using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HouseofTutorAPI.Controllers;

/// <summary>
/// Public, read-only student verification for organizations. No login is needed.
/// The rules are in Services/StudentVerification.cs and the request limits in Program.cs.
/// </summary>
[Route("api/[controller]")]
[AllowAnonymous]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class VerificationController : ControllerBase
{
    private readonly HouseofTutorContext db;
    private readonly IMemoryCache cache;
    private readonly ILogger<VerificationController> logger;

    public VerificationController(HouseofTutorContext db, IMemoryCache cache, ILogger<VerificationController> logger)
    {
        this.db = db;
        this.cache = cache;
        this.logger = logger;
    }

    [HttpGet("courses")]
    [EnableRateLimiting("verify-courses")]
    public async Task<IActionResult> Courses(CancellationToken ct)
    {
        try
        {
            return Ok(await db.Courses.AsNoTracking()
                .Where(c => c.CourseTitle != null && c.CourseTitle != "")
                .OrderBy(c => c.CourseTitle)
                .Select(c => new { c.CourseId, c.CourseTitle }).ToListAsync(ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The public course list failed.");
            return StatusCode(500, new { message = "Courses cannot be loaded right now. Please try again." });
        }
    }

    // POST, so that the CNIC is never part of a web address or a log. Nothing is saved.
    [HttpPost("student")]
    [EnableRateLimiting("verify-student")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Verify([FromBody] VerificationInput? body, CancellationToken ct)
    {
        var (error, input) = StudentVerification.Read(body);
        if (error != null) return BadRequest(new { message = error });
        try
        {
            var course = await db.Courses.AsNoTracking().Where(c => c.CourseId == input.CourseId)
                .Select(c => c.CourseTitle).FirstOrDefaultAsync(ct);
            if (string.IsNullOrEmpty(course)) return BadRequest(new { message = "Select a course from the list." });

            var result = await db.VerifyStudent(cache, input, course, ct);
            return result == null
                ? StatusCode(429, new { message = "Too many failed attempts for this CNIC. Please try again in an hour." })
                : Ok(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "A public verification failed."); // the typed details are not logged
            return StatusCode(500, new { message = "Verification is not available right now. Please try again." });
        }
    }
}
