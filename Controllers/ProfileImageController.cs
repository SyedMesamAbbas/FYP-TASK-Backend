using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HouseofTutorAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Roles = "Student,Tutor")]
    public class ProfileImageController(HouseofTutorContext db, ProtectedFiles tokens, IWebHostEnvironment env)
        : ControllerBase
    {
        [HttpGet("me")]
        public async Task<IActionResult> Mine()
        {
            var user = User.UserId() is int id ? await db.Users.FindAsync(id) : null;
            return user == null
                ? NotFound(new { message = "User not found." })
                : Ok(new { name = user.FullName, url = ProfilePhotos.Link(user.ProfileImage) });
        }

        /// <summary>
        /// Saves or replaces the caller's photo. During signup there is no login yet, so the token
        /// given by register says whose photo it is.
        /// </summary>
        [HttpPost]
        [AllowAnonymous]
        [RequestSizeLimit(ProfilePhotos.MaxBytes + 100_000)]
        public async Task<IActionResult> Upload([FromForm] IFormFile? file, [FromForm] string? locationToken)
        {
            int? userId = string.IsNullOrEmpty(locationToken) ? User.UserId() : tokens.SignupUser(locationToken);
            var user = userId == null ? null : await db.Users.FindAsync(userId.Value);
            if (user == null) return Unauthorized(new { message = "Please sign in to add a photo." });
            if (user.Role is not ("Student" or "Tutor"))
                return StatusCode(403, new { message = "Only students and tutors have a profile photo." });

            if (file == null || file.Length == 0) return BadRequest(new { message = "Choose a photo." });
            if (file.Length > ProfilePhotos.MaxBytes)
                return BadRequest(new { message = "The photo must be 5 MB or smaller." });
            if (ProfilePhotos.Extension(file) is not string extension)
                return BadRequest(new { message = "Only JPG and PNG photos are allowed." });

            var folder = Path.Combine(env.ContentRootPath, "wwwroot", ProfilePhotos.Folder);
            Directory.CreateDirectory(folder);
            var name = Guid.NewGuid().ToString("N") + extension;
            await using (var target = System.IO.File.Create(Path.Combine(folder, name)))
                await file.CopyToAsync(target);

            var old = user.ProfileImage;
            user.ProfileImage = $"/{ProfilePhotos.Folder}/{name}";
            await db.SaveChangesAsync();
            if (old != null)
            {
                var previous = Path.Combine(folder, Path.GetFileName(old));
                if (System.IO.File.Exists(previous)) System.IO.File.Delete(previous);
            }

            return Ok(new { message = "Photo saved.", url = ProfilePhotos.Link(user.ProfileImage) });
        }
    }
}
