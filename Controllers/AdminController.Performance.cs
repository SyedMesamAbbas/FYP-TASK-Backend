using System.Data;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    // Punctuality, attendance and teaching quality of tutors, shown inside Tutor Monitoring.
    public partial class AdminController
    {
        /// <summary>Reports and recorded delays. open=true: only those not yet decided.</summary>
        [HttpGet("incidents")]
        public async Task<IActionResult> Incidents(bool open = true, CancellationToken ct = default)
        {
            var query = db.TutorIncidents.AsNoTracking().AsQueryable();
            if (open)
                query = query.Where(i => i.Status == TutorPerformance.Reported || i.Status == TutorPerformance.Disputed);
            var rows = await query.OrderByDescending(i => i.ClassDate).ThenByDescending(i => i.StartTime)
                .Take(200).ToListAsync(ct);
            var names = await TutorNamesOf(rows.Select(r => r.TutorId), ct);
            return Ok(rows.Select(i => IncidentDto(i, names.GetValueOrDefault(i.TutorId, "Tutor"))));
        }

        /// <summary>Confirms (optionally with other minutes) or dismisses a record, for example an emergency.</summary>
        [HttpPut("incidents/{id:int}")]
        public async Task<IActionResult> DecideIncident(int id, [FromBody] DecideIncidentDto dto, CancellationToken ct)
        {
            if (AdminUserId() is not int adminId) return Unauthorized(new { message = "Invalid admin token." });
            if (TextError("Note", dto.Note) is string error) return BadRequest(new { message = error });
            if (dto.Note!.Trim().Length > 500) return BadRequest(new { message = "The note can be at most 500 characters." });

            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var incident = await db.TutorIncidents.FirstOrDefaultAsync(i => i.IncidentId == id, ct);
                if (incident == null) return NotFound(new { message = "Record not found." });
                if (incident.Status == TutorPerformance.Dismissed)
                    return Conflict(new { message = "This record was already dismissed." });
                if (dto.Verify && incident.Status == TutorPerformance.Verified)
                    return Conflict(new { message = "This record is already confirmed." });

                var scheduled = TutorPerformance.Minutes(incident.StartTime, incident.EndTime);
                if (dto.Verify && dto.Minutes is int minutes && incident.IncidentType != TutorPerformance.Absent)
                {
                    if (minutes <= 0 || minutes > scheduled)
                        return BadRequest(new { message = $"Minutes must be between 1 and {scheduled}." });
                    incident.Minutes = minutes;
                }
                incident.AdminUserId = adminId;
                incident.AdminNote = dto.Note.Trim();

                if (dto.Verify)
                    await db.VerifyIncident(incident);
                else
                {
                    incident.Status = TutorPerformance.Dismissed;
                    await db.SaveChangesAsync(ct);
                    await db.RecalculateSession(incident.TutorId, incident.ClassDate, incident.StartTime,
                        includeFinalized: true);
                }

                await db.AddNotice(await db.TutorUserId(incident.TutorId), "TutorWarning",
                    dto.Verify ? "Admin confirmed a class report" : "Admin dismissed a class report",
                    $"About the class of {incident.ClassDate:dd MMM yyyy}.",
                    $"incident-decided:{incident.IncidentId}:{incident.Status}", "TutorRecord");
                if (incident.ReportedByUserId is int reporter)
                    await db.AddNotice(reporter, "TutorWarning", "Your class report was decided",
                        $"The Admin {(dto.Verify ? "confirmed" : "dismissed")} your report about {incident.ClassDate:dd MMM yyyy}.",
                        $"incident-decided:{incident.IncidentId}:{incident.Status}", "StudentAttendanceHistory");
                await db.SaveChangesAsync(ct);
                await db.EvaluateTutor(incident.TutorId, ct);
                await transaction.CommitAsync(ct);
                return Ok(new { message = "Saved.", incident.Status });
            }
            catch (BillingException ex)
            {
                return Conflict(new { message = ex.Message });
            }
        }

        /// <summary>One tutor's attendance, punctuality, teaching quality and warnings, kept apart.</summary>
        [HttpGet("performance/{tutorId:int}")]
        public async Task<IActionResult> TutorPerformanceSummary(int tutorId, CancellationToken ct)
        {
            var tutor = await db.Tutors.AsNoTracking().Include(t => t.User)
                .FirstOrDefaultAsync(t => t.TutorId == tutorId, ct);
            if (tutor == null) return NotFound(new { message = "Tutor not found." });

            var settings = await db.PerformanceSettings(ct);
            var today = PakistanTime.Today();
            var from = today.AddDays(-settings.WindowDays);
            if (from < settings.StartedOn) from = settings.StartedOn;

            var evidence = await db.TutorEvidence(tutorId, settings);
            var sessions = await db.BookedSessions(tutorId, from, today);
            var held = (await db.IndividualClassAttendances
                    .Where(a => a.TutorId == tutorId && a.ClassDate >= from && a.TutorStatus == "Present")
                    .Select(a => new { a.ClassDate, a.StartTime }).ToListAsync(ct))
                .Concat(await db.GroupClasses
                    .Where(c => c.TutorId == tutorId && c.ClassDate >= from && c.Status == "Completed" && c.TutorStatus == "Present")
                    .Select(c => new { c.ClassDate, c.StartTime }).ToListAsync(ct))
                .Concat(await db.MakeupClasses
                    .Where(m => m.TutorId == tutorId && m.ClassDate >= from && m.Status == "Completed" && m.TutorStatus == "Present")
                    .Select(m => new { m.ClassDate, m.StartTime }).ToListAsync(ct))
                .Distinct().Count();

            var makeups = await db.MakeupClasses
                .Where(m => m.TutorId == tutorId && m.ClassDate >= from && m.Status != "Cancelled")
                .Select(m => m.Status).ToListAsync(ct);
            var oneToOneMakeups = await db.Requests
                .Where(r => r.TutorId == tutorId && r.ClassDate >= from && r.RequestType == "Makeup"
                            && (r.Status == "Accepted" || r.Status == "Complete"))
                .Select(r => r.Status).ToListAsync(ct);

            var timings = await db.ClassSessionTimings.AsNoTracking()
                .Where(t => t.TutorId == tutorId && t.ClassDate >= from && t.ArrivedAt != null).ToListAsync(ct);
            var scheduledMinutes = timings.Sum(t => TutorPerformance.Minutes(t.StartTime, t.EndTime));
            var allIncidents = await db.TutorIncidents.AsNoTracking()
                .Where(i => i.TutorId == tutorId && i.ClassDate >= from)
                .OrderByDescending(i => i.ClassDate).ThenByDescending(i => i.StartTime).ToListAsync(ct);
            var missingMinutes = timings.Sum(t => Math.Min(TutorPerformance.Minutes(t.StartTime, t.EndTime),
                TutorPerformance.Missing(allIncidents.Where(i => i.ClassDate == t.ClassDate && i.StartTime == t.StartTime))));
            var lateArrivals = evidence.Lates.Where(i => i.IncidentType == TutorPerformance.Late).ToList();

            var feedback = await (
                from f in db.TopicFeedbacks.AsNoTracking()
                join t in db.CourseTopics on f.TopicId equals t.TopicId
                where f.TutorId == tutorId && f.FeedbackBy == "Student" && f.ClassDate >= @from
                orderby f.FeedbackDate descending
                select new { t.TopicName, f.Rating, f.Comment, f.ClassDate }).Take(20).ToListAsync(ct);
            var warnings = await db.TutorWarnings.AsNoTracking().Where(w => w.TutorId == tutorId)
                .OrderByDescending(w => w.WarningId).ToListAsync(ct);
            var monitoring = await db.TutorMonitorings.AsNoTracking()
                .Where(m => m.TutorId == tutorId && m.Status != "Cleared")
                .Select(m => new { m.MonitoringId, m.Status, m.Priority }).FirstOrDefaultAsync(ct);

            return Ok(new
            {
                tutorId,
                tutorName = tutor.User?.FullName,
                accountStatus = tutor.User?.AccountStatus,
                monitoring,
                windowDays = settings.WindowDays,
                from,
                punctuality = new
                {
                    scheduledClasses = sessions.Count,
                    completedClasses = held,
                    verifiedAbsences = evidence.Absences.Count,
                    lateArrivals = lateArrivals.Count,
                    earlyDepartures = evidence.Lates.Count - lateArrivals.Count,
                    averageDelayMinutes = lateArrivals.Count == 0 ? 0 : Math.Round(lateArrivals.Average(i => i.Minutes), 1),
                    timedScheduledMinutes = scheduledMinutes,
                    timedTaughtMinutes = scheduledMinutes - missingMinutes,
                    makeupsBooked = makeups.Count + oneToOneMakeups.Count,
                    makeupsCompleted = makeups.Count(s => s == "Completed") + oneToOneMakeups.Count(s => s == "Complete")
                },
                teaching = new
                {
                    averageRating = evidence.Ratings.Count == 0 ? (double?)null : Math.Round(evidence.Ratings.Average(), 1),
                    feedbackCount = evidence.Ratings.Count,
                    negativeCount = evidence.Ratings.Count(r => r <= 2),
                    upheldComplaints = evidence.UpheldComplaints,
                    recent = feedback
                },
                incidents = allIncidents.Select(i => IncidentDto(i, tutor.User?.FullName ?? "Tutor")),
                warnings = warnings.Select(w => new
                {
                    w.WarningId, w.Category, w.Stage, w.Reason, w.MonitoringId, w.MonitoringUntil, w.Status, w.CreatedAt
                })
            });
        }

        [HttpGet("performance-settings")]
        public async Task<IActionResult> PerformanceSettings(CancellationToken ct) =>
            Ok(await db.PerformanceSettings(ct));

        [HttpPut("performance-settings")]
        public async Task<IActionResult> SavePerformanceSettings([FromBody] TutorPerformanceSetting dto,
            CancellationToken ct)
        {
            var error = dto.GraceMinutes is < 0 or > 60 ? "Grace must be 0 to 60 minutes."
                : dto.WindowDays is < 7 or > 365 ? "The monitoring period must be 7 to 365 days."
                : dto.ResponseDays is < 1 or > 14 ? "The answer time must be 1 to 14 days."
                : dto.AbsenceWarning < 1 || dto.AbsenceOfficial <= dto.AbsenceWarning || dto.AbsenceReview <= dto.AbsenceOfficial
                    ? "Absence stages must increase: warning, official warning, review."
                : dto.LateWarning < 1 || dto.LateOfficial <= dto.LateWarning ? "Late stages must increase."
                : dto.MinFeedback < 2 ? "At least 2 ratings are needed."
                : dto.MinRating is < 1 or > 5 ? "The minimum rating must be 1 to 5."
                : dto.MinComplaints < 1 ? "At least 1 complaint is needed."
                : dto.ImprovementDays is < 7 or > 365 ? "The improvement period must be 7 to 365 days."
                : null;
            if (error != null) return BadRequest(new { message = error });

            var row = await db.PerformanceSettings(ct);
            // The start date is fixed when the script runs.
            (row.GraceMinutes, row.WindowDays, row.ResponseDays) = (dto.GraceMinutes, dto.WindowDays, dto.ResponseDays);
            (row.AbsenceWarning, row.AbsenceOfficial, row.AbsenceReview) =
                (dto.AbsenceWarning, dto.AbsenceOfficial, dto.AbsenceReview);
            (row.LateWarning, row.LateOfficial) = (dto.LateWarning, dto.LateOfficial);
            (row.MinFeedback, row.MinRating, row.MinComplaints, row.ImprovementDays) =
                (dto.MinFeedback, dto.MinRating, dto.MinComplaints, dto.ImprovementDays);
            await db.SaveChangesAsync(ct);
            return Ok(new { message = "Settings saved." });
        }

        private static object IncidentDto(TutorIncident i, string tutorName) => new
        {
            i.IncidentId, i.TutorId, tutorName, i.ClassDate, i.StartTime, i.EndTime, i.ClassKind, i.IncidentType,
            i.Minutes, i.Status, reportedByStudent = i.ReportedByUserId != null, i.ReportNote, i.TutorReply, i.AdminNote
        };

        private Task<Dictionary<int, string>> TutorNamesOf(IEnumerable<int> tutorIds, CancellationToken ct)
        {
            var ids = tutorIds.Distinct().ToList();
            return db.Tutors.Where(t => ids.Contains(t.TutorId))
                .Select(t => new { t.TutorId, t.User!.FullName })
                .ToDictionaryAsync(t => t.TutorId, t => t.FullName ?? "Tutor", ct);
        }
    }

    public sealed class DecideIncidentDto
    {
        public bool Verify { get; set; }
        /// <summary>Admin's corrected minutes for a late arrival or early departure.</summary>
        public int? Minutes { get; set; }
        public string? Note { get; set; }
    }
}
