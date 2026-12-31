using System.Security.Claims;
using System.Text.RegularExpressions;
using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>One dated class, used when checking for clashes.</summary>
public readonly record struct ClassSession(DateOnly Date, TimeOnly Start, TimeOnly End);

/// <summary>Ownership and double-booking checks shared by the student and tutor endpoints.</summary>
public static class ClassRules
{
    public static async Task<bool> IsOwnStudentClass(this HouseofTutorContext db, ClaimsPrincipal user, Request request)
    {
        var userId = user.UserId();
        return userId != null && request.StudentId != null
            && await db.Students.AnyAsync(s => s.StudentId == request.StudentId && s.UserId == userId);
    }

    public static async Task<bool> IsOwnTutorClass(this HouseofTutorContext db, ClaimsPrincipal user, Request request)
    {
        var userId = user.UserId();
        return userId != null && request.TutorId != null
            && await db.Tutors.AnyAsync(t => t.TutorId == request.TutorId && t.UserId == userId);
    }

    /// <summary>
    /// Why this tutor cannot be requested or assigned for the course, or null when they can.
    /// </summary>
    public static async Task<string?> TutorProblem(this HouseofTutorContext db, int tutorId, int courseId)
    {
        var tutor = await db.Tutors.AsNoTracking().FirstOrDefaultAsync(t => t.TutorId == tutorId);
        if (tutor == null) return "Tutor not found.";

        bool userActive = await db.Users.AnyAsync(u => u.UserId == tutor.UserId && u.AccountStatus == "Active");
        if ((tutor.Status != "Approved" && tutor.Status != "Active") || !userActive)
            return "The selected tutor is not approved and active.";
        if (!await db.TutorCourses.AnyAsync(tc => tc.TutorId == tutorId && tc.CourseId == courseId
                && tc.GradeVerificationStatus == "Verified"))
            return "The selected tutor does not teach this subject.";
        if (await db.IsCourseRestricted(tutorId, courseId))
            return CourseRestrictionRules.Blocked;
        if (!await db.TutorCourseRates.AnyAsync(r => r.TutorId == tutorId && r.CourseId == courseId && r.HourlyRate > 0))
            return "The selected tutor has no approved fee for this subject.";
        return null;
    }

    /// <summary>Parses every stored class time format, including a leading day ("Fri, 10:00-11:00 am").</summary>
    public static bool TryClassTime(string? time, out TimeOnly start, out TimeOnly end)
    {
        start = end = default;
        if (string.IsNullOrWhiteSpace(time)) return false;
        var text = Regex.Replace(time.Trim(), @"^(mon|tue|wed|thu|fri|sat|sun)[a-z]*[,\s]+", "", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"([ap])\s*\.\s*m\s*\.?", "$1m", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s+(to|till)\s+", "-", RegexOptions.IgnoreCase);
        if (Scheduling.TryRange(text, out start, out end)) return true;

        // "11:00 pm-12:00 am" ends at midnight, which is not after the start as a TimeOnly.
        var midnight = Regex.Match(text, @"^(.*)-\s*12:00\s*am$", RegexOptions.IgnoreCase);
        if (!midnight.Success) return false;
        if (!Scheduling.TryRange(midnight.Groups[1].Value + "-11:59 pm", out start, out _)) return false;
        end = TimeOnly.MaxValue;
        return true;
    }

    /// <summary>The message when the database stopped one of two bookings made at the same moment.</summary>
    public const string Busy = "Another change happened at the same time. Please try again.";

    public static bool IsDeadlock(Exception ex) =>
        ex.ToString().Contains("deadlocked", StringComparison.OrdinalIgnoreCase);

    /// <summary>Weekly sessions of a course plan: one class per slot and week.</summary>
    /// <summary>With a leave calendar, a date on leave is skipped and a week is added at the end instead.</summary>
    public static List<ClassSession> WeeklySessions(DateOnly startDate, int weeks, IEnumerable<(string Day, string Time)> slots,
        LeaveCalendar? leave = null)
    {
        var sessions = new List<ClassSession>();
        foreach (var slot in slots)
        {
            if (!TryClassTime(slot.Time, out var start, out var end)) continue;
            var first = startDate;
            while (!Scheduling.SameDay(slot.Day, first))
            {
                first = first.AddDays(1);
                if (first > startDate.AddDays(6)) break;
            }
            if (!Scheduling.SameDay(slot.Day, first)) continue;
            for (int week = 0, added = 0; added < weeks && week < weeks + 104; week++)
            {
                var date = first.AddDays(week * 7);
                if (leave?.IsOff(date, start, end) == true) continue;
                sessions.Add(new ClassSession(date, start, end));
                added++;
            }
        }
        return sessions;
    }

    /// <summary>
    /// The first overlap between the wanted sessions and the classes the tutor or the student
    /// already has: one-to-one classes, group classes and make-up classes. Null when free.
    /// Members of one study group share their class, so that is not a clash.
    /// </summary>
    public static async Task<string?> FindClassClash(this HouseofTutorContext db, int? tutorId,
        IReadOnlyCollection<int> studentIds, IReadOnlyCollection<ClassSession> sessions,
        IReadOnlyCollection<int>? ignoreRequestIds = null, int? studyGroupId = null)
    {
        if (sessions.Count == 0) return null;
        var from = sessions.Min(s => s.Date);
        var to = sessions.Max(s => s.Date);
        var ignore = ignoreRequestIds ?? Array.Empty<int>();

        string? Hit(string who, string kind, DateOnly date, TimeOnly start, TimeOnly end) =>
            sessions.Any(s => s.Date == date && s.Start < end && start < s.End)
                ? $"{who} already has {kind} on {date:ddd, dd MMM yyyy} at {start:HH\\:mm}-{end:HH\\:mm}."
                : null;

        if (tutorId is int tutor)
        {
            var leave = await db.LeaveCalendarOf(tutor);
            foreach (var s in sessions)
                if (leave.IsOff(s.Date, s.Start, s.End))
                    return $"The tutor is on leave on {s.Date:ddd, dd MMM yyyy} at {s.Start:HH\\:mm}-{s.End:HH\\:mm}.";
        }

        var requests = await db.Requests.AsNoTracking()
            .Where(r => r.Status == "Accepted" && !ignore.Contains(r.RequestId)
                        && ((tutorId != null && r.TutorId == tutorId)
                            || (r.StudentId != null && studentIds.Contains(r.StudentId.Value)))
                        && (r.ClassDate == null || (r.ClassDate >= from && r.ClassDate <= to)))
            .ToListAsync();
        foreach (var r in requests)
        {
            if (studyGroupId != null && r.StudyGroupId == studyGroupId) continue;
            if (!TryClassTime(r.Time, out var start, out var end)) continue;
            var who = tutorId != null && r.TutorId == tutorId ? "The tutor" : "The student";
            // Old rows without a date repeat every week on their day.
            var dates = r.ClassDate is DateOnly d
                ? new[] { d }
                : sessions.Select(s => s.Date).Where(x => Scheduling.SameDay(r.Day, x)).Distinct().ToArray();
            foreach (var date in dates)
                if (Hit(who, "a class", date, start, end) is string message) return message;
        }

        var groupClasses = await db.GroupClasses.AsNoTracking()
            .Where(c => c.Status != "Cancelled" && c.ClassDate >= from && c.ClassDate <= to
                        && (studyGroupId == null || c.StudyGroupId != studyGroupId)
                        && ((tutorId != null && c.TutorId == tutorId)
                            || db.StudyGroupMembers.Any(m => m.StudyGroupId == c.StudyGroupId
                                && m.Status == "Active" && studentIds.Contains(m.StudentId))))
            .Select(c => new { c.TutorId, c.ClassDate, c.StartTime, c.EndTime }).ToListAsync();
        foreach (var c in groupClasses)
            if (Hit(c.TutorId == tutorId ? "The tutor" : "The student", "a group class",
                    c.ClassDate, c.StartTime, c.EndTime) is string message) return message;

        var makeups = await db.MakeupClasses.AsNoTracking()
            .Where(m => m.Status != "Cancelled" && m.ClassDate >= from && m.ClassDate <= to
                        && ((tutorId != null && m.TutorId == tutorId)
                            || m.Students.Any(s => s.InvitationStatus != "Rejected" && studentIds.Contains(s.StudentId))))
            .Select(m => new { m.TutorId, m.ClassDate, m.StartTime, m.EndTime }).ToListAsync();
        foreach (var m in makeups)
            if (Hit(m.TutorId == tutorId ? "The tutor" : "The student", "a make-up class",
                    m.ClassDate, m.StartTime, m.EndTime) is string message) return message;

        return null;
    }

    /// <summary>Clash check for moving one existing class to a new date and time.</summary>
    public static async Task<string?> RescheduleClash(this HouseofTutorContext db, Request original, DateOnly date,
        string? time, int? alsoIgnoreRequestId = null)
    {
        if (!TryClassTime(time, out var start, out var end)) return "The class time is not valid.";
        if (date.ToDateTime(start) <= PakistanTime.Now()) return "This date and time has already passed.";
        // The clash check below skips the group's own classes, so another class of the group is looked for here.
        if (original.StudyGroupId is int group)
        {
            var others = await db.Requests.AsNoTracking()
                .Where(r => r.StudyGroupId == group && r.Status == "Accepted" && r.ClassDate == date
                            && !(r.ClassDate == original.ClassDate && r.Time == original.Time))
                .Select(r => r.Time).ToListAsync();
            if (others.Any(t => TryClassTime(t, out var s, out var e) && s < end && start < e))
                return "This group already has a class at that time.";
        }
        var ignore = new List<int> { original.RequestId };
        if (alsoIgnoreRequestId != null) ignore.Add(alsoIgnoreRequestId.Value);
        return await db.FindClassClash(original.TutorId,
            original.StudentId is int s ? new[] { s } : Array.Empty<int>(),
            new[] { new ClassSession(date, start, end) }, ignore, original.StudyGroupId);
    }
}
