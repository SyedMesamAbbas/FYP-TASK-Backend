using System.Data;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    public sealed record TopicStudyDto(int TutorId, int CourseId, int TopicId, string? Level, string? Problem,
        List<TopicSlot>? Slots,
        string? TopicName = null);
    public sealed record SuggestionAnswerDto(bool Accept);

    public partial class StudentController
    {
        private Task<int?> TopicStudentId() => db.StudentIdOf(User.UserId());

        /// <summary>Enrolled courses with their active topics.</summary>
        [Authorize(Roles = "Student"), HttpGet("topic-study/courses")]
        public async Task<IActionResult> TopicStudyCourses()
        {
            var studentId = await TopicStudentId();
            if (studentId == null) return NotFound(new { message = "Student not found." });
            var ids = await db.StudentCourses.Where(sc => sc.StudentId == studentId).Select(sc => sc.CourseId).ToListAsync();
            var titles = await db.CourseTitles(ids);
            var topics = await db.CourseTopics.AsNoTracking()
                .Where(t => ids.Contains(t.CourseId)
                            && (t.Status == "Active" || (t.Status == "Special" && t.StudentId == studentId)))
                .OrderBy(t => t.TopicOrder).ThenBy(t => t.TopicId).ToListAsync();
            return Ok(ids.Select(id => new
            {
                courseId = id,
                courseName = titles.GetValueOrDefault(id),
                topics = topics.Where(t => t.CourseId == id)
                    .Select(t => new { t.TopicId, t.TopicName, isSpecial = t.StudentId != null })
            }).OrderBy(c => c.courseName));
        }

        /// <summary>The hours of one date that can be booked with this tutor, and the fee per hour.</summary>
        [Authorize(Roles = "Student"), HttpGet("topic-study/slots")]
        public async Task<IActionResult> TopicStudySlots(int tutorId, int courseId, string? level, DateOnly? date)
        {
            var studentId = await TopicStudentId();
            if (studentId == null) return NotFound(new { message = "Student not found." });
            var (quote, tutor, problem) = await db.TopicQuote(studentId.Value, tutorId, courseId,
                CourseLevels.Normalize(level) ?? CourseLevels.Beginner);
            if (problem != null) return BadRequest(new { message = problem });

            var free = new List<object>();
            if (date is DateOnly day)
                foreach (var time in TopicStudy.Slots)
                    if (await db.SlotProblem(studentId.Value, tutor!, day, time) == null)
                        free.Add(new { time });
            return Ok(new
            {
                slots = free,
                hourlyFee = EarningsCalculator.Money(quote!.HourlyRate * quote.Multiplier),
                normalHourlyFee = quote.HourlyRate,
                quote.Multiplier,
                maxSessions = TopicStudy.MaxSessions,
                teachingMode = tutor!.TeachingMode
            });
        }

        [Authorize(Roles = "Student"), HttpPost("topic-study")]
        public async Task<IActionResult> SendTopicRequest(TopicStudyDto dto,
            [FromServices] NotificationService notifications)
        {
            var studentId = await TopicStudentId();
            if (studentId == null) return NotFound(new { message = "Student not found." });
            var slots = dto.Slots ?? new List<TopicSlot>();
            if (slots.Count is < 1 or > TopicStudy.MaxSessions)
                return BadRequest(new { message = $"Choose 1 to {TopicStudy.MaxSessions} sessions of one hour." });
            var text = string.IsNullOrWhiteSpace(dto.Problem) ? null : dto.Problem.Trim();
            if (text?.Length > 1000) return BadRequest(new { message = "Keep the description within 1000 characters." });
            var level = string.IsNullOrWhiteSpace(dto.Level) ? CourseLevels.Beginner : CourseLevels.Normalize(dto.Level);
            if (level == null) return BadRequest(new { message = "Level must be Beginner, Medium or Advanced." });
            // The student's own topic: a name the subject or the student already has is reused.
            var own = dto.TopicName?.Trim();
            CourseTopic? topic;
            if (dto.TopicId == 0 && !string.IsNullOrEmpty(own))
            {
                if (own.Length > 200) return BadRequest(new { message = "Keep the topic name within 200 characters." });
                var named = await db.CourseTopics.Where(t => t.CourseId == dto.CourseId && t.TopicName == own
                        && ((t.StudentId == null && t.Status == "Active") || t.StudentId == studentId))
                    .OrderBy(t => t.StudentId == null ? 0 : 1).FirstOrDefaultAsync();
                topic = named ?? new CourseTopic
                {
                    CourseId = dto.CourseId,
                    StudentId = studentId,
                    TopicName = own,
                    Description = text == null ? null : text[..Math.Min(text.Length, 500)],
                    Status = "Special",
                    CreatedDate = DateTime.Now
                };
            }
            else
            {
                topic = await db.CourseTopics.FirstOrDefaultAsync(t => t.TopicId == dto.TopicId && t.CourseId == dto.CourseId
                    && (t.Status == "Active" || (t.Status == "Special" && t.StudentId == studentId)));
                if (topic == null) return BadRequest(new { message = "Choose a topic of this course." });
            }

            var (quote, tutor, problem) = await db.TopicQuote(studentId.Value, dto.TutorId, dto.CourseId, level);
            if (problem != null) return BadRequest(new { message = problem });
            const string already = "You already have an open request for this topic. Cancel it before sending another.";
            if (await db.TopicStudyRequests.AnyAsync(r => r.StudentId == studentId && r.TopicId == topic.TopicId
                    && (r.Status == "Pending" || r.Status == "Suggested")))
                return Conflict(new { message = already });
            if (await db.SessionsProblem(studentId.Value, tutor!, slots, slots.Count) is string busy)
                return Conflict(new { message = busy });

            // Saved only now, so a refused request leaves no topic behind.
            if (topic.TopicId == 0)
            {
                db.CourseTopics.Add(topic);
                try { await db.SaveChangesAsync(); }
                catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
                {
                    return Conflict(new { message = already });
                }
            }

            var request = new TopicStudyRequest
            {
                StudentId = studentId.Value,
                TutorId = dto.TutorId,
                CourseId = dto.CourseId,
                TopicId = topic.TopicId,
                Level = level,
                Problem = text,
                SessionCount = slots.Count,
                HourlyRate = quote!.HourlyRate,
                FeeMultiplier = quote.Multiplier,
                EstimatedFee = quote.Fee(slots.Count),
                Status = "Pending",
                CreatedAt = DateTime.UtcNow,
                Sessions = slots.Select(s => new TopicStudySession { ClassDate = s.Date, Time = SlotFormat.Time(s.Time)! }).ToList()
            };
            db.TopicStudyRequests.Add(request);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
            {
                return Conflict(new { message = already });
            }

            var name = topic.TopicName;
            await db.TellTutor(notifications, request, "New topic study request",
                $"A student asks for help with {name} ({slots.Count} session(s), about Rs {request.EstimatedFee:N0}).");
            return Ok(new { message = "Your request was sent to the tutor. Nothing is charged now.", request.TopicRequestId, request.EstimatedFee });
        }

        [Authorize(Roles = "Student"), HttpGet("topic-study")]
        public async Task<IActionResult> MyTopicRequests([FromServices] NotificationService notifications)
        {
            var studentId = await TopicStudentId();
            if (studentId == null) return NotFound(new { message = "Student not found." });
            await db.ExpireTopicRequests(notifications);
            var rows = await db.TopicStudyRequests.AsNoTracking().Include(r => r.Sessions)
                .Where(r => r.StudentId == studentId).OrderByDescending(r => r.TopicRequestId).Take(30).ToListAsync();
            return Ok(await db.DescribeTopicRequests(rows, false));
        }

        private Task<TopicStudyRequest?> OwnTopicRequest(int id, int? studentId) =>
            db.TopicStudyRequests.Include(r => r.Sessions)
                .FirstOrDefaultAsync(r => r.TopicRequestId == id && r.StudentId == studentId);

        [Authorize(Roles = "Student"), HttpPut("topic-study/{id:int}/cancel")]
        public async Task<IActionResult> CancelTopicRequest(int id, [FromServices] NotificationService notifications)
        {
            var r = await OwnTopicRequest(id, await TopicStudentId());
            if (r == null) return NotFound(new { message = "Request not found." });
            if (!TopicStudy.OpenStatuses.Contains(r.Status))
                return Conflict(new { message = "Only an unanswered request can be cancelled." });
            (r.Status, r.RespondedAt) = ("Cancelled", DateTime.UtcNow);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { return Conflict(new { message = ClassRules.Busy }); }
            await db.TellTutor(notifications, r, "Topic request cancelled", "The student cancelled a topic study request.");
            return Ok(new { message = "Request cancelled." });
        }

        /// <summary>Accepting the tutor's times books the classes at once, if they are still free.</summary>
        [Authorize(Roles = "Student"), HttpPut("topic-study/{id:int}/suggestion")]
        public async Task<IActionResult> AnswerTopicSuggestion(int id, SuggestionAnswerDto dto,
            [FromServices] NotificationService notifications)
        {
            var studentId = await TopicStudentId();
            await db.ExpireTopicRequests(notifications);
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                var r = await OwnTopicRequest(id, studentId);
                if (r == null) return NotFound(new { message = "Request not found." });
                if (r.Status != "Suggested")
                    return Conflict(new { message = "There are no suggested times waiting for your answer." });

                if (!dto.Accept)
                {
                    (r.Status, r.RespondedAt, r.Reason) = ("Cancelled", DateTime.UtcNow, "Suggested times were declined.");
                    await db.SaveChangesAsync();
                    await transaction.CommitAsync();
                    await db.TellTutor(notifications, r, "Suggested times declined", "The student declined your suggested times.");
                    return Ok(new { message = "Suggestion declined. You can send a new request." });
                }

                if (await db.BookTopicClasses(r) is string problem)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new { message = problem });
                }
                await transaction.CommitAsync();
                await db.TellTutor(notifications, r, "Suggested times accepted", "The student accepted your times. The classes are booked.");
                return Ok(new { message = "Your classes are booked." });
            }
            catch (Exception ex) when (ClassRules.IsDeadlock(ex)) { return Conflict(new { message = ClassRules.Busy }); }
        }
    }
}
