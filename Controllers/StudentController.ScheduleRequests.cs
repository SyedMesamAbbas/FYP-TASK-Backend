using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    public partial class StudentController
    {
        [Authorize(Roles = "Student"), HttpGet("schedule-requests")]
        public async Task<IActionResult> ScheduleRequestList()
        {
            var userId = User.UserId();
            var student = await db.Students.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId);
            if (student == null) return NotFound(new { message = "Student not found." });
            return Ok(new { requests = await db.ScheduleRequests("Student", student.StudentId) });
        }
    }
}
