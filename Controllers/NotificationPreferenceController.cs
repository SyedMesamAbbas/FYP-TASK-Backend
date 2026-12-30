using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "Student,Tutor,Parent")]
public class NotificationPreferenceController : ControllerBase
{
    private readonly HouseofTutorContext db;

    public NotificationPreferenceController(HouseofTutorContext db) => this.db = db;

    private IEnumerable<NotificationGroup> MyGroups() =>
        NotificationGroups.All.Where(g => g.Roles.Any(User.IsInRole));

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        if (User.UserId() is not int userId) return Unauthorized();
        var off = await db.NotificationPreferences.AsNoTracking()
            .Where(p => p.UserId == userId && !p.IsEnabled)
            .Select(p => p.Category).ToListAsync();
        return Ok(MyGroups().Select(g => new
        {
            category = g.Key,
            label = g.Label,
            isEnabled = !off.Contains(g.Key)
        }));
    }

    [HttpPut]
    public async Task<IActionResult> Save(NotificationPreferenceDto dto)
    {
        if (User.UserId() is not int userId) return Unauthorized();
        var group = MyGroups().FirstOrDefault(g => g.Key == dto.Category);
        if (group == null) return BadRequest(new { message = "This setting does not exist." });

        var saved = await db.NotificationPreferences
            .Where(p => p.UserId == userId && p.Category == group.Key).ToListAsync();
        if (saved.Count == 0)
        {
            saved.Add(new NotificationPreference { UserId = userId, Category = group.Key });
            db.NotificationPreferences.Add(saved[0]);
        }
        saved.ForEach(p => p.IsEnabled = dto.IsEnabled);
        await db.SaveChangesAsync();
        return Ok(new { message = $"{group.Label}: {(dto.IsEnabled ? "on" : "off")}." });
    }
}
