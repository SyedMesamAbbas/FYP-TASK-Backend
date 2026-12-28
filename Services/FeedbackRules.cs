using HouseofTutorAPI.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// One booking of a course by a student with a tutor, seen from one side (the student's or the
/// tutor's). Each side may give one feedback per enrolment.
/// </summary>
public sealed record FeedbackEnrolment(
    int StudentId, int TutorId, int CourseId, int? RequestGroupId,
    DateTime? StartedDate, string Status, int? FeedbackId)
{
    public bool IsRated => FeedbackId != null;
}

public static class FeedbackRules
{
    public const string Student = "Student";
    public const string Tutor = "Tutor";
    public const int MaxCommentLength = 255;   // Feedback.comment is varchar(255)
    public const string AlreadySubmitted = "Feedback already submitted";

    /// <summary>
    /// Enrolments with an accepted or completed class, newest first. <paramref name="feedbackBy"/>
    /// is the side whose feedback marks an enrolment as rated.
    /// </summary>
    public static async Task<List<FeedbackEnrolment>> FeedbackEnrolments(
        this HouseofTutorContext db, string feedbackBy, int? studentId = null, int? tutorId = null)
    {
        var enrolments = await db.Requests.AsNoTracking()
            .Where(r => r.StudentId != null && r.TutorId != null && r.CourseId != null
                        && (r.Status == "Accepted" || r.Status == "Complete")
                        && (studentId == null || r.StudentId == studentId)
                        && (tutorId == null || r.TutorId == tutorId))
            .Select(r => new { r.StudentId, r.TutorId, r.CourseId, r.RequestGroupId })
            .Distinct()
            .ToListAsync();

        var groupIds = enrolments.Where(e => e.RequestGroupId != null)
            .Select(e => e.RequestGroupId!.Value).Distinct().ToList();
        var groups = await db.RequestGroups.AsNoTracking()
            .Where(g => groupIds.Contains(g.RequestGroupId))
            .ToDictionaryAsync(g => g.RequestGroupId);

        var given = await db.Feedbacks.AsNoTracking()
            .Where(f => f.FeedbackBy == feedbackBy
                        && (studentId == null || f.StudentId == studentId)
                        && (tutorId == null || f.TutorId == tutorId))
            .Select(f => new { f.FeedbackId, f.StudentId, f.TutorId, f.CourseId, f.RequestGroupId, f.FeedbackDate })
            .ToListAsync();

        var completed = await db.CompletedEnrolments(tutorId, studentId);

        var result = new List<FeedbackEnrolment>();
        foreach (var pair in enrolments.GroupBy(e => (e.StudentId!.Value, e.TutorId!.Value, e.CourseId!.Value)))
        {
            var latestGroupId = pair.Max(e => e.RequestGroupId);

            foreach (var e in pair)
            {
                var group = e.RequestGroupId is int id ? groups.GetValueOrDefault(id) : null;

                // Created_date is server local time; feedback_date is UTC.
                DateTime? startedUtc = group?.CreatedDate is DateTime created
                    ? DateTime.SpecifyKind(created, DateTimeKind.Local).ToUniversalTime()
                    : null;

                var mine = given.Where(f => (f.StudentId, f.TutorId, f.CourseId) ==
                                            (e.StudentId, e.TutorId, e.CourseId)).ToList();

                // A row saved before enrolments were recorded has no group. It counts for
                // every enrolment that already existed when it was written.
                var feedback =
                    mine.FirstOrDefault(f => f.RequestGroupId == e.RequestGroupId)
                    ?? mine.FirstOrDefault(f => f.RequestGroupId == null
                        && (startedUtc == null || f.FeedbackDate == null || f.FeedbackDate >= startedUtc));

                var status = e.RequestGroupId != latestGroupId || group?.Status == "Left"
                    ? "Previous"
                    : completed.ContainsKey(pair.Key) ? "Completed" : "Ongoing";

                result.Add(new FeedbackEnrolment(
                    pair.Key.Item1, pair.Key.Item2, pair.Key.Item3, e.RequestGroupId,
                    group?.CreatedDate, status, feedback?.FeedbackId));
            }
        }

        return result.OrderByDescending(e => e.RequestGroupId ?? 0).ToList();
    }

    /// <summary>
    /// Saves one feedback and returns null, or returns why it was refused. The caller's own id
    /// must come from the token. With <paramref name="anyEnrolment"/> the newest unrated
    /// enrolment of the course is used and <paramref name="requestGroupId"/> is ignored.
    /// </summary>
    public static async Task<string?> SubmitFeedback(
        this HouseofTutorContext db, string feedbackBy, int studentId, int tutorId, int courseId,
        int? requestGroupId, bool anyEnrolment, int rating, string? comment)
    {
        comment = comment?.Trim();

        if (rating < 1 || rating > 5)
            return "Rating must be between 1 and 5.";
        if (string.IsNullOrEmpty(comment))
            return "Please write a comment.";
        if (comment.Length > MaxCommentLength)
            return $"The comment can be at most {MaxCommentLength} characters.";

        var matches = (await db.FeedbackEnrolments(feedbackBy, studentId, tutorId))
            .Where(e => e.CourseId == courseId && (anyEnrolment || e.RequestGroupId == requestGroupId))
            .ToList();

        if (matches.Count == 0)
            return feedbackBy == Student
                ? "You can only rate a tutor who teaches you this course."
                : "You can only rate students you teach in this course.";

        var enrolment = matches.FirstOrDefault(e => !e.IsRated);
        if (enrolment == null)
            return AlreadySubmitted;

        var feedback = new Feedback
        {
            StudentId = studentId,
            TutorId = tutorId,
            CourseId = courseId,
            RequestGroupId = enrolment.RequestGroupId,
            Rating = rating,
            Comment = comment,
            FeedbackBy = feedbackBy,
            FeedbackDate = DateTime.UtcNow
        };
        db.Feedbacks.Add(feedback);

        try
        {
            await db.SaveChangesAsync();
        }
        // The unique index caught a second submit that arrived at the same time.
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(feedback).State = EntityState.Detached;
            return AlreadySubmitted;
        }

        return null;
    }
}