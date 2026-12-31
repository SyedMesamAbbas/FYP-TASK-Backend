using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

public sealed record SubjectExperienceDto(int? Years);

[ApiController]
[Route("api/[controller]")]
[Authorize]
public sealed class SubjectRatingController : ControllerBase
{
    private readonly HouseofTutorContext db;
    public SubjectRatingController(HouseofTutorContext db) => this.db = db;

    /// <summary>What anyone may see about a tutor: verified subjects only.</summary>
    [HttpGet("tutor/{tutorId:int}")]
    public async Task<IActionResult> Tutor(int tutorId)
    {
        if (!await db.Tutors.AnyAsync(t => t.TutorId == tutorId))
            return NotFound(new { message = "Tutor not found." });
        return Ok(await db.SubjectRecords(tutorId, User.IsInRole("Admin")));
    }

    [Authorize(Roles = "Tutor"), HttpGet("mine")]
    public async Task<IActionResult> Mine()
    {
        var userId = User.UserId();
        var tutor = await db.Tutors.AsNoTracking().FirstOrDefaultAsync(t => t.UserId == userId);
        if (tutor == null) return NotFound(new { message = "Tutor not found." });
        return Ok(await db.SubjectRecords(tutor.TutorId, true));
    }

    [Authorize(Roles = "Admin"), HttpGet("tutor/{tutorId:int}/course/{courseId:int}/students")]
    public async Task<IActionResult> Students(int tutorId, int courseId) =>
        Ok(await db.StudentRatings(tutorId, courseId));

    [Authorize(Roles = "Tutor"), HttpPut("experience/{courseId:int}")]
    public async Task<IActionResult> SetExperience(int courseId, SubjectExperienceDto dto)
    {
        if (dto.Years is < 0 or > 60)
            return BadRequest(new { message = "Years of experience must be between 0 and 60." });
        var userId = User.UserId();
        var subject = await db.TutorCourses
            .FirstOrDefaultAsync(c => c.Tutor.UserId == userId && c.CourseId == courseId);
        if (subject == null) return NotFound(new { message = "This is not one of your subjects." });
        subject.ExperienceYears = dto.Years;
        await db.SaveChangesAsync();
        return Ok(new { message = "Experience saved." });
    }
}
