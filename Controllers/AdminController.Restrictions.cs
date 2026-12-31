using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    public sealed record ManualRestrictionDto(int TutorId, int CourseId, string? Reason, int? Days);
    public sealed record RestrictionNoteDto(string? Note);
    public sealed record ExtendRestrictionDto(int? Days);
    public sealed record RestorationAnswerDto(string? Decision, string? Reply);
    public sealed record RestrictionSettingDto(bool AutoEnabled, int MinFeedback, decimal MinRating, int FeedbackDays,
        int FailuresNeeded, int DaysBetween, int MinComplaints, int ComplaintDays, int? RestrictionDays);

    public partial class AdminController
    {
        private const int RestrictionTextLength = 1000;

        private static string? RestrictionText(string name, string? text) =>
            string.IsNullOrWhiteSpace(text) ? $"{name} is required."
            : text.Trim().Length > RestrictionTextLength ? $"{name} can be at most {RestrictionTextLength} characters." : null;

        private static bool ValidDays(int? days) => days is null or (>= 1 and <= 365);

        private static string RestrictionStatus(CourseRestriction r) =>
            r.EndedAt == null ? "Active" : r.EndType ?? "Restored";

        private static DateTime? AsUtc(DateTime? value) =>
            value is DateTime v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

        private async Task<List<object>> RestrictionRows(IReadOnlyCollection<CourseRestriction> rows)
        {
            var tutors = await db.TutorNames(rows.Select(r => r.TutorId));
            var courses = await db.CourseTitles(rows.Select(r => r.CourseId));
            return rows.Select(r => (object)new
            {
                r.RestrictionId,
                r.TutorId,
                tutorName = tutors.GetValueOrDefault(r.TutorId),
                r.CourseId,
                courseName = courses.GetValueOrDefault(r.CourseId),
                r.AverageRating,
                r.RatingCount,
                r.ComplaintCount,
                r.Reason,
                type = r.Source,
                startAt = AsUtc(r.StartAt),
                endAt = AsUtc(r.EndAt),
                endedAt = AsUtc(r.EndedAt),
                r.EndNote,
                status = RestrictionStatus(r),
                r.RequestStatus,
                r.RequestMessage,
                r.RequestReply
            }).ToList();
        }

        [HttpGet("restrictions")]
        public async Task<IActionResult> GetRestrictions(string? status)
        {
            var rows = await db.CourseRestrictions.AsNoTracking()
                .Where(r => status == "Active" ? r.EndedAt == null
                    : status == "Expired" || status == "Restored" ? r.EndType == status : true)
                .OrderBy(r => r.EndedAt != null).ThenByDescending(r => r.RestrictionId)
                .ToListAsync();
            return Ok(await RestrictionRows(rows));
        }

        /// <summary>Tutors and their verified courses, for a manual restriction.</summary>
        [HttpGet("restrictions/options")]
        public async Task<IActionResult> GetRestrictionOptions()
        {
            var rows = await (
                from tc in db.TutorCourses
                join t in db.Tutors on tc.TutorId equals t.TutorId
                join c in db.Courses on tc.CourseId equals c.CourseId
                where tc.GradeVerificationStatus == "Verified"
                      && !db.CourseRestrictions.Any(r => r.TutorId == tc.TutorId && r.CourseId == tc.CourseId && r.EndedAt == null)
                select new { t.TutorId, TutorName = t.User!.FullName, c.CourseId, c.CourseTitle }).ToListAsync();
            return Ok(rows.GroupBy(r => new { r.TutorId, r.TutorName }).OrderBy(g => g.Key.TutorName).Select(g => new
            {
                id = g.Key.TutorId,
                name = g.Key.TutorName,
                courses = g.OrderBy(x => x.CourseTitle).Select(x => new { id = x.CourseId, name = x.CourseTitle })
            }));
        }

        [HttpGet("restrictions/{id:int}")]
        public async Task<IActionResult> GetRestriction(int id)
        {
            var r = await db.CourseRestrictions.AsNoTracking().FirstOrDefaultAsync(x => x.RestrictionId == id);
            if (r == null) return NotFound(new { message = "Restriction not found." });

            var feedback = await db.Feedbacks.AsNoTracking()
                .Where(f => f.TutorId == r.TutorId && f.CourseId == r.CourseId && f.FeedbackBy == "Student")
                .OrderByDescending(f => f.FeedbackDate)
                .Select(f => new { f.FeedbackId, student = f.Student!.User!.FullName, f.Rating, f.Comment, f.FeedbackDate })
                .ToListAsync();
            var complaints = await (
                from c in db.CourseComplaints(r.TutorId, r.CourseId).AsNoTracking()
                join u in db.Users on c.ComplainantUserId equals u.UserId
                orderby c.ComplaintId descending
                select new
                {
                    c.ComplaintId, complainant = u.FullName, c.ComplaintReason, c.ComplaintDescription,
                    c.Status, c.IsUpheld, c.IsSerious, c.CreatedAt
                }).ToListAsync();
            var history = await (
                from h in db.CourseRestrictionHistories.AsNoTracking()
                join x in db.CourseRestrictions on h.RestrictionId equals x.RestrictionId
                where x.TutorId == r.TutorId && x.CourseId == r.CourseId
                orderby h.HistoryId descending
                select new
                {
                    h.HistoryId, h.RestrictionId, h.Action, h.Details, h.CreatedAt,
                    changedBy = db.Users.Where(u => u.UserId == h.ChangedByUserId).Select(u => u.FullName).FirstOrDefault()
                }).ToListAsync();

            return Ok(new
            {
                restriction = (await RestrictionRows(new[] { r }))[0],
                feedback = feedback.Select(f => new
                {
                    f.FeedbackId, f.student, f.Rating, f.Comment, date = AsUtc(f.FeedbackDate)
                }),
                complaints = complaints.Select(c => new
                {
                    c.ComplaintId, c.complainant, c.ComplaintReason, c.ComplaintDescription, c.Status,
                    c.IsUpheld, c.IsSerious, date = AsUtc(c.CreatedAt)
                }),
                history = history.Select(h => new
                {
                    h.HistoryId, h.Action, h.Details, date = AsUtc(h.CreatedAt), changedBy = h.changedBy ?? "System"
                })
            });
        }

        [HttpPost("restrictions")]
        public async Task<IActionResult> AddRestriction(ManualRestrictionDto dto,
            [FromServices] NotificationService notifications)
        {
            var error = RestrictionText("Reason", dto.Reason)
                        ?? (ValidDays(dto.Days) ? null : "Choose 1 to 365 days, or until restored.");
            if (error != null) return BadRequest(new { message = error });
            if (!await db.TutorCourses.AnyAsync(t => t.TutorId == dto.TutorId && t.CourseId == dto.CourseId))
                return NotFound(new { message = "This tutor does not teach that course." });

            const string already = "This course of the tutor is already restricted.";
            if (await db.IsCourseRestricted(dto.TutorId, dto.CourseId)) return Conflict(new { message = already });
            var evidence = await db.Evidence(dto.TutorId, dto.CourseId, await db.RestrictionSettings(), DateTime.UtcNow, null);
            try
            {
                var restriction = await db.Restrict(notifications, dto.TutorId, dto.CourseId, "Manual",
                    dto.Reason!.Trim(), dto.Days, evidence, AdminUserId());
                return Ok(new { message = "Course restricted.", restriction.RestrictionId });
            }
            catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
            {
                return Conflict(new { message = already });
            }
        }

        /// <summary>The restriction if it is still in force, otherwise the answer to send.</summary>
        private async Task<(CourseRestriction? Row, IActionResult? Error)> OpenRestriction(int id)
        {
            var r = await db.CourseRestrictions.FirstOrDefaultAsync(x => x.RestrictionId == id);
            if (r == null) return (null, NotFound(new { message = "Restriction not found." }));
            return r.EndedAt == null ? (r, null) : (null, Conflict(new { message = "This restriction has already ended." }));
        }

        [HttpPut("restrictions/{id:int}/restore")]
        public async Task<IActionResult> RestoreCourse(int id, RestrictionNoteDto dto,
            [FromServices] NotificationService notifications)
        {
            if (RestrictionText("A note", dto.Note) is string error) return BadRequest(new { message = error });
            var (r, problem) = await OpenRestriction(id);
            if (problem != null) return problem;
            await db.Lift(notifications, r!, "Restored", dto.Note!.Trim(), AdminUserId());
            return Ok(new { message = "Course restored." });
        }

        /// <summary>Days are added to the time left. No days means until restored.</summary>
        [HttpPut("restrictions/{id:int}/extend")]
        public async Task<IActionResult> ExtendRestriction(int id, ExtendRestrictionDto dto,
            [FromServices] NotificationService notifications)
        {
            if (!ValidDays(dto.Days)) return BadRequest(new { message = "Choose 1 to 365 days, or until restored." });
            var (r, problem) = await OpenRestriction(id);
            if (problem != null) return problem;
            if (r!.EndAt == null) return Conflict(new { message = "It already lasts until you restore it." });

            var now = DateTime.UtcNow;
            r.EndAt = dto.Days is int days ? (r.EndAt > now ? r.EndAt.Value : now).AddDays(days) : null;
            var until = r.EndAt is DateTime end ? $"until {end.AddHours(5):dd MMM yyyy}" : "until restored";
            db.CourseRestrictionHistories.Add(CourseRestrictionRules.Entry(r, "Extended", $"Now {until}.", AdminUserId()));
            await db.SaveChangesAsync();
            var names = await db.PairNames(r.TutorId, r.CourseId);
            await notifications.ToTutor(db, r.TutorId, "Course restriction extended",
                $"{names.Course} stays restricted {until}.", $"restriction:{id}:extended:{now:yyyyMMddHHmmss}");
            return Ok(new { message = "Restriction extended." });
        }

        [HttpPut("restrictions/{id:int}/reason")]
        public async Task<IActionResult> ChangeRestrictionReason(int id, RestrictionNoteDto dto)
        {
            if (RestrictionText("Reason", dto.Note) is string error) return BadRequest(new { message = error });
            var (r, problem) = await OpenRestriction(id);
            if (problem != null) return problem;
            db.CourseRestrictionHistories.Add(CourseRestrictionRules.Entry(r!, "ReasonChanged",
                $"Before: {r!.Reason}", AdminUserId()));
            r.Reason = dto.Note!.Trim();
            await db.SaveChangesAsync();
            return Ok(new { message = "Reason changed." });
        }

        [HttpPut("restrictions/{id:int}/restoration-request")]
        public async Task<IActionResult> AnswerRestorationRequest(int id, RestorationAnswerDto dto,
            [FromServices] NotificationService notifications)
        {
            if (dto.Decision is not ("Approve" or "Reject" or "MoreInfo"))
                return BadRequest(new { message = "Decision must be Approve, Reject or MoreInfo." });
            if (RestrictionText("A reply", dto.Reply) is string error) return BadRequest(new { message = error });
            var (r, problem) = await OpenRestriction(id);
            if (problem != null) return problem;
            if (r!.RequestStatus != "Pending")
                return Conflict(new { message = "There is no restoration request waiting for an answer." });

            var reply = dto.Reply!.Trim();
            r.RequestReply = reply;
            if (dto.Decision == "Approve")
            {
                r.RequestStatus = "Approved";
                await db.Lift(notifications, r, "Restored", reply, AdminUserId());
                return Ok(new { message = "Course restored." });
            }

            r.RequestStatus = dto.Decision == "Reject" ? "Rejected" : "MoreInfo";
            db.CourseRestrictionHistories.Add(CourseRestrictionRules.Entry(r, r.RequestStatus, reply, AdminUserId()));
            await db.SaveChangesAsync();
            var names = await db.PairNames(r.TutorId, r.CourseId);
            await notifications.ToTutor(db, r.TutorId,
                dto.Decision == "Reject" ? "Restoration request rejected" : "More information needed",
                $"{names.Course}: {reply}", $"restriction:{id}:answer:{DateTime.UtcNow:yyyyMMddHHmmss}");
            return Ok(new { message = "Answer sent." });
        }

        [HttpGet("restriction-settings")]
        public async Task<IActionResult> GetRestrictionSettings() => Ok(await db.RestrictionSettings());

        [HttpPut("restriction-settings")]
        public async Task<IActionResult> SaveRestrictionSettings(RestrictionSettingDto dto)
        {
            var error =
                dto.MinFeedback is < 1 or > 1000 ? "Minimum ratings must be 1 to 1000."
                : dto.MinRating is < 1 or > 5 ? "Minimum average rating must be 1 to 5."
                : dto.FeedbackDays is < 1 or > 3650 || dto.ComplaintDays is < 1 or > 3650 ? "Periods must be 1 to 3650 days."
                : dto.FailuresNeeded is < 1 or > 10 ? "Failed evaluations must be 1 to 10."
                : dto.DaysBetween is < 0 or > 365 ? "Days between evaluations must be 0 to 365."
                : dto.MinComplaints is < 1 or > 100 ? "Minimum complaints must be 1 to 100."
                : ValidDays(dto.RestrictionDays) ? null : "Choose 1 to 365 days, or until restored.";
            if (error != null) return BadRequest(new { message = error });

            var s = await db.CourseRestrictionSettings.FirstOrDefaultAsync();
            if (s == null) db.CourseRestrictionSettings.Add(s = new CourseRestrictionSetting());
            s.AutoEnabled = dto.AutoEnabled;
            s.MinFeedback = dto.MinFeedback;
            s.MinRating = dto.MinRating;
            s.FeedbackDays = dto.FeedbackDays;
            s.FailuresNeeded = dto.FailuresNeeded;
            s.DaysBetween = dto.DaysBetween;
            s.MinComplaints = dto.MinComplaints;
            s.ComplaintDays = dto.ComplaintDays;
            s.RestrictionDays = dto.RestrictionDays;
            s.UpdatedByUserId = AdminUserId();
            s.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return Ok(new { message = "Settings saved." });
        }
    }
}
