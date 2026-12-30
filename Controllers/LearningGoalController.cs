using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.SqlClient;

namespace HouseofTutorAPI.Controllers;

/// <summary>
/// The signed-in student's learning goals and badges. The student always comes from the token,
/// and another student's goal is reported as not found.
/// </summary>
[ApiController]
[Route("api/learning-goals")]
[Authorize(Roles = "Student")]
[LearningGoalErrors]
public sealed class LearningGoalController : ControllerBase
{
    private readonly HouseofTutorContext db;
    private readonly LearningGoalService goals;

    public LearningGoalController(HouseofTutorContext db, LearningGoalService goals)
    {
        this.db = db;
        this.goals = goals;
    }

    private async Task<IActionResult> ForStudent(Func<int, Task<IActionResult>> action) =>
        await db.StudentIdOf(User.UserId()) is int id ? await action(id)
            : NotFound(new { message = "Student not found." });

    private IActionResult Missing() => NotFound(new { message = "Goal not found." });

    [HttpGet]
    public Task<IActionResult> List() => ForStudent(async id => Ok(await goals.Dashboard(id)));

    [HttpGet("courses")]
    public Task<IActionResult> Courses() => ForStudent(async id =>
    {
        var titles = await db.CourseTitles(await goals.EnrolledCourses(id));
        return Ok(titles.Select(c => new { courseId = c.Key, courseTitle = c.Value }).OrderBy(c => c.courseTitle));
    });

    [HttpGet("{goalId:int}")]
    public Task<IActionResult> Get(int goalId) => ForStudent(async id =>
        await goals.Get(id, goalId) is { } goal ? Ok(goal) : Missing());

    [HttpPost]
    public Task<IActionResult> Create(LearningGoalInput input) => Save(null, input);

    [HttpPut("{goalId:int}")]
    public Task<IActionResult> Update(int goalId, LearningGoalInput input) => Save(goalId, input);

    private Task<IActionResult> Save(int? goalId, LearningGoalInput input) => ForStudent(async id =>
    {
        var (code, message, saved) = await goals.Save(id, goalId, input);
        return StatusCode(code, new { message, goalId = saved });
    });

    [HttpPut("{goalId:int}/progress")]
    public Task<IActionResult> Progress(int goalId, GoalProgressInput input) => ForStudent(async id =>
    {
        var (code, message) = await goals.SetProgress(id, goalId, input.Value);
        return StatusCode(code, new { message });
    });

    [HttpDelete("{goalId:int}")]
    public Task<IActionResult> Delete(int goalId) => ForStudent(async id =>
        await goals.Delete(id, goalId) ? Ok(new { message = "Goal deleted." }) : Missing());
}

/// <summary>A clear message when LearningGoals.sql has not been run on the database yet.</summary>
public sealed class LearningGoalErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not SqlException { Number: 208 or 51000 } ex) return;
        context.Result = new ObjectResult(new
        {
            message = ex.Number == 208 ? "Learning goals are not set up yet. Run LearningGoals.sql on the database." : ex.Message
        }) { StatusCode = 503 };
    }
}
