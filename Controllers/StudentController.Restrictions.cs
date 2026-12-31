using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    public partial class StudentController
    {
        /// <summary>
        /// Restricted tutor courses in which the student still has classes and has neither chosen
        /// to stay nor asked for a replacement.
        /// </summary>
        [Authorize(Roles = "Student"), HttpGet("course-restrictions")]
        public async Task<IActionResult> CourseRestrictionNotices()
        {
            var studentId = await db.StudentIdOf(User.UserId());
            if (studentId == null) return NotFound(new { message = "Student not found." });

            var rows = await db.CourseRestrictions.AsNoTracking()
                .Where(r => r.EndedAt == null
                    && !db.CourseRestrictionStays.Any(s => s.RestrictionId == r.RestrictionId && s.StudentId == studentId)
                    && !db.TutorReplacementRequests.Any(x => x.StudentId == studentId && x.CourseId == r.CourseId
                        && x.CurrentTutorId == r.TutorId
                        && (x.Status == "Pending" || x.Status == "Under Review" || x.Status == "Approved"
                            || x.Status == "Tutor Assignment Pending")))
                .ToListAsync();

            var mine = new List<CourseRestriction>();
            foreach (var r in rows)
                if (await db.StudentsWithClasses(r.TutorId, r.CourseId).ContainsAsync(studentId.Value))
                    mine.Add(r);

            var tutors = await db.TutorNames(mine.Select(r => r.TutorId));
            var courses = await db.CourseTitles(mine.Select(r => r.CourseId));
            return Ok(mine.Select(r => new
            {
                r.RestrictionId,
                r.TutorId,
                tutorName = tutors.GetValueOrDefault(r.TutorId),
                r.CourseId,
                courseName = courses.GetValueOrDefault(r.CourseId),
                // Why, without the figures or the Admin's wording.
                cause = r.Source == "Manual" ? "a decision of the Admin"
                    : r.ComplaintCount > 0 && r.RatingCount > 0 ? "complaints and poor feedback"
                    : r.ComplaintCount > 0 ? "complaints" : "poor feedback"
            }));
        }

        [Authorize(Roles = "Student"), HttpPost("course-restrictions/{id:int}/stay")]
        public async Task<IActionResult> StayWithRestrictedTutor(int id)
        {
            var studentId = await db.StudentIdOf(User.UserId());
            var r = await db.CourseRestrictions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.RestrictionId == id && x.EndedAt == null);
            if (studentId == null || r == null
                || !await db.StudentsWithClasses(r.TutorId, r.CourseId).ContainsAsync(studentId.Value))
                return NotFound(new { message = "Restriction not found." });

            if (await db.CourseRestrictionStays.FindAsync(id, studentId.Value) == null)
            {
                db.CourseRestrictionStays.Add(new CourseRestrictionStay
                    { RestrictionId = id, StudentId = studentId.Value, CreatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            return Ok(new { message = "You will continue with your tutor. Your classes stay as they are." });
        }
    }
}
