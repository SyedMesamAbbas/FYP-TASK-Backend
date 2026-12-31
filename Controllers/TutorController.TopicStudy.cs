using System.Data;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    public sealed record TopicRejectDto(string? Reason);
    public sealed record TopicSuggestDto(List<TopicSlot>? Slots, string? Note);

    public partial class TutorController
    {
        private async Task<int?> TopicTutorId()
        {
            var userId = User.UserId();
            return await db.Tutors.Where(t => t.UserId == userId).Select(t => (int?)t.TutorId).FirstOrDefaultAsync();
        }

        private Task<TopicStudyRequest?> OwnTopic(int id, int? tutorId) =>
            db.TopicStudyRequests.Include(r => r.Sessions)
                .FirstOrDefaultAsync(r => r.TopicRequestId == id && r.TutorId == tutorId);

        private static string? TopicText(string? text) =>
            string.IsNullOrWhiteSpace(text) ? null : text.Trim().Length > 500 ? text.Trim()[..500] : text.Trim();

        [Authorize(Roles = "Tutor"), HttpGet("topic-study")]
        public async Task<IActionResult> TopicRequests([FromServices] NotificationService notifications)
        {
            var tutorId = await TopicTutorId();
            if (tutorId == null) return NotFound(new { message = "Tutor not found." });
            await db.ExpireTopicRequests(notifications);
            var rows = await db.TopicStudyRequests.AsNoTracking().Include(r => r.Sessions)
                .Where(r => r.TutorId == tutorId && (r.Status == "Pending" || r.Status == "Suggested"))
                .OrderByDescending(r => r.TopicRequestId).ToListAsync();
            return Ok(await db.DescribeTopicRequests(rows, true));
        }

        /// <summary>Hours of one date free for both, to suggest instead of the requested ones.</summary>
        [Authorize(Roles = "Tutor"), HttpGet("topic-study/{id:int}/slots")]
        public async Task<IActionResult> TopicRequestSlots(int id, DateOnly date)
        {
            var r = await OwnTopic(id, await TopicTutorId());
            if (r == null) return NotFound(new { message = "Request not found." });
            var tutor = await db.Tutors.AsNoTracking().FirstAsync(t => t.TutorId == r.TutorId);
            var free = new List<object>();
            foreach (var time in TopicStudy.Slots)
                if (await db.SlotProblem(r.StudentId, tutor, date, time) == null)
                    free.Add(new { time });
            return Ok(new { slots = free });
        }

        [Authorize(Roles = "Tutor"), HttpPut("topic-study/{id:int}/accept")]
        public async Task<IActionResult> AcceptTopicRequest(int id, [FromServices] NotificationService notifications)
        {
            var tutorId = await TopicTutorId();
            await db.ExpireTopicRequests(notifications);
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                var r = await OwnTopic(id, tutorId);
                if (r == null) return NotFound(new { message = "Request not found." });
                if (r.Status != "Pending")
                    return Conflict(new { message = $"This request is {r.Status.ToLowerInvariant()} and cannot be accepted." });
                if (await db.BookTopicClasses(r) is string problem)
                {
                    await transaction.RollbackAsync();
                    await db.TellStudent(notifications, r, "Topic request cannot proceed yet",
                        $"Your tutor could not accept it: {problem}");
                    return Conflict(new { message = problem });
                }
                await transaction.CommitAsync();
                await db.TellStudent(notifications, r, "Topic request accepted",
                    $"Your tutor accepted. {r.SessionCount} class(es) are booked.");
                return Ok(new { message = "Accepted. The classes are booked." });
            }
            catch (Exception ex) when (ClassRules.IsDeadlock(ex)) { return Conflict(new { message = ClassRules.Busy }); }
        }

        [Authorize(Roles = "Tutor"), HttpPut("topic-study/{id:int}/reject")]
        public async Task<IActionResult> RejectTopicRequest(int id, TopicRejectDto dto,
            [FromServices] NotificationService notifications)
        {
            var reason = TopicText(dto.Reason);
            if (reason == null) return BadRequest(new { message = "Tell the student why." });
            var r = await OwnTopic(id, await TopicTutorId());
            if (r == null) return NotFound(new { message = "Request not found." });
            if (!TopicStudy.OpenStatuses.Contains(r.Status))
                return Conflict(new { message = "This request has already been settled." });
            (r.Status, r.Reason, r.RespondedAt) = ("Rejected", reason, DateTime.UtcNow);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { return Conflict(new { message = ClassRules.Busy }); }
            await db.TellStudent(notifications, r, "Topic request rejected", $"Reason: {reason}");
            return Ok(new { message = "Request rejected." });
        }

        [Authorize(Roles = "Tutor"), HttpPut("topic-study/{id:int}/suggest")]
        public async Task<IActionResult> SuggestTopicTimes(int id, TopicSuggestDto dto,
            [FromServices] NotificationService notifications)
        {
            var r = await OwnTopic(id, await TopicTutorId());
            if (r == null) return NotFound(new { message = "Request not found." });
            if (r.Status != "Pending") return Conflict(new { message = "Times can be suggested once, for a waiting request." });
            var (_, tutor, problem) = await db.TopicQuote(r.StudentId, r.TutorId, r.CourseId, r.Level);
            if (problem != null) return Conflict(new { message = problem });
            var slots = dto.Slots ?? new List<TopicSlot>();
            if (await db.SessionsProblem(r.StudentId, tutor!, slots, r.SessionCount) is string busy)
                return Conflict(new { message = busy });

            r.Sessions.AddRange(slots.Select(s => new TopicStudySession
                { ClassDate = s.Date, Time = SlotFormat.Time(s.Time)!, IsSuggestion = true }));
            (r.Status, r.Reason) = ("Suggested", TopicText(dto.Note));
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { return Conflict(new { message = ClassRules.Busy }); }
            await db.TellStudent(notifications, r, "Tutor suggested other times", "Open the request to accept or decline them.");
            return Ok(new { message = "Your times were sent to the student." });
        }
    }
}
