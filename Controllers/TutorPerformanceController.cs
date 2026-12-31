using System.Data;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>
/// Arrival and end of classes, students' no-show and late reports, the tutor's own record and the
/// fee choice for late classes. The Admin's part is in AdminController.Performance.cs.
/// </summary>
[ApiController]
[Authorize]
[Route("api/[controller]")]
public sealed class TutorPerformanceController(HouseofTutorContext db, ILogger<TutorPerformanceController> logger)
    : ControllerBase
{
    // ------------------------------------------------------------ Tutor: arrive and end

    [Authorize(Roles = "Tutor"), HttpGet("tutor/today")]
    public async Task<IActionResult> Today()
    {
        if (await OwnTutor() is not Tutor tutor) return NotTutor();
        var now = PakistanTime.Now();
        var today = DateOnly.FromDateTime(now);

        var sessions = await db.BookedSessions(tutor.TutorId, today, today);
        var timings = await db.ClassSessionTimings.AsNoTracking()
            .Where(t => t.TutorId == tutor.TutorId && t.ClassDate == today).ToListAsync();
        var names = await db.StudentNames(sessions.SelectMany(s => s.StudentIds));
        var courses = await CourseTitles(sessions.Select(s => s.CourseId));

        return Ok(sessions.Select(s =>
        {
            var timing = timings.FirstOrDefault(t => t.StartTime == s.Start);
            return new
            {
                classDate = s.ClassDate,
                startTime = s.Start,
                endTime = s.End,
                s.Kind,
                courseTitle = courses.GetValueOrDefault(s.CourseId, "Course"),
                students = s.StudentIds.Select(id => names.GetValueOrDefault(id, "Student")).OrderBy(n => n),
                arrivedAt = timing?.ArrivedAt,
                endedAt = timing?.EndedAt,
                canArrive = timing?.ArrivedAt == null && CanArrive(s, now),
                canEnd = timing?.ArrivedAt != null && timing.EndedAt == null
            };
        }));
    }

    [Authorize(Roles = "Tutor"), HttpPost("tutor/arrive")]
    public Task<IActionResult> Arrive([FromBody] SessionDto dto) => Save(async () =>
    {
        if (await OwnTutor() is not Tutor tutor) return NotTutor();
        var now = PakistanTime.Now();
        var today = DateOnly.FromDateTime(now);
        var session = (await db.BookedSessions(tutor.TutorId, today, today)).FirstOrDefault(s => s.Start == dto.StartTime);
        if (session == null) return NotFound(new { message = "No class of yours starts at this time today." });

        var timing = await Timing(session);
        // A second tap keeps the first time.
        if (timing.ArrivedAt != null) return Ok(new { message = "Your arrival was already recorded.", arrivedAt = timing.ArrivedAt });
        if (!CanArrive(session, now))
            return BadRequest(new
            {
                message = $"Arrival can be marked from {TutorPerformance.ArriveEarlyMinutes} minutes before the class until it ends."
            });
        timing.ArrivedAt = now;

        var settings = await db.PerformanceSettings();
        var late = (int)(now - TutorPerformance.At(today, session.Start)).TotalMinutes;
        var isLate = late > settings.GraceMinutes;
        var incidents = await db.TutorIncidents
            .Where(i => i.TutorId == tutor.TutorId && i.ClassDate == today && i.StartTime == session.Start).ToListAsync();
        // A student already said the tutor did not come: the Admin has to decide.
        foreach (var report in incidents.Where(i => i.IncidentType == TutorPerformance.Absent
                                                    && i.Status == TutorPerformance.Reported))
        {
            report.Status = TutorPerformance.Disputed;
            await TellAdmins(report);
        }
        if (isLate && incidents.All(i => i.IncidentType != TutorPerformance.Late))
            db.TutorIncidents.Add(NewIncident(session, TutorPerformance.Late, late));

        foreach (var studentId in session.StudentIds)
            await db.AddNotice(await db.StudentUserId(studentId), "ClassArrival", "Your tutor has arrived",
                $"Arrival was marked at {now:h:mm tt}" + (isLate ? $", {late} minutes late." : ".")
                + " You can confirm or dispute it when you verify attendance.",
                $"arrival:{tutor.TutorId}:{today:yyyyMMdd}:{session.Start:HHmm}", "StudentAttendanceHistory");
        if (isLate)
            await db.AddNotice(tutor.UserId, "TutorWarning", "Late arrival recorded",
                $"You arrived {late} minutes after the class time.",
                $"arrival-late:{today:yyyyMMdd}:{session.Start:HHmm}", "TutorRecord");
        await db.SaveChangesAsync();

        return Ok(new
        {
            message = isLate ? $"Arrival recorded: {late} minutes late." : "Arrival recorded.",
            arrivedAt = now
        });
    });

    [Authorize(Roles = "Tutor"), HttpPost("tutor/end")]
    public Task<IActionResult> End([FromBody] SessionDto dto) => Save(async () =>
    {
        if (await OwnTutor() is not Tutor tutor) return NotTutor();
        var now = PakistanTime.Now();
        var today = DateOnly.FromDateTime(now);
        var timing = await db.ClassSessionTimings.FirstOrDefaultAsync(t =>
            t.TutorId == tutor.TutorId && t.ClassDate == today && t.StartTime == dto.StartTime);
        if (timing?.ArrivedAt == null) return BadRequest(new { message = "Mark your arrival first." });
        if (timing.EndedAt != null) return Ok(new { message = "The end of this class was already recorded.", endedAt = timing.EndedAt });
        timing.EndedAt = now;

        var settings = await db.PerformanceSettings();
        var early = (int)(TutorPerformance.At(today, timing.EndTime) - now).TotalMinutes;
        if (early > settings.GraceMinutes
            && !await db.TutorIncidents.AnyAsync(i => i.TutorId == tutor.TutorId && i.ClassDate == today
                && i.StartTime == timing.StartTime && i.IncidentType == TutorPerformance.LeftEarly))
        {
            var session = (await db.BookedSessions(tutor.TutorId, today, today)).FirstOrDefault(s => s.Start == dto.StartTime);
            // Ending before the start means nothing was taught, never more than the class length.
            var scheduled = TutorPerformance.Minutes(timing.StartTime, timing.EndTime);
            db.TutorIncidents.Add(new TutorIncident
            {
                TutorId = tutor.TutorId, ClassDate = today, StartTime = timing.StartTime, EndTime = timing.EndTime,
                ClassKind = session?.Kind ?? "individual", IncidentType = TutorPerformance.LeftEarly,
                Minutes = Math.Min(early, scheduled), Status = TutorPerformance.Reported, CreatedAt = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync();
        return Ok(new { message = "End of class recorded.", endedAt = now });
    });

    // ------------------------------------------------------------ Tutor: own record

    [Authorize(Roles = "Tutor"), HttpGet("tutor/my-record")]
    public async Task<IActionResult> MyRecord()
    {
        if (await OwnTutor() is not Tutor tutor) return NotTutor();
        var warnings = await db.TutorWarnings.AsNoTracking().Where(w => w.TutorId == tutor.TutorId)
            .OrderByDescending(w => w.WarningId).ToListAsync();
        var incidents = await db.TutorIncidents.AsNoTracking().Where(i => i.TutorId == tutor.TutorId)
            .OrderByDescending(i => i.ClassDate).ThenByDescending(i => i.StartTime).Take(100).ToListAsync();
        return Ok(new
        {
            // Only the warning itself: monitoring notes stay with the Admin.
            warnings = warnings.Select(w => new
            {
                w.WarningId, w.Category, w.Stage, w.Reason, w.MonitoringUntil, w.Status, w.CreatedAt
            }),
            incidents = incidents.Select(i => new
            {
                i.IncidentId, i.ClassDate, i.StartTime, i.EndTime, i.ClassKind, i.IncidentType, i.Minutes, i.Status,
                i.ReportNote, i.TutorReply,
                canReply = i.Status == TutorPerformance.Reported
            })
        });
    }

    /// <summary>The tutor agrees with a report or recorded delay, or disputes it for the Admin.</summary>
    [Authorize(Roles = "Tutor"), HttpPut("tutor/incidents/{id:int}/reply")]
    public Task<IActionResult> Reply(int id, [FromBody] IncidentReplyDto dto) => Save(async () =>
    {
        if (await OwnTutor() is not Tutor tutor) return NotTutor();
        var incident = await db.TutorIncidents.FirstOrDefaultAsync(i => i.IncidentId == id && i.TutorId == tutor.TutorId);
        if (incident == null) return NotFound(new { message = "Record not found." });
        if (incident.Status != TutorPerformance.Reported)
            return Conflict(new { message = "This record has already been answered." });
        var note = dto.Note?.Trim();
        if (!dto.Accept && ((note?.Length ?? 0) < 5 || note!.Length > 500))
            return BadRequest(new { message = "Explain your dispute in 5 to 500 characters." });
        if (note?.Length > 500) return BadRequest(new { message = "The reply can be at most 500 characters." });

        incident.TutorReply = note;
        if (dto.Accept)
        {
            await db.VerifyIncident(incident);
            await db.EvaluateTutor(tutor.TutorId);
        }
        else
        {
            incident.Status = TutorPerformance.Disputed;
            await db.SaveChangesAsync();
            await db.RecalculateSession(incident.TutorId, incident.ClassDate, incident.StartTime);
            await TellAdmins(incident);
            await db.SaveChangesAsync();
        }
        return Ok(new { message = dto.Accept ? "Recorded." : "Sent to the Admin." });
    });

    // ------------------------------------------------------------ Student: report

    /// <summary>Classes of the last days that the student can still report.</summary>
    [Authorize(Roles = "Student"), HttpGet("student/reportable")]
    public async Task<IActionResult> Reportable()
    {
        if (await OwnStudentId() is not int studentId) return NotFound(new { message = "Student not found." });
        var sessions = await ReportableSessions(studentId);
        var tutorIds = sessions.Select(s => s.TutorId).Distinct().ToList();
        var tutors = await db.Tutors.Where(t => tutorIds.Contains(t.TutorId))
            .Select(t => new { t.TutorId, t.User!.FullName }).ToDictionaryAsync(t => t.TutorId, t => t.FullName);
        var courses = await CourseTitles(sessions.Select(s => s.CourseId));
        var settings = await db.PerformanceSettings();

        return Ok(sessions.Select(s => new
        {
            tutorId = s.TutorId,
            tutorName = tutors.GetValueOrDefault(s.TutorId) ?? "Tutor",
            courseTitle = courses.GetValueOrDefault(s.CourseId, "Course"),
            classDate = s.ClassDate,
            startTime = s.Start,
            endTime = s.End,
            graceMinutes = settings.GraceMinutes
        }));
    }

    [Authorize(Roles = "Student"), HttpPost("student/reports")]
    public Task<IActionResult> Report([FromBody] TutorReportDto dto) => Save(async () =>
    {
        if (await OwnStudentId() is not int studentId) return NotFound(new { message = "Student not found." });
        var type = dto.Type == TutorPerformance.Absent ? TutorPerformance.Absent
            : dto.Type == TutorPerformance.Late ? TutorPerformance.Late : null;
        if (type == null) return BadRequest(new { message = "Report either a no-show or a late arrival." });
        var note = dto.Note?.Trim();
        if (note?.Length > 500) return BadRequest(new { message = "The note can be at most 500 characters." });

        var session = (await ReportableSessions(studentId)).FirstOrDefault(s =>
            s.TutorId == dto.TutorId && s.ClassDate == dto.ClassDate && s.Start == dto.StartTime);
        if (session == null) return BadRequest(new { message = "This class can no longer be reported." });

        var settings = await db.PerformanceSettings();
        var scheduled = TutorPerformance.Minutes(session.Start, session.End);
        if (type == TutorPerformance.Late && (dto.Minutes is not int minutes || minutes <= settings.GraceMinutes || minutes >= scheduled))
            return BadRequest(new { message = $"Enter the minutes late, more than {settings.GraceMinutes} and less than {scheduled}." });

        var incidents = await db.SessionIncidents(session.TutorId, session.ClassDate, session.Start);
        if (incidents.Any(i => i.IncidentType == type))
            return Conflict(new { message = "This has already been recorded for the class." });

        var userId = User.UserId()!.Value;
        var incident = NewIncident(session, type, type == TutorPerformance.Absent ? scheduled : dto.Minutes!.Value);
        incident.ReportedByUserId = userId;
        incident.ReportNote = note;
        // Evidence against the report (the tutor's tap, or a member who accepted the class) goes to the Admin.
        var tapped = await db.ClassSessionTimings.AnyAsync(t => t.TutorId == session.TutorId
            && t.ClassDate == session.ClassDate && t.StartTime == session.Start && t.ArrivedAt != null);
        if (tapped || await SessionAccepted(session)) incident.Status = TutorPerformance.Disputed;
        db.TutorIncidents.Add(incident);
        await db.SaveChangesAsync();

        await db.AddNotice(await db.TutorUserId(session.TutorId), "TutorWarning",
            type == TutorPerformance.Absent ? "A student says you did not come" : "A student says you were late",
            $"Class of {session.ClassDate:dd MMM yyyy}. " + (incident.Status == TutorPerformance.Disputed
                ? "Your records differ from the report, so the Admin will decide it."
                : $"Accept or dispute it within {settings.ResponseDays} days."),
            $"report:{incident.IncidentId}", "TutorRecord");
        if (incident.Status == TutorPerformance.Disputed) await TellAdmins(incident);
        await db.SaveChangesAsync();
        return Ok(new { message = "Your report was sent to the tutor." });
    });

    // ------------------------------------------------------------ Fee choice

    /// <summary>Late classes of the student, or of the parent's children, that have a fee choice.</summary>
    [Authorize(Roles = "Student,Parent"), HttpGet("fee-choices")]
    public async Task<IActionResult> FeeChoices()
    {
        var isParent = User.IsInRole("Parent");
        var studentIds = isParent
            ? await db.FeeChildIds(User.UserId() ?? 0)
            : await OwnStudentId() is int own ? new List<int> { own } : new List<int>();
        var rows = await db.ClassFeeChoices.AsNoTracking().Where(c => studentIds.Contains(c.StudentId))
            .OrderByDescending(c => c.ClassDate).ThenByDescending(c => c.StartTime).Take(100).ToListAsync();

        var names = await db.StudentNames(rows.Select(r => r.StudentId));
        var tutorIds = rows.Select(r => r.TutorId).Distinct().ToList();
        var tutors = await db.Tutors.Where(t => tutorIds.Contains(t.TutorId))
            .Select(t => new { t.TutorId, t.User!.FullName }).ToDictionaryAsync(t => t.TutorId, t => t.FullName);
        var parentPays = new HashSet<int>(await db.Students
            .Where(s => studentIds.Contains(s.StudentId) && s.FeeResponsibility == "ByParent")
            .Select(s => s.StudentId).ToListAsync());

        var result = new List<object>();
        foreach (var c in rows)
        {
            var inQuestion = TutorPerformance.Unresolved(await db.SessionIncidents(c.TutorId, c.ClassDate, c.StartTime));
            result.Add(new
            {
                c.ChoiceId,
                c.ClassKind,
                c.AttendanceId,
                c.StudentId,
                studentName = names.GetValueOrDefault(c.StudentId, "Student"),
                tutorName = tutors.GetValueOrDefault(c.TutorId) ?? "Tutor",
                c.ClassDate,
                c.StartTime,
                c.ScheduledMinutes,
                c.TaughtMinutes,
                missingMinutes = c.ScheduledMinutes - c.TaughtMinutes,
                c.FullAmount,
                deduction = c.FullAmount - c.AdjustedAmount,
                c.AdjustedAmount,
                c.Choice,
                c.SettledBy,
                c.DueBy,
                payableAmount = c.Choice == TutorPerformance.Full ? c.FullAmount
                    : c.Choice == TutorPerformance.Adjustment ? c.AdjustedAmount : (decimal?)null,
                timeInQuestion = inQuestion,
                parentPays = parentPays.Contains(c.StudentId),
                canChoose = c.Choice == null && c.DueBy != null && !inQuestion
                            && (isParent || !parentPays.Contains(c.StudentId))
            });
        }
        return Ok(result);
    }

    [Authorize(Roles = "Student,Parent"), HttpPut("fee-choices/{id:int}")]
    public Task<IActionResult> Choose(int id, [FromBody] FeeChoiceDto dto) => Save(async () =>
    {
        var choice = dto.Choice == TutorPerformance.Full ? TutorPerformance.Full
            : dto.Choice == TutorPerformance.Adjustment ? TutorPerformance.Adjustment : null;
        if (choice == null) return BadRequest(new { message = "Choose Full Pay or Fee Adjustment." });

        var row = await db.ClassFeeChoices.FirstOrDefaultAsync(c => c.ChoiceId == id);
        if (row == null) return NotFound(new { message = "Fee choice not found." });
        // The payer chooses: the parent when the parent pays, otherwise the student.
        var parentPays = await db.ParentPays(row.StudentId);
        var mine = User.IsInRole("Parent")
            ? (await db.FeeChildIds(User.UserId() ?? 0)).Contains(row.StudentId)
            : !parentPays && await OwnStudentId() == row.StudentId;
        if (!mine) return StatusCode(403, new { message = "Only the person who pays this fee can choose." });
        if (row.Choice != null) return Conflict(new { message = "This class fee has already been decided." });
        if (row.DueBy == null || TutorPerformance.Unresolved(await db.SessionIncidents(row.TutorId, row.ClassDate, row.StartTime)))
            return Conflict(new { message = "The length of this class is still being checked." });

        (row.Choice, row.SettledBy, row.ChosenByUserId, row.ChosenAt) = (choice, "Payer", User.UserId(), DateTime.UtcNow);
        await db.SaveChangesAsync();
        await db.RecalculateSession(row.TutorId, row.ClassDate, row.StartTime);

        var amount = choice == TutorPerformance.Full ? row.FullAmount : row.AdjustedAmount;
        var label = choice == TutorPerformance.Full ? "Full Pay" : "Fee Adjustment";
        var text = $"{label} chosen for the class of {row.ClassDate:dd MMM yyyy}: Rs {amount:N0}.";
        var key = $"feechoice:done:{row.ChoiceId}";
        await db.AddNotice(await db.TutorUserId(row.TutorId), "FeeChoice", "Late class fee decided", text, key, "TutorEarnings");
        await db.AddNotice(await db.StudentUserId(row.StudentId), "FeeChoice", "Late class fee decided", text, key, "StudentFee");
        if (parentPays)
            foreach (var parent in await db.ParentUserIds(row.StudentId))
                await db.AddNotice(parent, "FeeChoice", "Late class fee decided", text, key, "ParentChildFee", row.StudentId);
        await db.SaveChangesAsync();
        return Ok(new { message = $"{label} saved: Rs {amount:N0}.", choice, payableAmount = amount });
    });

    // ------------------------------------------------------------ Helpers

    private async Task TellAdmins(TutorIncident incident)
    {
        foreach (var admin in await db.Users.Where(u => u.Role == "Admin" && u.AccountStatus == "Active")
                     .Select(u => u.UserId).ToListAsync())
            await db.AddNotice(admin, "TutorWarning", "Disputed class report",
                $"A report about the class of {incident.ClassDate:dd MMM yyyy} is disputed. Please decide it.",
                $"incident-dispute:{incident.IncidentId}", "AdminTutorMonitoring");
    }

    /// <summary>One transaction per change; a double tap or a race gives a friendly message.</summary>
    private async Task<IActionResult> Save(Func<Task<IActionResult>> work)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var result = await work();
            // A refused request leaves nothing behind.
            if (result is not ObjectResult { StatusCode: >= 400 }) await transaction.CommitAsync();
            return result;
        }
        catch (BillingException ex)
        {
            return Conflict(new { message = ex.Message });
        }
        catch (Exception ex) when (ex is DbUpdateException || ex.InnerException is DbUpdateException
                                   || (ex.InnerException?.Message ?? ex.Message)
                                       .Contains("deadlock", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(ex, "A tutor performance change collided with another one.");
            return Conflict(new { message = "Another change happened at the same time. Please try again." });
        }
    }

    private static bool CanArrive(BookedSession s, DateTime now) =>
        now >= TutorPerformance.At(s.ClassDate, s.Start).AddMinutes(-TutorPerformance.ArriveEarlyMinutes)
        && now <= TutorPerformance.At(s.ClassDate, s.End);

    private static TutorIncident NewIncident(BookedSession s, string type, int minutes) => new()
    {
        TutorId = s.TutorId, ClassDate = s.ClassDate, StartTime = s.Start, EndTime = s.End, ClassKind = s.Kind,
        IncidentType = type, Minutes = minutes, Status = TutorPerformance.Reported, CreatedAt = DateTime.UtcNow
    };

    private async Task<ClassSessionTiming> Timing(BookedSession s)
    {
        var timing = await db.ClassSessionTimings.FirstOrDefaultAsync(t =>
            t.TutorId == s.TutorId && t.ClassDate == s.ClassDate && t.StartTime == s.Start);
        if (timing != null) return timing;
        timing = new ClassSessionTiming { TutorId = s.TutorId, ClassDate = s.ClassDate, StartTime = s.Start, EndTime = s.End };
        db.ClassSessionTimings.Add(timing);
        return timing;
    }

    /// <summary>Ended classes of the last days that this student has not already accepted.</summary>
    private async Task<List<BookedSession>> ReportableSessions(int studentId)
    {
        var settings = await db.PerformanceSettings();
        var now = PakistanTime.Now();
        var today = DateOnly.FromDateTime(now);
        var from = today.AddDays(-settings.ResponseDays);
        if (from < settings.StartedOn) from = settings.StartedOn;

        var groupIds = await db.StudyGroupMembers.Where(m => m.StudentId == studentId && m.Status == "Active")
            .Select(m => m.StudyGroupId).ToListAsync();
        var tutorIds = await db.Requests
            .Where(r => r.TutorId != null && r.ClassDate >= from && r.ClassDate <= today
                        && (r.StudentId == studentId || (r.StudyGroupId != null && groupIds.Contains(r.StudyGroupId.Value))))
            .Select(r => r.TutorId!.Value)
            .Union(db.MakeupClassStudents.Where(s => s.StudentId == studentId && s.MakeupClass.ClassDate >= from
                    && s.MakeupClass.ClassDate <= today)
                .Select(s => s.MakeupClass.TutorId))
            .ToListAsync();

        var result = new List<BookedSession>();
        foreach (var tutorId in tutorIds)
            foreach (var session in await db.BookedSessions(tutorId, from, today))
                if (session.StudentIds.Contains(studentId)
                    && TutorPerformance.At(session.ClassDate, session.End) <= now
                    && !await StudentAccepted(session, studentId))
                    result.Add(session);
        return result.OrderByDescending(s => s.ClassDate).ThenByDescending(s => s.Start).ToList();
    }

    private async Task<bool> StudentAccepted(BookedSession s, int studentId) =>
        await db.IndividualClassAttendances.AnyAsync(a => a.TutorId == s.TutorId && a.ClassDate == s.ClassDate
            && a.StartTime == s.Start && a.StudentId == studentId && a.VerificationStatus == "Accepted")
        || await db.GroupClassAttendances.AnyAsync(a => a.GroupClass.TutorId == s.TutorId
            && a.GroupClass.ClassDate == s.ClassDate && a.GroupClass.StartTime == s.Start
            && a.StudentId == studentId && a.VerificationStatus == "Accepted")
        || await db.MakeupClassStudents.AnyAsync(a => a.MakeupClass.TutorId == s.TutorId
            && a.MakeupClass.ClassDate == s.ClassDate && a.MakeupClass.StartTime == s.Start
            && a.StudentId == studentId && a.VerificationStatus == "Accepted");

    private async Task<bool> SessionAccepted(BookedSession s)
    {
        foreach (var studentId in s.StudentIds)
            if (await StudentAccepted(s, studentId)) return true;
        return false;
    }

    private async Task<Tutor?> OwnTutor() => await db.ApprovedTutor(User);

    private async Task<int?> OwnStudentId()
    {
        var userId = User.UserId();
        return await db.Students.Where(s => s.UserId == userId).Select(s => (int?)s.StudentId).FirstOrDefaultAsync();
    }

    private Task<Dictionary<int, string>> CourseTitles(IEnumerable<int> courseIds)
    {
        var ids = courseIds.Distinct().ToList();
        return db.Courses.Where(c => ids.Contains(c.CourseId))
            .ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle ?? "Course");
    }

    private ObjectResult NotTutor() => StatusCode(403, new { message = "Only an approved tutor can do this." });
}

public sealed class SessionDto
{
    public TimeOnly StartTime { get; set; }
}

public sealed class IncidentReplyDto
{
    public bool Accept { get; set; }
    public string? Note { get; set; }
}

public sealed class TutorReportDto
{
    public int TutorId { get; set; }
    public DateOnly ClassDate { get; set; }
    public TimeOnly StartTime { get; set; }
    /// <summary>Absent | Late</summary>
    public string? Type { get; set; }
    public int? Minutes { get; set; }
    public string? Note { get; set; }
}

public sealed class FeeChoiceDto
{
    /// <summary>Full | Adjustment</summary>
    public string? Choice { get; set; }
}
