using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// Academic events, written through the existing NotificationService (its dedupe key stops
/// repeats). A notification failure never undoes the saved academic record.
/// </summary>
public sealed class AcademicNotifications
{
    private readonly HouseofTutorContext db;
    private readonly NotificationService notifications;
    private readonly ILogger<AcademicNotifications> logger;

    public AcademicNotifications(HouseofTutorContext db, NotificationService notifications,
        ILogger<AcademicNotifications> logger)
    {
        this.db = db;
        this.notifications = notifications;
        this.logger = logger;
    }

    private async Task Safe(Func<Task> write)
    {
        try { await write(); }
        catch (Exception ex) { logger.LogError(ex, "Could not save an academic notification."); }
    }

    private async Task ToStudentAndParents(int studentId, int assessmentId, string type, string title,
        string message, string key, bool student = true)
    {
        var person = await (from s in db.Students
                            join u in db.Users on s.UserId equals u.UserId
                            where s.StudentId == studentId
                            select new { u.UserId, u.FullName }).FirstOrDefaultAsync();
        if (person == null) return;
        if (student)
            await notifications.CreateAsync(person.UserId, type, Cut(title, 160), Cut(message, 1000), key,
                actionRoute: "StudentAssessment", actionId: assessmentId);
        foreach (var parent in await db.ParentUserIds(studentId))
            await notifications.CreateAsync(parent, type, Cut(title, 160),
                Cut($"For {person.FullName}: {message}", 1000), key,
                actionRoute: "ParentAcademic", actionId: studentId);
    }

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..(max - 3)] + "...";

    public Task Published(Assessment a, IEnumerable<int> studentIds) => Safe(async () =>
    {
        var assignment = a.AssessmentType == "Assignment";
        var when = assignment
            ? $"Submit by {a.SubmissionDeadline:dd MMM yyyy, HH:mm}."
            : $"Date: {a.AssessmentDate:dd MMM yyyy}.";
        foreach (var id in studentIds)
            await ToStudentAndParents(id, a.AssessmentId, assignment ? "AssignmentPublished" : "AssessmentCreated",
                assignment ? "New assignment" : "New assessment", $"{a.Title}. {when}",
                $"assessment:published:{a.AssessmentId}:{id}");
    });

    /// <summary>
    /// Tells students the assignment file changed. Reuses the AssignmentPublished type, because the
    /// database only accepts the existing notification types.
    /// </summary>
    public Task FileReplaced(Assessment a, IEnumerable<int> studentIds) => Safe(async () =>
    {
        var ids = studentIds.ToList();
        var users = await db.Students.Where(s => ids.Contains(s.StudentId) && s.UserId != null)
            .Select(s => new { s.StudentId, s.UserId }).ToListAsync();
        foreach (var user in users)
            await notifications.CreateAsync(user.UserId!.Value, "AssignmentPublished", "Assignment file updated",
                Cut($"Your tutor replaced the file for \"{a.Title}\". Please check the new version.", 1000),
                $"assessment:file:{a.AssessmentId}:{user.StudentId}:{a.UpdatedAt:yyyyMMddHHmmssfff}",
                actionRoute: "StudentAssessment", actionId: a.AssessmentId);
    });

    public Task Result(Assessment a, AssessmentStudent row) => Safe(async () =>
    {
        var failed = !row.IsAbsent && row.ObtainedMarks < a.PassingMarks;
        var message = row.IsAbsent
            ? $"{a.Title}: marked Absent."
            : $"{a.Title}: {row.ObtainedMarks:0.##}/{a.TotalMarks:0.##}" + (failed ? " (below passing marks)." : ".");
        await ToStudentAndParents(row.StudentId, a.AssessmentId, failed ? "AssessmentFailed" : "ResultPublished",
            failed ? "Assessment not passed" : "Result published", message,
            $"assessment:result:{row.AssessmentStudentId}");
    });

    public Task Corrected(Assessment a, AssessmentStudent row, int correctionId) => Safe(() =>
        ToStudentAndParents(row.StudentId, a.AssessmentId, "MarksCorrected", "Marks corrected",
            row.IsAbsent ? $"{a.Title} was corrected to Absent."
                : $"{a.Title} was corrected to {row.ObtainedMarks:0.##}/{a.TotalMarks:0.##}.",
            $"assessment:correction:{correctionId}"));

    public Task Reviewed(Assessment a, AssessmentStudent row) => Safe(async () =>
    {
        var userId = await db.Students.Where(s => s.StudentId == row.StudentId)
            .Select(s => s.UserId).FirstOrDefaultAsync();
        if (userId is int id)
            await notifications.CreateAsync(id, "AssignmentReviewed", "Assignment reviewed",
                Cut($"Your tutor reviewed \"{a.Title}\".", 1000),
                $"assessment:reviewed:{row.AssessmentStudentId}:{row.ReviewedAt:yyyyMMddHHmmss}",
                actionRoute: "StudentAssessment", actionId: a.AssessmentId);
    });

    public Task Submitted(Assessment a, AssessmentStudent row) => Safe(async () =>
    {
        var tutorUser = await db.Tutors.Where(t => t.TutorId == a.TutorId)
            .Select(t => t.UserId).FirstOrDefaultAsync();
        var name = (await db.StudentNames(new[] { row.StudentId })).GetValueOrDefault(row.StudentId, "A student");
        if (tutorUser is int id)
            await notifications.CreateAsync(id, "AssignmentSubmitted", "Assignment submitted",
                Cut($"{name} submitted \"{a.Title}\"{(row.IsLate ? " (late)" : "")}.", 1000),
                $"assessment:submitted:{row.AssessmentStudentId}:{row.SubmittedAt:yyyyMMddHHmmss}",
                actionRoute: "TutorAssessment", actionId: a.AssessmentId);
    });

    /// <summary>At most once a month per subject, when the student's average is below the threshold.</summary>
    public Task CheckThreshold(int studentId, int courseId, int assessmentId) => Safe(async () =>
    {
        var settings = await db.Settings();
        var results = AcademicCalculator.Effective(
            await db.Results(new[] { studentId }, courseId: courseId), settings.RetakePolicy);
        var average = AcademicCalculator.Average(
            results.Where(r => r.Percentage != null).Select(r => r.Percentage!.Value));
        if (average == null || average >= settings.WeakThreshold) return;
        var course = (await db.CourseTitles(new[] { courseId })).GetValueOrDefault(courseId, "a subject");
        await ToStudentAndParents(studentId, assessmentId, "PerformanceBelowThreshold", "Extra practice recommended",
            $"Average in {course} is {average:0.##}%, below {settings.WeakThreshold:0.##}%.",
            $"performance:low:{studentId}:{courseId}:{PakistanTime.Now():yyyyMM}");
    });

    /// <summary>
    /// Tells a tutor about a student with a high risk or a sharp decline. Needs a recent result, is
    /// sent once for each latest result, and at most once a month per student and subject.
    /// </summary>
    public async Task SendEarlyWarnings(CancellationToken ct)
    {
        var now = PakistanTime.Now();
        var since = DateOnly.FromDateTime(now).AddDays(-PerformanceInsights.InactiveDays);
        var tutors = await db.Tutors.AsNoTracking()
            .Where(t => t.UserId != null && (t.Status == "Approved" || t.Status == "Active")
                        && db.AssessmentStudents.Any(s => s.Assessment.TutorId == t.TutorId
                            && s.ResultPublishedAt != null && s.Assessment.AssessmentDate >= since))
            .Select(t => new { t.TutorId, UserId = t.UserId!.Value }).ToListAsync(ct);
        // Notification times are UTC; Pakistan is always five hours ahead.
        var month = new DateTime(now.Year, now.Month, 1).AddHours(-5);
        foreach (var tutor in tutors)
        {
            var sent = await db.Notifications.AsNoTracking()
                .Where(n => n.UserId == tutor.UserId && n.CreatedAt >= month && n.DedupeKey!.StartsWith("performance:risk:"))
                .Select(n => n.DedupeKey!).ToListAsync(ct);
            foreach (var student in await db.Insights(null, tutor.TutorId, ct))
            foreach (var subject in student.Subjects.Where(s => s.Risk == PerformanceInsights.High || s.SharpDecline))
            {
                if (subject.LatestDate < since) continue;
                var prefix = $"performance:risk:{tutor.TutorId}:{student.StudentId}:{subject.CourseId}:";
                if (sent.Any(key => key.StartsWith(prefix))) continue;
                await notifications.CreateAsync(tutor.UserId, "PerformanceBelowThreshold",
                    subject.Risk == PerformanceInsights.High ? "Early warning: high risk" : "Early warning: results declined",
                    Cut($"{student.StudentName}, {subject.CourseTitle}: {string.Join(" ", subject.Reasons)}", 1000),
                    prefix + subject.LatestAssessmentId, actionRoute: "EarlyWarnings", ct: ct);
            }
        }
    }

    /// <summary>Deadline reminders and last month's progress report for parents.</summary>
    public async Task SendScheduled(CancellationToken ct)
    {
        var settings = await db.Settings();
        var now = PakistanTime.Now();
        var until = now.AddHours(settings.DeadlineReminderHours);

        var due = await db.AssessmentStudents.AsNoTracking()
            .Where(s => s.SubmittedAt == null && s.ResultPublishedAt == null && s.Assessment.Status == "Published"
                        && s.Assessment.AssessmentType == "Assignment"
                        && s.Assessment.SubmissionDeadline > now && s.Assessment.SubmissionDeadline <= until)
            .Select(s => new { s.StudentId, s.AssessmentId, s.Assessment.Title, s.Assessment.SubmissionDeadline })
            .ToListAsync(ct);
        foreach (var item in due)
        {
            var userId = await db.Students.Where(s => s.StudentId == item.StudentId)
                .Select(s => s.UserId).FirstOrDefaultAsync(ct);
            if (userId is int id)
                await notifications.CreateAsync(id, "AssignmentDeadline", "Assignment deadline approaching",
                    Cut($"\"{item.Title}\" is due {item.SubmissionDeadline:dd MMM yyyy, HH:mm}.", 1000),
                    $"assessment:deadline:{item.AssessmentId}:{item.StudentId}",
                    actionRoute: "StudentAssessment", actionId: item.AssessmentId, ct: ct);
        }

        // Last month's report is announced once, during the first week of the new month.
        if (now.Day > 7) return;
        var first = new DateOnly(now.Year, now.Month, 1).AddMonths(-1);
        var next = first.AddMonths(1);
        var students = await db.AssessmentStudents.AsNoTracking()
            .Where(s => s.ResultPublishedAt != null && s.Assessment.AssessmentDate >= first
                        && s.Assessment.AssessmentDate < next)
            .Select(s => s.StudentId).Distinct().ToListAsync(ct);
        foreach (var studentId in students)
            await ToStudentAndParents(studentId, 0, "MonthlyReportAvailable", "Monthly progress report",
                $"The progress report for {first:MMMM yyyy} is available.",
                $"report:monthly:{studentId}:{first:yyyyMM}", student: false);
    }
}

public sealed class AcademicReminderService : BackgroundService
{
    private readonly IServiceScopeFactory scopes;
    private readonly ILogger<AcademicReminderService> logger;

    public AcademicReminderService(IServiceScopeFactory scopes, ILogger<AcademicReminderService> logger)
    {
        this.scopes = scopes;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        try
        {
            do
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<AcademicNotifications>()
                        .SendScheduled(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Academic reminders failed; they will be retried.");
                }
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<AcademicNotifications>()
                        .SendEarlyWarnings(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Early warnings failed; they will be retried.");
                }
                // Separate scope and handler, so a study plan problem never affects the reminders above.
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<StudyPlanService>().RunScheduled(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Study plan updates failed; they will be retried.");
                }
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<LearningGoalService>().RunScheduled(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Learning goal checks failed; they will be retried.");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }
}
















































//using HouseofTutorAPI.Models;
//using Microsoft.EntityFrameworkCore;

//namespace HouseofTutorAPI.Services;

///// <summary>
///// Academic events, written through the existing NotificationService (its dedupe key stops
///// repeats). A notification failure never undoes the saved academic record.
///// </summary>
//public sealed class AcademicNotifications
//{
//    private readonly HouseofTutorContext db;
//    private readonly NotificationService notifications;
//    private readonly ILogger<AcademicNotifications> logger;

//    public AcademicNotifications(HouseofTutorContext db, NotificationService notifications,
//        ILogger<AcademicNotifications> logger)
//    {
//        this.db = db;
//        this.notifications = notifications;
//        this.logger = logger;
//    }

//    private async Task Safe(Func<Task> write)
//    {
//        try { await write(); }
//        catch (Exception ex) { logger.LogError(ex, "Could not save an academic notification."); }
//    }

//    private async Task ToStudentAndParents(int studentId, int assessmentId, string type, string title,
//        string message, string key, bool student = true)
//    {
//        var person = await (from s in db.Students
//                            join u in db.Users on s.UserId equals u.UserId
//                            where s.StudentId == studentId
//                            select new { u.UserId, u.FullName }).FirstOrDefaultAsync();
//        if (person == null) return;
//        if (student)
//            await notifications.CreateAsync(person.UserId, type, Cut(title, 160), Cut(message, 1000), key,
//                actionRoute: "StudentAssessment", actionId: assessmentId);
//        foreach (var parent in await db.ParentUserIds(studentId))
//            await notifications.CreateAsync(parent, type, Cut(title, 160),
//                Cut($"For {person.FullName}: {message}", 1000), key,
//                actionRoute: "ParentAcademic", actionId: studentId);
//    }

//    private static string Cut(string value, int max) => value.Length <= max ? value : value[..(max - 3)] + "...";

//    public Task Published(Assessment a, IEnumerable<int> studentIds) => Safe(async () =>
//    {
//        var assignment = a.AssessmentType == "Assignment";
//        var when = assignment
//            ? $"Submit by {a.SubmissionDeadline:dd MMM yyyy, HH:mm}."
//            : $"Date: {a.AssessmentDate:dd MMM yyyy}.";
//        foreach (var id in studentIds)
//            await ToStudentAndParents(id, a.AssessmentId, assignment ? "AssignmentPublished" : "AssessmentCreated",
//                assignment ? "New assignment" : "New assessment", $"{a.Title}. {when}",
//                $"assessment:published:{a.AssessmentId}:{id}");
//    });

//    public Task Result(Assessment a, AssessmentStudent row) => Safe(async () =>
//    {
//        var failed = !row.IsAbsent && row.ObtainedMarks < a.PassingMarks;
//        var message = row.IsAbsent
//            ? $"{a.Title}: marked Absent."
//            : $"{a.Title}: {row.ObtainedMarks:0.##}/{a.TotalMarks:0.##}" + (failed ? " (below passing marks)." : ".");
//        await ToStudentAndParents(row.StudentId, a.AssessmentId, failed ? "AssessmentFailed" : "ResultPublished",
//            failed ? "Assessment not passed" : "Result published", message,
//            $"assessment:result:{row.AssessmentStudentId}");
//    });

//    public Task Corrected(Assessment a, AssessmentStudent row, int correctionId) => Safe(() =>
//        ToStudentAndParents(row.StudentId, a.AssessmentId, "MarksCorrected", "Marks corrected",
//            row.IsAbsent ? $"{a.Title} was corrected to Absent."
//                : $"{a.Title} was corrected to {row.ObtainedMarks:0.##}/{a.TotalMarks:0.##}.",
//            $"assessment:correction:{correctionId}"));

//    public Task Reviewed(Assessment a, AssessmentStudent row) => Safe(async () =>
//    {
//        var userId = await db.Students.Where(s => s.StudentId == row.StudentId)
//            .Select(s => s.UserId).FirstOrDefaultAsync();
//        if (userId is int id)
//            await notifications.CreateAsync(id, "AssignmentReviewed", "Assignment reviewed",
//                Cut($"Your tutor reviewed \"{a.Title}\".", 1000),
//                $"assessment:reviewed:{row.AssessmentStudentId}:{row.ReviewedAt:yyyyMMddHHmmss}",
//                actionRoute: "StudentAssessment", actionId: a.AssessmentId);
//    });

//    public Task Submitted(Assessment a, AssessmentStudent row) => Safe(async () =>
//    {
//        var tutorUser = await db.Tutors.Where(t => t.TutorId == a.TutorId)
//            .Select(t => t.UserId).FirstOrDefaultAsync();
//        var name = (await db.StudentNames(new[] { row.StudentId })).GetValueOrDefault(row.StudentId, "A student");
//        if (tutorUser is int id)
//            await notifications.CreateAsync(id, "AssignmentSubmitted", "Assignment submitted",
//                Cut($"{name} submitted \"{a.Title}\"{(row.IsLate ? " (late)" : "")}.", 1000),
//                $"assessment:submitted:{row.AssessmentStudentId}:{row.SubmittedAt:yyyyMMddHHmmss}",
//                actionRoute: "TutorAssessment", actionId: a.AssessmentId);
//    });

//    /// <summary>At most once a month per subject, when the student's average is below the threshold.</summary>
//    public Task CheckThreshold(int studentId, int courseId, int assessmentId) => Safe(async () =>
//    {
//        var settings = await db.Settings();
//        var results = AcademicCalculator.Effective(
//            await db.Results(new[] { studentId }, courseId: courseId), settings.RetakePolicy);
//        var average = AcademicCalculator.Average(
//            results.Where(r => r.Percentage != null).Select(r => r.Percentage!.Value));
//        if (average == null || average >= settings.WeakThreshold) return;
//        var course = (await db.CourseTitles(new[] { courseId })).GetValueOrDefault(courseId, "a subject");
//        await ToStudentAndParents(studentId, assessmentId, "PerformanceBelowThreshold", "Extra practice recommended",
//            $"Average in {course} is {average:0.##}%, below {settings.WeakThreshold:0.##}%.",
//            $"performance:low:{studentId}:{courseId}:{PakistanTime.Now():yyyyMM}");
//    });

//    /// <summary>Deadline reminders and last month's progress report for parents.</summary>
//    public async Task SendScheduled(CancellationToken ct)
//    {
//        var settings = await db.Settings();
//        var now = PakistanTime.Now();
//        var until = now.AddHours(settings.DeadlineReminderHours);

//        var due = await db.AssessmentStudents.AsNoTracking()
//            .Where(s => s.SubmittedAt == null && s.ResultPublishedAt == null && s.Assessment.Status == "Published"
//                        && s.Assessment.AssessmentType == "Assignment"
//                        && s.Assessment.SubmissionDeadline > now && s.Assessment.SubmissionDeadline <= until)
//            .Select(s => new { s.StudentId, s.AssessmentId, s.Assessment.Title, s.Assessment.SubmissionDeadline })
//            .ToListAsync(ct);
//        foreach (var item in due)
//        {
//            var userId = await db.Students.Where(s => s.StudentId == item.StudentId)
//                .Select(s => s.UserId).FirstOrDefaultAsync(ct);
//            if (userId is int id)
//                await notifications.CreateAsync(id, "AssignmentDeadline", "Assignment deadline approaching",
//                    Cut($"\"{item.Title}\" is due {item.SubmissionDeadline:dd MMM yyyy, HH:mm}.", 1000),
//                    $"assessment:deadline:{item.AssessmentId}:{item.StudentId}",
//                    actionRoute: "StudentAssessment", actionId: item.AssessmentId, ct: ct);
//        }

//        // Last month's report is announced once, during the first week of the new month.
//        if (now.Day > 7) return;
//        var first = new DateOnly(now.Year, now.Month, 1).AddMonths(-1);
//        var next = first.AddMonths(1);
//        var students = await db.AssessmentStudents.AsNoTracking()
//            .Where(s => s.ResultPublishedAt != null && s.Assessment.AssessmentDate >= first
//                        && s.Assessment.AssessmentDate < next)
//            .Select(s => s.StudentId).Distinct().ToListAsync(ct);
//        foreach (var studentId in students)
//            await ToStudentAndParents(studentId, 0, "MonthlyReportAvailable", "Monthly progress report",
//                $"The progress report for {first:MMMM yyyy} is available.",
//                $"report:monthly:{studentId}:{first:yyyyMM}", student: false);
//    }
//}

//public sealed class AcademicReminderService : BackgroundService
//{
//    private readonly IServiceScopeFactory scopes;
//    private readonly ILogger<AcademicReminderService> logger;

//    public AcademicReminderService(IServiceScopeFactory scopes, ILogger<AcademicReminderService> logger)
//    {
//        this.scopes = scopes;
//        this.logger = logger;
//    }

//    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
//    {
//        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
//        try
//        {
//            do
//            {
//                try
//                {
//                    using var scope = scopes.CreateScope();
//                    await scope.ServiceProvider.GetRequiredService<AcademicNotifications>()
//                        .SendScheduled(stoppingToken);
//                }
//                catch (Exception ex) when (ex is not OperationCanceledException)
//                {
//                    logger.LogError(ex, "Academic reminders failed; they will be retried.");
//                }
//            } while (await timer.WaitForNextTickAsync(stoppingToken));
//        }
//        catch (OperationCanceledException) { }
//    }
//}
