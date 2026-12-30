using HouseofTutorAPI.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace HouseofTutorAPI.Services;

/// <summary>A group of notifications that a user may turn off.</summary>
public sealed record NotificationGroup(string Key, string Label, string[] Roles, string[] Types);

public static class NotificationGroups
{
    // Everything that is not listed here (account, payments, answers to requests, cancelled or
    // moved classes, attendance to verify, support replies) can never be turned off.
    public static readonly NotificationGroup[] All =
    {
        new("ClassReminders", "Class reminders", new[] { "Student", "Tutor", "Parent" },
            new[] { "UpcomingClassReminder" }),
        new("Attendance", "Attendance answers", new[] { "Tutor" },
            new[] { "AttendanceAccepted" }),
        new("Assessments", "Assessments and results", new[] { "Student", "Tutor", "Parent" },
            new[]
            {
                "AssessmentCreated", "AssignmentPublished", "AssignmentDeadline",
                "AssignmentSubmitted", "AssignmentReviewed", "ResultPublished",
                "AssessmentFailed", "MarksCorrected"
            }),
        new("Performance", "Performance and reports", new[] { "Student", "Tutor", "Parent" },
            new[] { "PerformanceBelowThreshold", "MonthlyReportAvailable" }),
        new("StudyPlan", "Study plan", new[] { "Student" },
            new[] { "StudyReminder", "StudyRecommendation" }),
        new("Recommendations", "Tutor recommendations", new[] { "Student" },
            new[] { "TutorRecommendation" }),
        new("StudyMaterial", "New study material", new[] { "Student" },
            new[] { "StudyMaterial" }),
        new("Feedback", "Replies to my feedback", new[] { "Student" },
            new[] { "FeedbackReply" }),
        new("Messages", "Parent and tutor messages", new[] { "Tutor", "Parent" },
            new[] { "ParentMessage" }),
        new("GoalReminders", "Learning goal reminders", new[] { "Student" },
            new[] { "GoalReminder" }),
        new("LessonPlans", "Lesson plans", new[] { "Student", "Tutor" },
            new[] { "LessonPlan" }),
        new("ClassFeedback", "Class feedback", new[] { "Student", "Parent" },
            new[] { "ClassFeedback" })
    };

    public static string? KeyOf(string type) =>
        All.FirstOrDefault(g => g.Types.Contains(type))?.Key;
}

/// <summary>
/// Drops a new notification just before it is saved, if the user turned its group off.
/// It works for every part of the app without changing any of them.
/// </summary>
public sealed class NotificationPreferenceInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        if (eventData.Context is HouseofTutorContext db && Pending(db) is { Count: > 0 } pending)
        {
            try { Drop(db, pending, Muted(db, pending).ToList()); }
            catch (SqlException ex) when (ex.Number == 208) { }
        }
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (eventData.Context is HouseofTutorContext db && Pending(db) is { Count: > 0 } pending)
        {
            // 208: the table does not exist yet, so nothing is turned off.
            try { Drop(db, pending, await Muted(db, pending).ToListAsync(ct)); }
            catch (SqlException ex) when (ex.Number == 208) { }
        }
        return result;
    }

    private static List<Notification> Pending(HouseofTutorContext db) =>
        db.ChangeTracker.Entries<Notification>()
            .Where(e => e.State == EntityState.Added
                        && NotificationGroups.KeyOf(e.Entity.NotificationType) != null)
            .Select(e => e.Entity).ToList();

    private static IQueryable<NotificationPreference> Muted(HouseofTutorContext db,
        List<Notification> pending)
    {
        var userIds = pending.Select(n => n.UserId).Distinct().ToList();
        return db.NotificationPreferences.AsNoTracking()
            .Where(p => !p.IsEnabled && userIds.Contains(p.UserId));
    }

    private static void Drop(HouseofTutorContext db, List<Notification> pending,
        List<NotificationPreference> muted)
    {
        foreach (var n in pending)
        {
            var key = NotificationGroups.KeyOf(n.NotificationType);
            if (muted.Any(p => p.UserId == n.UserId && p.Category == key))
                db.Entry(n).State = EntityState.Detached;
        }
    }
}
