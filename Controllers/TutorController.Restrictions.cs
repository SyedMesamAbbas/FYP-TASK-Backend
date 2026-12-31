using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    public sealed record RestorationRequestDto(string? Message);

    public partial class TutorController
    {
        private async Task<int?> RestrictedTutorId()
        {
            var userId = User.UserId();
            return await db.Tutors.Where(t => t.UserId == userId).Select(t => (int?)t.TutorId).FirstOrDefaultAsync();
        }

        /// <summary>The caller's own courses that are restricted now.</summary>
        [Authorize(Roles = "Tutor"), HttpGet("restrictions")]
        public async Task<IActionResult> MyRestrictions()
        {
            var tutorId = await RestrictedTutorId();
            if (tutorId == null) return NotFound(new { message = "Tutor not found." });
            var rows = await db.CourseRestrictions.AsNoTracking()
                .Where(r => r.TutorId == tutorId && r.EndedAt == null).OrderByDescending(r => r.RestrictionId).ToListAsync();
            var courses = await db.CourseTitles(rows.Select(r => r.CourseId));
            return Ok(rows.Select(r => new
            {
                r.RestrictionId,
                courseName = courses.GetValueOrDefault(r.CourseId),
                type = r.Source,
                r.Reason,
                endAt = r.EndAt is DateTime end ? DateTime.SpecifyKind(end, DateTimeKind.Utc) : (DateTime?)null,
                r.RequestStatus,
                r.RequestReply
            }));
        }

        [Authorize(Roles = "Tutor"), HttpPost("restrictions/{id:int}/restoration-request")]
        public async Task<IActionResult> RequestRestoration(int id, RestorationRequestDto dto,
            [FromServices] NotificationService notifications)
        {
            var message = dto.Message?.Trim();
            if (string.IsNullOrEmpty(message) || message.Length > 1000)
                return BadRequest(new { message = "Write your request in up to 1000 characters." });
            var tutorId = await RestrictedTutorId();
            var r = await db.CourseRestrictions.FirstOrDefaultAsync(x =>
                x.RestrictionId == id && x.TutorId == tutorId && x.EndedAt == null);
            if (r == null) return NotFound(new { message = "Restriction not found." });
            if (r.RequestStatus == "Pending")
                return Conflict(new { message = "Your request is already waiting for the Admin." });

            r.RequestStatus = "Pending";
            r.RequestMessage = message;
            r.RequestedAt = DateTime.UtcNow;
            db.CourseRestrictionHistories.Add(CourseRestrictionRules.Entry(r, "RestorationRequested", message, User.UserId()));
            await db.SaveChangesAsync();
            var names = await db.PairNames(r.TutorId, r.CourseId);
            await notifications.ToAdmins(db, "Course restoration request",
                $"{names.Tutor} asks to restore {names.Course}.", $"restriction:{id}:request:{DateTime.UtcNow:yyyyMMddHHmmss}");
            return Ok(new { message = "Your request was sent to the Admin." });
        }
    }
}
