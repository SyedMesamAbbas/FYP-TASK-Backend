using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>A tutor's one public reply to a student's review.</summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class FeedbackReplyController : ControllerBase
{
    private const int MaxLength = 500;

    private readonly HouseofTutorContext db;
    private readonly NotificationService notifications;

    public FeedbackReplyController(HouseofTutorContext db, NotificationService notifications)
    {
        this.db = db;
        this.notifications = notifications;
    }

    /// <summary>The reviews of a tutor with the replies. The student's name is not shown.</summary>
    [Authorize(Roles = "Student,Parent,Admin")]
    [HttpGet("tutor/{tutorId:int}")]
    public async Task<IActionResult> TutorReviews(int tutorId)
    {
        var tutorName = await db.Tutors.AsNoTracking().Where(t => t.TutorId == tutorId)
            .Select(t => t.User!.FullName).FirstOrDefaultAsync();
        if (tutorName == null) return NotFound(new { message = "Tutor not found." });

        var reviews = await db.Feedbacks.AsNoTracking()
            .Where(f => f.TutorId == tutorId && f.FeedbackBy == "Student" && f.Rating != null)
            .OrderByDescending(f => f.FeedbackDate).ThenByDescending(f => f.FeedbackId)
            .Select(f => new
            {
                f.FeedbackId,
                Rating = f.Rating!.Value,
                f.Comment,
                f.FeedbackDate,
                CourseName = f.Course!.CourseTitle,
                Reply = db.FeedbackReplies.Where(r => r.FeedbackId == f.FeedbackId)
                    .OrderBy(r => r.ReplyId)
                    .Select(r => new { r.ReplyText, r.CreatedAt }).FirstOrDefault()
            }).ToListAsync();
        return Ok(new
        {
            tutorName,
            averageRating = reviews.Count == 0 ? 0 : Math.Round(reviews.Average(r => r.Rating), 1),
            reviews
        });
    }

    /// <summary>The reply to one review, for the student who wrote it and for the tutor.</summary>
    [Authorize(Roles = "Student,Tutor")]
    [HttpGet("{feedbackId:int}")]
    public async Task<IActionResult> Get(int feedbackId)
    {
        var userId = User.UserId();
        var feedback = await db.Feedbacks.AsNoTracking()
            .Where(f => f.FeedbackId == feedbackId
                        && (f.Tutor!.UserId == userId || f.Student!.UserId == userId))
            .Select(f => new { f.FeedbackBy }).FirstOrDefaultAsync();
        if (feedback == null) return NotFound(new { message = "Feedback not found." });
        var reply = await db.FeedbackReplies.AsNoTracking()
            .Where(r => r.FeedbackId == feedbackId).OrderBy(r => r.ReplyId)
            .Select(r => new { r.ReplyText, r.CreatedAt }).FirstOrDefaultAsync();
        return Ok(new
        {
            canReply = reply == null && User.IsInRole("Tutor") && feedback.FeedbackBy == "Student",
            reply
        });
    }

    [Authorize(Roles = "Tutor")]
    [HttpPost("{feedbackId:int}")]
    public async Task<IActionResult> Add(int feedbackId, FeedbackReplyDto dto)
    {
        var text = (dto.ReplyText ?? "").Trim();
        if (text == "") return BadRequest(new { message = "Write a reply first." });
        if (text.Length > MaxLength)
            return BadRequest(new { message = $"A reply can be at most {MaxLength} characters." });

        var tutor = await db.ActiveTutor(User.UserId());
        if (tutor == null) return NotFound(new { message = "Tutor not found." });
        var feedback = await db.Feedbacks.AsNoTracking()
            .Where(f => f.FeedbackId == feedbackId && f.TutorId == tutor.TutorId
                        && f.FeedbackBy == "Student")
            .Select(f => new { StudentUserId = f.Student!.UserId }).FirstOrDefaultAsync();
        if (feedback == null) return NotFound(new { message = "Feedback not found." });
        if (await db.FeedbackReplies.AnyAsync(r => r.FeedbackId == feedbackId))
            return Conflict(new { message = "You already replied to this feedback." });

        db.FeedbackReplies.Add(new FeedbackReply
        {
            FeedbackId = feedbackId,
            TutorId = tutor.TutorId,
            ReplyText = text,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        if (feedback.StudentUserId is int studentUserId)
            await notifications.TryCreateAsync(studentUserId, "FeedbackReply", "Tutor replied",
                "Your tutor replied to your feedback.", $"feedback-reply:{feedbackId}",
                "FeedbackDetail", feedbackId);
        return Ok(new { message = "Reply posted." });
    }
}
