using HouseofTutorAPI.Models;

namespace HouseofTutorAPI.Services;

/// <summary>What is known about one topic for one student.</summary>
public sealed record TopicState(
    int TopicId, string TopicName, int CourseId, string CourseTitle, int Order,
    decimal? Latest, string Category, bool ConsistentlyLow, bool Completed, bool MissedClass,
    int? AssessmentInDays, string Reason, int? LatestTutorId, bool SelfStudied);

/// <summary>How much study a topic needs in one week.</summary>
public sealed record StudyNeed(string Activity, int Minutes, int Sessions, int Score)
{
    public string Priority => Score >= 90 ? "High" : Score >= 45 ? "Medium" : "Low";
}

/// <summary>All study plan rules. No database access, so it can be tested directly.</summary>
public static class StudyPlanner
{
    public const string NoData = "Not enough data";
    public const int PlanDays = 7;
    /// <summary>An assessment this close raises the priority of its topics.</summary>
    public const int AssessmentWindow = 14;
    /// <summary>A task that must be kept is placed within this many days.</summary>
    public const int MaxDays = 60;

    public static readonly string[] Days = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

    public static string DayName(DateOnly date) => Days[((int)date.DayOfWeek + 6) % 7];

    public static DateOnly Monday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    public static bool IsStudyDay(StudyPreference p, DateOnly date) => p.StudyDays.Split(',').Contains(DayName(date));

    /// <summary>The two Admin thresholds, with the gap between them split into two categories.</summary>
    public static string Category(decimal? latest, decimal weak, decimal strong) =>
        latest == null ? NoData
        : latest < weak ? "Weak"
        : latest >= strong ? "Strong"
        : latest < (weak + strong) / 2 ? "Needs Improvement" : "Average";

    /// <summary>Null when the topic needs no study now.</summary>
    public static StudyNeed? Need(TopicState t)
    {
        var near = t.AssessmentInDays is >= 0 and <= AssessmentWindow;
        var (activity, minutes, sessions, score) = t.Category switch
        {
            "Weak" => (t.Completed ? "Practice" : "Study", 40, 3, 100),
            "Needs Improvement" => (t.Completed ? "Practice" : "Study", 30, 2, 70),
            "Average" => t.Completed ? ("Revision", 20, 1, 30) : ("Study", 30, 1, 45),
            "Strong" => ("Revision", 20, near ? 1 : 0, 10),
            _ => t.Completed ? ("Revision", 20, 1, 20) : ("Study", 30, 1, 50)
        };
        if (sessions == 0) return null;
        if (t.ConsistentlyLow) score += 20;
        if (t.MissedClass && !t.Completed) score += 15;
        if (near) score += (t.Category == "Strong" ? 10 : t.Completed ? 30 : 40) + AssessmentWindow - t.AssessmentInDays!.Value;
        return new StudyNeed(activity, minutes, sessions, score);
    }

    /// <summary>
    /// Topics to plan now. New topics follow the subject's order, a few at a time, unless an
    /// assessment covers them. A target date raises how many are planned each week.
    /// </summary>
    public static List<TopicState> Select(IEnumerable<TopicState> topics, DateOnly today, DateOnly? target)
    {
        var chosen = new List<TopicState>();
        foreach (var course in topics.GroupBy(t => t.CourseId))
        {
            bool IsNew(TopicState t) => t.Category == NoData && !t.Completed;
            bool Near(TopicState t) => t.AssessmentInDays is >= 0 and <= AssessmentWindow;
            var fresh = course.Where(t => IsNew(t) && !Near(t) && !t.SelfStudied)
                .OrderBy(t => t.Order).ThenBy(t => t.TopicId).ToList();
            var weekly = 2;
            if (target > today)
                weekly = Math.Max(2, (int)Math.Ceiling(fresh.Count * 7.0 / (target.Value.DayNumber - today.DayNumber)));
            chosen.AddRange(course.Where(t => !IsNew(t) || Near(t)));
            chosen.AddRange(fresh.Take(weekly));
        }
        return chosen;
    }

    /// <summary>
    /// Changes the pending tasks of a plan and returns the new ones. Completed tasks and tasks of
    /// past days are only read. No pending task is dropped.
    /// </summary>
    /// <param name="tasks">Every Pending task, and Completed tasks of the last week or later.</param>
    /// <param name="extra">A new task that must be placed (an accepted recommendation).</param>
    public static List<StudyTask> Plan(StudyPreference p, List<TopicState> topics, List<StudyTask> tasks,
        DateOnly today, DateTime now, StudyTask? extra = null)
    {
        var states = topics.ToDictionary(t => t.TopicId);
        var needs = topics.ToDictionary(t => t.TopicId, Need);
        var live = tasks.Where(t => t.Status == "Pending" && t.TaskDate >= today).ToList();
        var advised = live.Append(extra).Where(t => t?.RecommendationId != null || t == extra)
            .Where(t => t != null).Select(t => t!.TopicId).ToHashSet();

        StudyNeed Effective(int topicId)
        {
            // An improved topic keeps its tasks as light revision.
            var need = needs.GetValueOrDefault(topicId) ?? new StudyNeed("Revision", 20, 0, 5);
            if (advised.Contains(topicId)) need = need with { Score = Math.Max(110, need.Score), Minutes = Math.Max(30, need.Minutes) };
            return need with { Minutes = Math.Min(need.Minutes, p.DailyMinutes) };
        }

        foreach (var task in live.Append(extra).Where(t => t != null).Select(t => t!))
        {
            var need = Effective(task.TopicId);
            var activity = task.RecommendationId != null || task == extra ? task.Activity : need.Activity;
            var reason = states.TryGetValue(task.TopicId, out var state) ? state.Reason : task.Reason;
            if (task.RecommendationId != null || task == extra) reason = "Recommended by your tutor. " + reason;
            if (reason.Length > 300) reason = reason[..300];
            if (task.Activity == activity && task.Priority == need.Priority && task.Reason == reason
                && task.Minutes == need.Minutes) continue;
            (task.Activity, task.Priority, task.Reason, task.Minutes) = (activity, need.Priority, reason, need.Minutes);
            task.UpdatedAt = now;
        }

        // Load already on each day: completed work, dates chosen by the student and today's list.
        var load = new Dictionary<DateOnly, int>();
        var onDay = new HashSet<(int, DateOnly)>();
        void Put(int topicId, DateOnly day, int minutes)
        {
            load[day] = load.GetValueOrDefault(day) + minutes;
            onDay.Add((topicId, day));
        }
        int Capacity(DateOnly day) => IsStudyDay(p, day) ? p.DailyMinutes : 0;

        foreach (var t in tasks.Where(t => t.Status == "Completed" || (t.Status == "Pending" && t.IsFixed && t.TaskDate >= today)))
            Put(t.TopicId, t.TaskDate, t.Minutes);
        var movable = live.Where(t => !t.IsFixed && t.TaskDate > today).ToList();
        foreach (var t in live.Where(t => !t.IsFixed && t.TaskDate == today)
                     .OrderByDescending(t => Effective(t.TopicId).Score).ThenBy(t => t.StudyTaskId))
        {
            if (load.GetValueOrDefault(today) + t.Minutes <= Capacity(today)) Put(t.TopicId, today, t.Minutes);
            else movable.Add(t);
        }

        // What must be placed again, then what is still missing this week.
        var wanted = new List<(int TopicId, bool Keep, int Rank)>();
        foreach (var group in movable.GroupBy(t => t.TopicId))
        {
            var score = Effective(group.Key).Score;
            wanted.AddRange(group.Select((_, i) => (group.Key, true, score - 25 * i)));
        }
        if (extra != null) wanted.Add((extra.TopicId, true, 1000));

        var overdue = tasks.Where(t => t.Status == "Pending" && t.TaskDate < today).Select(t => t.TopicId).ToHashSet();
        var weekAgo = today.AddDays(-PlanDays);
        foreach (var topic in Select(topics, today, p.TargetDate))
        {
            // A missed topic waits until the student confirms its new date.
            if (needs[topic.TopicId] is not { } need || overdue.Contains(topic.TopicId)) continue;
            var have = tasks.Count(t => t.TopicId == topic.TopicId &&
                (t.Status == "Pending" ? t.TaskDate >= today : t.Status == "Completed" && t.TaskDate > weekAgo));
            if (extra?.TopicId == topic.TopicId) have++;
            for (var i = have; i < need.Sessions; i++)
                wanted.Add((topic.TopicId, false, Effective(topic.TopicId).Score - 25 * i));
        }

        var placed = new Dictionary<int, List<DateOnly>>();
        foreach (var (topicId, keep, _) in wanted.OrderByDescending(w => w.Rank).ThenByDescending(w => w.Keep)
                     .ThenBy(w => states.GetValueOrDefault(w.TopicId)?.Order ?? 0).ThenBy(w => w.TopicId))
        {
            var minutes = Effective(topicId).Minutes;
            bool Fits(DateOnly d) => !onDay.Contains((topicId, d)) && load.GetValueOrDefault(d) + minutes <= Capacity(d);
            // Sessions of one topic are spread out when there is room.
            bool Spaced(DateOnly d) => !onDay.Contains((topicId, d.AddDays(-1))) && !onDay.Contains((topicId, d.AddDays(1)));
            var days = Enumerable.Range(0, PlanDays).Select(today.AddDays).Where(Fits).ToList();
            DateOnly? day = days.Cast<DateOnly?>().FirstOrDefault(d => Spaced(d!.Value)) ?? days.Cast<DateOnly?>().FirstOrDefault();
            if (day == null && keep)
                day = Enumerable.Range(PlanDays, MaxDays * 7).Select(today.AddDays).Where(Fits).Cast<DateOnly?>().FirstOrDefault();
            if (day == null) continue;
            Put(topicId, day.Value, minutes);
            if (!placed.TryGetValue(topicId, out var list)) placed[topicId] = list = new List<DateOnly>();
            list.Add(day.Value);
        }

        var created = new List<StudyTask>();
        foreach (var (topicId, dates) in placed)
        {
            // A task whose date is still planned stays there, so the unique index never sees a clash.
            var rows = movable.Where(t => t.TopicId == topicId).ToList();
            var free = dates.ToList();
            rows.RemoveAll(t => free.Remove(t.TaskDate));
            free.Sort();
            foreach (var row in rows.OrderBy(t => t.TaskDate))
            {
                if (free.Count == 0) break;
                (row.TaskDate, row.UpdatedAt) = (free[0], now);
                free.RemoveAt(0);
            }
            if (extra?.TopicId == topicId && free.Count > 0)
            {
                extra.TaskDate = free[0];
                free.RemoveAt(0);
                created.Add(extra);
            }
            var need = Effective(topicId);
            var state = states.GetValueOrDefault(topicId);
            if (state == null) continue;
            created.AddRange(free.Select(d => new StudyTask
            {
                StudentId = p.StudentId, CourseId = state.CourseId, TopicId = topicId, Activity = need.Activity,
                TaskDate = d, Minutes = need.Minutes, Priority = need.Priority, Reason = state.Reason,
                CreatedAt = now, UpdatedAt = now
            }));
        }
        return created;
    }

    /// <summary>
    /// A date for each missed task, most important first. Tasks the planner placed itself make
    /// room, so only completed work and dates chosen by the student count from tomorrow on.
    /// </summary>
    public static Dictionary<int, DateOnly> Suggest(StudyPreference p, List<StudyTask> tasks, DateOnly today)
    {
        var used = tasks.Where(t => t.Status == "Completed" || (t.Status == "Pending" && (t.IsFixed || t.TaskDate == today)))
            .GroupBy(t => t.TaskDate).ToDictionary(g => g.Key, g => g.Sum(t => t.Minutes));
        var onDay = tasks.Where(t => t.Status is "Pending" or "Completed").Select(t => (t.TopicId, t.TaskDate)).ToHashSet();
        var result = new Dictionary<int, DateOnly>();
        foreach (var t in tasks.Where(t => t.Status == "Pending" && t.TaskDate < today)
                     .OrderBy(t => Array.IndexOf(new[] { "High", "Medium", "Low" }, t.Priority)).ThenBy(t => t.TaskDate)
                     .ThenBy(t => t.StudyTaskId))
        {
            var minutes = Math.Min(t.Minutes, p.DailyMinutes);
            for (var i = 0; i <= MaxDays; i++)
            {
                var day = today.AddDays(i);
                if (!IsStudyDay(p, day) || onDay.Contains((t.TopicId, day))
                    || used.GetValueOrDefault(day) + minutes > p.DailyMinutes) continue;
                used[day] = used.GetValueOrDefault(day) + minutes;
                onDay.Add((t.TopicId, day));
                result[t.StudyTaskId] = day;
                break;
            }
        }
        return result;
    }

    /// <summary>The day all topics that still need study could be finished; null when nothing is left.</summary>
    public static DateOnly? FinishDate(StudyPreference p, IEnumerable<TopicState> topics, DateOnly today)
    {
        var minutes = topics.Where(t => !t.SelfStudied || t.Category is "Weak" or "Needs Improvement")
            .Where(t => !t.Completed || t.Category is "Weak" or "Needs Improvement")
            .Select(Need).Where(n => n != null).Sum(n => n!.Minutes * n.Sessions);
        if (minutes == 0) return null;
        var day = today;
        for (var i = 0; i < 3650; i++, day = day.AddDays(1))
        {
            if (IsStudyDay(p, day)) minutes -= p.DailyMinutes;
            if (minutes <= 0) break;
        }
        return day;
    }

    /// <summary>Planned and completed counts of one day. A task moved before its day ended is not counted.</summary>
    public static (int Planned, int Completed) DayCounts(IEnumerable<StudyTask> tasks, DateOnly day,
        Func<DateTime, DateOnly> localDate)
    {
        var rows = tasks.Where(t => t.TaskDate == day && (t.Status is "Pending" or "Completed"
            || (t.Status == "Rescheduled" && localDate(t.UpdatedAt) > day))).ToList();
        return (rows.Count, rows.Count(t => t.Status == "Completed"));
    }

    /// <summary>One message for the whole day, following the student's switches; null when there is nothing to say.</summary>
    public static string? Reminder(StudyPreference p, DateOnly today, int pendingToday, int missed,
        int? lastWeekMinutes, IReadOnlyList<(string Title, int InDays)> assessments, int toRevise, int notCovered)
    {
        var parts = new List<string>();
        if (p.RemindDaily && pendingToday > 0) parts.Add($"{pendingToday} study task(s) left today.");
        if (p.RemindDaily && missed > 0) parts.Add($"{missed} missed task(s) need a new date.");
        if (p.RemindAssessments)
            parts.AddRange(assessments.Where(a => a.InDays <= 3).Take(3).Select(a =>
                $"\"{a.Title}\" is {(a.InDays == 0 ? "today" : a.InDays == 1 ? "tomorrow" : $"in {a.InDays} days")}."));
        if (today.DayOfWeek == DayOfWeek.Monday)
        {
            if (p.RemindWeekly && lastWeekMinutes < p.WeeklyGoalMinutes)
                parts.Add($"Last week you studied {lastWeekMinutes} of {p.WeeklyGoalMinutes} minutes.");
            if (p.RemindRevision && toRevise > 0) parts.Add($"{toRevise} topic(s) need revision.");
            if (p.RemindRevision && notCovered > 0) parts.Add($"{notCovered} topic(s) are not covered yet.");
        }
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }
}
