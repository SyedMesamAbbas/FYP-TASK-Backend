using System.Security.Claims;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

public sealed class SubmitFeedbackDto
{
    /// <summary>The tutor being rated (sent by a student) or the student (sent by a tutor).</summary>
    public int CounterpartId { get; set; }
    public int CourseId { get; set; }
    public int? RequestGroupId { get; set; }
    public int Rating { get; set; }
    public string? Comment { get; set; }
}

/// <summary>
/// Feedback history and submission for the logged-in student or tutor. Who is asking, and so
/// which direction the feedback goes, comes only from the token.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "Student,Tutor")]
public class FeedbackController : ControllerBase
{
    private readonly HouseofTutorContext db;
    public FeedbackController(HouseofTutorContext db) => this.db = db;

    private sealed record Caller(string Role, int? StudentId, int? TutorId)
    {
        public string Other => Role == FeedbackRules.Student ? FeedbackRules.Tutor : FeedbackRules.Student;
    }

    private async Task<Caller?> CurrentCaller()
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return null;

        if (User.IsInRole(FeedbackRules.Student))
        {
            var id = await db.Students.AsNoTracking().Where(s => s.UserId == userId)
                .Select(s => (int?)s.StudentId).FirstOrDefaultAsync();
            return id == null ? null : new Caller(FeedbackRules.Student, id, null);
        }

        var tutorId = await db.Tutors.AsNoTracking().Where(t => t.UserId == userId)
            .Select(t => (int?)t.TutorId).FirstOrDefaultAsync();
        return tutorId == null ? null : new Caller(FeedbackRules.Tutor, null, tutorId);
    }

    private NotFoundObjectResult NoProfile() => NotFound(new { message = "Profile not found." });

    /// <summary>Feedback about the caller, with the average and the count per star.</summary>
    [HttpGet("received")]
    public async Task<IActionResult> Received()
    {
        var me = await CurrentCaller();
        if (me == null) return NoProfile();

        var items = await Items(me, me.Other);
        var ratings = items.Where(i => i.rating != null).Select(i => i.rating!.Value).ToList();

        return Ok(new
        {
            averageRating = ratings.Count == 0 ? 0 : Math.Round(ratings.Average(), 1),
            totalCount = items.Count,
            starCounts = Enumerable.Range(1, 5).Select(star => ratings.Count(r => r == star)),
            items
        });
    }

    /// <summary>Feedback the caller has written.</summary>
    [HttpGet("given")]
    public async Task<IActionResult> Given()
    {
        var me = await CurrentCaller();
        if (me == null) return NoProfile();

        return Ok(await Items(me, me.Role));
    }

    /// <summary>Enrolments the caller has not rated yet.</summary>
    [HttpGet("pending")]
    public async Task<IActionResult> Pending()
    {
        var me = await CurrentCaller();
        if (me == null) return NoProfile();

        var pending = (await db.FeedbackEnrolments(me.Role, me.StudentId, me.TutorId))
            .Where(e => !e.IsRated).ToList();

        var asStudent = me.Role == FeedbackRules.Student;
        var otherIds = pending.Select(e => asStudent ? e.TutorId : e.StudentId).Distinct().ToList();
        var names = asStudent
            ? await db.Tutors.AsNoTracking().Where(t => otherIds.Contains(t.TutorId))
                .Select(t => new { Id = t.TutorId, t.User!.FullName })
                .ToDictionaryAsync(t => t.Id, t => t.FullName)
            : await db.Students.AsNoTracking().Where(s => otherIds.Contains(s.StudentId))
                .Select(s => new { Id = s.StudentId, s.User!.FullName })
                .ToDictionaryAsync(s => s.Id, s => s.FullName);

        var courseIds = pending.Select(e => e.CourseId).Distinct().ToList();
        var courses = await db.Courses.AsNoTracking().Where(c => courseIds.Contains(c.CourseId))
            .ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle);

        return Ok(pending.Select(e =>
        {
            var otherId = asStudent ? e.TutorId : e.StudentId;
            return new
            {
                counterpartId = otherId,
                counterpartName = names.GetValueOrDefault(otherId),
                courseId = e.CourseId,
                courseName = courses.GetValueOrDefault(e.CourseId),
                requestGroupId = e.RequestGroupId,
                startedDate = e.StartedDate,
                status = e.Status
            };
        }));
    }

    /// <summary>One feedback the caller wrote or received.</summary>
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Details(int id)
    {
        var me = await CurrentCaller();
        if (me == null) return NoProfile();

        var item = (await Items(me, null, id)).FirstOrDefault();
        return item == null ? NotFound(new { message = "Feedback not found." }) : Ok(item);
    }

    [HttpPost]
    public async Task<IActionResult> Submit(SubmitFeedbackDto dto)
    {
        var me = await CurrentCaller();
        if (me == null) return NoProfile();

        var error = await db.SubmitFeedback(
            me.Role,
            me.StudentId ?? dto.CounterpartId,
            me.TutorId ?? dto.CounterpartId,
            dto.CourseId, dto.RequestGroupId, anyEnrolment: false,
            dto.Rating, dto.Comment);

        return error == null
            ? Ok(new { message = "Feedback submitted successfully" })
            : BadRequest(new { message = error });
    }

    private sealed record Item(
        int id, int? rating, string comment, DateTime? date, int? courseId, string courseName,
        string reviewerName, string reviewerRole, string receiverName, string? enrolmentStatus,
        DateTime? enrolmentStartedDate);

    /// <summary>The caller's feedback rows, newest first; <paramref name="feedbackBy"/> null means both directions.</summary>
    private async Task<List<Item>> Items(Caller me, string? feedbackBy, int? feedbackId = null)
    {
        var rows = await db.Feedbacks.AsNoTracking()
            .Where(f => (me.StudentId != null ? f.StudentId == me.StudentId : f.TutorId == me.TutorId)
                        && (feedbackBy == null || f.FeedbackBy == feedbackBy)
                        && (feedbackId == null || f.FeedbackId == feedbackId))
            .OrderByDescending(f => f.FeedbackDate).ThenByDescending(f => f.FeedbackId)
            .Select(f => new
            {
                f.FeedbackId,
                f.StudentId,
                f.TutorId,
                f.CourseId,
                f.RequestGroupId,
                f.Rating,
                f.Comment,
                f.FeedbackDate,
                f.FeedbackBy,
                StudentName = f.Student!.User!.FullName,
                TutorName = f.Tutor!.User!.FullName,
                CourseName = f.Course!.CourseTitle
            })
            .ToListAsync();

        // Either side works here: only the status and start date of the enrolment are used.
        var enrolments = await db.FeedbackEnrolments(me.Role, me.StudentId, me.TutorId);

        return rows.Select(f =>
        {
            var enrolment = enrolments.FirstOrDefault(e =>
                e.StudentId == f.StudentId && e.TutorId == f.TutorId && e.CourseId == f.CourseId
                && (f.RequestGroupId == null || e.RequestGroupId == f.RequestGroupId));
            var byStudent = f.FeedbackBy == FeedbackRules.Student;

            return new Item(
                f.FeedbackId,
                f.Rating,
                f.Comment ?? "",
                f.FeedbackDate is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null,
                f.CourseId,
                f.CourseName ?? "",
                (byStudent ? f.StudentName : f.TutorName) ?? "",
                byStudent ? FeedbackRules.Student : FeedbackRules.Tutor,
                (byStudent ? f.TutorName : f.StudentName) ?? "",
                enrolment?.Status,
                enrolment?.StartedDate);
        }).ToList();
    }
}