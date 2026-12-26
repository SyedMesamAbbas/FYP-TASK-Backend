using HouseofTutorAPI.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    /// <summary>The admin writes announcements; each role reads the ones meant for it.</summary>
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class AnnouncementController : ControllerBase
    {
        private static readonly string[] Audiences = { "All", "Student", "Tutor", "Parent" };
        private readonly HouseofTutorContext db;

        public AnnouncementController(HouseofTutorContext _db) => db = _db;

        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            var isAdmin = User.IsInRole("Admin");
            var role = Audiences.FirstOrDefault(User.IsInRole) ?? "All";

            return Ok(await db.Announcements.AsNoTracking()
                // Parents also read what their children were told.
                .Where(a => isAdmin || a.Audience == "All" || a.Audience == role
                            || (role == "Parent" && a.Audience == "Student"))
                .OrderByDescending(a => a.CreatedDate).ThenByDescending(a => a.AnnouncementId)
                .Select(a => new { a.AnnouncementId, a.Title, a.Message, a.Audience, a.CreatedDate })
                .ToListAsync());
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Create([FromBody] AnnouncementDto dto)
        {
            var announcement = new Announcement { CreatedDate = DateTime.Now };
            if (Apply(dto, announcement) is string problem) return BadRequest(new { message = problem });

            db.Announcements.Add(announcement);
            await db.SaveChangesAsync();
            return Ok(new { message = "Announcement posted.", announcement.AnnouncementId });
        }

        [HttpPut("{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Update(int id, [FromBody] AnnouncementDto dto)
        {
            var announcement = await db.Announcements.FindAsync(id);
            if (announcement == null) return NotFound(new { message = "Announcement not found." });
            if (Apply(dto, announcement) is string problem) return BadRequest(new { message = problem });

            await db.SaveChangesAsync();
            return Ok(new { message = "Announcement updated." });
        }

        [HttpDelete("{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Delete(int id)
        {
            var announcement = await db.Announcements.FindAsync(id);
            if (announcement == null) return NotFound(new { message = "Announcement not found." });

            db.Announcements.Remove(announcement);
            await db.SaveChangesAsync();
            return Ok(new { message = "Announcement deleted." });
        }

        // Copies the checked values, or returns what is wrong.
        private static string? Apply(AnnouncementDto dto, Announcement target)
        {
            var title = dto.Title?.Trim() ?? "";
            var message = dto.Message?.Trim() ?? "";
            var audience = Audiences.FirstOrDefault(a =>
                string.Equals(a, dto.Audience?.Trim(), StringComparison.OrdinalIgnoreCase));

            if (title.Length is 0 or > 100) return "Enter a title of at most 100 characters.";
            if (message.Length is 0 or > 1000) return "Enter a message of at most 1,000 characters.";
            if (audience == null) return "Choose who should see it: All, Student, Tutor or Parent.";

            target.Title = title;
            target.Message = message;
            target.Audience = audience;
            return null;
        }
    }

    public class AnnouncementDto
    {
        public string? Title { get; set; }
        public string? Message { get; set; }
        public string? Audience { get; set; }
    }
}
