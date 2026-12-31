using HouseofTutorAPI.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// Reads results, attendance and assessments, and keeps the student's study tasks up to date.
/// It writes only the Study_* tables and notifications, never academic records.
/// </summary>
public sealed class StudyPlanService
{
    private sealed record Upcoming(int AssessmentId, string Title, string Type, int CourseId, int TutorId,
        DateOnly Date, int[] TopicIds);

    private sealed record Snapshot(Dictionary<int, string> Courses, List<TopicState> Topics, List<Upcoming> Upcoming);

    private readonly HouseofTutorContext db;
    private readonly NotificationService notifications;
    private readonly ILogger<StudyPlanService> logger;

    public StudyPlanService(HouseofTutorContext db, NotificationService notifications, ILogger<StudyPlanService> logger)
    {
        this.db = db;
        this.notifications = notifications;
        this.logger = logger;
    }

    /// <summary>Saved times are UTC; Pakistan is always five hours ahead.</summary>
    private static DateOnly LocalDate(DateTime utc) => DateOnly.FromDateTime(utc.AddHours(5));

    // ------------------------------------------------------------------ reading academic data

    private async Task<Snapshot> Load(int studentId, ICollection<int>? onlyCourses = null)
    {
        var courseIds = await db.CourseClasses().AsNoTracking()
            .Where(r => r.StudentId == studentId && r.CourseId != null && r.Status == "Accepted")
            .Select(r => r.CourseId!.Value).Distinct().ToListAsync();
        courseIds.AddRange(await (
            from g in db.StudyGroups.AsNoTracking()
            join m in db.StudyGroupMembers.AsNoTracking() on g.StudyGroupId equals m.StudyGroupId
            where m.StudentId == studentId && m.Status == "Active" && g.TutorId != null
                  && g.Status != "Cancelled" && g.Status != "Completed"
            select g.CourseId).ToListAsync());
        courseIds = courseIds.Distinct().Where(id => onlyCourses == null || onlyCourses.Contains(id)).ToList();

        var today = PakistanTime.Today();
        var now = PakistanTime.Now();
        var settings = await db.Settings();
        var courses = await db.CourseTitles(courseIds);
        var topics = await db.CourseTopics.AsNoTracking()
            .Where(t => courseIds.Contains(t.CourseId) && t.Status == "Active").ToListAsync();
        var results = AcademicCalculator.Effective(await db.Results(new[] { studentId }), settings.RetakePolicy)
            .Where(r => r.Percentage != null).OrderByDescending(r => r.Date).ThenByDescending(r => r.AssessmentId)
            .ToList();

        var open = await db.AssessmentStudents.AsNoTracking()
            .Where(s => s.StudentId == studentId && s.Assessment.Status == "Published" && s.ResultPublishedAt == null
                        && s.SubmittedAt == null && courseIds.Contains(s.Assessment.CourseId))
            .Select(s => new
            {
                s.AssessmentId, s.Assessment.Title, s.Assessment.AssessmentType, s.Assessment.CourseId,
                s.Assessment.TutorId, s.Assessment.AssessmentDate, s.Assessment.SubmissionDeadline,
                Topics = s.Assessment.Topics.Select(t => t.TopicId).ToList()
            }).ToListAsync();
        var upcoming = open
            .Where(a => a.AssessmentType == "Assignment" ? a.SubmissionDeadline > now : a.AssessmentDate >= today)
            .Select(a => new Upcoming(a.AssessmentId, a.Title, a.AssessmentType, a.CourseId, a.TutorId,
                a.AssessmentType == "Assignment" ? DateOnly.FromDateTime(a.SubmissionDeadline!.Value) : a.AssessmentDate,
                a.Topics.ToArray()))
            .OrderBy(a => a.Date).ToList();

        var coverage = await Coverage(studentId);
        var completed = coverage.Where(c => c.Done).Select(c => c.TopicId).ToHashSet();
        var missed = coverage.Where(c => !c.Done).Select(c => c.TopicId).ToHashSet();
        var selfStudied = (await db.StudyTasks.AsNoTracking()
            .Where(t => t.StudentId == studentId && t.Status == "Completed")
            .Select(t => t.TopicId).Distinct().ToListAsync()).ToHashSet();

        var states = topics.Select(t =>
        {
            var own = results.Where(r => r.TopicIds.Contains(t.TopicId)).ToList();
            var latest = own.FirstOrDefault();
            var category = StudyPlanner.Category(latest?.Percentage, settings.WeakThreshold, settings.StrongThreshold);
            var low = AcademicCalculator.ConsistentlyWeak(own, settings.WeakThreshold);
            var next = upcoming.FirstOrDefault(a => a.TopicIds.Contains(t.TopicId));
            var done = completed.Contains(t.TopicId);
            var absent = !done && missed.Contains(t.TopicId);
            var reason = latest != null
                ? $"{latest.Percentage:0.##}% in {latest.Title}"
                  + (category == "Weak" ? $", below {settings.WeakThreshold:0.##}%" : "")
                  + (low ? ". Consistently low in the last 3 results." : ".")
                : done ? "Covered in class, no result yet."
                : absent ? "You missed the class that covered this topic."
                : "Not covered in class yet.";
            if (next != null) reason += $" In {next.Title} on {next.Date:dd MMM yyyy}.";
            return new TopicState(t.TopicId, t.TopicName, t.CourseId, courses[t.CourseId], t.TopicOrder ?? int.MaxValue,
                latest?.Percentage, category, low, done, absent,
                next == null ? null : next.Date.DayNumber - today.DayNumber, reason, latest?.TutorId,
                selfStudied.Contains(t.TopicId));
        }).OrderBy(t => t.CourseTitle).ThenBy(t => t.Order).ThenBy(t => t.TopicId).ToList();

        return new Snapshot(courses, states, upcoming);
    }

    /// <summary>
    /// Topics of the student's classes. Done means the student attended, the tutor was present and
    /// the record is accepted. Only read here; attendance stays the one place that records it.
    /// </summary>
    private async Task<List<(int TopicId, bool Done)>> Coverage(int studentId)
    {
        var rows = await (
            from a in db.IndividualClassAttendances.AsNoTracking()
            join t in db.IndividualClassTopics.AsNoTracking() on a.IndividualAttendanceId equals t.IndividualAttendanceId
            where a.StudentId == studentId
            select new { t.TopicId, a.AttendanceStatus, a.VerificationStatus, a.TutorStatus }).ToListAsync();
        rows.AddRange(await (
            from a in db.GroupClassAttendances.AsNoTracking()
            join c in db.GroupClasses.AsNoTracking() on a.GroupClassId equals c.GroupClassId
            join t in db.GroupClassTopics.AsNoTracking() on c.GroupClassId equals t.GroupClassId
            where a.StudentId == studentId && c.Status == "Completed"
            select new { t.TopicId, a.AttendanceStatus, a.VerificationStatus, c.TutorStatus }).ToListAsync());
        var makeups = await (
            from s in db.MakeupClassStudents.AsNoTracking()
            join m in db.MakeupClasses.AsNoTracking() on s.MakeupClassId equals m.MakeupClassId
            join t in db.MakeupClassTopics.AsNoTracking() on m.MakeupClassId equals t.MakeupClassId
            where s.StudentId == studentId && m.Status == "Completed" && s.InvitationStatus != "Rejected"
            select new { t.TopicId, s.AttendanceStatus, s.VerificationStatus, m.TutorStatus }).ToListAsync();

        var done = rows.Select(r => (r.TopicId, Done: AttendanceRules.Attended(r.AttendanceStatus)
                && r.VerificationStatus == "Accepted" && r.TutorStatus != "Absent",
                Missed: r.AttendanceStatus is "Absent" or "Excused"))
            .Concat(makeups.Select(r => (r.TopicId, Done: AttendanceRules.Attended(r.AttendanceStatus)
                && r.VerificationStatus == "Accepted" && r.TutorStatus != "Absent",
                Missed: r.AttendanceStatus is "Absent" or "Excused")));
        return done.Where(r => r.Done || r.Missed).Select(r => (r.TopicId, r.Done)).ToList();
    }

    // ------------------------------------------------------------------ keeping the plan up to date

    /// <summary>One change at a time per student, so two requests cannot plan the same work twice.</summary>
    private async Task<T> Locked<T>(int studentId, Func<Task<T>> work)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var resource = $"study-plan:{studentId}";
        await db.Database.ExecuteSqlInterpolatedAsync($@"DECLARE @r int;
            EXEC @r = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
            IF @r < 0 THROW 51000, 'The study plan is busy. Please try again.', 1;");
        var result = await work();
        await transaction.CommitAsync();
        return result;
    }

    public Task<bool> Refresh(int studentId) => Locked(studentId, () => Update(studentId));

    /// <summary>Updates the plan from current data. Call inside Locked. False when there are no preferences yet.</summary>
    private async Task<bool> Update(int studentId, StudyTask? extra = null)
    {
        var preference = await db.StudyPreferences.FindAsync(studentId);
        if (preference == null) return false;
        var today = PakistanTime.Today();
        var snapshot = await Load(studentId);
        var since = today.AddDays(-StudyPlanner.PlanDays);
        var tasks = await db.StudyTasks.Where(t => t.StudentId == studentId
            && (t.Status == "Pending" || (t.Status == "Completed" && t.TaskDate >= since))).ToListAsync();

        var known = snapshot.Topics.Select(t => t.TopicId).ToHashSet();
        foreach (var task in tasks.Where(t => t.Status == "Pending" && !known.Contains(t.TopicId)))
            (task.Status, task.UpdatedAt) = ("Removed", DateTime.UtcNow);

        db.StudyTasks.AddRange(StudyPlanner.Plan(preference, snapshot.Topics, tasks, today, DateTime.UtcNow, extra));
        await db.SaveChangesAsync();
        return true;
    }

    // ------------------------------------------------------------------ student actions

    public Task<StudyPreference?> Preferences(int studentId) =>
        db.StudyPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.StudentId == studentId);

    public Task SavePreferences(int studentId, Action<StudyPreference> apply) => Locked(studentId, async () =>
    {
        var row = await db.StudyPreferences.FindAsync(studentId);
        if (row == null)
        {
            row = new StudyPreference { StudentId = studentId, CreatedAt = DateTime.UtcNow };
            db.StudyPreferences.Add(row);
        }
        apply(row);
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return await Update(studentId);
    });

    /// <summary>Returns an HTTP status and message.</summary>
    public Task<(int Code, string Message)> SetStatus(int studentId, int taskId, bool completed) =>
        Locked(studentId, async () =>
        {
            var task = await db.StudyTasks.FirstOrDefaultAsync(t => t.StudyTaskId == taskId && t.StudentId == studentId);
            if (task == null) return (404, "Study task not found.");
            if (task.Status is "Rescheduled" or "Removed") return (409, "This task is no longer in your plan.");
            if (completed == (task.Status == "Completed")) return (200, "Nothing to change.");
            var now = DateTime.UtcNow;
            if (!completed && LocalDate(task.CompletedAt!.Value) != PakistanTime.Today())
                return (409, "A task can be set back to pending only on the day it was completed.");
            (task.Status, task.CompletedAt, task.UpdatedAt) = (completed ? "Completed" : "Pending", completed ? now : null, now);
            await db.SaveChangesAsync();
            await Update(studentId);
            return (200, completed ? "Task completed." : "Task set back to pending.");
        });

    public Task<(int Code, string Message)> Reschedule(int studentId, int taskId, DateOnly date) =>
        Locked(studentId, async () =>
        {
            var tasks = await LiveTasks(studentId);
            var task = tasks.FirstOrDefault(t => t.StudyTaskId == taskId);
            if (task == null) return (404, "Study task not found.");
            if (task.Status == "Completed") return (409, "This task is already completed.");
            var today = PakistanTime.Today();
            if (date < today || date > today.AddDays(StudyPlanner.MaxDays))
                return (400, $"Choose a date from today up to {StudyPlanner.MaxDays} days ahead.");
            if (date == task.TaskDate) return (400, "The task is already on this date.");
            if (tasks.Any(t => t.TopicId == task.TopicId && t.TaskDate == date))
                return (409, "This topic is already planned on that day.");
            var preference = await db.StudyPreferences.FindAsync(studentId);
            var minutes = Math.Min(task.Minutes, preference!.DailyMinutes);
            var used = tasks.Where(t => t != task && t.TaskDate == date && (t.IsFixed || t.Status == "Completed"))
                .Sum(t => t.Minutes);
            if (used + minutes > preference.DailyMinutes)
                return (409, "That day already has your full study time. Choose another day.");
            Move(task, date);
            await db.SaveChangesAsync();
            await Update(studentId);
            return (200, $"Task moved to {date:dd MMM yyyy}.");
        });

    public Task<(int Code, string Message)> AcceptSuggested(int studentId) => Locked(studentId, async () =>
    {
        var preference = await db.StudyPreferences.FindAsync(studentId);
        if (preference == null) return (409, "Choose your study time first.");
        var tasks = await LiveTasks(studentId);
        var dates = StudyPlanner.Suggest(preference, tasks, PakistanTime.Today());
        if (dates.Count == 0) return (409, "There are no missed tasks to move.");
        foreach (var task in tasks.Where(t => dates.ContainsKey(t.StudyTaskId))) Move(task, dates[task.StudyTaskId]);
        await db.SaveChangesAsync();
        await Update(studentId);
        return (200, $"{dates.Count} task(s) moved.");
    });

    private Task<List<StudyTask>> LiveTasks(int studentId) => db.StudyTasks
        .Where(t => t.StudentId == studentId && (t.Status == "Pending" || t.Status == "Completed")).ToListAsync();

    /// <summary>The old row stays as history; a linked copy gets the date the student chose.</summary>
    private void Move(StudyTask task, DateOnly date)
    {
        var now = DateTime.UtcNow;
        (task.Status, task.UpdatedAt) = ("Rescheduled", now);
        db.StudyTasks.Add(new StudyTask
        {
            StudentId = task.StudentId, CourseId = task.CourseId, TopicId = task.TopicId, Activity = task.Activity,
            TaskDate = date, Minutes = task.Minutes, Priority = task.Priority, Reason = task.Reason, IsFixed = true,
            RescheduledFromTaskId = task.StudyTaskId, RecommendationId = task.RecommendationId,
            CreatedAt = now, UpdatedAt = now
        });
    }

    public Task<(int Code, string Message)> Respond(int studentId, int recommendationId, bool accept) =>
        Locked(studentId, async () =>
        {
            var row = await db.StudyRecommendations
                .FirstOrDefaultAsync(r => r.RecommendationId == recommendationId && r.StudentId == studentId);
            if (row == null) return (404, "Recommendation not found.");
            if (row.Status != "Pending") return (409, "You have already answered this.");
            var addTask = accept && (row.Kind is "Practice" or "Revision");
            StudyTask? task = null;
            if (addTask)
            {
                if (await db.StudyPreferences.FindAsync(studentId) == null)
                    return (409, "Choose your study time first.");
                if ((await Load(studentId)).Topics.All(t => t.TopicId != row.TopicId))
                    return (409, "This topic is no longer part of your subjects.");
                task = new StudyTask
                {
                    StudentId = studentId, CourseId = row.CourseId, TopicId = row.TopicId!.Value, Activity = row.Kind,
                    RecommendationId = row.RecommendationId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
                };
            }
            (row.Status, row.RespondedAt) = (accept ? "Accepted" : "Dismissed", DateTime.UtcNow);
            await db.SaveChangesAsync();
            if (task == null) return (200, accept ? "Marked as read." : "Dismissed.");
            await Update(studentId, task);
            return (200, $"Added to your plan on {task.TaskDate:dd MMM yyyy}.");
        });

    public async Task<object> History(int studentId, DateOnly from, DateOnly to)
    {
        var rows = await db.StudyTasks.AsNoTracking()
            .Where(t => t.StudentId == studentId && t.TaskDate >= from && t.TaskDate <= to)
            .OrderByDescending(t => t.TaskDate).ThenBy(t => t.StudyTaskId).ToListAsync();
        return await Describe(rows);
    }

    private async Task<List<object>> Describe(IReadOnlyCollection<StudyTask> rows, Func<StudyTask, string>? reason = null)
    {
        var topics = await db.TopicNames(rows.Select(t => t.TopicId));
        var courses = await db.CourseTitles(rows.Select(t => t.CourseId));
        return rows.Select(t => (object)new
        {
            t.StudyTaskId, t.TopicId, topicName = topics.GetValueOrDefault(t.TopicId, "Topic"),
            courseTitle = courses.GetValueOrDefault(t.CourseId, "Untitled course"),
            t.Activity, t.TaskDate, t.Minutes, t.Priority, t.Status, reason = reason?.Invoke(t) ?? t.Reason,
            t.IsFixed, t.CompletedAt, fromTutor = t.RecommendationId != null,
            canUndo = t.CompletedAt != null && LocalDate(t.CompletedAt.Value) == PakistanTime.Today()
        }).ToList();
    }

    // ------------------------------------------------------------------ dashboard

    /// <summary>
    /// The student's dashboard. With a tutorId: only the subjects that tutor teaches the student,
    /// and no mark that came from another tutor.
    /// </summary>
    public async Task<object> Dashboard(int studentId, int? tutorId = null)
    {
        db.ChangeTracker.Clear();
        List<int>? shared = tutorId == null ? null : await SharedCourses(tutorId.Value, studentId);
        var snapshot = await Load(studentId, shared);
        var preference = await Preferences(studentId);
        var today = PakistanTime.Today();
        var monday = StudyPlanner.Monday(today);
        var firstWeek = monday.AddDays(-35);
        var utcFrom = firstWeek.ToDateTime(TimeOnly.MinValue).AddHours(-5);
        var tasks = await db.StudyTasks.AsNoTracking().Where(t => t.StudentId == studentId
            && (t.Status == "Pending" || t.TaskDate >= firstWeek || t.CompletedAt >= utcFrom)
            && (shared == null || shared.Contains(t.CourseId))).ToListAsync();

        var states = snapshot.Topics.ToDictionary(t => t.TopicId);
        bool Hidden(TopicState t) => tutorId != null && t.Latest != null && t.LatestTutorId != tutorId;
        string Reason(TopicState t) => Hidden(t) ? "Based on another tutor's assessment." : t.Reason;
        object Topic(TopicState t) => new
        {
            t.TopicId, t.TopicName, t.CourseId, t.CourseTitle, latest = Hidden(t) ? null : t.Latest, t.Category,
            t.Completed, t.ConsistentlyLow, reason = Reason(t), priority = StudyPlanner.Need(t)?.Priority
        };
        async Task<List<object>> Show(IEnumerable<StudyTask> rows) => await Describe(
            rows.OrderBy(t => t.TaskDate).ThenBy(t => Array.IndexOf(new[] { "High", "Medium", "Low" }, t.Priority))
                .ThenBy(t => t.StudyTaskId).ToList(),
            tutorId == null ? null : t => states.TryGetValue(t.TopicId, out var s) ? Reason(s) : "");

        var live = tasks.Where(t => t.Status is "Pending" or "Completed").ToList();
        var missed = live.Where(t => t.Status == "Pending" && t.TaskDate < today).ToList();
        var suggested = preference == null || tutorId != null
            ? new Dictionary<int, DateOnly>() : StudyPlanner.Suggest(preference, live, today);
        var weak = snapshot.Topics.Where(t => t.Category == "Weak").OrderBy(t => t.Latest).ToList();
        var recommended = StudyPlanner.Select(snapshot.Topics, today, preference?.TargetDate)
            .Select(t => (Topic: t, Need: StudyPlanner.Need(t))).Where(x => x.Need != null)
            .OrderByDescending(x => x.Need!.Score).ThenBy(x => x.Topic.Order).Take(8).Select(x => Topic(x.Topic)).ToList();

        int Percent(int done, int all) => all == 0 ? 0 : (int)Math.Round(100.0 * done / all);
        object Day(DateOnly d)
        {
            var (planned, completed) = StudyPlanner.DayCounts(tasks, d, LocalDate);
            return new { date = d, day = StudyPlanner.DayName(d), planned, completed, percentage = Percent(completed, planned) };
        }
        int Minutes(DateOnly start) => tasks.Where(t => t.CompletedAt != null
            && LocalDate(t.CompletedAt.Value) >= start && LocalDate(t.CompletedAt.Value) < start.AddDays(7)).Sum(t => t.Minutes);
        var week = Enumerable.Range(0, 7).Select(i => StudyPlanner.DayCounts(tasks, monday.AddDays(i), LocalDate)).ToList();
        var pendingTopics = tasks.Where(t => t.Status == "Pending").Select(t => t.TopicId).ToHashSet();
        var done = snapshot.Topics.Count(t => t.Completed);

        DateOnly? finish = null;
        if (preference?.TargetDate != null && tutorId == null)
            finish = StudyPlanner.FinishDate(preference, snapshot.Topics, today);

        var recommendations = await db.StudyRecommendations.AsNoTracking()
            .Where(r => r.StudentId == studentId && (tutorId == null ? r.Status == "Pending" : r.TutorId == tutorId))
            .OrderByDescending(r => r.RecommendationId).Take(50).ToListAsync();
        var tutors = await db.TutorNames(recommendations.Select(r => r.TutorId));
        var adviceTopics = await db.TopicNames(recommendations.Where(r => r.TopicId != null).Select(r => r.TopicId!.Value));
        var adviceCourses = await db.CourseTitles(recommendations.Select(r => r.CourseId));

        return new
        {
            studentId,
            studentName = (await db.StudentNames(new[] { studentId })).GetValueOrDefault(studentId, "Student"),
            configured = preference != null,
            dailyMinutes = preference?.DailyMinutes,
            targetDate = preference?.TargetDate,
            // Set only when the target cannot be reached with the chosen study time.
            realisticDate = finish > preference?.TargetDate ? finish : null,
            coursesWithoutTopics = snapshot.Courses.Where(c => snapshot.Topics.All(t => t.CourseId != c.Key))
                .Select(c => c.Value).OrderBy(c => c),
            courses = snapshot.Courses.Select(c => new { courseId = c.Key, courseTitle = c.Value }).OrderBy(c => c.courseTitle),
            today = await Show(live.Where(t => t.TaskDate == today)),
            week = await Show(live.Where(t => t.TaskDate >= today && t.TaskDate < today.AddDays(StudyPlanner.PlanDays))),
            missed = await Show(missed),
            suggestedDates = suggested.Select(s => new { studyTaskId = s.Key, date = s.Value }),
            weakTopics = weak.Select(Topic),
            recommendedTopics = recommended,
            topics = snapshot.Topics.Select(Topic),
            upcomingAssessments = snapshot.Upcoming.Where(a => tutorId == null || a.TutorId == tutorId).Select(a => new
            {
                a.AssessmentId, a.Title, a.Type, courseTitle = snapshot.Courses[a.CourseId], a.Date,
                inDays = a.Date.DayNumber - today.DayNumber,
                pendingTopics = a.TopicIds.Where(states.ContainsKey).Select(id => states[id])
                    .Where(t => !t.Completed).Select(t => t.TopicName)
            }),
            recommendations = recommendations.Select(r => new
            {
                r.RecommendationId, r.Kind, r.Message, r.Status, r.CreatedAt,
                topicName = r.TopicId == null ? null : adviceTopics.GetValueOrDefault(r.TopicId.Value),
                courseTitle = adviceCourses.GetValueOrDefault(r.CourseId), tutorName = tutors.GetValueOrDefault(r.TutorId, "Tutor")
            }),
            progress = new
            {
                totalTopics = snapshot.Topics.Count,
                completedTopics = done,
                pendingTopics = snapshot.Topics.Count - done,
                weakTopics = weak.Count,
                revisionTopics = snapshot.Topics.Count(t => t.Completed && pendingTopics.Contains(t.TopicId)),
                overallPercentage = Percent(done, snapshot.Topics.Count),
                today = Day(today),
                weekPlanned = week.Sum(d => d.Planned),
                weekCompleted = week.Sum(d => d.Completed),
                weekPercentage = Percent(week.Sum(d => d.Completed), week.Sum(d => d.Planned)),
                weekMinutes = Minutes(monday),
                // The goal covers all subjects, so a tutor who sees only some of them does not get it.
                weeklyGoalMinutes = tutorId == null ? preference?.WeeklyGoalMinutes : null,
                days = Enumerable.Range(0, 7).Select(i => Day(monday.AddDays(i))),
                weeks = Enumerable.Range(0, 6).Select(i => firstWeek.AddDays(7 * i))
                    .Select(start => new { start, minutes = Minutes(start) })
            }
        };
    }

    // ------------------------------------------------------------------ tutor

    private async Task<List<int>> SharedCourses(int tutorId, int studentId) =>
        (await db.Teaching(tutorId)).Where(x => x.StudentId == studentId).Select(x => x.CourseId).Distinct().ToList();

    public async Task<bool> Teaches(int tutorId, int studentId) => (await SharedCourses(tutorId, studentId)).Count > 0;

    public async Task<List<object>> TutorStudents(int tutorId)
    {
        var today = PakistanTime.Today();
        var monday = StudyPlanner.Monday(today);
        var teaching = (await db.Teaching(tutorId)).GroupBy(x => x.StudentId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.CourseId).ToList());
        var ids = teaching.Keys.ToList();
        var names = await db.StudentNames(ids);
        var planned = (await db.StudyPreferences.AsNoTracking().Where(p => ids.Contains(p.StudentId))
            .Select(p => p.StudentId).ToListAsync()).ToHashSet();
        var tasks = await db.StudyTasks.AsNoTracking().Where(t => ids.Contains(t.StudentId)
            && (t.Status == "Pending" || t.TaskDate >= monday)).ToListAsync();
        var list = new List<object>();
        foreach (var id in ids.OrderBy(i => names.GetValueOrDefault(i, "Student")))
        {
            var topics = (await Load(id, teaching[id])).Topics;
            var own = tasks.Where(t => t.StudentId == id && teaching[id].Contains(t.CourseId)).ToList();
            var days = Enumerable.Range(0, 7).Select(i => StudyPlanner.DayCounts(own, monday.AddDays(i), LocalDate)).ToList();
            list.Add(new
            {
                studentId = id, name = names.GetValueOrDefault(id, "Student"), hasPlan = planned.Contains(id),
                weakTopics = topics.Count(t => t.Category == "Weak"),
                missedTasks = own.Count(t => t.Status == "Pending" && t.TaskDate < today),
                weekPlanned = days.Sum(d => d.Planned), weekCompleted = days.Sum(d => d.Completed)
            });
        }
        return list;
    }

    public async Task<(int Code, string Message)> Recommend(int tutorId, int studentId, int courseId, int? topicId,
        string kind, string? message)
    {
        if (!(await SharedCourses(tutorId, studentId)).Contains(courseId))
            return (403, "You do not teach this subject to this student.");
        var needsTopic = kind is "Practice" or "Revision";
        string? topic = null;
        if (needsTopic)
        {
            topic = await db.CourseTopics.Where(t => t.TopicId == topicId && t.CourseId == courseId && t.Status == "Active")
                .Select(t => t.TopicName).FirstOrDefaultAsync();
            if (topic == null) return (400, "Choose a topic of this subject.");
        }
        var row = await Locked(studentId, async () =>
        {
            if (needsTopic && await db.StudyRecommendations.AnyAsync(r => r.StudentId == studentId && r.TutorId == tutorId
                    && r.TopicId == topicId && r.Kind == kind && r.Status == "Pending")) return null;
            var added = new StudyRecommendation
            {
                StudentId = studentId, TutorId = tutorId, CourseId = courseId, TopicId = needsTopic ? topicId : null,
                Kind = kind, Message = message, CreatedAt = DateTime.UtcNow
            };
            db.StudyRecommendations.Add(added);
            await db.SaveChangesAsync();
            return added;
        });
        if (row == null) return (409, "The student has not answered this recommendation yet.");

        var userId = await db.Students.Where(s => s.StudentId == studentId).Select(s => s.UserId).FirstOrDefaultAsync();
        if (userId is int id)
        {
            var name = (await db.TutorNames(new[] { tutorId })).GetValueOrDefault(tutorId, "Your tutor");
            var text = kind switch
            {
                "Practice" => $"{name} recommends practising \"{topic}\".",
                "Revision" => $"{name} recommends revising \"{topic}\".",
                "PlanChange" => $"{name} suggested a change to your study plan.",
                _ => $"{name} gave feedback on your learning progress."
            };
            await notifications.TryCreateAsync(id, "StudyRecommendation", "Study advice from your tutor", text,
                $"study:advice:{row.RecommendationId}", "StudyPlan");
        }
        return (200, "Sent to the student.");
    }

    // ------------------------------------------------------------------ scheduled work

    /// <summary>
    /// Updates every plan and sends at most one reminder a day, after the student's study time
    /// starts (5 pm when none is chosen).
    /// </summary>
    public async Task RunScheduled(CancellationToken ct)
    {
        List<(int StudentId, int UserId)> students;
        try
        {
            students = (await (
                from p in db.StudyPreferences.AsNoTracking()
                join s in db.Students.AsNoTracking() on p.StudentId equals s.StudentId
                join u in db.Users.AsNoTracking() on s.UserId equals u.UserId
                where u.AccountStatus == "Active"
                select new { p.StudentId, u.UserId }).ToListAsync(ct)).Select(x => (x.StudentId, x.UserId)).ToList();
        }
        // StudyPlan.sql has not been run on this database.
        catch (SqlException ex) when (ex.Number == 208) { return; }

        foreach (var (studentId, userId) in students)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await Refresh(studentId);
                await Remind(studentId, userId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not update the study plan of student {StudentId}.", studentId);
            }
        }
    }

    private async Task Remind(int studentId, int userId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var now = PakistanTime.Now();
        var today = DateOnly.FromDateTime(now);
        var preference = (await Preferences(studentId))!;
        if (TimeOnly.FromDateTime(now) < (preference.PreferredTime ?? new TimeOnly(17, 0))) return;
        var key = $"study:daily:{studentId}:{today:yyyyMMdd}";
        if (await db.Notifications.AnyAsync(n => n.UserId == userId && n.DedupeKey == key, ct)) return;

        var tasks = await db.StudyTasks.AsNoTracking()
            .Where(t => t.StudentId == studentId && t.Status == "Pending" && t.TaskDate <= today).ToListAsync(ct);
        int? lastWeek = null;
        var start = StudyPlanner.Monday(today).AddDays(-7);
        if (LocalDate(preference.CreatedAt) <= start)
        {
            var from = start.ToDateTime(TimeOnly.MinValue).AddHours(-5);
            var to = from.AddDays(7);
            lastWeek = await db.StudyTasks.Where(t => t.StudentId == studentId && t.CompletedAt >= from
                && t.CompletedAt < to).SumAsync(t => t.Minutes, ct);
        }
        var snapshot = await Load(studentId);
        var message = StudyPlanner.Reminder(preference, today, tasks.Count(t => t.TaskDate == today),
            tasks.Count(t => t.TaskDate < today), lastWeek,
            snapshot.Upcoming.Select(a => (a.Title, a.Date.DayNumber - today.DayNumber)).ToList(),
            snapshot.Topics.Count(t => t.Category is "Weak" or "Needs Improvement"),
            snapshot.Topics.Count(t => !t.Completed));
        if (message != null)
            await notifications.CreateAsync(userId, "StudyReminder", "Study reminder",
                message.Length > 1000 ? message[..1000] : message, key, actionRoute: "StudyPlan", ct: ct);
    }
}

public static class StudyPlanData
{
    /// <summary>A topic in any study plan is kept, so study history stays complete.</summary>
    public static async Task<bool> InStudyPlan(this HouseofTutorContext db, int topicId)
    {
        try
        {
            return await db.StudyTasks.AnyAsync(t => t.TopicId == topicId)
                   || await db.StudyRecommendations.AnyAsync(r => r.TopicId == topicId);
        }
        // StudyPlan.sql has not been run on this database: topics must still work.
        catch (SqlException ex) when (ex.Number == 208) { return false; }
    }
}
