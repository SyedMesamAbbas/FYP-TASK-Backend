using HouseofTutorAPI.Models;

namespace HouseofTutorAPI.Services;

/// <summary>An attended and accepted class, a completed study task or a submitted assignment.</summary>
public sealed record GoalActivity(string Kind, int CourseId, DateOnly Date, int Minutes, int[] TopicIds, bool Final = true)
{
    public const string Class = "Class", Task = "Task", Assignment = "Assignment";
}

public sealed record BadgeInfo(string Code, string Name, string Description, string Icon, int Target);

/// <summary>Fixed rules for learning goals and badges. No database access.</summary>
public static class GoalRules
{
    public const string Weekly = "Weekly", Monthly = "Monthly";
    public const string Completed = "Completed", Overdue = "Overdue", Pending = "Pending", InProgress = "In Progress";
    public const int MaxTarget = 1000;

    // Badge thresholds approved for this project.
    public const int StreakWeeks = 2, ExplorerTopics = 5, MasterHours = 10;
    /// <summary>Days left at which the deadline reminder is sent.</summary>
    public const int WeeklySoonDays = 2, MonthlySoonDays = 5;
    /// <summary>An overdue reminder is not sent for goals that ended longer ago than this.</summary>
    private const int OverdueNoticeDays = 7;

    public static readonly string[] Activities = { "Classes", "StudyHours", "StudyTasks", "Topics", "Assignments", "Other" };

    public static readonly BadgeInfo[] Badges =
    {
        new("FirstGoal", "First Goal", "Create your first learning goal.", "flag", 1),
        new("GoalAchiever", "Goal Achiever", "Complete a learning goal.", "emoji-events", 1),
        new("WeeklyChampion", "Weekly Champion", "Complete a weekly goal.", "date-range", 1),
        new("MonthlyChampion", "Monthly Champion", "Complete a monthly goal.", "event", 1),
        new("ConsistencyStar", "Consistency Star", $"Study {StreakWeeks} weeks in a row.", "star", StreakWeeks),
        new("CourseExplorer", "Course Explorer", $"Cover {ExplorerTopics} course topics in class.", "explore", ExplorerTopics),
        new("StudyMaster", "Study Master", $"Reach {MasterHours} study hours.", "school", MasterHours),
    };

    public static DateOnly Monday(DateOnly date) => StudyPlanner.Monday(date);

    /// <summary>
    /// Null when the goal is valid. old is the saved goal when editing: dates that did not
    /// change are not checked against today again.
    /// </summary>
    public static string? Validate(LearningGoalInput input, LearningGoal? old, DateOnly today)
    {
        var title = input.Title?.Trim() ?? "";
        if (title.Length is 0 or > 150) return "Enter a goal title of up to 150 characters.";
        if ((input.Description?.Trim().Length ?? 0) > 1000) return "The description can be at most 1000 characters.";
        if (input.Period is not (Weekly or Monthly)) return "Choose Weekly or Monthly.";
        if (!Activities.Contains(input.Activity)) return "Choose what the goal measures.";
        if (input.TargetValue is < 1 or > MaxTarget) return $"The target must be from 1 to {MaxTarget}.";
        if (input.StartDate == default || input.EndDate == default) return "Choose the start and end dates.";
        if (input.EndDate < input.StartDate) return "The end date cannot be before the start date.";

        var length = input.EndDate.DayNumber - input.StartDate.DayNumber + 1;
        if (input.Period == Weekly && length > 7) return "A weekly goal can last at most 7 days.";
        if (input.Period == Monthly && length > 31) return "A monthly goal can last at most 31 days.";

        var periodChanged = old == null || old.Period != input.Period;
        if (periodChanged || old!.StartDate != input.StartDate)
        {
            var earliest = input.Period == Weekly ? Monday(today) : new DateOnly(today.Year, today.Month, 1);
            if (input.StartDate < earliest)
                return input.Period == Weekly ? "A weekly goal cannot start before this week."
                    : "A monthly goal cannot start before this month.";
            if (input.StartDate > today.AddYears(1)) return "The start date is too far ahead.";
        }
        if ((old == null || old.EndDate != input.EndDate) && input.EndDate < today)
            return "The end date cannot be in the past.";
        return null;
    }

    public static IEnumerable<GoalActivity> Within(IEnumerable<GoalActivity> all, LearningGoal goal) =>
        all.Where(a => a.CourseId == goal.CourseId && a.Date >= goal.StartDate && a.Date <= goal.EndDate);

    /// <summary>Hours are measured in minutes so part of an hour counts.</summary>
    public static int Scale(string activity) => activity == "StudyHours" ? 60 : 1;

    /// <summary>
    /// Recorded progress in the goal's smallest unit. finalOnly leaves out submissions that can
    /// still be withdrawn, and is what badges use.
    /// </summary>
    public static int Done(LearningGoal goal, IEnumerable<GoalActivity> all, bool finalOnly = false)
    {
        if (goal.Activity == "Other") return goal.ManualValue;
        var own = Within(all, goal).Where(a => !finalOnly || a.Final);
        return goal.Activity switch
        {
            "Classes" => own.Count(a => a.Kind == GoalActivity.Class),
            "StudyHours" => own.Sum(a => a.Minutes),
            "StudyTasks" => own.Count(a => a.Kind == GoalActivity.Task),
            "Topics" => own.Where(a => a.Kind == GoalActivity.Class).SelectMany(a => a.TopicIds).Distinct().Count(),
            "Assignments" => own.Count(a => a.Kind == GoalActivity.Assignment),
            _ => 0
        };
    }

    public static bool Reached(LearningGoal goal, int done) => done >= goal.TargetValue * Scale(goal.Activity);

    /// <summary>Rounded down and never above 100.</summary>
    public static int Percent(int done, int target) =>
        target <= 0 ? 0 : (int)Math.Min(100, 100L * done / target);

    public static string Status(LearningGoal goal, int done, DateOnly today) =>
        Reached(goal, done) ? Completed
        : today > goal.EndDate ? Overdue
        : today < goal.StartDate || done == 0 ? Pending
        : InProgress;

    /// <summary>Hours are shown with one decimal, rounded down.</summary>
    public static decimal Shown(string activity, int done) =>
        activity == "StudyHours" ? Math.Floor(done / 6m) / 10m : done;

    public static string Unit(string activity) => activity switch
    {
        "Classes" => "classes",
        "StudyHours" => "study hours",
        "StudyTasks" => "study tasks",
        "Topics" => "topics",
        "Assignments" => "assignments",
        _ => "targets"
    };

    /// <summary>Weeks in a row with any recorded activity: the longest run.</summary>
    public static int Streak(IEnumerable<GoalActivity> all)
    {
        int best = 0, run = 0;
        DateOnly? last = null;
        foreach (var week in all.Where(a => a.Final).Select(a => Monday(a.Date)).Distinct().OrderBy(d => d))
        {
            run = last?.AddDays(7) == week ? run + 1 : 1;
            best = Math.Max(best, run);
            last = week;
        }
        return best;
    }

    /// <summary>How far the student is toward each badge; the target is reached when it is earned.</summary>
    public static Dictionary<string, int> BadgeProgress(IReadOnlyCollection<LearningGoal> goals,
        IReadOnlyCollection<GoalActivity> all)
    {
        // Goals the student fills in by hand earn no completion badge.
        var done = goals.Where(g => g.Activity != "Other" && Reached(g, Done(g, all, finalOnly: true))).ToList();
        var topics = all.Where(a => a.Kind == GoalActivity.Class).SelectMany(a => a.TopicIds).Distinct().Count();
        return new Dictionary<string, int>
        {
            ["FirstGoal"] = Math.Min(1, goals.Count),
            ["GoalAchiever"] = Math.Min(1, done.Count),
            ["WeeklyChampion"] = done.Any(g => g.Period == Weekly) ? 1 : 0,
            ["MonthlyChampion"] = done.Any(g => g.Period == Monthly) ? 1 : 0,
            ["ConsistencyStar"] = Math.Min(StreakWeeks, Streak(all)),
            ["CourseExplorer"] = Math.Min(ExplorerTopics, topics),
            ["StudyMaster"] = Math.Min(MasterHours, all.Sum(a => a.Minutes) / 60),
        };
    }

    /// <summary>The one reminder due for an unfinished goal, or null. Each kind is sent once.</summary>
    public static (string Kind, string Message)? Reminder(LearningGoal goal, int done, string course, DateOnly today)
    {
        if (Reached(goal, done) || today < goal.StartDate) return null;
        var target = goal.TargetValue * Scale(goal.Activity);
        var percent = Percent(done, target);
        var name = $"{goal.Period.ToLowerInvariant()} {course} goal";
        if (today > goal.EndDate)
            return today.DayNumber - goal.EndDate.DayNumber > OverdueNoticeDays ? null
                : ("overdue", $"Your {name} \"{goal.Title}\" is overdue at {percent}%. Open it to see what is left.");

        // Rounded up, so a goal is never described as having 0 left.
        var left = goal.Activity == "StudyHours" ? Math.Ceiling((target - done) / 6m) / 10m : target - done;
        var remaining = $"{left:0.#} {Unit(goal.Activity)} remain.";
        var days = goal.EndDate.DayNumber - today.DayNumber;
        if (days <= (goal.Period == Weekly ? WeeklySoonDays : MonthlySoonDays))
        {
            var when = days == 0 ? "ends today" : $"ends in {days} day{(days == 1 ? "" : "s")}";
            return ("soon", $"Your {name} is {percent}% complete and {when}. Only {remaining}");
        }
        var middle = goal.StartDate.DayNumber + (goal.EndDate.DayNumber - goal.StartDate.DayNumber) / 2;
        return today.DayNumber >= middle && percent < 50
            ? ("halfway", $"Half the time is gone and your {name} is {percent}% complete. {remaining}")
            : null;
    }
}
