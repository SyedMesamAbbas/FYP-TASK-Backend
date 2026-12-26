using System.Data;
using System.Globalization;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>Admin's view of all attendance: list, rejections, corrections, summary and export.</summary>
[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/[controller]")]
public sealed class AdminAttendanceController(HouseofTutorContext db, NotificationService notifications)
    : ControllerBase
{
    private sealed class Row
    {
        public string Kind { get; init; } = "";
        public int AttendanceId { get; init; }
        public DateOnly ClassDate { get; init; }
        public TimeOnly StartTime { get; init; }
        public TimeOnly EndTime { get; init; }
        public int StudentId { get; init; }
        public int TutorId { get; init; }
        public int CourseId { get; init; }
        public string TutorStatus { get; init; } = "Present";
        public string StudentStatus { get; init; } = "Present";
        public string VerificationStatus { get; set; } = "Pending";
        public string? RejectionReason { get; init; }
        public string? AdminNote { get; init; }
        public bool AdminDecided { get; init; }
        public string StudentName { get; set; } = "Student";
        public string TutorName { get; set; } = "Tutor";
        public string CourseTitle { get; set; } = "Course";

        public bool Present => TutorStatus == "Present" && AttendanceRules.Attended(StudentStatus);
        public bool NeedsDecision => VerificationStatus == "Rejected" && !AdminDecided;
    }

    public sealed class Filter
    {
        public DateOnly? From { get; set; }
        public DateOnly? To { get; set; }
        public int? TutorId { get; set; }
        public int? StudentId { get; set; }
        public int? CourseId { get; set; }
        /// <summary>present | studentAbsent | tutorAbsent | pending | rejected | accepted</summary>
        public string? Status { get; set; }
    }

    /// <summary>Records matching the filter, with totals per day, week or month.</summary>
    [HttpGet("records")]
    public async Task<IActionResult> Records([FromQuery] Filter filter, string groupBy = "day")
    {
        if (filter.From > filter.To) return BadRequest(new { message = "The start date must be on or before the end date." });
        groupBy = groupBy.ToLowerInvariant();
        if (groupBy is not ("day" or "week" or "month"))
            return BadRequest(new { message = "Group by day, week or month." });
        await AcceptUnanswered();

        var rows = await Load(filter);
        return Ok(new
        {
            totals = Totals(rows),
            groups = rows.GroupBy(r => Period(r.ClassDate, groupBy))
                .OrderByDescending(g => g.Key)
                .Select(g => new
                {
                    start = g.Key,
                    label = groupBy switch
                    {
                        "month" => g.Key.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
                        "week" => $"{g.Key:dd MMM} - {g.Key.AddDays(6):dd MMM yyyy}",
                        _ => g.Key.ToString("ddd, dd MMM yyyy", CultureInfo.InvariantCulture)
                    },
                    totals = Totals(g.ToList()),
                    records = g.OrderByDescending(r => r.ClassDate).ThenByDescending(r => r.StartTime)
                })
        });
    }

    /// <summary>Tutors, students and courses that have attendance, for the filters.</summary>
    [HttpGet("options")]
    public async Task<IActionResult> Options()
    {
        var rows = await Load(new Filter());
        return Ok(new
        {
            tutors = rows.GroupBy(r => r.TutorId).Select(g => new { id = g.Key, name = g.First().TutorName }).OrderBy(x => x.name),
            students = rows.GroupBy(r => r.StudentId).Select(g => new { id = g.Key, name = g.First().StudentName }).OrderBy(x => x.name),
            courses = rows.GroupBy(r => r.CourseId).Select(g => new { id = g.Key, name = g.First().CourseTitle }).OrderBy(x => x.name)
        });
    }

    /// <summary>Attendance and make-ups still owed, per tutor and per student.</summary>
    [HttpGet("summary")]
    public async Task<IActionResult> Summary([FromQuery] Filter filter)
    {
        await AcceptUnanswered();
        var rows = await Load(filter);
        var owed = await MakeupsOwed(rows);
        return Ok(new
        {
            tutors = PerPerson(rows, owed, tutors: true),
            students = PerPerson(rows, owed, tutors: false)
        });
    }

    [HttpGet("report")]
    public async Task<IActionResult> Report([FromQuery] Filter filter, string format = "pdf")
    {
        format = format.ToLowerInvariant();
        if (format is not ("pdf" or "xlsx")) return BadRequest(new { message = "Format must be pdf or xlsx." });
        await AcceptUnanswered();

        var rows = await Load(filter);
        var owed = await MakeupsOwed(rows);
        var totals = Totals(rows);
        var report = new FinancialReport("House of Tutor - Attendance Report",
            new()
            {
                ("Period", $"{filter.From?.ToString("yyyy-MM-dd") ?? "Beginning"} to {filter.To?.ToString("yyyy-MM-dd") ?? "Today"}"),
                ("Generated (PKT)", PakistanTime.Now().ToString("yyyy-MM-dd HH:mm")),
                ("Records", totals.Total),
                ("Both present", totals.Present),
                ("Student absent", totals.StudentAbsent),
                ("Tutor absent", totals.TutorAbsent),
                ("Waiting for student", totals.Pending),
                ("Rejected, not settled", totals.ToSettle)
            },
            new()
            {
                Table("Tutors", "Tutor", PerPerson(rows, owed, tutors: true)),
                Table("Students", "Student", PerPerson(rows, owed, tutors: false)),
                new("Records", new[] { "Date", "Tutor", "Student", "Course", "Tutor", "Student", "Answer" },
                    rows.OrderBy(r => r.ClassDate).ThenBy(r => r.StartTime)
                        .Select(r => new object?[] { r.ClassDate, r.TutorName, r.StudentName, r.CourseTitle,
                            r.TutorStatus, r.StudentStatus, r.VerificationStatus }).ToList())
            });

        var name = $"attendance-{PakistanTime.Today():yyyyMMdd}.{format}";
        return format == "pdf"
            ? File(ReportExporter.Pdf(report), ReportExporter.PdfType, name)
            : File(ReportExporter.Xlsx(report), ReportExporter.XlsxType, name);
    }

    /// <summary>Settles a rejected (or unanswered) record. The decision is final.</summary>
    [HttpPut("decide/{kind}/{attendanceId:int}")]
    public Task<IActionResult> Decide(string kind, int attendanceId, [FromBody] AdminDecisionDto dto) =>
        Change(kind, attendanceId, dto?.Note, accept: dto?.Accept ?? false, tutorStatus: null, studentStatus: null);

    /// <summary>Corrects who was present. The corrected record counts as accepted.</summary>
    [HttpPut("correct/{kind}/{attendanceId:int}")]
    public Task<IActionResult> Correct(string kind, int attendanceId, [FromBody] AdminCorrectionDto dto)
    {
        var tutorStatus = dto?.TutorStatus is "Present" or "Absent" ? dto.TutorStatus : null;
        var studentStatus = AttendanceRules.NormalizeStatus(dto?.StudentStatus);
        if (tutorStatus == null || studentStatus == null)
            return Task.FromResult<IActionResult>(BadRequest(new { message = "Choose the attendance of the tutor and the student." }));
        return Change(kind, attendanceId, dto!.Note, accept: true, tutorStatus, studentStatus);
    }

    private async Task<IActionResult> Change(string kind, int id, string? note, bool accept,
        string? tutorStatus, string? studentStatus)
    {
        note = note?.Trim();
        if ((note?.Length ?? 0) < AttendanceRules.RejectionReasonMinLength || note!.Length > 500)
            return BadRequest(new { message = "Write a note of 5 to 500 characters saying why." });
        if (User.UserId() is not int adminId) return Unauthorized();

        var verification = accept ? "Accepted" : "Rejected";
        var now = DateTime.UtcNow;
        int tutorId, studentId;
        DateOnly classDate;

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            switch (kind.ToLowerInvariant())
            {
                case "individual":
                    var one = await db.IndividualClassAttendances.FirstOrDefaultAsync(a => a.IndividualAttendanceId == id);
                    if (one == null) return NotFound(new { message = "Attendance record not found." });
                    (one.VerificationStatus, one.VerifiedDate) = (verification, now);
                    (one.AdminUserId, one.AdminNote, one.AdminDate) = (adminId, note, now);
                    if (studentStatus != null) (one.AttendanceStatus, one.TutorStatus) = (studentStatus, tutorStatus!);
                    (tutorId, studentId, classDate) = (one.TutorId, one.StudentId, one.ClassDate);
                    await db.SaveChangesAsync();
                    await db.RecalculateEnrolment(one.RequestId, includeFinalized: true);
                    break;

                case "group":
                    var row = await db.GroupClassAttendances.Include(a => a.GroupClass)
                        .FirstOrDefaultAsync(a => a.AttendanceId == id);
                    if (row == null) return NotFound(new { message = "Attendance record not found." });
                    (row.VerificationStatus, row.VerifiedDate) = (verification, now);
                    (row.AdminUserId, row.AdminNote, row.AdminDate) = (adminId, note, now);
                    // The tutor's attendance belongs to the whole class.
                    if (studentStatus != null)
                        (row.AttendanceStatus, row.GroupClass.TutorStatus) = (studentStatus, tutorStatus!);
                    (tutorId, studentId, classDate) = (row.GroupClass.TutorId, row.StudentId, row.GroupClass.ClassDate);
                    await db.SaveChangesAsync();
                    await db.ReleaseUnneededMakeups(row.GroupClass.CourseId, new[] { row.StudentId });
                    await db.RecalculateGroup(row.GroupClass.StudyGroupId, includeFinalized: true);
                    break;

                case "makeup":
                    var makeup = await db.MakeupClassStudents.Include(s => s.MakeupClass)
                        .FirstOrDefaultAsync(s => s.MakeupStudentId == id && s.AttendanceStatus != null);
                    if (makeup == null) return NotFound(new { message = "Attendance record not found." });
                    (makeup.VerificationStatus, makeup.VerifiedDate) = (verification, now);
                    (makeup.AdminUserId, makeup.AdminNote, makeup.AdminDate) = (adminId, note, now);
                    if (studentStatus != null)
                        (makeup.AttendanceStatus, makeup.MakeupClass.TutorStatus) = (studentStatus, tutorStatus!);
                    (tutorId, studentId, classDate) =
                        (makeup.MakeupClass.TutorId, makeup.StudentId, makeup.MakeupClass.ClassDate);
                    await db.SaveChangesAsync();
                    await db.RecalculateGroup(makeup.MakeupClass.StudyGroupId, includeFinalized: true);
                    break;

                default:
                    return BadRequest(new { message = "Attendance kind must be 'group', 'individual' or 'makeup'." });
            }
            await transaction.CommitAsync();
        }
        catch (BillingException ex)
        {
            return Conflict(new { message = ex.Message });
        }

        var users = new[]
        {
            await db.Students.Where(s => s.StudentId == studentId).Select(s => s.UserId).FirstOrDefaultAsync(),
            await db.Tutors.Where(t => t.TutorId == tutorId).Select(t => t.UserId).FirstOrDefaultAsync()
        };
        foreach (var userId in users.Where(u => u != null).Select(u => u!.Value))
            await notifications.TryCreateAsync(userId, accept ? "AttendanceAccepted" : "AttendanceRejected",
                "Admin decided an attendance record",
                $"Admin {(studentStatus != null ? "corrected" : accept ? "accepted" : "rejected")} " +
                $"the attendance of {classDate:dd MMM yyyy}. Note: {note}",
                $"attendance:admin:{kind}:{id}:{userId}:{now:yyyyMMddHHmmssfff}");

        return Ok(new { message = "Saved." });
    }

    private async Task AcceptUnanswered()
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await db.AutoAccept();
        await transaction.CommitAsync();
    }

    private async Task<List<Row>> Load(Filter f)
    {
        var rows = await (
            from a in db.IndividualClassAttendances.AsNoTracking()
            where (f.From == null || a.ClassDate >= f.From) && (f.To == null || a.ClassDate <= f.To)
                  && (f.TutorId == null || a.TutorId == f.TutorId)
                  && (f.StudentId == null || a.StudentId == f.StudentId)
                  && (f.CourseId == null || a.CourseId == f.CourseId)
            select new Row
            {
                Kind = "individual", AttendanceId = a.IndividualAttendanceId, ClassDate = a.ClassDate,
                StartTime = a.StartTime, EndTime = a.EndTime, StudentId = a.StudentId, TutorId = a.TutorId,
                CourseId = a.CourseId, TutorStatus = a.TutorStatus, StudentStatus = a.AttendanceStatus,
                VerificationStatus = a.VerificationStatus ?? "Pending", RejectionReason = a.RejectionReason,
                AdminNote = a.AdminNote, AdminDecided = a.AdminDate != null
            }).ToListAsync();

        rows.AddRange(await (
            from a in db.GroupClassAttendances.AsNoTracking()
            join c in db.GroupClasses on a.GroupClassId equals c.GroupClassId
            where c.Status == "Completed"
                  && (f.From == null || c.ClassDate >= f.From) && (f.To == null || c.ClassDate <= f.To)
                  && (f.TutorId == null || c.TutorId == f.TutorId)
                  && (f.StudentId == null || a.StudentId == f.StudentId)
                  && (f.CourseId == null || c.CourseId == f.CourseId)
            select new Row
            {
                Kind = "group", AttendanceId = a.AttendanceId, ClassDate = c.ClassDate,
                StartTime = c.StartTime, EndTime = c.EndTime, StudentId = a.StudentId, TutorId = c.TutorId,
                CourseId = c.CourseId, TutorStatus = c.TutorStatus, StudentStatus = a.AttendanceStatus,
                VerificationStatus = a.VerificationStatus ?? "Pending", RejectionReason = a.RejectionReason,
                AdminNote = a.AdminNote, AdminDecided = a.AdminDate != null
            }).ToListAsync());

        rows.AddRange(await (
            from s in db.MakeupClassStudents.AsNoTracking()
            join m in db.MakeupClasses on s.MakeupClassId equals m.MakeupClassId
            where m.Status == "Completed" && s.AttendanceStatus != null
                  && (f.From == null || m.ClassDate >= f.From) && (f.To == null || m.ClassDate <= f.To)
                  && (f.TutorId == null || m.TutorId == f.TutorId)
                  && (f.StudentId == null || s.StudentId == f.StudentId)
                  && (f.CourseId == null || m.CourseId == f.CourseId)
            select new Row
            {
                Kind = "makeup", AttendanceId = s.MakeupStudentId, ClassDate = m.ClassDate,
                StartTime = m.StartTime, EndTime = m.EndTime, StudentId = s.StudentId, TutorId = m.TutorId,
                CourseId = m.CourseId, TutorStatus = m.TutorStatus, StudentStatus = s.AttendanceStatus!,
                VerificationStatus = s.VerificationStatus ?? "Accepted", RejectionReason = s.RejectionReason,
                AdminNote = s.AdminNote, AdminDecided = s.AdminDate != null
            }).ToListAsync());

        rows = (f.Status ?? "").ToLowerInvariant() switch
        {
            "present" => rows.Where(r => r.Present).ToList(),
            "studentabsent" => rows.Where(r => !AttendanceRules.Attended(r.StudentStatus)).ToList(),
            "tutorabsent" => rows.Where(r => r.TutorStatus == "Absent").ToList(),
            "pending" => rows.Where(r => r.VerificationStatus == "Pending").ToList(),
            "rejected" => rows.Where(r => r.VerificationStatus == "Rejected").ToList(),
            "accepted" => rows.Where(r => r.VerificationStatus == "Accepted").ToList(),
            _ => rows
        };

        var students = await db.StudentNames(rows.Select(r => r.StudentId));
        var tutorIds = rows.Select(r => r.TutorId).Distinct().ToList();
        var tutors = await (from t in db.Tutors
                            join u in db.Users on t.UserId equals (int?)u.UserId
                            where tutorIds.Contains(t.TutorId)
                            select new { t.TutorId, u.FullName })
            .ToDictionaryAsync(x => x.TutorId, x => x.FullName ?? "Tutor");
        var courseIds = rows.Select(r => r.CourseId).Distinct().ToList();
        var courses = await db.Courses.Where(c => courseIds.Contains(c.CourseId))
            .ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle ?? "Course");
        foreach (var r in rows)
        {
            r.StudentName = students.GetValueOrDefault(r.StudentId, "Student");
            r.TutorName = tutors.GetValueOrDefault(r.TutorId, "Tutor");
            r.CourseTitle = courses.GetValueOrDefault(r.CourseId, "Course");
        }
        return rows;
    }

    public sealed record Counts(int Total, int Present, int StudentAbsent, int TutorAbsent, int Pending, int ToSettle);

    private static Counts Totals(IReadOnlyCollection<Row> rows) => new(
        rows.Count,
        rows.Count(r => r.Present),
        rows.Count(r => !AttendanceRules.Attended(r.StudentStatus)),
        rows.Count(r => r.TutorStatus == "Absent"),
        rows.Count(r => r.VerificationStatus == "Pending"),
        rows.Count(r => r.NeedsDecision));

    public sealed record PersonSummary(int Id, string Name, int Classes, int Absent, double AttendancePercentage,
        int MakeupsOwed);

    /// <summary>A tutor's own absences for tutors, a student's own for students.</summary>
    private static List<PersonSummary> PerPerson(IReadOnlyCollection<Row> rows,
        List<(int TutorId, int StudentId)> owed, bool tutors) =>
        rows.GroupBy(r => tutors ? r.TutorId : r.StudentId)
            .Select(g =>
            {
                // A tutor holds a group class once, however many students it has.
                var classes = tutors ? g.GroupBy(r => (r.ClassDate, r.StartTime)).Select(c => c.First()).ToList() : g.ToList();
                int absent = classes.Count(r => tutors ? r.TutorStatus == "Absent" : !AttendanceRules.Attended(r.StudentStatus));
                return new PersonSummary(g.Key, tutors ? g.First().TutorName : g.First().StudentName,
                    classes.Count, absent, AttendanceReports.Percent(classes.Count - absent, classes.Count),
                    owed.Count(o => (tutors ? o.TutorId : o.StudentId) == g.Key));
            })
            .OrderByDescending(p => p.Absent).ThenBy(p => p.Name).ToList();

    /// <summary>One entry per missed one-to-one class or missed group topic not yet made up.</summary>
    private async Task<List<(int TutorId, int StudentId)>> MakeupsOwed(IReadOnlyCollection<Row> rows)
    {
        var missedIds = rows.Where(r => r.Kind == "individual" && !r.Present).Select(r => r.AttendanceId).ToList();
        var owed = (await db.IndividualClassAttendances.AsNoTracking()
                .Where(a => missedIds.Contains(a.IndividualAttendanceId)
                            && !db.Requests.Any(r => r.MakeupForRequestId == a.RequestId
                                && (r.Status == "RequestedByTutor" || r.Status == "Accepted" || r.Status == "Complete")))
                .Select(a => new { a.TutorId, a.StudentId }).ToListAsync())
            .Select(a => (a.TutorId, a.StudentId)).ToList();

        foreach (var course in rows.Where(r => r.Kind != "individual").GroupBy(r => r.CourseId))
        {
            var missed = (await db.MissedTopics(course.Key, course.Select(r => r.StudentId).Distinct().ToList()))
                .Where(m => m.IsOutstanding).ToList();
            var groupIds = missed.Select(m => m.StudyGroupId).Distinct().ToList();
            var groupTutors = await db.StudyGroups.Where(g => groupIds.Contains(g.StudyGroupId) && g.TutorId != null)
                .ToDictionaryAsync(g => g.StudyGroupId, g => g.TutorId!.Value);
            owed.AddRange(missed.Where(m => groupTutors.ContainsKey(m.StudyGroupId))
                .Select(m => (groupTutors[m.StudyGroupId], m.StudentId)));
        }
        return owed;
    }

    private static DateOnly Period(DateOnly date, string groupBy) =>
        EarningsCalculator.BucketStart(date, groupBy == "week" ? "weekly" : groupBy == "month" ? "monthly" : "daily");

    private static ReportTable Table(string name, string person, List<PersonSummary> people) =>
        new(name, new[] { person, "Classes", "Absent", "Attendance %", "Make-ups owed" },
            people.Select(p => new object?[] { p.Name, p.Classes, p.Absent, p.AttendancePercentage, p.MakeupsOwed })
                .ToList());
}

public sealed class AdminDecisionDto
{
    public bool Accept { get; set; }
    public string? Note { get; set; }
}

public sealed class AdminCorrectionDto
{
    public string? TutorStatus { get; set; }
    public string? StudentStatus { get; set; }
    public string? Note { get; set; }
}
