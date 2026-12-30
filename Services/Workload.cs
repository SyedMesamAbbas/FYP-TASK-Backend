using HouseofTutorAPI.Models;

namespace HouseofTutorAPI.Services;

/// <summary>
/// One booked date and time of a tutor. A group class is one session. Exactly one of
/// <paramref name="GroupId"/> and <paramref name="StudentId"/> is set.
/// </summary>
public sealed record WorkSession(
    DateOnly Date, TimeOnly Start, TimeOnly End, bool Completed, string Kind,
    int CourseId, int? StudentId, int? GroupId, int? RequestId);

public sealed record WorkWarning(string Type, DateOnly? Date, string Message);

/// <summary>Numbers for a day or a week. All durations are minutes.</summary>
public sealed record WorkTotals(
    int Classes, int Completed, int Upcoming, int NotRecorded, int Cancelled,
    int ScheduledMinutes, int AvailableMinutes, int RemainingMinutes, double? Utilization);

public sealed record WorkDay(DateOnly Date, WorkTotals Totals, List<WorkSession> Sessions, List<WorkWarning> Warnings);

/// <summary>
/// Teaching hours and capacity, calculated from the tutor's classes, weekly availability
/// and leave. No database access and nothing is changed: warnings are information only.
/// </summary>
public static class Workload
{
    // Ranges are [from, to) in minutes from midnight.
    private static (int From, int To) Range(TimeOnly start, TimeOnly end) =>
        ((int)Math.Round(start.ToTimeSpan().TotalMinutes), (int)Math.Round(end.ToTimeSpan().TotalMinutes));

    private static List<(int From, int To)> Merge(IEnumerable<(int From, int To)> ranges)
    {
        var result = new List<(int From, int To)>();
        foreach (var r in ranges.Where(r => r.From < r.To).OrderBy(r => r.From))
            if (result.Count > 0 && r.From <= result[^1].To)
                result[^1] = (result[^1].From, Math.Max(result[^1].To, r.To));
            else result.Add(r);
        return result;
    }

    private static List<(int From, int To)> Subtract(List<(int From, int To)> from, List<(int From, int To)> remove)
    {
        var result = new List<(int From, int To)>();
        foreach (var range in from)
        {
            var start = range.From;
            foreach (var cut in remove.Where(c => c.From < range.To && range.From < c.To))
            {
                if (cut.From > start) result.Add((start, cut.From));
                start = Math.Max(start, cut.To);
            }
            if (start < range.To) result.Add((start, range.To));
        }
        return result;
    }

    // Both lists are merged, so the shared parts never overlap each other.
    private static int Shared(List<(int From, int To)> a, List<(int From, int To)> b) =>
        a.Sum(x => b.Sum(y => Math.Max(0, Math.Min(x.To, y.To) - Math.Max(x.From, y.From))));

    private static int Length(List<(int From, int To)> ranges) => ranges.Sum(r => r.To - r.From);

    private static double? Percent(int scheduled, int available) =>
        available == 0 ? null : Math.Round(scheduled * 100.0 / available, 1);

    private static string Clock(TimeOnly t) => t.ToString("HH\\:mm");

    public static string Hours(int minutes) =>
        minutes % 60 == 0 ? $"{minutes / 60}h" : $"{minutes / 60}h {minutes % 60}m";

    /// <summary>The weekly availability rows that apply on this date.</summary>
    private static List<(int From, int To)> Offered(DateOnly date, IEnumerable<Schedule> schedule)
    {
        var ranges = new List<(int, int)>();
        foreach (var s in schedule)
            if (Scheduling.SameDay(s.Day, date)
                && (s.StartDate == null || s.StartDate <= date) && (s.EndDate == null || s.EndDate >= date)
                && ClassRules.TryClassTime(s.Time, out var start, out var end))
                ranges.Add(Range(start, end));
        return Merge(ranges);
    }

    public static WorkDay Day(DateOnly date, IEnumerable<WorkSession> all, IReadOnlyCollection<Schedule> schedule,
        IReadOnlyCollection<TutorLeave> leaves, int cancelled, DateTime now)
    {
        var sessions = all.Where(s => s.Date == date).OrderBy(s => s.Start).ThenBy(s => s.End).ToList();
        var offered = Offered(date, schedule);
        var off = Merge(leaves
            .Where(l => LeaveCalendar.Covers(l, date, l.StartTime ?? TimeOnly.MinValue, l.EndTime ?? TimeOnly.MaxValue))
            .Select(l => l.StartTime == null ? (0, 24 * 60) : Range(l.StartTime.Value, l.EndTime!.Value)));
        var available = Subtract(offered, off);
        var busy = Merge(sessions.Select(s => Range(s.Start, s.End)));

        var scheduled = Length(busy);
        var free = Length(available);
        var completed = sessions.Count(s => s.Completed);
        var upcoming = sessions.Count(s => !s.Completed && s.Date.ToDateTime(s.End) > now);
        var totals = new WorkTotals(sessions.Count, completed, upcoming, sessions.Count - completed - upcoming,
            cancelled, scheduled, free, free - Shared(available, busy), Percent(scheduled, free));

        var warnings = new List<WorkWarning>();
        if (date >= DateOnly.FromDateTime(now))
        {
            void Warn(string type, string message) => warnings.Add(new WorkWarning(type, date, message));

            for (var i = 0; i < sessions.Count; i++)
                for (var j = i + 1; j < sessions.Count; j++)
                    if (sessions[i].Start < sessions[j].End && sessions[j].Start < sessions[i].End)
                        Warn("Overlap", $"Classes at {Clock(sessions[i].Start)}-{Clock(sessions[i].End)} and "
                            + $"{Clock(sessions[j].Start)}-{Clock(sessions[j].End)} overlap.");

            foreach (var s in sessions)
            {
                var range = new List<(int From, int To)> { Range(s.Start, s.End) };
                if (Shared(off, range) > 0)
                    Warn("OnLeave", $"The class at {Clock(s.Start)}-{Clock(s.End)} is during your leave.");
                if (Shared(offered, range) < Length(range))
                    Warn("OutsideAvailability", $"The class at {Clock(s.Start)}-{Clock(s.End)} is outside your availability.");
            }

            if (scheduled > free)
                Warn("OverCapacity", $"{Hours(scheduled)} of classes but only {Hours(free)} available.");
        }

        return new WorkDay(date, totals, sessions, warnings);
    }

    /// <summary>Adds up the days of a week.</summary>
    public static (WorkTotals Totals, List<WorkWarning> Warnings) Week(IReadOnlyList<WorkDay> days, DateTime now)
    {
        var scheduled = days.Sum(d => d.Totals.ScheduledMinutes);
        var available = days.Sum(d => d.Totals.AvailableMinutes);
        var totals = new WorkTotals(
            days.Sum(d => d.Totals.Classes), days.Sum(d => d.Totals.Completed), days.Sum(d => d.Totals.Upcoming),
            days.Sum(d => d.Totals.NotRecorded), days.Sum(d => d.Totals.Cancelled),
            scheduled, available, days.Sum(d => d.Totals.RemainingMinutes), Percent(scheduled, available));

        var warnings = days.SelectMany(d => d.Warnings).ToList();
        if (days[^1].Date >= DateOnly.FromDateTime(now) && scheduled > available)
            warnings.Insert(0, new WorkWarning("OverCapacity", null,
                $"This week has {Hours(scheduled)} of classes but only {Hours(available)} available."));
        return (totals, warnings);
    }
}
