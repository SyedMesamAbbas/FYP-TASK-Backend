using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Request = HouseofTutorAPI.Models.Request;

namespace HouseofTutorAPI.Controllers
{
    public sealed class TutorLeaveDto
    {
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
        /// <summary>"HH:mm". Leave both empty for a full day.</summary>
        public string? StartTime { get; set; }
        public string? EndTime { get; set; }
        /// <summary>"Sun".."Sat" for a weekly day off.</summary>
        public string? WeekDay { get; set; }
        public string? Reason { get; set; }
        public string? Note { get; set; }
    }

    public sealed record AffectedClass(int? RequestId, string Kind, DateOnly Date, string Time, string Course,
        List<string> Students, List<int> StudentUserIds, bool CanMove, bool MoveRequested);

    // Holidays, weekly days off and the moving of classes that fall on them.
    public partial class TutorController
    {
        private static readonly string[] LeaveReasons = { "Personal Work", "Family Event", "Vacation", "Emergency", "Other" };
        private static readonly string[] WeekDays = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

        private async Task<Tutor?> LeaveTutor()
        {
            var userId = User.UserId();
            return userId == null ? null : await db.Tutors.AsNoTracking().FirstOrDefaultAsync(t => t.UserId == userId);
        }

        private async Task<string> UserName(int? userId) =>
            await db.Users.Where(u => u.UserId == userId).Select(u => u.FullName).FirstOrDefaultAsync() ?? "Your tutor";

        private static bool HasStarted(TutorLeave leave) =>
            leave.StartDate.ToDateTime(leave.StartTime ?? TimeOnly.MinValue) <= PakistanTime.Now();

        private static object Describe(TutorLeave l, string status) => new
        {
            leaveId = l.LeaveId,
            startDate = l.StartDate,
            endDate = l.EndDate,
            startTime = l.StartTime?.ToString("HH\\:mm"),
            endTime = l.EndTime?.ToString("HH\\:mm"),
            weekDay = l.WeekDay,
            type = l.StartTime == null ? "Full Day" : "Partial Day",
            reason = l.Reason,
            note = l.Note,
            status,
            canEdit = !HasStarted(l),
            canDelete = l.WeekDay != null || !HasStarted(l)
        };

        private static string Period(TutorLeave l)
        {
            var hours = l.StartTime == null ? "" : $" ({l.StartTime:HH\\:mm}-{l.EndTime:HH\\:mm})";
            if (l.WeekDay != null) return $"every {l.WeekDay}{hours}";
            return l.EndDate == l.StartDate
                ? $"on {l.StartDate:dd MMM yyyy}{hours}"
                : $"from {l.StartDate:dd MMM yyyy} to {l.EndDate:dd MMM yyyy}{hours}";
        }

        /// <summary>Checks a new or changed leave and builds the row to save.</summary>
        private async Task<(TutorLeave? Leave, string? Error)> ReadLeave(int tutorId, TutorLeaveDto dto, int? editing)
        {
            var today = DateOnly.FromDateTime(PakistanTime.Now());
            var reason = LeaveReasons.FirstOrDefault(r => r.Equals(dto.Reason?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (reason == null) return (null, "Choose a reason: " + string.Join(", ", LeaveReasons) + ".");
            if (dto.Note?.Trim().Length > 300) return (null, "The note can have up to 300 characters.");

            TimeOnly? start = null, end = null;
            if (!string.IsNullOrWhiteSpace(dto.StartTime) || !string.IsNullOrWhiteSpace(dto.EndTime))
            {
                if (!TimeOnly.TryParse(dto.StartTime, out var from) || !TimeOnly.TryParse(dto.EndTime, out var to))
                    return (null, "For a partial day give both the start and the end time.");
                if (to <= from) return (null, "The end time must be after the start time.");
                (start, end) = (from, to);
            }

            var weekDay = string.IsNullOrWhiteSpace(dto.WeekDay) ? null
                : WeekDays.FirstOrDefault(d => d.Equals(dto.WeekDay.Trim(), StringComparison.OrdinalIgnoreCase));
            if (weekDay == null && !string.IsNullOrWhiteSpace(dto.WeekDay)) return (null, "The weekday is not valid.");

            var leave = new TutorLeave
            {
                TutorId = tutorId, WeekDay = weekDay, StartTime = start, EndTime = end, Reason = reason,
                Note = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim(), StartDate = today
            };
            if (weekDay == null)
            {
                if (dto.StartDate == null || dto.EndDate == null) return (null, "Choose the start and end date.");
                if (dto.EndDate < dto.StartDate) return (null, "The end date cannot be before the start date.");
                if (dto.StartDate < today) return (null, "The leave cannot start in the past.");
                if (dto.EndDate.Value.DayNumber - dto.StartDate.Value.DayNumber > 365)
                    return (null, "A leave can be at most one year long.");
                leave.StartDate = dto.StartDate.Value;
                leave.EndDate = dto.EndDate.Value;
                if (start != null && leave.StartDate.ToDateTime(start.Value) <= PakistanTime.Now())
                    return (null, "This start time has already passed.");
            }

            var others = await db.TutorLeaves.AsNoTracking()
                .Where(l => l.TutorId == tutorId && l.LeaveId != (editing ?? 0)).ToListAsync();
            bool TimesCross(TutorLeave o) => o.StartTime == null || start == null || (start < o.EndTime && o.StartTime < end);
            var overlap = others.FirstOrDefault(o => TimesCross(o) && (weekDay != null
                ? o.WeekDay == weekDay
                : o.WeekDay == null && o.StartDate <= leave.EndDate && leave.StartDate <= o.EndDate));
            return overlap == null ? (leave, null) : (null, $"This overlaps your leave {Period(overlap)}.");
        }

        /// <summary>Booked classes still to come that fall on a leave. Nothing is changed.</summary>
        private async Task<List<AffectedClass>> ClassesDuring(int tutorId, TutorLeave leave)
        {
            var now = PakistanTime.Now();
            var today = DateOnly.FromDateTime(now);
            var calendar = new LeaveCalendar(new[] { leave });
            bool Hit(DateOnly date, TimeOnly start, TimeOnly end) => date.ToDateTime(start) > now && calendar.IsOff(date, start, end);

            var courses = await db.Courses.AsNoTracking().ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle);
            string Course(int? id) => id is int key && courses.TryGetValue(key, out var title) ? title ?? "Class" : "Class";

            var rows = (await db.Requests.AsNoTracking()
                    .Where(r => r.TutorId == tutorId && r.Status == "Accepted" && r.ClassDate >= today).ToListAsync())
                .Where(r => ClassRules.TryClassTime(r.Time, out var s, out var e) && Hit(r.ClassDate!.Value, s, e))
                .ToList();
            var ids = rows.Select(r => (int?)r.RequestId).ToList();
            var asked = (await db.Requests.AsNoTracking()
                    .Where(r => ids.Contains(r.ParentRequestId)
                                && (r.Status == "RequestedByTutor" || r.Status == "RequestedByStudent" || r.Status == TutorLeaves.AwaitingGroup))
                    .Select(r => r.ParentRequestId).ToListAsync()).ToHashSet();

            var makeups = (await db.MakeupClasses.AsNoTracking().Include(m => m.Students)
                    .Where(m => m.TutorId == tutorId && m.Status != "Cancelled" && m.ClassDate >= today).ToListAsync())
                .Where(m => Hit(m.ClassDate, m.StartTime, m.EndTime)).ToList();
            var groupClasses = (await db.GroupClasses.AsNoTracking()
                    .Where(c => c.TutorId == tutorId && c.Status != "Cancelled" && c.ClassDate >= today).ToListAsync())
                .Where(c => Hit(c.ClassDate, c.StartTime, c.EndTime)
                            && !rows.Any(r => r.StudyGroupId == c.StudyGroupId && r.ClassDate == c.ClassDate))
                .ToList();
            var groupIds = groupClasses.Select(c => c.StudyGroupId).ToList();
            var members = await db.StudyGroupMembers.AsNoTracking()
                .Where(m => groupIds.Contains(m.StudyGroupId) && m.Status == "Active").ToListAsync();

            var studentIds = rows.Where(r => r.StudentId != null).Select(r => r.StudentId!.Value)
                .Concat(makeups.SelectMany(m => m.Students.Select(s => s.StudentId)))
                .Concat(members.Select(m => m.StudentId)).Distinct().ToList();
            var people = await (from s in db.Students
                                join u in db.Users on s.UserId equals u.UserId
                                where studentIds.Contains(s.StudentId)
                                select new { s.StudentId, u.UserId, u.FullName })
                .ToDictionaryAsync(x => x.StudentId);

            AffectedClass Entry(int? requestId, string kind, DateOnly date, string time, int? courseId,
                IEnumerable<int> students, bool canMove, bool moveRequested)
            {
                var known = students.Distinct().Where(people.ContainsKey).Select(id => people[id]).ToList();
                return new AffectedClass(requestId, kind, date, time, Course(courseId),
                    known.Select(p => p.FullName ?? "Student").ToList(), known.Select(p => p.UserId).ToList(),
                    canMove, moveRequested);
            }

            var result = rows.Where(r => r.StudyGroupId == null)
                .Select(r => Entry(r.RequestId, "One-to-one", r.ClassDate!.Value, r.Time ?? "", r.CourseId,
                    r.StudentId is int s ? new[] { s } : Array.Empty<int>(), true, asked.Contains(r.RequestId)))
                .ToList();
            result.AddRange(rows.Where(r => r.StudyGroupId != null)
                .GroupBy(r => new { r.StudyGroupId, r.ClassDate, r.Time })
                .Select(g => Entry(g.First().RequestId, "Group", g.Key.ClassDate!.Value, g.Key.Time ?? "", g.First().CourseId,
                    g.Where(r => r.StudentId != null).Select(r => r.StudentId!.Value), true,
                    g.Any(r => asked.Contains(r.RequestId)))));
            result.AddRange(groupClasses.Select(c => Entry(null, "Group", c.ClassDate,
                $"{c.StartTime:HH\\:mm}-{c.EndTime:HH\\:mm}", c.CourseId,
                members.Where(m => m.StudyGroupId == c.StudyGroupId).Select(m => m.StudentId), false, false)));
            result.AddRange(makeups.Select(m => Entry(null, "Make-up", m.ClassDate,
                $"{m.StartTime:HH\\:mm}-{m.EndTime:HH\\:mm}", m.CourseId,
                m.Students.Where(s => s.InvitationStatus != "Rejected").Select(s => s.StudentId), false, false)));
            return result.OrderBy(c => c.Date).ThenBy(c => c.Time).ToList();
        }

        private async Task TellStudents(Tutor tutor, TutorLeave leave, IEnumerable<AffectedClass> classes, string change)
        {
            var name = await UserName(tutor.UserId);
            var perStudent = classes.SelectMany(c => c.StudentUserIds.Select(id => (UserId: id, Class: c)))
                .GroupBy(x => (x.UserId, x.Class.Course));
            var stamp = DateTime.UtcNow.Ticks;
            foreach (var group in perStudent)
            {
                var dates = group.Select(x => $"{x.Class.Date:dd MMM} {x.Class.Time}").Distinct().ToList();
                var list = string.Join(", ", dates.Take(3)) + (dates.Count > 3 ? $" and {dates.Count - 3} more" : "");
                var message = change switch
                {
                    "removed" => $"{name} cancelled the leave {Period(leave)}. Your {group.Key.Course} class ({list}) goes ahead as booked.",
                    "changed" => $"{name} changed a leave, now {Period(leave)}. Affected {group.Key.Course} class: {list}. It stays booked unless you accept a new time.",
                    _ => $"{name} is on leave {Period(leave)}. Affected {group.Key.Course} class: {list}. It stays booked unless you accept a new time."
                };
                await _notificationService.TryCreateAsync(group.Key.UserId, "TutorLeave", "Tutor leave", message,
                    $"leave:{leave.LeaveId}:{stamp}:{group.Key.Course}:{group.Key.UserId}", "StudentAllClasses", leave.LeaveId);
            }
        }

        /// <summary>Reschedule and preschedule requests of this tutor, with their status.</summary>
        [Authorize(Roles = "Tutor"), HttpGet("schedule-requests")]
        public async Task<IActionResult> ScheduleRequestList()
        {
            var tutor = await LeaveTutor();
            if (tutor == null) return NotFound(new { message = "Tutor not found." });
            return Ok(new { requests = await db.ScheduleRequests("Tutor", tutor.TutorId) });
        }

        [Authorize(Roles = "Tutor"), HttpGet("leaves")]
        public async Task<IActionResult> Leaves()
        {
            var tutor = await LeaveTutor();
            if (tutor == null) return NotFound(new { message = "Tutor not found." });
            var all = await db.TutorLeaves.AsNoTracking().Where(l => l.TutorId == tutor.TutorId).ToListAsync();
            var now = PakistanTime.Now();
            string Status(TutorLeave l) => l.WeekDay != null ? "Weekly"
                : l.EndDate!.Value.ToDateTime(l.EndTime ?? TimeOnly.MaxValue) < now ? "Past"
                : HasStarted(l) ? "Current" : "Upcoming";
            var list = all.OrderBy(l => l.StartDate).ThenBy(l => l.StartTime).ToList();
            List<object> Of(string status) => list.Where(l => Status(l) == status).Select(l => Describe(l, status)).ToList();
            var past = Of("Past");
            past.Reverse();
            return Ok(new { current = Of("Current"), upcoming = Of("Upcoming"), past, weekly = Of("Weekly") });
        }

        /// <summary>The classes a leave would affect, before it is saved.</summary>
        [Authorize(Roles = "Tutor"), HttpPost("leaves/check")]
        public async Task<IActionResult> CheckLeave([FromBody] TutorLeaveDto dto, [FromQuery] int? editing = null)
        {
            var tutor = await LeaveTutor();
            if (tutor == null) return NotFound(new { message = "Tutor not found." });
            var (leave, error) = await ReadLeave(tutor.TutorId, dto, editing);
            if (leave == null) return BadRequest(new { message = error });
            return Ok(new { affected = await ClassesDuring(tutor.TutorId, leave) });
        }

        [Authorize(Roles = "Tutor"), HttpGet("leaves/{id:int}/affected")]
        public async Task<IActionResult> LeaveClasses(int id)
        {
            var tutor = await LeaveTutor();
            var leave = await db.TutorLeaves.AsNoTracking().FirstOrDefaultAsync(l => l.LeaveId == id);
            if (tutor == null || leave == null || leave.TutorId != tutor.TutorId) return NotFound(new { message = "Leave not found." });
            return Ok(new { affected = await ClassesDuring(tutor.TutorId, leave) });
        }

        [Authorize(Roles = "Tutor"), HttpPost("leaves")]
        public async Task<IActionResult> AddLeave([FromBody] TutorLeaveDto dto)
        {
            var tutor = await LeaveTutor();
            if (tutor == null) return NotFound(new { message = "Tutor not found." });
            var (leave, error) = await ReadLeave(tutor.TutorId, dto, null);
            if (leave == null) return BadRequest(new { message = error });
            leave.CreatedAt = PakistanTime.Now();
            db.TutorLeaves.Add(leave);
            await db.SaveChangesAsync();
            var affected = await ClassesDuring(tutor.TutorId, leave);
            await TellStudents(tutor, leave, affected, "added");
            return Ok(new { message = "Leave saved.", leaveId = leave.LeaveId, affected });
        }

        [Authorize(Roles = "Tutor"), HttpPut("leaves/{id:int}")]
        public async Task<IActionResult> EditLeave(int id, [FromBody] TutorLeaveDto dto)
        {
            var tutor = await LeaveTutor();
            var stored = await db.TutorLeaves.FirstOrDefaultAsync(l => l.LeaveId == id);
            if (tutor == null || stored == null || stored.TutorId != tutor.TutorId) return NotFound(new { message = "Leave not found." });
            if (HasStarted(stored)) return Conflict(new { message = "This leave has already started and cannot be edited." });
            var (leave, error) = await ReadLeave(tutor.TutorId, dto, id);
            if (leave == null) return BadRequest(new { message = error });

            var before = await ClassesDuring(tutor.TutorId, stored);
            (stored.StartDate, stored.EndDate, stored.StartTime, stored.EndTime) = (leave.StartDate, leave.EndDate, leave.StartTime, leave.EndTime);
            (stored.WeekDay, stored.Reason, stored.Note) = (leave.WeekDay, leave.Reason, leave.Note);
            await db.SaveChangesAsync();
            var affected = await ClassesDuring(tutor.TutorId, stored);
            var both = affected.Concat(before).DistinctBy(c => (c.RequestId, c.Kind, c.Date, c.Time)).ToList();
            await TellStudents(tutor, stored, both, "changed");
            return Ok(new { message = "Leave updated.", leaveId = stored.LeaveId, affected });
        }

        [Authorize(Roles = "Tutor"), HttpDelete("leaves/{id:int}")]
        public async Task<IActionResult> DeleteLeave(int id)
        {
            var tutor = await LeaveTutor();
            var stored = await db.TutorLeaves.FirstOrDefaultAsync(l => l.LeaveId == id);
            if (tutor == null || stored == null || stored.TutorId != tutor.TutorId) return NotFound(new { message = "Leave not found." });
            if (stored.WeekDay == null && HasStarted(stored))
                return Conflict(new { message = "This leave has already started and cannot be deleted." });
            var affected = await ClassesDuring(tutor.TutorId, stored);
            db.TutorLeaves.Remove(stored);
            await db.SaveChangesAsync();
            await TellStudents(tutor, stored, affected, "removed");
            return Ok(new { message = "Leave removed." });
        }


    }
}
