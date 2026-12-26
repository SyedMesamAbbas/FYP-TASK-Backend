using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    /// <summary>Students asking each other for, and recommending, tutors.</summary>
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class RecommendationController : ControllerBase
    {
        private const string NotificationType = "TutorRecommendation";
        private const string StudentScreen = "StudentRecommendations";

        private readonly HouseofTutorContext db;
        private readonly NotificationService notifications;

        public RecommendationController(HouseofTutorContext _db, NotificationService _notifications)
        {
            db = _db;
            notifications = _notifications;
        }

        private sealed record Me(int StudentId, int UserId, string Name);

        private async Task<Me?> CurrentStudent()
        {
            var userId = User.UserId();

            return await (
                from s in db.Students
                join u in db.Users on s.UserId equals u.UserId
                where u.UserId == userId
                select new Me(s.StudentId, u.UserId, u.FullName!)
            ).FirstOrDefaultAsync();
        }

        private IActionResult NotAStudent() => StatusCode(403, new { message = "Only students can use recommendations." });

        // ---------------- ASKING ----------------

        /// <summary>Students who are learning or have completed the course.</summary>
        [HttpGet("classmates/{courseId}")]
        public async Task<IActionResult> Classmates(int courseId)
        {
            var me = await CurrentStudent();
            if (me == null) return NotAStudent();

            var studied = db.StudiedClasses().Where(r => r.CourseId == courseId);

            var students = await (
                from s in db.Students
                join u in db.Users on s.UserId equals u.UserId
                where s.StudentId != me.StudentId && u.AccountStatus == "Active" &&
                      studied.Any(r => r.StudentId == s.StudentId)
                orderby u.FullName
                select new
                {
                    student_id = s.StudentId,
                    name = u.FullName,
                    is_friend = db.StudentFriends.Any(f => f.Status == "Accepted" &&
                        ((f.StudentId == me.StudentId && f.FriendStudentId == s.StudentId) ||
                         (f.StudentId == s.StudentId && f.FriendStudentId == me.StudentId))),
                    already_asked = db.TutorRecommendations.Any(x => x.Status == Recommendations.Asked &&
                        x.ReceiverStudentId == me.StudentId && x.RecommenderStudentId == s.StudentId &&
                        x.CourseId == courseId)
                }
            ).ToListAsync();

            return Ok(new { students = students.OrderByDescending(x => x.is_friend) });
        }

        [HttpPost("ask")]
        public async Task<IActionResult> Ask([FromBody] AskRecommendationDto dto)
        {
            var me = await CurrentStudent();
            if (me == null) return NotAStudent();

            var course = await db.Courses.FirstOrDefaultAsync(c => c.CourseId == dto.courseId);
            var ids = (dto.studentIds ?? new List<int>()).Distinct().Where(x => x != me.StudentId).ToList();

            if (course == null || ids.Count == 0)
                return BadRequest(new { message = "Choose a course and at least one student." });

            var classmates = await db.StudiedClasses()
                .Where(r => r.CourseId == dto.courseId && ids.Contains(r.StudentId!.Value))
                .Select(r => r.StudentId!.Value).Distinct().ToListAsync();

            if (classmates.Count != ids.Count)
                return BadRequest(new { message = $"You can only ask students who study or studied {course.CourseTitle}." });

            var waiting = await db.TutorRecommendations
                .Where(x => x.ReceiverStudentId == me.StudentId && x.CourseId == dto.courseId &&
                            x.Status == Recommendations.Asked)
                .Select(x => x.RecommenderStudentId).ToListAsync();

            var rows = ids.Except(waiting).Select(id => new TutorRecommendation
            {
                ReceiverStudentId = me.StudentId,
                RecommenderStudentId = id,
                CourseId = dto.courseId,
                Status = Recommendations.Asked,
                AskedDate = DateTime.UtcNow
            }).ToList();

            if (rows.Count == 0)
                return BadRequest(new { message = "You already asked. Please wait for an answer." });

            db.TutorRecommendations.AddRange(rows);
            await db.SaveChangesAsync();

            foreach (var row in rows)
            {
                await Notify(await StudentUserId(row.RecommenderStudentId), "Tutor recommendation wanted",
                    $"{me.Name} asks you to recommend a tutor for {course.CourseTitle}.",
                    $"rec-{row.RecommendationId}-asked", StudentScreen);
            }

            return Ok(new { message = rows.Count == 1 ? "Your request was sent." : $"Your request was sent to {rows.Count} students." });
        }

        // ---------------- RECOMMENDING ----------------

        /// <summary>Answers a student's question.</summary>
        [HttpPost("answer/{id}")]
        public async Task<IActionResult> Answer(int id, [FromBody] AnswerRecommendationDto dto)
        {
            var me = await CurrentStudent();
            if (me == null) return NotAStudent();

            var row = await db.TutorRecommendations.FirstOrDefaultAsync(x =>
                x.RecommendationId == id && x.RecommenderStudentId == me.StudentId &&
                x.Status == Recommendations.Asked);

            if (row == null)
                return NotFound(new { message = "This request is no longer waiting." });

            return await Recommend(me, row.ReceiverStudentId, row.CourseId, dto.tutorId, dto.message);
        }

        /// <summary>Recommends a tutor without being asked.</summary>
        [HttpPost("send")]
        public async Task<IActionResult> Send([FromBody] SendRecommendationDto dto)
        {
            var me = await CurrentStudent();
            if (me == null) return NotAStudent();

            if (dto.studentId == me.StudentId || !await db.Students.AnyAsync(s => s.StudentId == dto.studentId))
                return BadRequest(new { message = "Choose another student." });

            return await Recommend(me, dto.studentId, dto.courseId, dto.tutorId, dto.message);
        }

        private async Task<IActionResult> Recommend(Me me, int receiverId, int courseId, int tutorId, string? message)
        {
            message = string.IsNullOrWhiteSpace(message) ? null : message.Trim();

            if (message?.Length > 255)
                return BadRequest(new { message = "The message can be at most 255 characters." });

            if (!await db.StudiedClasses().AnyAsync(r =>
                    r.StudentId == me.StudentId && r.TutorId == tutorId && r.CourseId == courseId))
                return BadRequest(new { message = "You can only recommend a tutor who teaches or taught you this course." });

            var tutor = await (
                from t in db.Tutors
                join u in db.Users on t.UserId equals u.UserId
                where t.TutorId == tutorId && (t.Status == "Approved" || t.Status == "Active") &&
                      u.AccountStatus == "Active"
                select new { u.UserId, u.FullName }
            ).FirstOrDefaultAsync();

            if (tutor == null)
                return BadRequest(new { message = "This tutor is not available any more." });

            var existing = await db.TutorRecommendations
                .Where(x => x.ReceiverStudentId == receiverId && x.RecommenderStudentId == me.StudentId &&
                            x.CourseId == courseId)
                .ToListAsync();

            if (existing.Any(x => x.Status == Recommendations.Recommended && x.TutorId == tutorId))
                return BadRequest(new { message = "You already recommended this tutor to this student." });

            // A waiting question from this student is answered by this recommendation.
            var row = existing.FirstOrDefault(x => x.Status == Recommendations.Asked);

            if (row == null)
            {
                row = new TutorRecommendation
                {
                    ReceiverStudentId = receiverId,
                    RecommenderStudentId = me.StudentId,
                    CourseId = courseId
                };
                db.TutorRecommendations.Add(row);
            }

            row.TutorId = tutorId;
            row.Message = message;
            row.Status = Recommendations.Recommended;
            row.RecommendedDate = DateTime.UtcNow;
            await db.SaveChangesAsync();

            var courseTitle = await db.Courses.Where(c => c.CourseId == courseId)
                .Select(c => c.CourseTitle).FirstOrDefaultAsync();
            var receiverUserId = await StudentUserId(receiverId);
            var receiverName = await db.Users.Where(u => u.UserId == receiverUserId)
                .Select(u => u.FullName).FirstOrDefaultAsync();

            await Notify(receiverUserId, "Tutor recommended to you",
                $"{me.Name} recommended you {tutor.FullName} for {courseTitle}.",
                $"rec-{row.RecommendationId}-done", StudentScreen);
            await Notify(tutor.UserId, "A student recommended you",
                $"{me.Name} recommended you for {courseTitle} to {receiverName}.",
                $"rec-{row.RecommendationId}-tutor", null);

            return Ok(new { message = $"Recommendation sent to {receiverName}." });
        }

        [HttpPost("decline/{id}")]
        public async Task<IActionResult> Decline(int id)
        {
            var me = await CurrentStudent();
            if (me == null) return NotAStudent();

            var row = await db.TutorRecommendations.FirstOrDefaultAsync(x =>
                x.RecommendationId == id && x.RecommenderStudentId == me.StudentId &&
                x.Status == Recommendations.Asked);

            if (row == null)
                return NotFound(new { message = "This request is no longer waiting." });

            row.Status = Recommendations.Declined;
            await db.SaveChangesAsync();

            var courseTitle = await db.Courses.Where(c => c.CourseId == row.CourseId)
                .Select(c => c.CourseTitle).FirstOrDefaultAsync();

            await Notify(await StudentUserId(row.ReceiverStudentId), "No recommendation",
                $"{me.Name} could not recommend a tutor for {courseTitle}.",
                $"rec-{row.RecommendationId}-declined", StudentScreen);

            return Ok(new { message = "Request declined." });
        }

        // ---------------- LISTS ----------------

        /// <summary>Recommendations I received, and my questions not yet answered.</summary>
        [HttpGet("for-me")]
        public async Task<IActionResult> ForMe()
        {
            var me = await CurrentStudent();
            if (me == null) return NotAStudent();

            var rows = await (
                from x in db.TutorRecommendations
                join c in db.Courses on x.CourseId equals c.CourseId
                join s in db.Students on x.RecommenderStudentId equals s.StudentId
                join u in db.Users on s.UserId equals u.UserId
                where x.ReceiverStudentId == me.StudentId
                orderby x.RecommendedDate ?? x.AskedDate descending
                select new
                {
                    id = x.RecommendationId,
                    status = x.Status,
                    course_id = x.CourseId,
                    course_name = c.CourseTitle,
                    student_name = u.FullName,
                    message = x.Message,
                    date = x.RecommendedDate ?? x.AskedDate,
                    tutor_id = x.TutorId,
                    tutor_name = db.Tutors.Where(t => t.TutorId == x.TutorId)
                        .Select(t => t.User.FullName).FirstOrDefault(),
                    teaching_mode = db.Tutors.Where(t => t.TutorId == x.TutorId)
                        .Select(t => t.TeachingMode).FirstOrDefault()
                }
            ).ToListAsync();

            return Ok(new { items = rows });
        }

        /// <summary>Students waiting for my answer, with the tutors I can recommend to each.</summary>
        [HttpGet("requests-to-me")]
        public async Task<IActionResult> RequestsToMe()
        {
            var me = await CurrentStudent();
            if (me == null) return NotAStudent();

            var asked = await (
                from x in db.TutorRecommendations
                join c in db.Courses on x.CourseId equals c.CourseId
                join s in db.Students on x.ReceiverStudentId equals s.StudentId
                join u in db.Users on s.UserId equals u.UserId
                where x.RecommenderStudentId == me.StudentId && x.Status == Recommendations.Asked
                orderby x.AskedDate descending
                select new
                {
                    id = x.RecommendationId,
                    course_id = x.CourseId,
                    course_name = c.CourseTitle,
                    student_name = u.FullName,
                    date = x.AskedDate
                }
            ).ToListAsync();

            var studied = await (
                from r in db.StudiedClasses()
                join t in db.Tutors on r.TutorId equals t.TutorId
                join u in db.Users on t.UserId equals u.UserId
                where r.StudentId == me.StudentId && (t.Status == "Approved" || t.Status == "Active") &&
                      u.AccountStatus == "Active"
                select new { course_id = r.CourseId!.Value, tutor_id = t.TutorId, tutor_name = u.FullName }
            ).Distinct().ToListAsync();

            return Ok(new
            {
                items = asked.Select(x => new
                {
                    x.id,
                    x.course_id,
                    x.course_name,
                    x.student_name,
                    x.date,
                    tutors = studied.Where(t => t.course_id == x.course_id)
                        .Select(t => new { t.tutor_id, t.tutor_name })
                })
            });
        }

        private async Task<int> StudentUserId(int studentId) =>
            await db.Students.Where(s => s.StudentId == studentId).Select(s => s.UserId).FirstOrDefaultAsync() ?? 0;

        private Task Notify(int userId, string title, string message, string key, string? screen) =>
            notifications.TryCreateAsync(userId, NotificationType, title, message, key, screen);
    }

    public class AskRecommendationDto
    {
        public int courseId { get; set; }
        public List<int>? studentIds { get; set; }
    }

    public class AnswerRecommendationDto
    {
        public int tutorId { get; set; }
        public string? message { get; set; }
    }

    public class SendRecommendationDto : AnswerRecommendationDto
    {
        public int studentId { get; set; }
        public int courseId { get; set; }
    }
}
