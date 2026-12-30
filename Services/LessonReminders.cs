using HouseofTutorAPI.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// Reminds the tutor of a class without a lesson plan, from 24 hours before it: every hour, and every
/// 10 minutes in the last hour. It stops when the tutor accepts it, when the plan is made, or at class time.
/// Kept in Class_Reminder with the role "LessonPlan", next to the normal class reminders.
/// </summary>
public sealed class LessonReminders
{
    public const string Role = "LessonPlan";
    private static readonly TimeSpan Before = TimeSpan.FromHours(24);

    private readonly HouseofTutorContext db;
    private readonly LessonPlanService lessons;
    private readonly NotificationService notifications;

    public LessonReminders(HouseofTutorContext db, LessonPlanService lessons, NotificationService notifications)
    {
        this.db = db;
        this.lessons = lessons;
        this.notifications = notifications;
    }

    public static TimeSpan Interval(TimeSpan untilClass) =>
        untilClass <= TimeSpan.FromHours(1) ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(1);

    public async Task Run(CancellationToken ct)
    {
        LessonBook book;
        try { book = await lessons.Current(null); }
        catch (SqlException ex) when (ex.Number == 208) { return; } // LessonPlans.sql has not been run

        var soon = book.Classes.Where(c => c.Start > book.Now && c.Start - book.Now <= Before).ToList();
        if (soon.Count == 0) return;
        var ids = soon.Select(c => c.RequestId).ToList();
        var reminders = await db.ClassReminders.Where(r => ids.Contains(r.RequestId) && r.RecipientRole == Role).ToListAsync(ct);
        var tutorIds = soon.Select(c => c.TutorId).Distinct().ToList();
        var users = await (from t in db.Tutors.AsNoTracking()
                           join u in db.Users.AsNoTracking() on t.UserId equals u.UserId
                           where tutorIds.Contains(t.TutorId) && u.AccountStatus == "Active"
                           select new { t.TutorId, u.UserId }).ToDictionaryAsync(x => x.TutorId, x => x.UserId, ct);
        var courses = await db.CourseTitles(soon.Select(c => c.CourseId));

        foreach (var c in soon)
        {
            if (!users.TryGetValue(c.TutorId, out var user)) continue;
            var when = $"{courses.GetValueOrDefault(c.CourseId, "class")} class on {c.Start:ddd, dd MMM 'at' h:mm tt}";

            if (book.PlanOf(c) == null)
            {
                var reminder = reminders.FirstOrDefault(r => r.RequestId == c.RequestId);
                if (reminder == null)
                    db.ClassReminders.Add(reminder = new ClassReminder
                    {
                        RequestId = c.RequestId, RecipientRole = Role, TutorId = c.TutorId, CreatedDate = book.Now
                    });
                else if (reminder.TutorId != c.TutorId) // the class was moved to another tutor
                    (reminder.TutorId, reminder.IsAccepted, reminder.AcceptedAt, reminder.LastSentAt) = (c.TutorId, false, null, null);

                if (!reminder.IsAccepted
                    && (reminder.LastSentAt == null || book.Now - reminder.LastSentAt >= Interval(c.Start - book.Now)))
                {
                    reminder.SentCount++;
                    reminder.LastSentAt = book.Now;
                    await db.SaveChangesAsync(ct);
                    await notifications.TryCreateAsync(user, "LessonPlan", "Lesson plan missing",
                        $"Your {when} has no lesson plan yet.", $"lesson:noplan:{c.RequestId}:{user}", "TutorLessons");
                }
            }

            var plans = book.Plans.Where(p => LessonBook.SeriesOf(p) == c.Series).ToList();
            if (plans.Count == 0 || book.NextClass(c.Series) != c) continue;
            var left = book.Waiting(c.Series).Count + (book.PlanOf(c)?.Objectives
                .Count(o => o.Objective.OriginalLessonId != o.LessonPlanId) ?? 0);
            var unsaved = plans.Count(p => book.StatusOf(p) == "Waiting for progress" && p.Request.TutorId == c.TutorId);
            if (left + unsaved == 0) continue;
            await notifications.TryCreateAsync(user, "LessonPlan", "Earlier objectives are still pending",
                $"Before your {when}: " + string.Join(" and ", new[]
                {
                    left > 0 ? $"{left} earlier objective(s) are not completed" : null,
                    unsaved > 0 ? $"{unsaved} earlier lesson(s) have no saved progress" : null
                }.Where(x => x != null)) + ".", $"lesson:pending:{c.RequestId}:{user}", "TutorLessons");
        }
    }

    public async Task<object> Pending(int tutorId)
    {
        var book = await lessons.Current(tutorId);
        var open = await db.ClassReminders.AsNoTracking()
            .Where(r => r.RecipientRole == Role && r.TutorId == tutorId && !r.IsAccepted).ToListAsync();
        var due = book.Classes.Where(c => c.TutorId == tutorId && c.Start > book.Now && book.PlanOf(c) == null)
            .Join(open, c => c.RequestId, r => r.RequestId, (c, r) => (Class: c, Reminder: r)).ToList();
        var courses = await db.CourseTitles(due.Select(x => x.Class.CourseId));
        var students = await db.StudentNames(due.Select(x => x.Class.StudentId));
        var groupIds = due.Where(x => x.Class.GroupId != null).Select(x => x.Class.GroupId!.Value).ToList();
        var groups = await db.StudyGroups.AsNoTracking().Where(g => groupIds.Contains(g.StudyGroupId))
            .ToDictionaryAsync(g => g.StudyGroupId, g => g.GroupName);
        return due.Select(x => new
        {
            x.Class.RequestId,
            studyGroupId = x.Class.GroupId,
            courseTitle = courses.GetValueOrDefault(x.Class.CourseId),
            studentName = x.Class.GroupId is int g ? groups.GetValueOrDefault(g) : students.GetValueOrDefault(x.Class.StudentId),
            classDate = DateOnly.FromDateTime(x.Class.Start),
            time = $"{x.Class.Start:h:mm tt} - {x.Class.End:h:mm tt}",
            classStart = x.Class.Start,
            x.Reminder.SentCount
        });
    }

    public async Task<bool> Accept(int tutorId, int requestId)
    {
        var reminder = await db.ClassReminders.FirstOrDefaultAsync(r =>
            r.RequestId == requestId && r.RecipientRole == Role && r.TutorId == tutorId);
        if (reminder == null) return false;
        if (!reminder.IsAccepted)
        {
            reminder.IsAccepted = true;
            reminder.AcceptedAt = PakistanTime.Now();
            await db.SaveChangesAsync();
        }
        return true;
    }
}
