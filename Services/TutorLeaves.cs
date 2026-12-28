using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>The one place that decides whether a tutor is off at a date and time.</summary>
public sealed class LeaveCalendar
{
    private readonly IReadOnlyList<TutorLeave> _leaves;

    public LeaveCalendar(IReadOnlyList<TutorLeave> leaves) => _leaves = leaves;

    public static bool Covers(TutorLeave leave, DateOnly date, TimeOnly start, TimeOnly end)
    {
        if (date < leave.StartDate) return false;
        if (leave.WeekDay != null)
        {
            if (!Scheduling.SameDay(leave.WeekDay, date)) return false;
        }
        else if (date > leave.EndDate) return false;
        return leave.StartTime == null || (start < leave.EndTime && leave.StartTime < end);
    }

    public bool IsOff(DateOnly date, TimeOnly start, TimeOnly end) => _leaves.Any(l => Covers(l, date, start, end));

    /// <summary>A weekly day off covers this weekly slot, so it cannot be booked at all.</summary>
    public bool WeeklyOff(string? day, TimeOnly start, TimeOnly end) =>
        _leaves.Any(l => l.WeekDay != null && Scheduling.SameDayName(l.WeekDay, day)
                         && (l.StartTime == null || (start < l.EndTime && l.StartTime < end)));
}

public static class TutorLeaves
{
    /// <summary>Request status of a group member who accepted a move the others have not answered.</summary>
    public const string AwaitingGroup = "AwaitingGroup";

    public static async Task<LeaveCalendar> LeaveCalendarOf(this HouseofTutorContext db, int tutorId) =>
        new(await db.TutorLeaves.AsNoTracking().Where(l => l.TutorId == tutorId).ToListAsync());

    public static async Task<bool> TutorIsOff(this HouseofTutorContext db, int? tutorId, DateOnly date, string? time) =>
        tutorId is int id && ClassRules.TryClassTime(time, out var start, out var end)
        && (await db.LeaveCalendarOf(id)).IsOff(date, start, end);

    /// <summary>A message when one of the slots falls on the tutor's weekly day off.</summary>
    public static string? WeeklyOffProblem(this LeaveCalendar calendar, IEnumerable<(string Day, string Time)> slots)
    {
        foreach (var slot in slots)
            if (ClassRules.TryClassTime(slot.Time, out var start, out var end) && calendar.WeeklyOff(slot.Day, start, end))
                return $"The tutor has a weekly day off on {slot.Day} {slot.Time}.";
        return null;
    }

    /// <summary>
    /// A move proposed because of leave: the original class is still booked while the answer is awaited.
    /// (An ordinary reschedule marks the original "Rescheduled" straight away.)
    /// </summary>
    public static bool IsOpenMove(Request child, Request parent) =>
        child.RequestType is "Reschedule" or "Preschedule"
        && child.Status is "RequestedByTutor" or "RequestedByStudent" or AwaitingGroup
        && parent.Status is "Accepted" or "Complete";

    /// <summary>All members' requests for the same group move.</summary>
    public static async Task<List<Request>> GroupMoveOf(this HouseofTutorContext db, Request child) =>
        await db.Requests.Where(r => r.StudyGroupId == child.StudyGroupId && r.TutorId == child.TutorId
                && r.RequestType == child.RequestType && r.ClassDate == child.ClassDate
                && r.OriginalClassDate == child.OriginalClassDate && r.Time == child.Time
                && (r.Status == "RequestedByTutor" || r.Status == "RequestedByStudent" || r.Status == AwaitingGroup))
            .ToListAsync();
}
