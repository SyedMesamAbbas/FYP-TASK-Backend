using System.Data;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    /// <summary>
    /// The tutor ends a study group and its classes are charged to the students who attended.
    /// The fees are normal course fee rows, so paying and verifying work as for any other fee.
    /// </summary>
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class GroupFeeController : ControllerBase
    {
        private readonly HouseofTutorContext db;
        private readonly NotificationService _notifications;

        public GroupFeeController(HouseofTutorContext _db, NotificationService notifications)
        {
            db = _db;
            _notifications = notifications;
        }

        private Task<StudyGroup?> MyGroup(int groupId)
        {
            var userId = User.UserId();
            return db.StudyGroups.FirstOrDefaultAsync(g => g.StudyGroupId == groupId
                && db.Tutors.Any(t => t.TutorId == g.TutorId && t.UserId == userId));
        }

        // What ending the group would charge.
        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/{groupId:int}")]
        public async Task<IActionResult> Preview(int groupId)
        {
            var group = await MyGroup(groupId);
            if (group == null) return NotFound(new { message = "Study group not found." });

            await db.AutoAccept();
            var shares = (await db.GroupShares(group)).Where(s => s.Open).ToList();
            var fees = await db.StudentCourseFees.AsNoTracking()
                .Where(f => f.StudyGroupId == groupId)
                .Select(f => new { f.StudentId, f.TotalFee, f.GroupSessions }).ToListAsync();
            var names = await db.StudentNames(shares.Select(s => s.StudentId).Concat(fees.Select(f => f.StudentId)));
            var billed = fees.GroupBy(f => f.StudentId).Select(f => new
            {
                studentId = f.Key,
                studentName = names.GetValueOrDefault(f.Key, "Student"),
                sessions = f.Sum(x => x.GroupSessions ?? 0),
                makeups = 0,
                unverified = 0,
                amount = f.Sum(x => x.TotalFee)
            }).OrderBy(f => f.studentName).ToList();
            var ended = group.Ended();

            return Ok(new
            {
                group.StudyGroupId,
                group.GroupName,
                group.Status,
                ended,
                // Fees built up class by class.
                students = billed,
                // These hold back ending the group.
                waiting = shares.Where(s => !ended && (s.Unverified || s.Disputed)).Select(s => new
                {
                    s.Kind,
                    s.AttendanceId,
                    s.StudentId,
                    studentName = names.GetValueOrDefault(s.StudentId, "Student"),
                    s.ClassDate,
                    s.StartTime,
                    s.EndTime,
                    s.Amount,
                    rejected = s.Disputed
                }),
                // Coming classes that ending the group cancels.
                classesToCancel = ended ? 0 : (await db.BookedNotHeld(group)).Count
                    + await db.MakeupClasses.CountAsync(m => m.StudyGroupId == groupId && m.Status == "Scheduled")
            });
        }

        // Groups that are still running: classes of the student, or of each child of the parent,
        // that are not payable yet because the attendance is not accepted.
        [Authorize(Roles = "Student,Parent")]
        [HttpGet("so-far")]
        public async Task<IActionResult> SoFar()
        {
            if (User.UserId() is not int userId) return Unauthorized();
            var studentIds = User.IsInRole("Parent")
                ? await db.FeeChildIds(userId)
                : await db.Students.Where(s => s.UserId == userId).Select(s => s.StudentId).ToListAsync();

            var groups = await db.StudyGroups.AsNoTracking()
                .Where(g => g.Status != "Completed" && g.Status != "Cancelled"
                    && (db.GroupClasses.Any(c => c.StudyGroupId == g.StudyGroupId
                            && c.Attendance.Any(a => studentIds.Contains(a.StudentId)))
                        || db.MakeupClasses.Any(m => m.StudyGroupId == g.StudyGroupId
                            && m.Students.Any(s => studentIds.Contains(s.StudentId)))))
                .OrderBy(g => g.GroupName).ToListAsync();

            var courseIds = groups.Select(g => g.CourseId).ToList();
            var courses = await db.Courses.Where(c => courseIds.Contains(c.CourseId))
                .ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle);
            var names = await db.StudentNames(studentIds);

            var result = new List<object>();
            foreach (var group in groups)
            {
                var shares = await db.GroupShares(group);
                result.AddRange(shares.Where(s => s.Open && s.Unverified && studentIds.Contains(s.StudentId))
                    .GroupBy(s => s.StudentId).Select(s => new
                    {
                        group.StudyGroupId,
                        group.GroupName,
                        course = courses.GetValueOrDefault(group.CourseId, "Course"),
                        studentId = s.Key,
                        studentName = names.GetValueOrDefault(s.Key, "Student"),
                        sessions = s.Count(),
                        amount = s.Sum(x => x.Amount)
                    }));
            }
            return Ok(result);
        }

        [Authorize(Roles = "Tutor")]
        [HttpPost("tutor/{groupId:int}/end")]
        public async Task<IActionResult> End(int groupId)
        {
            StudyGroup group;
            List<StudentCourseFee> fees;
            try
            {
                // Serializable: attendance saved at the same moment is either billed or refused.
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

                var found = await MyGroup(groupId);
                if (found == null) return NotFound(new { message = "Study group not found." });
                group = found;
                if (group.Ended()) return Conflict(new { message = "This group has already ended." });

                await db.AutoAccept();
                var open = (await db.GroupShares(group)).Where(s => s.Open).ToList();
                int waiting = open.Count(s => s.Unverified), disputed = open.Count(s => s.Disputed);
                if (waiting + disputed > 0)
                    return Conflict(new
                    {
                        message = $"The group cannot be ended yet: {waiting} record(s) are waiting for a student " +
                                  $"and {disputed} rejected record(s) are not settled."
                    });

                await db.RecalculateGroup(groupId);
                fees = await db.StudentCourseFees
                    .Where(f => f.StudyGroupId == groupId && f.FinalizedAt == null).ToListAsync();
                fees.ForEach(f => f.FinalizedAt = DateTime.Now);

                await CancelComingClasses(group);
                group.Status = "Completed";
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (BillingException ex)
            {
                return Conflict(new { message = ex.Message });
            }
            catch (Exception ex) when (ex is DbUpdateException || ex.InnerException is DbUpdateException
                                       || (ex.InnerException?.Message ?? ex.Message)
                                           .Contains("deadlock", StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(new { message = "Another change happened at the same time. Please try again." });
            }

            await db.ForgetGroupAnswers(_notifications, groupId, await db.StudyGroupMembers
                .Where(m => m.StudyGroupId == groupId).Select(m => m.StudentId).ToListAsync());
            await NotifyMembers(group, fees);

            return Ok(new
            {
                message = fees.Count == 0
                    ? "Group ended. There was nothing to charge."
                    : $"Group ended. {fees.Count} student(s) have a fee, Rs {fees.Sum(f => f.TotalFee):N0} in total.",
                totalAmount = fees.Sum(f => f.TotalFee),
                students = fees.Select(f => new { f.StudentId, amount = f.TotalFee })
            });
        }

        // Make-ups that are still scheduled and classes booked under the group that were not held.
        private async Task CancelComingClasses(StudyGroup group)
        {
            foreach (var booked in await db.BookedNotHeld(group)) booked.Status = "Left";

            var makeups = await db.MakeupClasses.Include(m => m.Students)
                .Where(m => m.StudyGroupId == group.StudyGroupId && m.Status == "Scheduled").ToListAsync();
            foreach (var makeup in makeups)
            {
                makeup.Status = "Cancelled";
                await db.SetRoomBookingStatus(makeup, "Cancelled");
                await db.NotifyStudentsAndParents(
                    makeup.Students.Where(s => s.InvitationStatus != "Rejected").Select(s => s.StudentId),
                    "MakeupCancelled", "Make-up class cancelled",
                    $"The make-up class on {makeup.ClassDate:dd MMM yyyy} was cancelled because the study group {group.GroupName} has ended.",
                    makeup.MakeupClassId);
            }
        }

        private async Task NotifyMembers(StudyGroup group, List<StudentCourseFee> fees)
        {
            var members = await db.StudyGroupMembers.AsNoTracking()
                .Where(m => m.StudyGroupId == group.StudyGroupId && m.Status == "Active")
                .Select(m => m.StudentId).ToListAsync();

            foreach (var studentId in members.Union(fees.Select(f => f.StudentId)).ToList())
            {
                var fee = fees.FirstOrDefault(f => f.StudentId == studentId);
                var text = $"The study group {group.GroupName} has ended."
                           + (fee == null ? "" : $" Group fee to pay: Rs {fee.TotalFee:N0}.");

                await db.NotifyGroupFee(_notifications, studentId, "Study group ended", text,
                    $"groupfee:{group.StudyGroupId}:{studentId}", fee?.FeeId,
                    noFeeText: $"The study group {group.GroupName} has ended.");
            }
        }
    }
}
