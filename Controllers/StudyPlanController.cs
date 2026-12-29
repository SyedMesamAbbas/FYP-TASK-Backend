using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.SqlClient;

namespace HouseofTutorAPI.Controllers;

/// <summary>
/// Smart study plan. The student is always the signed-in one; a tutor sees only students and
/// subjects they teach. Nothing here writes attendance, topics or assessment results.
/// </summary>
[ApiController]
[Route("api/study-plan")]
[Authorize]
[StudyPlanErrors]
public sealed class StudyPlanController : ControllerBase
{
    private readonly HouseofTutorContext db;
    private readonly StudyPlanService plans;

    public StudyPlanController(HouseofTutorContext db, StudyPlanService plans)
    {
        this.db = db;
        this.plans = plans;
    }

    private async Task<IActionResult> ForStudent(Func<int, Task<IActionResult>> action) =>
        await db.StudentIdOf(User.UserId()) is int id ? await action(id)
            : NotFound(new { message = "Student not found." });

    private Task<IActionResult> Run(Func<int, Task<(int Code, string Message)>> action) => ForStudent(async id =>
    {
        var (code, message) = await action(id);
        return StatusCode(code, new { message });
    });

    [Authorize(Roles = "Student"), HttpGet]
    public Task<IActionResult> Get() => ForStudent(async id =>
    {
        await plans.Refresh(id);
        return Ok(await plans.Dashboard(id));
    });

    [Authorize(Roles = "Student"), HttpPost("generate")]
    public Task<IActionResult> Generate() => ForStudent(async id => await plans.Refresh(id)
        ? Ok(await plans.Dashboard(id))
        : Conflict(new { message = "Choose your study time first." }));

    [Authorize(Roles = "Student"), HttpGet("preferences")]
    public Task<IActionResult> Preferences() => ForStudent(async id =>
    {
        var p = await plans.Preferences(id);
        return Ok(new
        {
            configured = p != null,
            dailyMinutes = p?.DailyMinutes ?? 60,
            studyDays = (p?.StudyDays ?? string.Join(',', StudyPlanner.Days)).Split(','),
            preferredTime = p?.PreferredTime,
            weeklyGoalMinutes = p?.WeeklyGoalMinutes ?? 300,
            targetDate = p?.TargetDate,
            remindDaily = p?.RemindDaily ?? true,
            remindWeekly = p?.RemindWeekly ?? true,
            remindAssessments = p?.RemindAssessments ?? true,
            remindRevision = p?.RemindRevision ?? true
        });
    });

    [Authorize(Roles = "Student"), HttpPut("preferences")]
    public Task<IActionResult> SavePreferences(StudyPreferenceInput input) => ForStudent(async id =>
    {
        var days = StudyPlanner.Days.Where(d => input.StudyDays?.Contains(d) == true).ToList();
        var today = PakistanTime.Today();
        string? error =
            input.DailyMinutes is < 20 or > 480 ? "Daily study time must be between 20 minutes and 8 hours."
            : days.Count == 0 || days.Count != input.StudyDays!.Distinct().Count() ? "Choose at least one valid study day."
            : input.WeeklyGoalMinutes < 0 || input.WeeklyGoalMinutes > input.DailyMinutes * days.Count
                ? $"The weekly goal can be at most {input.DailyMinutes * days.Count} minutes with this study time."
            : null;
        if (error == null && input.TargetDate != null && (input.TargetDate <= today || input.TargetDate > today.AddYears(2))
            && input.TargetDate != (await plans.Preferences(id))?.TargetDate)
            error = "The target date must be in the future, within two years.";
        if (error != null) return BadRequest(new { message = error });

        await plans.SavePreferences(id, p =>
        {
            p.DailyMinutes = input.DailyMinutes;
            p.StudyDays = string.Join(',', days);
            p.PreferredTime = input.PreferredTime;
            p.WeeklyGoalMinutes = input.WeeklyGoalMinutes;
            p.TargetDate = input.TargetDate;
            p.RemindDaily = input.RemindDaily;
            p.RemindWeekly = input.RemindWeekly;
            p.RemindAssessments = input.RemindAssessments;
            p.RemindRevision = input.RemindRevision;
        });
        return Ok(new { message = "Your study plan is ready." });
    });

    [Authorize(Roles = "Student"), HttpGet("history")]
    public Task<IActionResult> History(DateOnly? from = null, DateOnly? to = null) => ForStudent(async id =>
    {
        var end = to ?? PakistanTime.Today();
        var start = from ?? end.AddDays(-30);
        return start > end || end.DayNumber - start.DayNumber > 366
            ? BadRequest(new { message = "Choose a range of up to one year." })
            : Ok(await plans.History(id, start, end));
    });

    [Authorize(Roles = "Student"), HttpPut("tasks/{id:int}/status")]
    public Task<IActionResult> SetStatus(int id, StudyStatusInput input) => Run(student =>
        input.Status is "Completed" or "Pending"
            ? plans.SetStatus(student, id, input.Status == "Completed")
            : Task.FromResult((400, "Status must be Completed or Pending.")));

    [Authorize(Roles = "Student"), HttpPost("tasks/{id:int}/reschedule")]
    public Task<IActionResult> Reschedule(int id, StudyDateInput input) => Run(student => plans.Reschedule(student, id, input.Date));

    [Authorize(Roles = "Student"), HttpPost("tasks/accept-suggested")]
    public Task<IActionResult> AcceptSuggested() => Run(plans.AcceptSuggested);

    [Authorize(Roles = "Student"), HttpPost("recommendations/{id:int}/respond")]
    public Task<IActionResult> Respond(int id, StudyAnswerInput input) => Run(student => plans.Respond(student, id, input.Accept));

    // ------------------------------------------------------------------ tutor

    private async Task<IActionResult> ForTutor(int? studentId, Func<int, Task<IActionResult>> action)
    {
        var tutor = await db.ActiveTutor(User.UserId());
        if (tutor == null) return StatusCode(403, new { message = "Only an approved tutor can view this." });
        if (studentId != null && !await plans.Teaches(tutor.TutorId, studentId.Value))
            return StatusCode(403, new { message = "This student is not enrolled with you." });
        return await action(tutor.TutorId);
    }

    [Authorize(Roles = "Tutor"), HttpGet("tutor/students")]
    public Task<IActionResult> TutorStudents() => ForTutor(null, async tutor => Ok(await plans.TutorStudents(tutor)));

    [Authorize(Roles = "Tutor"), HttpGet("tutor/students/{studentId:int}")]
    public Task<IActionResult> TutorStudent(int studentId) =>
        ForTutor(studentId, async tutor => Ok(await plans.Dashboard(studentId, tutor)));

    [Authorize(Roles = "Tutor"), HttpPost("tutor/students/{studentId:int}/recommendations")]
    public Task<IActionResult> Recommend(int studentId, StudyAdviceInput input) => ForTutor(studentId, async tutor =>
    {
        var message = string.IsNullOrWhiteSpace(input.Message) ? null : input.Message.Trim();
        if (input.Kind is not ("Practice" or "Revision" or "PlanChange" or "Feedback"))
            return BadRequest(new { message = "Choose the type of advice." });
        if (message == null && input.Kind is ("PlanChange" or "Feedback"))
            return BadRequest(new { message = "Write a message for the student." });
        if (message?.Length > 1000) return BadRequest(new { message = "Use at most 1000 characters." });
        var (code, text) = await plans.Recommend(tutor, studentId, input.CourseId, input.TopicId, input.Kind, message);
        return StatusCode(code, new { message = text });
    });
}

/// <summary>A clear message when StudyPlan.sql has not been run on the database yet.</summary>
public sealed class StudyPlanErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not SqlException { Number: 208 or 51000 } ex) return;
        context.Result = new ObjectResult(new
        {
            message = ex.Number == 208 ? "The study plan is not set up yet. Run StudyPlan.sql on the database." : ex.Message
        }) { StatusCode = 503 };
    }
}

public sealed class StudyPreferenceInput
{
    public int DailyMinutes { get; set; }
    public List<string>? StudyDays { get; set; }
    public TimeOnly? PreferredTime { get; set; }
    public int WeeklyGoalMinutes { get; set; }
    public DateOnly? TargetDate { get; set; }
    public bool RemindDaily { get; set; } = true;
    public bool RemindWeekly { get; set; } = true;
    public bool RemindAssessments { get; set; } = true;
    public bool RemindRevision { get; set; } = true;
}

public sealed class StudyStatusInput { public string? Status { get; set; } }
public sealed class StudyDateInput { public DateOnly Date { get; set; } }
public sealed class StudyAnswerInput { public bool Accept { get; set; } }

public sealed class StudyAdviceInput
{
    public int CourseId { get; set; }
    public int? TopicId { get; set; }
    public string? Kind { get; set; }
    public string? Message { get; set; }
}
