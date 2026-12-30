using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class FilesController : ControllerBase
    {
        private readonly HouseofTutorContext db;
        private readonly ProtectedFiles _files;

        public FilesController(HouseofTutorContext _db, ProtectedFiles files)
        {
            db = _db;
            _files = files;
        }

        /// <summary>A link to an uploaded file, valid for ten minutes, for someone who may see it.</summary>
        [HttpGet("link")]
        public async Task<IActionResult> Link([FromQuery] string? path)
        {
            var clean = ProtectedFiles.CleanPath(path);
            var userId = User.UserId();
            if (clean == null || userId == null)
                return BadRequest(new { message = "Invalid file path." });

            // The same answer for "no such file" and "not yours".
            if (!await MaySee(clean, userId.Value))
                return NotFound(new { message = "File not found, or you do not have access to it." });

            return Ok(new { url = _files.Link(clean) });
        }

        private async Task<bool> MaySee(string path, int userId)
        {
            if (User.IsInRole("Admin")) return true;

            // Older rows store the path without the leading slash or with the host.
            var bare = path.TrimStart('/');
            var tutorId = await db.Tutors.Where(t => t.UserId == userId)
                .Select(t => (int?)t.TutorId).FirstOrDefaultAsync();

            if (path.StartsWith("/PaymentProofs/", StringComparison.OrdinalIgnoreCase))
            {
                var fees = await db.Payments
                    .Where(p => p.PaymentProofPath != null && p.PaymentProofPath.EndsWith(bare) && p.Fee != null)
                    .Select(p => new { p.Fee!.StudentId, p.Fee.TutorId }).ToListAsync();
                if (fees.Count == 0) return false;
                if (tutorId != null && fees.Any(f => f.TutorId == tutorId)) return true;

                var mine = await db.FeeChildIds(userId);
                mine.AddRange(await db.Students.Where(s => s.UserId == userId).Select(s => s.StudentId).ToListAsync());
                return fees.Any(f => mine.Contains(f.StudentId));
            }

            if (path.StartsWith("/CourseContent/", StringComparison.OrdinalIgnoreCase))
            {
                var fileName = bare["CourseContent/".Length..];
                var owners = db.StudentCourseContents.Where(c =>
                    (c.FilePath != null && c.FilePath.EndsWith(bare))
                    || c.FilePath == fileName
                    || ((c.FilePath == null || c.FilePath == "") && c.FileName == fileName));

                // Same rule as Tutor/course-content: a request or class in this course.
                return await owners.AnyAsync(c =>
                    c.Student.UserId == userId
                    || (tutorId != null && db.Requests.Any(r =>
                        r.TutorId == tutorId && r.StudentId == c.StudentId && r.CourseId == c.CourseId)));
            }

            if (path.StartsWith("/uploads/tutor-course-transcripts/", StringComparison.OrdinalIgnoreCase))
                return tutorId != null && await db.TutorCourseEvidences.AnyAsync(e =>
                    e.TutorId == tutorId && e.FilePath.EndsWith(bare));

            if (path.StartsWith(ExtraSkills.Folder, StringComparison.OrdinalIgnoreCase))
                return await db.MaySeeExtraSkillFile(path, userId);

            return false;
        }
    }
}
