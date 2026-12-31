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
        var enrolments = await db.CourseClasses().AsNoTracking()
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
/// <summary>A topic taught to one student in one class: what topic feedback can be given on.</summary>
public sealed record TaughtTopic(
    string ClassKind, int ClassId, int TopicId, int CourseId, int StudentId, int TutorId, DateOnly ClassDate);

public static class TopicFeedbackRules
{
    /// <summary>
    /// Topics recorded on a completed class that the tutor held and the student attended and has
    /// not rejected. A topic of another course is ignored.
    /// </summary>
    public static async Task<List<TaughtTopic>> TaughtTopics(
        this HouseofTutorContext db, int? studentId = null, int? tutorId = null)
    {
        var individual = await (
            from a in db.IndividualClassAttendances
            join t in db.IndividualClassTopics on a.IndividualAttendanceId equals t.IndividualAttendanceId
            join c in db.CourseTopics on t.TopicId equals c.TopicId
            where c.CourseId == a.CourseId && a.TutorStatus != "Absent" && a.VerificationStatus != "Rejected"
                  && (studentId == null || a.StudentId == studentId) && (tutorId == null || a.TutorId == tutorId)
            select new
            {
                Status = a.AttendanceStatus, Kind = "Individual", Id = a.IndividualAttendanceId,
                t.TopicId, a.CourseId, a.StudentId, a.TutorId, a.ClassDate
            }).AsNoTracking().ToListAsync();

        var group = await (
            from a in db.GroupClassAttendances
            join g in db.GroupClasses on a.GroupClassId equals g.GroupClassId
            join t in db.GroupClassTopics on g.GroupClassId equals t.GroupClassId
            join c in db.CourseTopics on t.TopicId equals c.TopicId
            where c.CourseId == g.CourseId && g.Status == "Completed" && g.TutorStatus != "Absent"
                  && a.VerificationStatus != "Rejected"
                  && (studentId == null || a.StudentId == studentId) && (tutorId == null || g.TutorId == tutorId)
            select new
            {
                Status = a.AttendanceStatus, Kind = "Group", Id = g.GroupClassId,
                t.TopicId, g.CourseId, a.StudentId, g.TutorId, g.ClassDate
            }).AsNoTracking().ToListAsync();

        var makeup = await (
            from s in db.MakeupClassStudents
            join m in db.MakeupClasses on s.MakeupClassId equals m.MakeupClassId
            join t in db.MakeupClassTopics on m.MakeupClassId equals t.MakeupClassId
            join c in db.CourseTopics on t.TopicId equals c.TopicId
            where c.CourseId == m.CourseId && m.Status == "Completed" && m.TutorStatus != "Absent"
                  && s.InvitationStatus != "Rejected" && s.VerificationStatus != "Rejected"
                  && (studentId == null || s.StudentId == studentId) && (tutorId == null || m.TutorId == tutorId)
            select new
            {
                Status = s.AttendanceStatus ?? "", Kind = "Makeup", Id = m.MakeupClassId,
                t.TopicId, m.CourseId, s.StudentId, m.TutorId, m.ClassDate
            }).AsNoTracking().ToListAsync();

        return individual.Concat(group).Concat(makeup)
            .Where(x => AttendanceRules.Attended(x.Status))
            .Select(x => new TaughtTopic(x.Kind, x.Id, x.TopicId, x.CourseId, x.StudentId, x.TutorId, x.ClassDate))
            .ToList();
    }

    /// <summary>
    /// Saves one side's feedback on a taught topic. The caller passes its own ID from the token;
    /// a tutor also names the student. Returns the HTTP status and message when nothing was saved.
    /// </summary>
    public static async Task<(int Status, string? Error, TopicFeedback? Saved)> SubmitTopicFeedback(
        this HouseofTutorContext db, string feedbackBy, int studentId, int? tutorId,
        string? classKind, int classId, int topicId, int rating, string? comment)
    {
        const string duplicate = "You have already given feedback on this topic.";
        comment = comment?.Trim();
        if (rating < 1 || rating > 5)
            return (400, "Rating must be between 1 and 5.", null);
        if (string.IsNullOrEmpty(comment))
            return (400, "Please write a comment.", null);
        if (comment.Length > FeedbackRules.MaxCommentLength)
            return (400, $"The comment can be at most {FeedbackRules.MaxCommentLength} characters.", null);

        var taught = (await db.TaughtTopics(studentId, tutorId)).FirstOrDefault(t =>
            t.ClassKind == classKind && t.ClassId == classId && t.TopicId == topicId);
        if (taught == null)
            return (404, "Feedback is only open for a topic covered in a class you both attended.", null);

        if (await db.TopicFeedbacks.AnyAsync(f => f.ClassKind == taught.ClassKind && f.ClassId == classId
                && f.TopicId == topicId && f.StudentId == studentId && f.FeedbackBy == feedbackBy))
            return (409, duplicate, null);

        var feedback = new TopicFeedback
        {
            StudentId = studentId,
            TutorId = taught.TutorId,
            CourseId = taught.CourseId,
            TopicId = topicId,
            ClassKind = taught.ClassKind,
            ClassId = classId,
            ClassDate = taught.ClassDate,
            FeedbackBy = feedbackBy,
            Rating = rating,
            Comment = comment,
            FeedbackDate = DateTime.UtcNow
        };
        db.TopicFeedbacks.Add(feedback);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(feedback).State = EntityState.Detached;
            return (409, duplicate, null);
        }
        return (200, null, feedback);
    }
}
