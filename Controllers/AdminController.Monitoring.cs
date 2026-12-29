using System.Security.Claims;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    // Tutor monitoring cases. Admin only through the role on AdminController.
    // Starting a case never restricts the tutor; only the status "Suspended" blocks the account.
    public partial class AdminController
    {
        private static readonly string[] MonitoringStatuses = { "Active", "UnderReview", "Suspended", "Cleared" };
        private static readonly string[] MonitoringPriorities = { "Low", "Medium", "High" };

        // The complaint reasons, plus one that is not a complaint.
        private static readonly string[] MonitoringReasons =
        {
            "Misbehavior / Misconduct", "Unprofessional Behavior", "Payment Issues", "Attendance Issues",
            "Harassment / Inappropriate Behavior", "Violation of Terms and Conditions", "Communication Issues",
            "Suspicious Activity", "Other"
        };

        private const int MonitoringTextLength = 2000;
        private const int MaxActivityRows = 300;

        private int? AdminUserId() =>
            int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

        private static string? Match(string[] allowed, string? value) =>
            allowed.FirstOrDefault(a => a.Equals(value?.Trim(), StringComparison.OrdinalIgnoreCase));

        private static string? TextError(string name, string? text) =>
            string.IsNullOrWhiteSpace(text) ? $"{name} is required."
            : text.Trim().Length > MonitoringTextLength ? $"{name} can be at most {MonitoringTextLength} characters." : null;

        private static IQueryable<Tutor> SearchTutors(IQueryable<Tutor> tutors, string? search)
        {
            search = search?.Trim();
            if (string.IsNullOrEmpty(search)) return tutors;
            return int.TryParse(search, out var id)
                ? tutors.Where(t => t.TutorId == id)
                : tutors.Where(t => t.User!.FullName!.Contains(search));
        }

        /// <summary>All registered tutors, with the open monitoring case if there is one.</summary>
        [HttpGet("monitoring/tutors")]
        public async Task<IActionResult> GetTutorsForMonitoring(string? search, CancellationToken ct)
        {
            var tutors = await SearchTutors(db.Tutors.AsNoTracking().Where(t => t.User != null), search)
                .OrderBy(t => t.User!.FullName)
                .Select(t => new
                {
                    t.TutorId,
                    t.User!.FullName,
                    t.User.Email,
                    t.TeachingMode,
                    t.User.AccountStatus,
                    OpenCase = db.TutorMonitorings.Where(m => m.TutorId == t.TutorId && m.Status != "Cleared")
                        .Select(m => new { m.MonitoringId, m.Status }).FirstOrDefault(),
                    TotalCases = db.TutorMonitorings.Count(m => m.TutorId == t.TutorId)
                }).ToListAsync(ct);
            return Ok(new { reasons = MonitoringReasons, tutors });
        }

        /// <summary>Monitoring cases. Without a status: the open ones. "All" includes cleared cases.</summary>
        [HttpGet("monitoring")]
        public async Task<IActionResult> GetMonitoringCases(string? status, string? search, CancellationToken ct)
        {
            var cases = db.TutorMonitorings.AsNoTracking().AsQueryable();
            if (string.IsNullOrWhiteSpace(status))
                cases = cases.Where(m => m.Status != "Cleared");
            else if (!status.Trim().Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                var wanted = Match(MonitoringStatuses, status);
                if (wanted == null) return BadRequest(new { message = "Invalid monitoring status." });
                cases = cases.Where(m => m.Status == wanted);
            }

            var tutorIds = SearchTutors(db.Tutors, search).Select(t => t.TutorId);
            var rows = await cases.Where(m => tutorIds.Contains(m.TutorId))
                .OrderByDescending(m => m.UpdatedAt).ThenByDescending(m => m.MonitoringId)
                .Select(m => new
                {
                    m.MonitoringId,
                    m.TutorId,
                    TutorName = m.Tutor.User!.FullName,
                    m.Tutor.User.AccountStatus,
                    m.Reason,
                    m.Description,
                    m.Priority,
                    m.Status,
                    m.StartDate,
                    m.EndDate,
                    ComplaintCount = db.Complaints.Count(c => c.AccusedUserId == m.Tutor.UserId && c.WithdrawnAt == null),
                    AverageRating = db.Feedbacks.Where(f => f.TutorId == m.TutorId && f.FeedbackBy == "Student")
                        .Average(f => (double?)f.Rating)
                }).ToListAsync(ct);

            var today = PakistanTime.Today();
            return Ok(rows.Select(m => new
            {
                m.MonitoringId, m.TutorId, m.TutorName, m.AccountStatus, m.Reason, m.Description, m.Priority, m.Status,
                m.StartDate, m.EndDate, m.ComplaintCount,
                AverageRating = m.AverageRating is double average ? Math.Round(average, 1) : (double?)null,
                EndDatePassed = m.Status != "Cleared" && m.EndDate < today
            }));
        }

        [HttpPost("monitoring")]
        public async Task<IActionResult> StartMonitoring(StartMonitoringDto dto,
            [FromServices] NotificationService notifications, CancellationToken ct)
        {
            if (AdminUserId() is not int adminId) return Unauthorized(new { message = "Invalid admin token." });

            var reason = Match(MonitoringReasons, dto.Reason);
            var priority = string.IsNullOrWhiteSpace(dto.Priority) ? "Medium" : Match(MonitoringPriorities, dto.Priority);
            var today = PakistanTime.Today();
            var error = reason == null ? "Select a valid monitoring reason."
                : TextError("Description", dto.Description)
                  ?? (priority == null ? "Priority must be Low, Medium or High."
                      : dto.StartDate == null ? "Start date is required."
                      : dto.StartDate > today ? "The start date cannot be in the future."
                      : dto.EndDate < dto.StartDate ? "The end date cannot be before the start date." : null);
            if (error != null) return BadRequest(new { message = error });

            var tutor = await db.Tutors.AsNoTracking().FirstOrDefaultAsync(t => t.TutorId == dto.TutorId, ct);
            if (tutor == null) return NotFound(new { message = "Tutor not found." });
            const string alreadyOpen = "This tutor already has an open monitoring case.";
            if (await db.TutorMonitorings.AnyAsync(m => m.TutorId == dto.TutorId && m.Status != "Cleared", ct))
                return Conflict(new { message = alreadyOpen });

            var now = DateTime.UtcNow;
            var monitoring = new TutorMonitoring
            {
                TutorId = tutor.TutorId,
                StartedByUserId = adminId,
                Reason = reason!,
                Description = dto.Description!.Trim(),
                Priority = priority!,
                StartDate = dto.StartDate!.Value,
                EndDate = dto.EndDate,
                Status = "Active",
                CreatedAt = now,
                UpdatedAt = now
            };
            var entry = AddMonitoringEntry(monitoring, "Started", monitoring.Description, adminId, null, "Active");
            db.TutorMonitorings.Add(monitoring);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            // Two admins started a case at the same time.
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                return Conflict(new { message = alreadyOpen });
            }

            if (dto.NotifyTutor)
                await NotifyMonitoredTutor(notifications, tutor.UserId, entry, "Account monitoring started",
                    "Your account is now under monitoring by the Admin. You can keep using the app as usual.");

            return Ok(new { success = true, message = "Monitoring started.", monitoring.MonitoringId, monitoring.Status });
        }

        [HttpGet("monitoring/{id:int}")]
        public async Task<IActionResult> GetMonitoringCase(int id, CancellationToken ct)
        {
            var m = await db.TutorMonitorings.AsNoTracking().Include(x => x.Tutor).ThenInclude(t => t.User)
                .FirstOrDefaultAsync(x => x.MonitoringId == id, ct);
            if (m == null) return MonitoringNotFound();

            var history = await (
                from h in db.TutorMonitoringHistories.AsNoTracking()
                join u in db.Users on h.ChangedByUserId equals u.UserId
                where h.MonitoringId == id
                orderby h.HistoryId descending
                select new
                {
                    h.HistoryId, h.EntryType, h.PreviousStatus, h.NewStatus, h.Details,
                    ChangedBy = u.FullName, ChangedByRole = u.Role, h.CreatedAt
                }).ToListAsync(ct);
            var otherCases = await db.TutorMonitorings.AsNoTracking()
                .Where(x => x.TutorId == m.TutorId && x.MonitoringId != id)
                .OrderByDescending(x => x.MonitoringId)
                .Select(x => new { x.MonitoringId, x.Reason, x.Status, x.StartDate, x.EndDate, x.Resolution, x.ResolvedAt })
                .ToListAsync(ct);
            var startedBy = await db.Users.Where(u => u.UserId == m.StartedByUserId).Select(u => u.FullName).FirstOrDefaultAsync(ct);

            return Ok(new
            {
                m.MonitoringId, m.TutorId, m.StartedByUserId, StartedBy = startedBy,
                Tutor = new
                {
                    m.Tutor.User?.FullName, m.Tutor.User?.Email, m.Tutor.User?.Phone, m.Tutor.User?.AccountStatus,
                    m.Tutor.Qualification, m.Tutor.Experience, m.Tutor.TeachingMode, m.Tutor.Location
                },
                m.Reason, m.Description, m.Priority, m.Status, m.StartDate, m.EndDate,
                EndDatePassed = m.Status != "Cleared" && m.EndDate < PakistanTime.Today(),
                m.Resolution, m.ResolvedAt, m.CreatedAt, m.UpdatedAt,
                Flags = await MonitoringFlags(m.Tutor, ct),
                History = history,
                OtherCases = otherCases
            });
        }

        /// <summary>Changes the description, priority or end date of an open case. The change is logged.</summary>
        [HttpPut("monitoring/{id:int}")]
        public async Task<IActionResult> EditMonitoring(int id, EditMonitoringDto dto, CancellationToken ct)
        {
            if (AdminUserId() is not int adminId) return Unauthorized(new { message = "Invalid admin token." });
            var m = await db.TutorMonitorings.FirstOrDefaultAsync(x => x.MonitoringId == id, ct);
            if (m == null) return MonitoringNotFound();
            if (m.Status == "Cleared") return MonitoringClosed();

            var priority = Match(MonitoringPriorities, dto.Priority);
            var error = TextError("Description", dto.Description)
                        ?? (priority == null ? "Priority must be Low, Medium or High."
                            : dto.EndDate < m.StartDate ? "The end date cannot be before the start date." : null);
            if (error != null) return BadRequest(new { message = error });

            var description = dto.Description!.Trim();
            var changes = new List<string>();
            if (m.Priority != priority) changes.Add($"Priority: {m.Priority} to {priority}");
            if (m.EndDate != dto.EndDate)
                changes.Add($"End date: {m.EndDate?.ToString("dd MMM yyyy") ?? "none"} to {dto.EndDate?.ToString("dd MMM yyyy") ?? "none"}");
            // The old text goes into the audit trail, because the case only keeps the new one.
            if (m.Description != description) changes.Add($"Description changed. Before: {m.Description}");
            if (changes.Count == 0) return Ok(new { success = true, message = "Nothing changed." });

            m.Priority = priority!;
            m.EndDate = dto.EndDate;
            m.Description = description;
            AddMonitoringEntry(m, "Edited", string.Join("; ", changes), adminId);
            return await SaveMonitoring(ct) ?? Ok(new { success = true, message = "Case updated." });
        }

        /// <summary>
        /// Changes the status with a reason. "Suspended" also blocks the account, as block-tutor does.
        /// "Cleared" closes the case for good. No other status touches the account.
        /// </summary>
        [HttpPut("monitoring/{id:int}/status")]
        public async Task<IActionResult> ChangeMonitoringStatus(int id, MonitoringStatusDto dto,
            [FromServices] NotificationService notifications, CancellationToken ct)
        {
            if (AdminUserId() is not int adminId) return Unauthorized(new { message = "Invalid admin token." });
            var status = Match(MonitoringStatuses, dto.Status);
            if (status == null) return BadRequest(new { message = "Select a valid monitoring status." });
            if (TextError("Reason", dto.Reason) is string error) return BadRequest(new { message = error });

            var m = await db.TutorMonitorings.Include(x => x.Tutor).ThenInclude(t => t.User)
                .FirstOrDefaultAsync(x => x.MonitoringId == id, ct);
            if (m == null) return MonitoringNotFound();
            if (m.Status == "Cleared") return MonitoringClosed();
            if (m.Status == status) return Conflict(new { message = "The case already has this status." });

            if (status == "Suspended")
            {
                // Blocked accounts may sign in to ask for restoration; pending and rejected ones may not.
                if (m.Tutor.User?.AccountStatus is not ("Active" or "Blocked"))
                    return Conflict(new { message = "Only an active tutor account can be suspended." });
                if (m.Tutor.User.AccountStatus == "Active") SetTutorBlocked(m.Tutor);
            }

            var reason = dto.Reason!.Trim();
            var previous = m.Status;
            m.Status = status;
            if (status == "Cleared")
            {
                m.Resolution = reason;
                m.ResolvedAt = DateTime.UtcNow;
            }
            var entry = AddMonitoringEntry(m, "StatusChange", reason, adminId, previous, status);
            if (await SaveMonitoring(ct) is IActionResult conflict) return conflict;

            if (dto.NotifyTutor)
                await NotifyMonitoredTutor(notifications, m.Tutor.UserId, entry, "Account monitoring updated", status switch
                {
                    "Cleared" => "Monitoring of your account has ended.",
                    "Suspended" => "Your account has been suspended by the Admin.",
                    "UnderReview" => "The monitoring of your account is now under review by the Admin.",
                    _ => "Your account is under monitoring by the Admin."
                });

            var accountStatus = m.Tutor.User?.AccountStatus;
            return Ok(new
            {
                success = true,
                message = status == "Suspended" ? "Case suspended and the tutor's account is blocked."
                    : accountStatus == "Blocked" ? "Status updated. The tutor's account is still blocked; restore it from Blocked Tutor."
                    : "Status updated.",
                status,
                accountStatus
            });
        }

        /// <summary>Adds an internal note. Notes are allowed on cleared cases too.</summary>
        [HttpPost("monitoring/{id:int}/notes")]
        public async Task<IActionResult> AddMonitoringNote(int id, MonitoringNoteDto dto, CancellationToken ct)
        {
            if (AdminUserId() is not int adminId) return Unauthorized(new { message = "Invalid admin token." });
            if (TextError("Note", dto.Note) is string error) return BadRequest(new { message = error });
            var m = await db.TutorMonitorings.FirstOrDefaultAsync(x => x.MonitoringId == id, ct);
            if (m == null) return MonitoringNotFound();

            AddMonitoringEntry(m, "Note", dto.Note!.Trim(), adminId);
            return await SaveMonitoring(ct) ?? Ok(new { success = true, message = "Note added." });
        }

        /// <summary>The tutor's activity during the case, or everything recorded with all=true.</summary>
        [HttpGet("monitoring/{id:int}/activity")]
        public async Task<IActionResult> GetMonitoringActivity(int id, string? category, bool all = false, CancellationToken ct = default)
        {
            var m = await db.TutorMonitorings.AsNoTracking().FirstOrDefaultAsync(x => x.MonitoringId == id, ct);
            if (m == null) return MonitoringNotFound();
            var wanted = string.IsNullOrWhiteSpace(category) ? null : Match(TutorMonitoringData.Categories, category);
            if (wanted == null && !string.IsNullOrWhiteSpace(category))
                return BadRequest(new { message = "Invalid activity category." });

            var from = TutorMonitoringData.Pakistan(m.StartDate.ToDateTime(TimeOnly.MinValue));
            var rows = (await db.TutorActivity(m.TutorId, ct))
                .Where(a => (wanted == null || a.Category == wanted)
                            && (all || (a.At >= from && (m.ResolvedAt == null || a.At <= m.ResolvedAt))))
                .ToList();
            return Ok(new
            {
                categories = TutorMonitoringData.Categories,
                total = rows.Count,
                items = rows.Take(MaxActivityRows)
            });
        }

        /// <summary>All complaints about the tutor and all student feedback, whatever the case dates are.</summary>
        [HttpGet("monitoring/{id:int}/feedback-complaints")]
        public async Task<IActionResult> GetMonitoringFeedbackAndComplaints(int id, CancellationToken ct)
        {
            var tutor = await db.TutorMonitorings.Where(x => x.MonitoringId == id)
                .Select(x => new { x.TutorId, x.Tutor.UserId }).FirstOrDefaultAsync(ct);
            if (tutor == null) return MonitoringNotFound();

            var complaints = await (
                from c in db.Complaints.AsNoTracking()
                join u in db.Users on c.ComplainantUserId equals u.UserId
                where c.AccusedUserId == tutor.UserId
                orderby c.CreatedAt descending
                select new
                {
                    c.ComplaintId, ComplainantName = u.FullName, ComplainantRole = u.Role,
                    Reason = c.OtherReason ?? c.ComplaintReason, Description = c.ComplaintDescription,
                    c.Status, c.AdminResponse, c.CreatedAt, Withdrawn = c.WithdrawnAt != null
                }).ToListAsync(ct);
            var feedback = await db.Feedbacks.AsNoTracking()
                .Where(f => f.TutorId == tutor.TutorId && f.FeedbackBy == "Student")
                .OrderByDescending(f => f.FeedbackDate)
                .Select(f => new
                {
                    f.FeedbackId, StudentName = f.Student!.User!.FullName, CourseName = f.Course!.CourseTitle,
                    f.Rating, f.Comment, f.FeedbackDate
                }).ToListAsync(ct);
            var ratings = feedback.Where(f => f.Rating != null).Select(f => f.Rating!.Value).ToList();

            return Ok(new
            {
                averageRating = ratings.Count == 0 ? (double?)null : Math.Round(ratings.Average(), 1),
                complaints,
                feedback
            });
        }

        // Repeated problems, for the Admin to look into. Nothing acts on these.
        private async Task<List<string>> MonitoringFlags(Tutor tutor, CancellationToken ct)
        {
            var flags = new List<string>();

            var reasons = await db.Complaints
                .Where(c => c.AccusedUserId == tutor.UserId && c.WithdrawnAt == null && c.Status != "Rejected")
                .Select(c => c.ComplaintReason).ToListAsync(ct);
            if (reasons.Count >= 3) flags.Add($"{reasons.Count} complaints in total");
            flags.AddRange(reasons.GroupBy(r => r).Where(g => g.Count() >= 2)
                .Select(g => $"{g.Count()} complaints about \"{g.Key}\""));

            var low = await db.Feedbacks.CountAsync(f => f.TutorId == tutor.TutorId && f.FeedbackBy == "Student" && f.Rating <= 2, ct);
            if (low >= 2) flags.Add($"{low} ratings of 2 stars or less");

            var refused = await db.IndividualClassAttendances.CountAsync(a => a.TutorId == tutor.TutorId && a.VerificationStatus == "Rejected", ct)
                          + await db.GroupClassAttendances.CountAsync(a => a.GroupClass.TutorId == tutor.TutorId && a.VerificationStatus == "Rejected", ct);
            if (refused >= 2) flags.Add($"{refused} attendance records rejected by students");

            var absent = await db.IndividualClassAttendances.CountAsync(a => a.TutorId == tutor.TutorId && a.TutorStatus == "Absent", ct)
                         + await db.GroupClasses.CountAsync(c => c.TutorId == tutor.TutorId && c.TutorStatus == "Absent", ct);
            if (absent >= 2) flags.Add($"{absent} classes the tutor did not hold");

            var replacements = await db.TutorReplacementRequests.CountAsync(r => r.CurrentTutorId == tutor.TutorId, ct);
            if (replacements >= 2) flags.Add($"{replacements} requests by students for another tutor");
            return flags;
        }

        private static TutorMonitoringHistory AddMonitoringEntry(TutorMonitoring m, string type, string details,
            int adminId, string? previous = null, string? next = null)
        {
            var entry = new TutorMonitoringHistory
            {
                EntryType = type,
                PreviousStatus = previous,
                NewStatus = next,
                Details = details,
                ChangedByUserId = adminId,
                CreatedAt = DateTime.UtcNow
            };
            m.UpdatedAt = entry.CreatedAt;
            m.History.Add(entry);
            return entry;
        }

        // One save, so the case, its history and the account change together. Null means saved.
        private async Task<IActionResult?> SaveMonitoring(CancellationToken ct)
        {
            try
            {
                await db.SaveChangesAsync(ct);
                return null;
            }
            catch (DbUpdateConcurrencyException)
            {
                return Conflict(new { message = "This case was changed by someone else. Refresh and try again." });
            }
        }

        // The tutor is never told the reason, the description or the notes.
        private static Task NotifyMonitoredTutor(NotificationService notifications, int? tutorUserId,
            TutorMonitoringHistory entry, string title, string message) =>
            tutorUserId is int userId
                ? notifications.TryCreateAsync(userId, "TutorMonitoring", title, message, $"monitoring:{entry.HistoryId}:{userId}")
                : Task.CompletedTask;

        private NotFoundObjectResult MonitoringNotFound() => NotFound(new { message = "Monitoring case not found." });

        private ConflictObjectResult MonitoringClosed() =>
            Conflict(new { message = "This case is cleared and cannot be changed. Start a new case if there is a new concern." });
    }

    public sealed class StartMonitoringDto
    {
        public int TutorId { get; set; }
        public string? Reason { get; set; }
        public string? Description { get; set; }
        public string? Priority { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
        public bool NotifyTutor { get; set; }
    }

    public sealed class EditMonitoringDto
    {
        public string? Description { get; set; }
        public string? Priority { get; set; }
        public DateOnly? EndDate { get; set; }
    }

    public sealed class MonitoringStatusDto
    {
        public string? Status { get; set; }
        public string? Reason { get; set; }
        public bool NotifyTutor { get; set; }
    }

    public sealed class MonitoringNoteDto
    {
        public string? Note { get; set; }
    }
}
