using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>
/// Student and tutor performance reports built from the existing database
/// tables. No performance table or migration is required.
/// </summary>
[ApiController]
[Route("api/performance")]
public sealed class PerformanceController : ControllerBase
{
    private readonly HouseofTutorContext db;
    private readonly PerformanceReportService performance;

    public PerformanceController(HouseofTutorContext db, PerformanceReportService performance)
    {
        this.db = db;
        this.performance = performance;
    }

    /// <summary>The signed-in student's own performance report.</summary>
    [HttpGet("mine")]
    [Authorize(Roles = "Student")]
    public async Task<IActionResult> Mine(CancellationToken cancellationToken)
    {
        var userId = User.UserId();
        if (userId == null) return Unauthorized(new { message = "Invalid login session." });

        var studentId = await db.Students.AsNoTracking()
            .Where(s => s.UserId == userId)
            .Select(s => (int?)s.StudentId)
            .FirstOrDefaultAsync(cancellationToken);
        if (studentId == null) return NotFound(new { message = "Student not found." });

        var report = await performance.BuildReport(studentId.Value, null, cancellationToken);
        return report == null ? NotFound(new { message = "Student not found." }) : Ok(report);
    }

    /// <summary>Students available to the signed-in tutor.</summary>
    [HttpGet("students")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> Students(CancellationToken cancellationToken)
    {
        var tutor = await CurrentTutor(cancellationToken);
        if (tutor == null) return NotFound(new { message = "Tutor not found." });

        return Ok(await performance.GetStudents(tutor.TutorId, cancellationToken));
    }

    /// <summary>A performance report for one of the tutor's students.</summary>
    [HttpGet("students/{studentId:int}")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> StudentReport(
        int studentId,
        CancellationToken cancellationToken)
    {
        var tutor = await CurrentTutor(cancellationToken);
        if (tutor == null) return NotFound(new { message = "Tutor not found." });
        if (!await performance.CanAccessStudent(tutor.TutorId, studentId, cancellationToken))
            return NotFound(new { message = "Student not found for this tutor." });

        var report = await performance.BuildReport(studentId, tutor.TutorId, cancellationToken);
        return report == null ? NotFound(new { message = "Student not found." }) : Ok(report);
    }

    // ---- Performance insights and early warnings (read-only, see Services/PerformanceInsights.cs)

    private ObjectResult Denied(string message) => StatusCode(403, new { message });

    /// <summary>Trend, risk level, reasons and advice for the signed-in student.</summary>
    [HttpGet("mine/insights")]
    [Authorize(Roles = "Student")]
    public async Task<IActionResult> MyInsights(CancellationToken cancellationToken)
    {
        var studentId = await db.StudentIdOf(User.UserId());
        return studentId == null
            ? NotFound(new { message = "Student not found." })
            : Ok(ForFamily((await db.Insights(new[] { studentId.Value }, null, cancellationToken)).First()));
    }

    /// <summary>The same view for a parent's linked child.</summary>
    [HttpGet("children/{studentId:int}/insights")]
    [Authorize(Roles = "Parent")]
    public async Task<IActionResult> ChildInsights(int studentId, CancellationToken cancellationToken)
    {
        if (!(await db.ChildIds(User.UserId() ?? 0)).Contains(studentId))
            return Denied("This student does not belong to you.");
        return Ok(ForFamily((await db.Insights(new[] { studentId }, null, cancellationToken)).First()));
    }

    /// <summary>One of the tutor's students, from the tutor's own subjects, assessments and classes.</summary>
    [HttpGet("students/{studentId:int}/insights")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> StudentInsights(int studentId, CancellationToken cancellationToken)
    {
        var tutor = await db.ActiveTutor(User.UserId());
        if (tutor == null || !await performance.CanAccessStudent(tutor.TutorId, studentId, cancellationToken))
            return Denied("This student is not enrolled with you.");
        return Ok((await db.Insights(new[] { studentId }, tutor.TutorId, cancellationToken)).First());
    }

    /// <summary>All the tutor's students, one row per subject, highest risk first.</summary>
    [HttpGet("warnings")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> Warnings(CancellationToken cancellationToken)
    {
        var tutor = await db.ActiveTutor(User.UserId());
        if (tutor == null) return Denied("Only an approved tutor can view this.");
        var students = await db.Insights(null, tutor.TutorId, cancellationToken);
        return Ok(new
        {
            totalStudents = students.Count,
            highRisk = students.Count(s => s.Risk == PerformanceInsights.High),
            moderateRisk = students.Count(s => s.Risk == PerformanceInsights.Moderate),
            items = students.SelectMany(s => s.Subjects.Select(x => (Student: s, Subject: x)))
                .OrderBy(x => PerformanceInsights.Rank(x.Subject.Risk)).ThenByDescending(x => x.Subject.Points)
                .ThenBy(x => x.Student.StudentName).ThenBy(x => x.Subject.CourseTitle)
                .Select(x => new
                {
                    x.Student.StudentId, x.Student.StudentName, x.Subject.CourseId, x.Subject.CourseTitle,
                    x.Subject.Risk, x.Subject.Trend, x.Subject.Results, x.Subject.LastResultsAverage,
                    x.Subject.AttendancePercentage, x.Subject.AttendanceRecords, x.Subject.Reasons, x.Subject.Note,
                    x.Subject.Actions,
                    weakTopics = x.Subject.Topics.Where(PerformanceInsights.NeedsWork)
                        .Select(t => new { t.TopicId, t.TopicName, t.Status, t.Latest })
                })
        });
    }

    /// <summary>The advice written for tutors is not sent to students and parents.</summary>
    private static StudentInsight ForFamily(StudentInsight insight) => insight with
    {
        Subjects = insight.Subjects.Select(s => s with { Actions = new List<string>() }).ToList()
    };

    private async Task<Tutor?> CurrentTutor(CancellationToken cancellationToken)
    {
        var userId = User.UserId();
        if (userId == null) return null;
        return await db.Tutors.AsNoTracking()
            .FirstOrDefaultAsync(t => t.UserId == userId, cancellationToken);
    }

    public class PerformanceReportDto
    {
        public int StudentId { get; set; }
        public string StudentName { get; set; } = "Student";
        public double AttendancePercentage { get; set; }
        public int AttendanceRecords { get; set; }
        public double? AverageMarks { get; set; }
        public int GradedCourses { get; set; }
        public int TotalClasses { get; set; }
        public int CompletedClasses { get; set; }
        public List<PerformanceCourseDto> Courses { get; set; } = new();
        public List<PerformanceMarkDto> Marks { get; set; } = new();
        public List<PerformanceAttendanceDto> Attendance { get; set; } = new();
        public List<PerformanceNoteDto> Notes { get; set; } = new();
    }

    public class PerformanceCourseDto
    {
        public int CourseId { get; set; }
        public string CourseTitle { get; set; } = "Untitled course";
        public string? Grade { get; set; }
        public double? GradePercentage { get; set; }
        public int TotalClasses { get; set; }
        public int CompletedClasses { get; set; }
        public int RemainingClasses { get; set; }
        public double CompletionPercentage { get; set; }
        public int AttendanceRecords { get; set; }
        public double AttendancePercentage { get; set; }
    }

    public class PerformanceMarkDto
    {
        public int CourseId { get; set; }
        public string Title { get; set; } = string.Empty;
        public string AssessmentType { get; set; } = "Course grade";
        public double? MarksObtained { get; set; }
        public int TotalMarks { get; set; } = 100;
        public DateTime? AssessmentDate { get; set; }
        public string? Grade { get; set; }
    }

    public class PerformanceAttendanceDto
    {
        public int CourseId { get; set; }
        public string CourseTitle { get; set; } = string.Empty;
        public string AttendanceStatus { get; set; } = string.Empty;
        public DateTime? MarkedAt { get; set; }
        public DateTime? ClassDate { get; set; }
        public string ClassType { get; set; } = string.Empty;
        public string? Remarks { get; set; }
    }

    public class PerformanceNoteDto
    {
        public int CourseId { get; set; }
        public string CourseTitle { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
        public DateTime? CreatedAt { get; set; }
        public string? TutorName { get; set; }
        public int? Rating { get; set; }
    }

    public sealed class PerformanceStudentDto
    {
        public int StudentId { get; set; }
        public string Name { get; set; } = "Student";
    }

}
