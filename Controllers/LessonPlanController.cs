using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.SqlClient;

namespace HouseofTutorAPI.Controllers;

/// <summary>
/// Lesson plans of scheduled classes. The tutor of the class writes them; its student or group only reads.
/// The rules are in Services/LessonPlans.cs. Classes, attendance and fees are never changed here.
/// </summary>
[ApiController]
[Route("api/lesson-plans")]
[Authorize]
[LessonPlanErrors]
public sealed class LessonPlanController : ControllerBase
{
    private readonly HouseofTutorContext db;
    private readonly LessonPlanService lessons;
    private readonly LessonReminders reminders;

    public LessonPlanController(HouseofTutorContext db, LessonPlanService lessons, LessonReminders reminders)
    {
        this.db = db;
        this.lessons = lessons;
        this.reminders = reminders;
    }

    private async Task<IActionResult> ForTutor(Func<int, Task<IActionResult>> action) =>
        await db.ActiveTutor(User.UserId()) is { } tutor ? await action(tutor.TutorId)
            : StatusCode(403, new { message = "Only an approved tutor can plan lessons." });

    private Task<IActionResult> Save(Func<int, Task<LessonResult>> action) => ForTutor(async id =>
    {
        var (code, message, lessonId) = await action(id);
        return StatusCode(code, new { message, lessonId });
    });

    [Authorize(Roles = "Tutor"), HttpGet("tutor")]
    public Task<IActionResult> Tutor() => ForTutor(async id => Ok(await lessons.TutorDashboard(id)));

    [Authorize(Roles = "Tutor"), HttpGet("tutor/classes/{requestId:int}")]
    public Task<IActionResult> Form(int requestId, int? studyGroupId = null) => ForTutor(async id =>
        await lessons.Form(id, requestId, studyGroupId) is { } form ? Ok(form)
            : NotFound(new { message = "This is not one of your scheduled classes." }));

    [Authorize(Roles = "Tutor"), HttpPost("tutor")]
    public Task<IActionResult> Create(LessonPlanInput input) => Save(id => lessons.Create(id, input));

    [Authorize(Roles = "Tutor"), HttpPut("tutor/{lessonId:int}")]
    public Task<IActionResult> Update(int lessonId, LessonPlanInput input) => Save(id => lessons.Update(id, lessonId, input));

    [Authorize(Roles = "Tutor"), HttpPut("tutor/{lessonId:int}/progress")]
    public Task<IActionResult> Progress(int lessonId, LessonProgressInput input) =>
        Save(id => lessons.SaveProgress(id, lessonId, input));

    [Authorize(Roles = "Tutor"), HttpGet("tutor/history")]
    public Task<IActionResult> History(int? studentId = null, int? studyGroupId = null, int? courseId = null) =>
        ForTutor(async id => Ok(await lessons.TutorHistory(id, studentId, studyGroupId, courseId)));

    [Authorize(Roles = "Tutor"), HttpGet("tutor/reminders")]
    public Task<IActionResult> Reminders() => ForTutor(async id => Ok(await reminders.Pending(id)));

    [Authorize(Roles = "Tutor"), HttpPost("tutor/reminders/{requestId:int}/accept")]
    public Task<IActionResult> AcceptReminder(int requestId) => ForTutor(async id =>
        await reminders.Accept(id, requestId)
            ? Ok(new { message = "Reminder accepted. It will not be shown again for this class." })
            : NotFound(new { message = "No reminder found for this class." }));

    [Authorize(Roles = "Student"), HttpGet("student")]
    public async Task<IActionResult> Student() => await db.StudentIdOf(User.UserId()) is int id
        ? Ok(await lessons.StudentDashboard(id)) : NotFound(new { message = "Student not found." });

    [Authorize(Roles = "Tutor,Student"), HttpGet("{lessonId:int}")]
    public async Task<IActionResult> Details(int lessonId)
    {
        var tutorId = User.IsInRole("Tutor") ? (await db.ActiveTutor(User.UserId()))?.TutorId : null;
        var studentId = User.IsInRole("Student") ? await db.StudentIdOf(User.UserId()) : null;
        return (tutorId ?? studentId) != null && await lessons.Details(lessonId, tutorId, studentId) is { } lesson
            ? Ok(lesson) : NotFound(new { message = "Lesson plan not found." });
    }
}

public sealed class LessonPlanErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not SqlException { Number: 208 or 51000 } ex) return;
        context.Result = new ObjectResult(new
        {
            message = ex.Number == 208 ? "Lesson planning is not set up yet. Run LessonPlans.sql on the database." : ex.Message
        }) { StatusCode = 503 };
    }
}
