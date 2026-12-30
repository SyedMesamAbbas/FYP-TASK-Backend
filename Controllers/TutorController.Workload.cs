using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Request = HouseofTutorAPI.Models.Request;

namespace HouseofTutorAPI.Controllers
{
    // Daily and weekly workload of the logged-in tutor. Read only.
    public partial class TutorController
    {
        private const int UpcomingShown = 10;

        [HttpGet("workload")]
        [Authorize(Roles = "Tutor")]
        public async Task<IActionResult> GetWorkload([FromQuery] DateOnly? date)
        {
            var userId = User.UserId();
            var tutor = await db.Tutors.AsNoTracking().FirstOrDefaultAsync(t => t.UserId == userId);
            if (tutor == null) return NotFound(new { message = "Tutor not found" });

            var now = PakistanTime.Now();
            var today = DateOnly.FromDateTime(now);
            var selected = date ?? today;
            if (selected.Year < 2000 || selected.Year > 2100)
                return BadRequest(new { message = "Choose a date between 2000 and 2100." });
            var monday = selected.AddDays(-(((int)selected.DayOfWeek + 6) % 7));
            var from = monday < today ? monday : today;

            var (sessions, cancelled) = await WorkSessions(tutor.TutorId, from);
            var schedule = await db.Schedules.AsNoTracking().Where(s => s.TutorId == tutor.TutorId).ToListAsync();
            var leaves = await db.TutorLeaves.AsNoTracking().Where(l => l.TutorId == tutor.TutorId).ToListAsync();

            var days = Enumerable.Range(0, 7).Select(i => monday.AddDays(i))
                .Select(d => Workload.Day(d, sessions, schedule, leaves, cancelled.GetValueOrDefault(d), now))
                .ToList();
            var day = days.Single(d => d.Date == selected);
            var week = Workload.Week(days, now);
            var upcoming = sessions.Where(s => !s.Completed && s.Date.ToDateTime(s.End) > now)
                .OrderBy(s => s.Date).ThenBy(s => s.Start).Take(UpcomingShown).ToList();

            // Names and rooms, only for the classes that are shown.
            var shown = day.Sessions.Concat(upcoming).ToList();
            var courseIds = shown.Select(s => s.CourseId).Distinct().ToList();
            var studentIds = shown.Where(s => s.StudentId != null).Select(s => s.StudentId!.Value).Distinct().ToList();
            var groupIds = shown.Where(s => s.GroupId != null).Select(s => s.GroupId!.Value).Distinct().ToList();
            var courses = await db.Courses.AsNoTracking().Where(c => courseIds.Contains(c.CourseId))
                .ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle);
            var students = await db.Students.AsNoTracking().Where(s => studentIds.Contains(s.StudentId))
                .Select(s => new { s.StudentId, s.User.FullName })
                .ToDictionaryAsync(s => s.StudentId, s => s.FullName);
            var groups = await db.StudyGroups.AsNoTracking().Where(g => groupIds.Contains(g.StudyGroupId))
                .ToDictionaryAsync(g => g.StudyGroupId, g => g.GroupName);
            var places = await db.ClassPlaces(shown.Where(s => s.RequestId != null).Select(s => s.RequestId!.Value));

            object Show(WorkSession s) => new
            {
                requestId = s.RequestId,
                kind = s.Kind,
                name = s.GroupId is int g ? groups.GetValueOrDefault(g) : students.GetValueOrDefault(s.StudentId ?? 0),
                course = courses.GetValueOrDefault(s.CourseId),
                date = s.Date,
                start = s.Start.ToString("HH\\:mm"),
                end = s.End.ToString("HH\\:mm"),
                minutes = (int)Math.Round((s.End - s.Start).TotalMinutes),
                mode = tutor.TeachingMode,
                room = s.RequestId is int id ? places.GetValueOrDefault(id)?.RoomName : null,
                status = s.Completed ? "Completed" : s.Date.ToDateTime(s.End) > now ? "Upcoming" : "Not recorded"
            };

            return Ok(new
            {
                today,
                date = selected,
                weekStart = monday,
                weekEnd = monday.AddDays(6),
                mode = tutor.TeachingMode,
                hasAvailability = schedule.Count > 0,
                day = new { totals = day.Totals, warnings = day.Warnings, sessions = day.Sessions.Select(Show) },
                week = new
                {
                    totals = week.Totals,
                    warnings = week.Warnings,
                    days = days.Select(d => new { date = d.Date, totals = d.Totals, warnings = d.Warnings.Count })
                },
                upcoming = upcoming.Select(Show),
                activeStudents = await ActiveStudents(tutor.TutorId)
            });
        }

        /// <summary>
        /// The tutor's classes from a date on, one per booked date and time, and the number of
        /// cancelled classes on each date. A moved class is only at its new date ("Rescheduled"
        /// rows and unanswered requests are not classes).
        /// </summary>
        private async Task<(List<WorkSession> Sessions, Dictionary<DateOnly, int> Cancelled)> WorkSessions(
            int tutorId, DateOnly from)
        {
            var rows = await db.Requests.AsNoTracking()
                .Where(r => r.TutorId == tutorId && r.CourseId != null && r.ClassDate >= from
                            && (r.Status == "Accepted" || r.Status == "Complete" || r.Status == "Cancelled"))
                .ToListAsync();
            var groups = await db.StudyGroups.AsNoTracking().Where(g => g.TutorId == tutorId).ToListAsync();

            // The same test GroupSchedule uses: the group's own rows, or its creator's rows.
            int? GroupOf(Request r) => r.StudyGroupId ?? groups.FirstOrDefault(g =>
                !g.Ended() && g.CourseId == r.CourseId && g.CreatedByStudentId == r.StudentId)?.StudyGroupId;

            var classes = new List<WorkSession>();
            var cancelledRows = new List<WorkSession>();
            foreach (var r in rows)
            {
                if (!ClassRules.TryClassTime(r.Time, out var start, out var end)) continue;
                var group = GroupOf(r);
                if (group == null && r.StudentId == null) continue;
                var session = new WorkSession(r.ClassDate!.Value, start, end, r.Status == "Complete",
                    group == null ? "One-to-one" : "Group", r.CourseId!.Value,
                    group == null ? r.StudentId : null, group, r.RequestId);
                (r.Status == "Cancelled" ? cancelledRows : classes).Add(session);
            }

            static object Key(WorkSession s) => (s.Date, s.Start, s.End, s.CourseId, s.StudentId, s.GroupId);
            var sessions = classes.GroupBy(Key)
                .Select(g => g.First() with { Completed = g.All(s => s.Completed) }).ToList();

            // Group and make-up classes recorded for attendance.
            var held = await db.GroupClasses.AsNoTracking()
                .Where(c => c.TutorId == tutorId && c.ClassDate >= from).ToListAsync();
            foreach (var c in held.Where(c => c.Status != "Cancelled"))
                if (!sessions.Any(s => s.GroupId == c.StudyGroupId && s.Date == c.ClassDate
                        && s.Start < c.EndTime && c.StartTime < s.End))
                    sessions.Add(new WorkSession(c.ClassDate, c.StartTime, c.EndTime, c.Status == "Completed",
                        "Group", c.CourseId, null, c.StudyGroupId, null));

            var makeups = await db.MakeupClasses.AsNoTracking()
                .Where(m => m.TutorId == tutorId && m.ClassDate >= from && m.Status != "Cancelled").ToListAsync();
            sessions.AddRange(makeups.Select(m => new WorkSession(m.ClassDate, m.StartTime, m.EndTime,
                m.Status == "Completed", "Make-up", m.CourseId, null, m.StudyGroupId, null)));

            // A cancelled booking that another class replaced is not reported as cancelled.
            var cancelled = cancelledRows.GroupBy(Key).Select(g => g.First())
                .Where(c => !sessions.Any(s => s.Date == c.Date && s.Start == c.Start
                                               && s.StudentId == c.StudentId && s.GroupId == c.GroupId))
                .GroupBy(c => c.Date).ToDictionary(g => g.Key, g => g.Count());

            return (sessions, cancelled);
        }

        /// <summary>
        /// Students with an ongoing enrolment with this tutor, or in one of the tutor's unfinished
        /// study groups, whose account is active. Each student is counted once.
        /// </summary>
        private async Task<object> ActiveStudents(int tutorId)
        {
            var taught = (await db.FeedbackEnrolments(FeedbackRules.Tutor, tutorId: tutorId))
                .Where(e => e.Status == "Ongoing")
                .Select(e => (e.StudentId, e.CourseId)).ToList();

            var members = await (from m in db.StudyGroupMembers
                                 join g in db.StudyGroups on m.StudyGroupId equals g.StudyGroupId
                                 where g.TutorId == tutorId && m.Status == "Active"
                                       && g.Status != "Completed" && g.Status != "Cancelled"
                                 select new { m.StudentId, g.CourseId }).ToListAsync();
            taught.AddRange(members.Select(m => (m.StudentId, m.CourseId)));

            var studentIds = taught.Select(t => t.StudentId).Distinct().ToList();
            var courseIds = taught.Select(t => t.CourseId).Distinct().ToList();
            var names = await db.Students.AsNoTracking()
                .Where(s => studentIds.Contains(s.StudentId) && s.User.AccountStatus == "Active")
                .Select(s => new { s.StudentId, s.User.FullName }).ToListAsync();
            var courses = await db.Courses.AsNoTracking().Where(c => courseIds.Contains(c.CourseId))
                .ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle);

            var list = names.OrderBy(n => n.FullName).Select(n => new
            {
                studentId = n.StudentId,
                name = n.FullName,
                courses = taught.Where(t => t.StudentId == n.StudentId).Select(t => t.CourseId).Distinct()
                    .Select(id => courses.GetValueOrDefault(id)).OrderBy(c => c).ToList()
            }).ToList();

            return new { count = list.Count, students = list };
        }
    }
}
