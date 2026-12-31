using HouseofTutorAPI.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// Reads recorded classes, study tasks and assignments to measure goals. It writes only
/// Learning_Goal, Student_Badge and notifications, never academic records.
/// </summary>
public sealed class LearningGoalService
{
    private readonly HouseofTutorContext db;
    private readonly NotificationService notifications;
    private readonly ILogger<LearningGoalService> logger;

    public LearningGoalService(HouseofTutorContext db, NotificationService notifications,
        ILogger<LearningGoalService> logger)
    {
        this.db = db;
        this.notifications = notifications;
        this.logger = logger;
    }

    // ------------------------------------------------------------------ reading activity

    /// <summary>Subjects with an accepted booking or an active study group.</summary>
    public async Task<List<int>> EnrolledCourses(int studentId)
    {
        var ids = await db.CourseClasses().AsNoTracking()
            .Where(r => r.StudentId == studentId && r.CourseId != null && r.Status == "Accepted")
            .Select(r => r.CourseId!.Value).Distinct().ToListAsync();
        ids.AddRange(await (
            from g in db.StudyGroups.AsNoTracking()
            join m in db.StudyGroupMembers.AsNoTracking() on g.StudyGroupId equals m.StudyGroupId
            where m.StudentId == studentId && m.Status == "Active" && g.TutorId != null
                  && g.Status != "Cancelled" && g.Status != "Completed"
            select g.CourseId).ToListAsync());
        return ids.Distinct().ToList();
    }

    /// <summary>
    /// Everything the system recorded for the student. A class counts when the student attended,
    /// the tutor was present and the record is accepted, the same rule as the study plan.
    /// </summary>
    private async Task<List<GoalActivity>> Activity(int studentId)
    {
        var single = await db.IndividualClassAttendances.AsNoTracking()
            .Where(a => a.StudentId == studentId && a.VerificationStatus == "Accepted" && a.TutorStatus != "Absent")
            .Select(a => new
            {
                a.CourseId, a.ClassDate, a.StartTime, a.EndTime, a.AttendanceStatus,
                Topics = a.Topics.Select(t => t.TopicId).ToList()
            }).ToListAsync();
        var group = await (
            from a in db.GroupClassAttendances.AsNoTracking()
            join c in db.GroupClasses.AsNoTracking() on a.GroupClassId equals c.GroupClassId
            where a.StudentId == studentId && c.Status == "Completed"
                  && a.VerificationStatus == "Accepted" && c.TutorStatus != "Absent"
            select new
            {
                c.CourseId, c.ClassDate, c.StartTime, c.EndTime, a.AttendanceStatus,
                Topics = c.Topics.Select(t => t.TopicId).ToList()
            }).ToListAsync();
        var makeups = await (
            from s in db.MakeupClassStudents.AsNoTracking()
            join m in db.MakeupClasses.AsNoTracking() on s.MakeupClassId equals m.MakeupClassId
            where s.StudentId == studentId && m.Status == "Completed" && s.InvitationStatus != "Rejected"
                  && s.VerificationStatus == "Accepted" && m.TutorStatus != "Absent"
            select new
            {
                m.CourseId, m.ClassDate, m.StartTime, m.EndTime, s.AttendanceStatus,
                Topics = db.MakeupClassTopics.Where(t => t.MakeupClassId == m.MakeupClassId)
                    .Select(t => t.TopicId).ToList()
            }).ToListAsync();

        static GoalActivity Attended(int courseId, DateOnly date, TimeOnly start, TimeOnly end, List<int> topics) =>
            new(GoalActivity.Class, courseId, date,
                Math.Max(0, (int)(end.ToTimeSpan() - start.ToTimeSpan()).TotalMinutes), topics.ToArray());
        var all = single.Where(c => AttendanceRules.Attended(c.AttendanceStatus))
            .Select(c => Attended(c.CourseId, c.ClassDate, c.StartTime, c.EndTime, c.Topics))
            .Concat(group.Where(c => AttendanceRules.Attended(c.AttendanceStatus))
                .Select(c => Attended(c.CourseId, c.ClassDate, c.StartTime, c.EndTime, c.Topics)))
            .Concat(makeups.Where(c => AttendanceRules.Attended(c.AttendanceStatus))
                .Select(c => Attended(c.CourseId, c.ClassDate, c.StartTime, c.EndTime, c.Topics)))
            .ToList();

        var tasks = await db.StudyTasks.AsNoTracking()
            .Where(t => t.StudentId == studentId && t.Status == "Completed" && t.CompletedAt != null)
            .Select(t => new { t.CourseId, t.CompletedAt, t.Minutes }).ToListAsync();
        // Study task times are UTC; Pakistan is always five hours ahead.
        all.AddRange(tasks.Select(t => new GoalActivity(GoalActivity.Task, t.CourseId,
            DateOnly.FromDateTime(t.CompletedAt!.Value.AddHours(5)), t.Minutes, Array.Empty<int>())));

        var now = PakistanTime.Now();
        var assignments = await db.AssessmentStudents.AsNoTracking()
            .Where(s => s.StudentId == studentId && s.SubmittedAt != null && s.Assessment.AssessmentType == "Assignment")
            .Select(s => new { s.Assessment.CourseId, s.SubmittedAt, s.ReviewedAt, s.Assessment.SubmissionDeadline })
            .ToListAsync();
        // Submission times are already Pakistan time.
        all.AddRange(assignments.Select(a => new GoalActivity(GoalActivity.Assignment, a.CourseId,
            DateOnly.FromDateTime(a.SubmittedAt!.Value), 0, Array.Empty<int>(),
            a.ReviewedAt != null || a.SubmissionDeadline < now)));
        return all;
    }

    // ------------------------------------------------------------------ keeping results up to date

    /// <summary>One change at a time per student, so a badge cannot be awarded twice.</summary>
    private async Task<T> Locked<T>(int studentId, Func<Task<T>> work)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var resource = $"learning-goals:{studentId}";
        await db.Database.ExecuteSqlInterpolatedAsync($@"DECLARE @r int;
            EXEC @r = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
            IF @r < 0 THROW 51000, 'Your learning goals are busy. Please try again.', 1;");
        var result = await work();
        await transaction.CommitAsync();
        return result;
    }

    private sealed record Snapshot(List<LearningGoal> Goals, List<GoalActivity> Activity, List<StudentBadge> Badges);

    /// <summary>Records which goals are complete and awards any new badges. Call inside Locked.</summary>
    private async Task<Snapshot> Evaluate(int studentId)
    {
        var goals = await db.LearningGoals.Where(g => g.StudentId == studentId).ToListAsync();
        var activity = await Activity(studentId);
        var now = DateTime.UtcNow;
        foreach (var goal in goals)
        {
            var reached = GoalRules.Reached(goal, GoalRules.Done(goal, activity));
            if (reached && goal.CompletedAt == null) goal.CompletedAt = now;
            else if (!reached) goal.CompletedAt = null;
        }

        var badges = await db.StudentBadges.Where(b => b.StudentId == studentId).ToListAsync();
        var progress = GoalRules.BadgeProgress(goals, activity);
        foreach (var badge in GoalRules.Badges.Where(b => progress[b.Code] >= b.Target
                     && badges.All(x => x.BadgeCode != b.Code)))
        {
            var row = new StudentBadge { StudentId = studentId, BadgeCode = badge.Code, EarnedAt = now };
            db.StudentBadges.Add(row);
            badges.Add(row);
        }
        await db.SaveChangesAsync();
        return new Snapshot(goals, activity, badges);
    }

    // ------------------------------------------------------------------ responses

    private static object Describe(LearningGoal g, List<GoalActivity> activity, IReadOnlyDictionary<int, string> courses,
        DateOnly today)
    {
        var done = GoalRules.Done(g, activity);
        var scale = GoalRules.Scale(g.Activity);
        var completed = GoalRules.Shown(g.Activity, done);
        return new
        {
            g.GoalId, g.Title, g.Description, g.CourseId,
            courseTitle = courses.GetValueOrDefault(g.CourseId, "Untitled course"),
            g.Period, g.Activity, unit = GoalRules.Unit(g.Activity), target = g.TargetValue, completed,
            remaining = Math.Max(0, g.TargetValue - completed),
            percentage = GoalRules.Percent(done, g.TargetValue * scale),
            status = GoalRules.Status(g, done, today),
            g.StartDate, g.EndDate, daysLeft = g.EndDate.DayNumber - today.DayNumber,
            isCurrent = g.StartDate <= today && g.EndDate >= today,
            canUpdate = g.Activity == "Other" && g.StartDate <= today
        };
    }

    public Task<object> Dashboard(int studentId) => Locked(studentId, async () =>
    {
        var data = await Evaluate(studentId);
        var today = PakistanTime.Today();
        var courses = await db.CourseTitles(data.Goals.Select(g => g.CourseId));
        var ordered = data.Goals.OrderBy(g => g.EndDate < today).ThenBy(g => g.EndDate).ThenByDescending(g => g.GoalId).ToList();
        var statuses = ordered.Select(g => GoalRules.Status(g, GoalRules.Done(g, data.Activity), today)).ToList();

        // Goals measure different things, so the period summary averages their percentages.
        object Period(string period)
        {
            var current = ordered.Where(g => g.Period == period && g.StartDate <= today && g.EndDate >= today)
                .Select(g => GoalRules.Percent(GoalRules.Done(g, data.Activity), g.TargetValue * GoalRules.Scale(g.Activity)))
                .ToList();
            return new
            {
                current = current.Count,
                completed = current.Count(p => p >= 100),
                percentage = current.Count == 0 ? 0 : (int)current.Average()
            };
        }

        var progress = GoalRules.BadgeProgress(data.Goals, data.Activity);
        var badges = GoalRules.Badges.Select(b =>
        {
            var earned = data.Badges.FirstOrDefault(x => x.BadgeCode == b.Code);
            return new
            {
                b.Code, b.Name, b.Description, b.Icon, earned = earned != null,
                earnedOn = earned == null ? (DateOnly?)null : DateOnly.FromDateTime(earned.EarnedAt.AddHours(5)),
                current = earned == null ? progress[b.Code] : b.Target, target = b.Target
            };
        }).ToList();

        return (object)new
        {
            summary = new
            {
                total = statuses.Count,
                completed = statuses.Count(s => s == GoalRules.Completed),
                inProgress = statuses.Count(s => s == GoalRules.InProgress),
                pending = statuses.Count(s => s == GoalRules.Pending),
                overdue = statuses.Count(s => s == GoalRules.Overdue)
            },
            weekly = Period(GoalRules.Weekly),
            monthly = Period(GoalRules.Monthly),
            goals = ordered.Select(g => Describe(g, data.Activity, courses, today)),
            badges,
            badgesEarned = badges.Count(b => b.earned)
        };
    });

    public async Task<object?> Get(int studentId, int goalId)
    {
        if (!await db.LearningGoals.AnyAsync(g => g.GoalId == goalId && g.StudentId == studentId)) return null;
        return await Locked(studentId, async () =>
        {
            var data = await Evaluate(studentId);
            var goal = data.Goals.FirstOrDefault(g => g.GoalId == goalId);
            if (goal == null) return null;
            var courses = await db.CourseTitles(new[] { goal.CourseId });
            return Describe(goal, data.Activity, courses, PakistanTime.Today());
        });
    }

    // ------------------------------------------------------------------ student actions

    /// <summary>Creates the goal, or edits it when goalId is given. Returns an HTTP status, message and goal id.</summary>
    public Task<(int Code, string Message, int? GoalId)> Save(int studentId, int? goalId, LearningGoalInput input) =>
        Locked<(int, string, int?)>(studentId, async () =>
        {
            LearningGoal? goal = null;
            if (goalId != null)
            {
                goal = await db.LearningGoals.FirstOrDefaultAsync(g => g.GoalId == goalId && g.StudentId == studentId);
                if (goal == null) return (404, "Goal not found.", null);
            }
            var error = GoalRules.Validate(input, goal, PakistanTime.Today());
            if (error != null) return (400, error, null);
            if (goal?.CourseId != input.CourseId && !(await EnrolledCourses(studentId)).Contains(input.CourseId))
                return (400, "Choose one of your enrolled subjects.", null);

            var now = DateTime.UtcNow;
            var created = goal == null;
            if (goal == null)
            {
                goal = new LearningGoal { StudentId = studentId, CreatedAt = now };
                db.LearningGoals.Add(goal);
            }
            // Typed progress belongs to what was being measured.
            else if (goal.Activity != input.Activity) goal.ManualValue = 0;

            goal.CourseId = input.CourseId;
            goal.Title = input.Title!.Trim();
            goal.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
            goal.Period = input.Period!;
            goal.Activity = input.Activity!;
            goal.TargetValue = input.TargetValue;
            goal.StartDate = input.StartDate;
            goal.EndDate = input.EndDate;
            goal.UpdatedAt = now;
            await db.SaveChangesAsync();
            await Evaluate(studentId);
            return (200, created ? "Goal created." : "Goal updated.", goal.GoalId);
        });

    public Task<(int Code, string Message)> SetProgress(int studentId, int goalId, int value) =>
        Locked<(int, string)>(studentId, async () =>
        {
            var goal = await db.LearningGoals.FirstOrDefaultAsync(g => g.GoalId == goalId && g.StudentId == studentId);
            if (goal == null) return (404, "Goal not found.");
            if (goal.Activity != "Other") return (409, "This goal is updated automatically from your activity.");
            if (goal.StartDate > PakistanTime.Today()) return (409, "This goal has not started yet.");
            if (value is < 0 or > 100000) return (400, "Enter the amount completed, 0 or more.");
            (goal.ManualValue, goal.UpdatedAt) = (value, DateTime.UtcNow);
            await db.SaveChangesAsync();
            await Evaluate(studentId);
            return (200, "Progress saved.");
        });

    public Task<bool> Delete(int studentId, int goalId) => Locked(studentId, async () =>
        await db.LearningGoals.Where(g => g.GoalId == goalId && g.StudentId == studentId).ExecuteDeleteAsync() > 0);

    // ------------------------------------------------------------------ scheduled work

    /// <summary>Awards badges and sends due reminders to students who have goals.</summary>
    public async Task RunScheduled(CancellationToken ct)
    {
        List<(int StudentId, int UserId)> students;
        try
        {
            students = (await (
                from s in db.Students.AsNoTracking()
                join u in db.Users.AsNoTracking() on s.UserId equals u.UserId
                where u.AccountStatus == "Active" && db.LearningGoals.Any(g => g.StudentId == s.StudentId)
                select new { s.StudentId, u.UserId }).ToListAsync(ct)).Select(x => (x.StudentId, x.UserId)).ToList();
        }
        // LearningGoals.sql has not been run on this database.
        catch (SqlException ex) when (ex.Number == 208) { return; }

        foreach (var (studentId, userId) in students)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var data = await Locked(studentId, () => Evaluate(studentId));
                // No reminders at night.
                if (PakistanTime.Now().Hour >= 9) await Remind(userId, data, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not check the learning goals of student {StudentId}.", studentId);
            }
        }
    }

    private async Task Remind(int userId, Snapshot data, CancellationToken ct)
    {
        var today = PakistanTime.Today();
        var courses = await db.CourseTitles(data.Goals.Select(g => g.CourseId));
        foreach (var goal in data.Goals)
        {
            var due = GoalRules.Reminder(goal, GoalRules.Done(goal, data.Activity),
                courses.GetValueOrDefault(goal.CourseId, "course"), today);
            if (due == null) continue;
            // The end date is part of the key, so an extended goal is reminded again.
            await notifications.CreateAsync(userId, "GoalReminder", "Goal reminder", due.Value.Message,
                $"goal:{goal.GoalId}:{due.Value.Kind}:{goal.EndDate:yyyyMMdd}",
                actionRoute: "LearningGoal", actionId: goal.GoalId, ct: ct);
        }
    }
}
