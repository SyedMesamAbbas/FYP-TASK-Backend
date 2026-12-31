using System.Data;
using System.Security.Claims;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    // Attendance for
    //   * LT group study sessions of Non-Visiting tutors (unchanged), and
    //   * individual classes of Visiting and Non-Visiting tutors (new).
    // Every submission is verified by the student (Pending -> Accepted / Rejected).
    [Route("api/[controller]")]
    [ApiController]
    public class AttendanceController : ControllerBase
    {
        private readonly HouseofTutorContext db;
        private readonly NotificationService notifications;
        private readonly ILogger<AttendanceController> logger;

        public AttendanceController(HouseofTutorContext _db, NotificationService _notifications,
            ILogger<AttendanceController> _logger)
        {
            db = _db;
            notifications = _notifications;
            logger = _logger;
        }

        private ObjectResult NotNonVisiting() => StatusCode(403,
            new { message = "Group attendance is only available to approved Non-Visiting tutors." });

        private ObjectResult NotApprovedTutor() => StatusCode(403,
            new { message = "Attendance is only available to approved tutors." });

        private Task<StudyGroup?> OwnGroup(int groupId, int tutorId) =>
            db.StudyGroups.FirstOrDefaultAsync(g => g.StudyGroupId == groupId && g.TutorId == tutorId);

        /// <summary>Every current member of the group.</summary>
        private Task<List<int>> ActiveMembers(int groupId) =>
            db.StudyGroupMembers
                .Where(m => m.StudyGroupId == groupId && m.Status == "Active")
                .Select(m => m.StudentId).ToListAsync();

        // ---------------------------------------------------------------- Group members

        /// <summary>The group's class list, for every member.</summary>
        [Authorize(Roles = "Student")]
        [HttpGet("student/groups/{groupId}/classes")]
        public async Task<IActionResult> MemberClasses(int groupId)
        {
            var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var studentId = await db.Students.Where(s => s.UserId == userId)
                .Select(s => (int?)s.StudentId).FirstOrDefaultAsync();
            var group = await db.StudyGroups.FirstOrDefaultAsync(g => g.StudyGroupId == groupId
                && db.StudyGroupMembers.Any(m => m.StudyGroupId == g.StudyGroupId
                    && m.StudentId == studentId && m.Status == "Active"));
            if (group == null) return NotFound(new { message = "Study group not found." });

            var mine = await db.GroupClassAttendances
                .Where(a => a.StudentId == studentId && a.GroupClass.StudyGroupId == groupId
                            && a.GroupClass.Status == "Completed")
                .Select(a => new { a.GroupClass.ClassDate, a.GroupClass.StartTime, a.AttendanceStatus })
                .ToListAsync();

            var classes = await db.ScheduledClasses(group);
            var places = await db.ClassPlaces(classes.Select(s => s.RequestId));
            return Ok(classes.Select(s => new
            {
                s.RequestId,
                s.Status,
                roomName = places.GetValueOrDefault(s.RequestId)?.RoomName,
                s.ClassDate,
                s.StartTime,
                s.EndTime,
                attendanceStatus = mine
                    .FirstOrDefault(a => a.ClassDate == s.ClassDate && a.StartTime == s.StartTime)?.AttendanceStatus
            }));
        }

        // ---------------------------------------------------------------- Tutor

        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/eligibility")]
        public async Task<IActionResult> Eligibility()
        {
            var anyTutor = await db.ApprovedTutor(User);
            if (anyTutor == null)
                return Ok(new
                {
                    eligible = false,
                    teachingMode = (string?)null,
                    canMarkGroupAttendance = false,
                    canMarkIndividualAttendance = false
                });

            bool nonVisiting = anyTutor.TeachingMode == "Non-Visiting";
            return Ok(new
            {
                // `eligible` keeps its original meaning: can this tutor use group attendance?
                eligible = nonVisiting,
                teachingMode = anyTutor.TeachingMode,
                canMarkGroupAttendance = nonVisiting,
                canMarkIndividualAttendance = true
            });
        }

        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/groups")]
        public async Task<IActionResult> Groups()
        {
            var tutor = await db.NonVisitingTutor(User);
            if (tutor == null) return NotNonVisiting();

            var groups = await (
                from g in db.StudyGroups
                join c in db.Courses on g.CourseId equals c.CourseId
                where g.TutorId == tutor.TutorId && g.Status != "Cancelled"
                orderby c.CourseTitle, g.GroupName
                select new
                {
                    g.StudyGroupId,
                    g.GroupName,
                    g.CourseId,
                    c.CourseTitle,
                    g.Status,
                    MemberCount = db.StudyGroupMembers.Count(m =>
                        m.StudyGroupId == g.StudyGroupId && m.Status == "Active"),
                    ClassCount = db.GroupClasses.Count(x =>
                        x.StudyGroupId == g.StudyGroupId && x.Status == "Completed")
                }).ToListAsync();

            return Ok(groups);
        }

        /// <summary>Everything the "take attendance" screen needs for a given date.</summary>
        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/groups/{groupId}/class-form")]
        public async Task<IActionResult> ClassForm(int groupId)
        {
            var tutor = await db.NonVisitingTutor(User);
            if (tutor == null) return NotNonVisiting();
            var group = await OwnGroup(groupId, tutor.TutorId);
            if (group == null) return NotFound(new { message = "Study group not found." });

            var memberIds = await ActiveMembers(groupId);
            var names = await db.StudentNames(memberIds);

            var covered = await db.GroupClassTopics
                .Where(x => x.GroupClass.StudyGroupId == groupId && x.GroupClass.Status == "Completed")
                .Select(x => x.TopicId).Distinct().ToListAsync();
            var topics = await db.CourseTopics
                .Where(t => t.CourseId == group.CourseId && t.Status == "Active")
                .OrderBy(t => t.TopicOrder).ThenBy(t => t.TopicId)
                .Select(t => new { t.TopicId, t.TopicName })
                .ToListAsync();

            // Classes the tutor can pick from: scheduled up to today, with the ones already marked flagged.
            var today = PakistanTime.Today();
            var schedule = await db.ScheduledClasses(group);
            var places = await db.ClassPlaces(schedule.Select(s => s.RequestId));
            var taken = await db.GroupClasses
                .Where(c => c.StudyGroupId == groupId && c.Status == "Completed")
                .Select(c => new { c.ClassDate, c.StartTime }).ToListAsync();

            return Ok(new
            {
                group.StudyGroupId,
                group.GroupName,
                group.CourseId,
                scheduledClasses = schedule.Where(s => s.ClassDate <= today).Reverse().Select(s => new
                {
                    s.RequestId,
                    s.ClassDate,
                    s.StartTime,
                    s.EndTime,
                    marked = taken.Any(t => t.ClassDate == s.ClassDate && t.StartTime == s.StartTime)
                }),
                // Classes still to be held, which can be rescheduled or prescheduled.
                upcomingClasses = schedule.Where(s => s.ClassDate >= today && s.Status == "Accepted"
                        && !taken.Any(t => t.ClassDate == s.ClassDate && t.StartTime == s.StartTime))
                    .Select(s => new
                    {
                        s.RequestId, s.ClassDate, s.StartTime, s.EndTime,
                        roomName = places.GetValueOrDefault(s.RequestId)?.RoomName
                    }),
                nextClassDate = schedule.FirstOrDefault(s => s.ClassDate > today)?.ClassDate,
                students = memberIds
                    .Select(id => new { studentId = id, studentName = names.GetValueOrDefault(id, "Student") })
                    .OrderBy(s => s.studentName),
                topics = topics.Select(t => new
                {
                    t.TopicId,
                    t.TopicName,
                    alreadyCovered = covered.Contains(t.TopicId)
                })
            });
        }

        [Authorize(Roles = "Tutor")]
        [HttpPost("tutor/groups/{groupId}/classes")]
        public Task<IActionResult> CreateClass(int groupId, [FromBody] SaveGroupClassDto dto) =>
            TrySaveClass(groupId, null, dto);

        [Authorize(Roles = "Tutor")]
        [HttpPut("tutor/classes/{classId}")]
        public async Task<IActionResult> UpdateClass(int classId, [FromBody] SaveGroupClassDto dto)
        {
            var groupId = await db.GroupClasses.Where(c => c.GroupClassId == classId)
                .Select(c => (int?)c.StudyGroupId).FirstOrDefaultAsync();
            if (groupId == null) return NotFound(new { message = "Class not found." });
            return await TrySaveClass(groupId.Value, classId, dto);
        }

        private async Task<IActionResult> TrySaveClass(int groupId, int? classId, SaveGroupClassDto dto)
        {
            try
            {
                return await SaveClass(groupId, classId, dto);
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
        }

        private async Task<IActionResult> SaveClass(int groupId, int? classId, SaveGroupClassDto dto)
        {
            var tutor = await db.NonVisitingTutor(User);
            if (tutor == null) return NotNonVisiting();
            var group = await OwnGroup(groupId, tutor.TutorId);
            if (group == null) return NotFound(new { message = "Study group not found." });
            if (group.Status == "Cancelled" || group.Status == "Completed")
                return BadRequest(new { message = $"This group is {group.Status.ToLower()}, so its attendance can no longer be changed." });

            if (dto.ClassDate == default) return BadRequest(new { message = "Class date is required." });
            if (dto.ClassDate > PakistanTime.Today())
                return BadRequest(new { message = "Attendance cannot be marked for a future date." });
            if (dto.StartTime >= dto.EndTime)
                return BadRequest(new { message = "End time must be after start time." });
            if ((dto.Remarks?.Length ?? 0) > 500)
                return BadRequest(new { message = "Remarks can be at most 500 characters." });

            var tutorStatus = TutorStatusOf(dto.TutorStatus);
            if (tutorStatus == null)
                return BadRequest(new { message = "Your own attendance must be Present or Absent." });

            GroupClass? existing = null;
            if (classId != null)
            {
                existing = await db.GroupClasses.Include(c => c.Topics).Include(c => c.Attendance)
                    .FirstAsync(c => c.GroupClassId == classId);
                if (existing.TutorId != tutor.TutorId) return NotFound(new { message = "Class not found." });
                if (dto.ClassDate != existing.ClassDate || dto.StartTime != existing.StartTime
                                                        || dto.EndTime != existing.EndTime)
                    return BadRequest(new { message = "The date and time of a saved class cannot be changed." });
                if (await InFinalFee(existing.Attendance.Select(a => a.GroupFeeId).ToList()))
                    return BadRequest(new { message = "This class has already been billed and cannot be changed." });
            }

            var topicIds = dto.TopicIds?.Distinct().ToList() ?? new();
            if (topicIds.Count == 0)
                return BadRequest(new { message = "Select at least one topic covered in this class." });

            // Topics already saved on this class may since have been deactivated.
            var alreadyOnClass = existing?.Topics.Select(t => t.TopicId).ToList() ?? new();
            int validTopics = await db.CourseTopics.CountAsync(t =>
                topicIds.Contains(t.TopicId) && t.CourseId == group.CourseId &&
                (t.Status == "Active" || alreadyOnClass.Contains(t.TopicId)));
            if (validTopics != topicIds.Count)
                return BadRequest(new { message = "One or more topics do not belong to this group's subject." });

            // Editing keeps the original class list; a new class covers everyone in the group.
            var expected = existing != null
                ? existing.Attendance.Select(a => a.StudentId).ToList()
                : await ActiveMembers(groupId);
            if (expected.Count == 0)
                return BadRequest(new { message = "This group has no students." });

            var entries = dto.Attendance ?? new();
            if (entries.Count != expected.Count ||
                !entries.Select(e => e.StudentId).ToHashSet().SetEquals(expected))
                return BadRequest(new { message = "Mark attendance exactly once for every enrolled student." });
            if (entries.Any(e => AttendanceRules.NormalizeStatus(e.Status) == null))
                return BadRequest(new { message = "Attendance must be Present, Absent, Late or Excused." });
            if (entries.Any(e => (e.Remarks?.Length ?? 0) > 300))
                return BadRequest(new { message = "Student remarks can be at most 300 characters." });

            var booked = (await db.ScheduledClasses(group)).FirstOrDefault(s =>
                s.ClassDate == dto.ClassDate && s.StartTime == dto.StartTime && s.EndTime == dto.EndTime);
            if (existing == null && booked == null)
                return BadRequest(new { message = "Select one of this group's scheduled classes." });

            // The class is one of the creator's booked classes. Once their course is billed, it must
            // not move between their own fee and the group's fees.
            // The price is saved once, so a later change of the rate does not change this class.
            var price = existing != null
                ? existing.SessionPrice
                : await db.SessionPrice(groupId, tutor.TutorId, group.CourseId, dto.StartTime, dto.EndTime);
            // Students who joined the group after this class are never charged for it.
            var joinedLater = existing != null
                ? existing.Attendance.Where(a => a.GroupFeeId == GroupBilling.JoinedLater).Select(a => a.StudentId).ToList()
                : (await db.StudyGroupMembers
                    .Where(m => m.StudyGroupId == groupId && m.Status == "Active" && m.JoinedDate != null)
                    .Select(m => new { m.StudentId, m.JoinedDate }).ToListAsync())
                    .Where(m => DateOnly.FromDateTime(m.JoinedDate!.Value) > dto.ClassDate)
                    .Select(m => m.StudentId).ToList();

            bool priced = price != null && existing?.ChargedIndividually != true;
            // What the Admin decided stays as it is.
            if (existing != null && existing.Attendance.Where(a => a.AdminDate != null).Any(a =>
                    existing.TutorStatus != tutorStatus || entries.Any(e => e.StudentId == a.StudentId
                        && AttendanceRules.NormalizeStatus(e.Status) != a.AttendanceStatus)))
                return Conflict(new { message = "The Admin has decided a record of this class, so it can no longer be changed." });

            bool wasShared = existing != null && priced && existing.TutorStatus != "Absent" && existing.Attendance.Any(a =>
                AttendanceRules.Attended(a.AttendanceStatus) && !joinedLater.Contains(a.StudentId));
            bool willBeShared = priced && tutorStatus != "Absent" && entries.Any(e =>
                AttendanceRules.Attended(AttendanceRules.NormalizeStatus(e.Status)) && !joinedLater.Contains(e.StudentId));
            if (booked != null && wasShared != willBeShared && await db.CourseAlreadyBilled(booked.RequestId))
                return Conflict(new { message = "The course of the student who booked this class is already finalized, so this change would charge the class wrongly." });

            // Serializable: a double-submitted form cannot create the same class twice.
            await using var transaction =
                await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

            // Checked again inside the transaction: a student may have been billed meanwhile.
            if (existing != null && await InFinalFee(await db.GroupClassAttendances
                    .Where(a => a.GroupClassId == classId).Select(a => a.GroupFeeId).ToListAsync())
                || await db.StudyGroups.AnyAsync(g => g.StudyGroupId == groupId
                    && (g.Status == "Completed" || g.Status == "Cancelled")))
                return Conflict(new { message = "This class has already been billed and cannot be changed." });

            if (tutorStatus == "Present" && await db.VerifiedAbsence(tutor.TutorId, dto.ClassDate, dto.StartTime))
                return Conflict(new { message = "Your absence from this class is already confirmed." });

            var clash = await db.ClassClash(tutor.TutorId, dto.ClassDate, dto.StartTime, dto.EndTime,
                ignoreGroupClassId: classId);
            if (clash != null) return Conflict(new { message = clash });

            var groupClass = existing ?? new GroupClass
            {
                StudyGroupId = groupId,
                TutorId = tutor.TutorId,
                CourseId = group.CourseId,
                Status = "Completed",
                SessionPrice = price,
                CreatedDate = DateTime.Now
            };
            groupClass.ClassDate = dto.ClassDate;
            groupClass.StartTime = dto.StartTime;
            groupClass.EndTime = dto.EndTime;
            groupClass.Remarks = dto.Remarks?.Trim();
            bool tutorChanged = existing != null && existing.TutorStatus != tutorStatus;
            groupClass.TutorStatus = tutorStatus;
            if (existing == null) db.GroupClasses.Add(groupClass);

            foreach (var removed in groupClass.Topics.Where(t => !topicIds.Contains(t.TopicId)).ToList())
                db.GroupClassTopics.Remove(removed);
            foreach (var id in topicIds.Where(id => !alreadyOnClass.Contains(id)))
                groupClass.Topics.Add(new GroupClassTopic { TopicId = id, CreatedDate = DateTime.Now });

            // Editing the topics changes what every student has to verify.
            bool topicsChanged = existing == null ||
                                 !topicIds.ToHashSet().SetEquals(alreadyOnClass.ToHashSet());
            var submittedAt = DateTime.UtcNow;
            var awaitingVerification = new List<GroupClassAttendance>();

            foreach (var entry in entries)
            {
                var record = groupClass.Attendance.FirstOrDefault(a => a.StudentId == entry.StudentId);
                bool isNew = record == null;
                if (record == null)
                {
                    record = new GroupClassAttendance
                    {
                        StudentId = entry.StudentId,
                        GroupFeeId = joinedLater.Contains(entry.StudentId) ? GroupBilling.JoinedLater : null
                    };
                    groupClass.Attendance.Add(record);
                }

                string status = AttendanceRules.NormalizeStatus(entry.Status)!;
                string? remarks = entry.Remarks?.Trim();

                // Only a real change starts a new verification round, so re-saving an
                // unchanged form never spams the student with notifications.
                bool changed = isNew || topicsChanged || tutorChanged
                               || record.AttendanceStatus != status
                               || (record.Remarks ?? string.Empty) != (remarks ?? string.Empty);

                record.AttendanceStatus = status;
                record.Remarks = remarks;
                record.MarkedByTutorId = tutor.TutorId;
                record.MarkedDate = DateTime.Now;

                if (!changed) continue;

                record.VerificationStatus = "Pending";
                record.RejectionReason = null;
                record.SubmittedDate = submittedAt;
                record.VerifiedDate = null;
                awaitingVerification.Add(record);
            }

            await db.SaveChangesAsync();
            await db.ReleaseUnneededMakeups(group.CourseId, expected);
            await db.RecalculateGroup(groupId);
            await transaction.CommitAsync();

            // In-app notifications only; a notification failure never fails the save.
            var title = await db.Courses.Where(c => c.CourseId == group.CourseId)
                .Select(c => c.CourseTitle).FirstOrDefaultAsync() ?? "your course";
            var topicNames = await db.TopicNames(topicIds);
            foreach (var record in awaitingVerification)
            {
                await NotifySafely(() => NotifyAttendanceSubmitted("group", record.AttendanceId,
                    record.StudentId, group.CourseId, title, groupClass.ClassDate, record.AttendanceStatus,
                    topicIds.Select(id => topicNames.GetValueOrDefault(id, "Topic")),
                    record.SubmittedDate ?? submittedAt, groupClass.TutorStatus));
            }

            return Ok(new
            {
                message = existing == null ? "Attendance saved." : "Attendance updated.",
                groupClass.GroupClassId,
                pendingVerification = awaitingVerification.Count,
                verificationStatus = "Pending"
            });
        }

        /// <summary>The classes that make up one fee, for the people concerned.</summary>
        [Authorize(Roles = "Student,Parent")]
        [HttpGet("fee-classes/{feeId:int}")]
        public async Task<IActionResult> FeeClasses(int feeId)
        {
            var fee = await db.StudentCourseFees.AsNoTracking().FirstOrDefaultAsync(f => f.FeeId == feeId);
            if (fee == null) return NotFound(new { message = "Fee not found." });
            bool mine = User.IsInRole("Parent")
                ? (await db.FeeChildIds(User.UserId() ?? 0)).Contains(fee.StudentId)
                : await OwnStudentId() == fee.StudentId;
            if (!mine) return StatusCode(403, new { message = "This fee does not belong to you." });

            var lines = new List<(DateOnly? Date, string? Time, bool Makeup)>();
            if (fee.StudyGroupId != null)
            {
                lines.AddRange((await db.GroupClassAttendances.Where(a => a.GroupFeeId == feeId)
                        .Select(a => new { a.GroupClass.ClassDate, a.GroupClass.StartTime, a.GroupClass.EndTime })
                        .ToListAsync())
                    .Select(a => ((DateOnly?)a.ClassDate, (string?)$"{a.StartTime:HH\\:mm}-{a.EndTime:HH\\:mm}", false)));
                lines.AddRange((await db.MakeupClassStudents.Where(s => s.GroupFeeId == feeId)
                        .Select(s => new { s.MakeupClass.ClassDate, s.MakeupClass.StartTime, s.MakeupClass.EndTime })
                        .ToListAsync())
                    .Select(a => ((DateOnly?)a.ClassDate, (string?)$"{a.StartTime:HH\\:mm}-{a.EndTime:HH\\:mm}", true)));
            }
            else
            {
                var classes = await db.Requests.AsNoTracking()
                    .Where(r => r.StudentId == fee.StudentId && r.TutorId == fee.TutorId && r.CourseId == fee.CourseId
                                && (fee.RequestGroupId == null || r.RequestGroupId == fee.RequestGroupId))
                    .ToListAsync();
                var held = AttendanceBilling.LiveClasses(classes).Where(c => c.Status == "Complete").ToList();
                var skip = await db.ChargedToGroup(held);
                skip.UnionWith(await db.FreeClassIds(held.Select(c => c.RequestId).ToList()));
                lines.AddRange(held.Where(c => !skip.Contains(c.RequestId))
                    .Select(c => (c.ClassDate, c.Time, c.MakeupForRequestId != null)));
            }

            return Ok(lines.OrderBy(l => l.Date).Select(l => new { classDate = l.Date, time = l.Time, makeup = l.Makeup }));
        }

        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/groups/{groupId}/classes")]
        public async Task<IActionResult> ClassHistory(int groupId)
        {
            var tutor = await db.NonVisitingTutor(User);
            if (tutor == null) return NotNonVisiting();
            if (await OwnGroup(groupId, tutor.TutorId) == null)
                return NotFound(new { message = "Study group not found." });

            var classes = await db.GroupClasses
                .Include(c => c.Topics).Include(c => c.Attendance)
                .Where(c => c.StudyGroupId == groupId && c.TutorId == tutor.TutorId && c.Status == "Completed")
                .OrderByDescending(c => c.ClassDate).ThenByDescending(c => c.StartTime)
                .AsNoTracking().ToListAsync();

            var topics = await db.TopicNames(classes.SelectMany(c => c.Topics).Select(t => t.TopicId));
            var names = await db.StudentNames(classes.SelectMany(c => c.Attendance).Select(a => a.StudentId));

            return Ok(classes.Select(c => new
            {
                c.GroupClassId,
                c.ClassDate,
                c.StartTime,
                c.EndTime,
                c.Remarks,
                c.TutorStatus,
                Topics = c.Topics.Select(t => new { t.TopicId, TopicName = topics[t.TopicId] }),
                Attendance = c.Attendance.Select(a => new
                {
                    a.AttendanceId,
                    a.StudentId,
                    StudentName = names.GetValueOrDefault(a.StudentId, "Student"),
                    a.AttendanceStatus,
                    a.Remarks,
                    // Student verification of this submission (Pending / Accepted / Rejected).
                    VerificationStatus = AttendanceRules.NormalizeVerification(a.VerificationStatus),
                    a.RejectionReason,
                    a.SubmittedDate,
                    a.VerifiedDate
                }).OrderBy(a => a.StudentName)
            }));
        }

        /// <summary>Every student of a group with their attendance figures.</summary>
        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/groups/{groupId}/students")]
        public async Task<IActionResult> GroupStudents(int groupId)
        {
            var tutor = await db.NonVisitingTutor(User);
            if (tutor == null) return NotNonVisiting();
            var group = await OwnGroup(groupId, tutor.TutorId);
            if (group == null) return NotFound(new { message = "Study group not found." });

            var records = await db.GroupClassAttendances
                .Where(a => a.GroupClass.StudyGroupId == groupId && a.GroupClass.Status == "Completed")
                .Select(a => new { a.StudentId, a.AttendanceStatus }).ToListAsync();
            var ids = await db.StudyGroupMembers
                .Where(m => m.StudyGroupId == groupId && m.Status == "Active")
                .Select(m => m.StudentId).ToListAsync();
            ids = ids.Union(records.Select(r => r.StudentId)).ToList();

            var names = await db.StudentNames(ids);
            var missed = await db.MissedTopics(group.CourseId, ids);

            return Ok(ids.Select(id =>
            {
                var mine = records.Where(r => r.StudentId == id).ToList();
                int attended = mine.Count(r => AttendanceRules.Attended(r.AttendanceStatus));
                return new
                {
                    studentId = id,
                    studentName = names.GetValueOrDefault(id, "Student"),
                    totalClasses = mine.Count,
                    attendedClasses = attended,
                    missedClasses = mine.Count - attended,
                    attendancePercentage = AttendanceReports.Percent(attended, mine.Count),
                    outstandingTopics = missed.Count(m =>
                        m.StudentId == id && m.StudyGroupId == groupId && m.IsOutstanding)
                };
            }).OrderBy(s => s.studentName));
        }

        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/groups/{groupId}/students/{studentId}")]
        public async Task<IActionResult> TutorStudentReport(int groupId, int studentId)
        {
            var tutor = await db.NonVisitingTutor(User);
            if (tutor == null) return NotNonVisiting();
            if (await OwnGroup(groupId, tutor.TutorId) == null)
                return NotFound(new { message = "Study group not found." });
            var report = await db.Report(groupId, studentId);
            return report == null ? NotFound(new { message = "No records for this student." }) : Ok(report);
        }

        // ---------------------------------------------------------------- Student

        private async Task<int?> OwnStudentId()
        {
            var userId = User.UserId();
            return await db.Students.Where(s => s.UserId == userId)
                .Select(s => (int?)s.StudentId).FirstOrDefaultAsync();
        }

        [Authorize(Roles = "Student")]
        [HttpGet("student/summary")]
        public async Task<IActionResult> StudentSummary()
        {
            var id = await OwnStudentId();
            return id == null ? NotFound(new { message = "Student not found." }) : Ok(await db.Summary(id.Value));
        }

        [Authorize(Roles = "Student")]
        [HttpGet("student/groups/{groupId}")]
        public async Task<IActionResult> StudentReport(int groupId)
        {
            var id = await OwnStudentId();
            var report = id == null ? null : await db.Report(groupId, id.Value);
            return report == null ? NotFound(new { message = "No records for this group." }) : Ok(report);
        }

        // ---------------------------------------------------------------- Parent

        private async Task<bool> IsMyChild(int studentId) =>
            (await db.ChildIds(User.UserId() ?? 0)).Contains(studentId);

        [Authorize(Roles = "Parent")]
        [HttpGet("parent/children/{studentId}/summary")]
        public async Task<IActionResult> ChildSummary(int studentId)
        {
            if (!await IsMyChild(studentId))
                return StatusCode(403, new { message = "This student does not belong to you." });
            return Ok(await db.Summary(studentId));
        }

        [Authorize(Roles = "Parent")]
        [HttpGet("parent/children/{studentId}/groups/{groupId}")]
        public async Task<IActionResult> ChildReport(int studentId, int groupId)
        {
            if (!await IsMyChild(studentId))
                return StatusCode(403, new { message = "This student does not belong to you." });
            var report = await db.Report(groupId, studentId);
            return report == null ? NotFound(new { message = "No records for this group." }) : Ok(report);
        }

        // =================================================================
        // Individual classes (Visiting + Non-Visiting tutors)
        //
        // An individual class already exists as a Request row:
        //   Status "Accepted"  -> scheduled, not conducted yet
        //   Status "Complete"  -> conducted
        // Attendance is stored in Individual_Class_Attendance (one row per
        // request_id, enforced by a UNIQUE index) and the topics covered in
        // Individual_Class_Topic, reusing Course_Topic.
        // =================================================================

        /// <summary>Individual classes of this tutor that have a class date, up to today.</summary>
        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/individual-classes")]
        public async Task<IActionResult> IndividualClasses(
            [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate,
            [FromQuery] int? studentId)
        {
            var tutor = await db.ApprovedTutor(User);
            if (tutor == null) return NotApprovedTutor();

            var today = PakistanTime.Today();
            var start = fromDate ?? today.AddDays(-45);
            var end = toDate ?? today;

            var rows = await (
                from r in db.Requests
                join s in db.Students on r.StudentId equals s.StudentId
                join u in db.Users on s.UserId equals u.UserId
                join c in db.Courses on r.CourseId equals c.CourseId
                where r.TutorId == tutor.TutorId
                      && r.ClassDate != null
                      && r.ClassDate >= start && r.ClassDate <= end
                      && (r.Status == "Accepted" || r.Status == "Complete")
                      && (studentId == null || r.StudentId == studentId)
                orderby r.ClassDate descending, r.Time
                select new
                {
                    r.RequestId,
                    StudentId = s.StudentId,
                    StudentName = u.FullName,
                    r.CourseId,
                    CourseTitle = c.CourseTitle,
                    r.ClassDate,
                    r.Time,
                    r.Status
                }).AsNoTracking().ToListAsync();

            var requestIds = rows.Select(r => r.RequestId).ToList();
            var marked = await db.IndividualClassAttendances
                .Where(a => requestIds.Contains(a.RequestId))
                .Select(a => new
                {
                    a.IndividualAttendanceId,
                    a.RequestId,
                    a.AttendanceStatus,
                    a.TutorStatus,
                    a.VerificationStatus
                }).ToListAsync();

            var result = new List<object>();
            foreach (var r in rows)
            {
                var date = r.ClassDate!.Value;
                bool timeKnown = Scheduling.TryRange(r.Time, out var slotStart, out var slotEnd);
                var record = marked.FirstOrDefault(a => a.RequestId == r.RequestId);
                result.Add(new
                {
                    r.RequestId,
                    r.StudentId,
                    StudentName = r.StudentName ?? "Student",
                    r.CourseId,
                    r.CourseTitle,
                    classDate = date,
                    startTime = timeKnown ? (TimeOnly?)slotStart : null,
                    endTime = timeKnown ? (TimeOnly?)slotEnd : null,
                    time = r.Time,
                    classStatus = r.Status,
                    teachingMode = tutor.TeachingMode,
                    attendanceId = record?.IndividualAttendanceId,
                    attendanceStatus = record?.AttendanceStatus,
                    tutorStatus = record?.TutorStatus,
                    verificationStatus = record == null
                        ? null
                        : AttendanceRules.NormalizeVerification(record.VerificationStatus),
                    isMarked = record != null,
                    canMark = timeKnown && date <= today
                });
            }
            return Ok(result);
        }

        /// <summary>Everything the individual "mark attendance" screen needs.</summary>
        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/individual-classes/{requestId:int}/form")]
        public async Task<IActionResult> IndividualClassForm(int requestId)
        {
            var tutor = await db.ApprovedTutor(User);
            if (tutor == null) return NotApprovedTutor();

            var cls = await (
                from r in db.Requests
                join s in db.Students on r.StudentId equals s.StudentId
                join u in db.Users on s.UserId equals u.UserId
                join c in db.Courses on r.CourseId equals c.CourseId
                where r.RequestId == requestId && r.TutorId == tutor.TutorId
                select new
                {
                    r.RequestId,
                    StudentId = s.StudentId,
                    StudentName = u.FullName,
                    r.CourseId,
                    CourseTitle = c.CourseTitle,
                    r.ClassDate,
                    r.Time,
                    r.Status
                }).AsNoTracking().FirstOrDefaultAsync();

            if (cls == null) return NotFound(new { message = "Class not found." });
            if (cls.Status != "Accepted" && cls.Status != "Complete")
                return BadRequest(new { message = "Attendance can only be marked on an accepted or completed class." });
            if (cls.ClassDate == null)
                return BadRequest(new { message = "This class has no scheduled date." });
            if (cls.ClassDate.Value > PakistanTime.Today())
                return BadRequest(new { message = "Attendance cannot be marked for a future date." });
            if (!Scheduling.TryRange(cls.Time, out var start, out var end))
                return BadRequest(new { message = "This class has no valid time slot." });
            if (cls.CourseId == null)
                return BadRequest(new { message = "This class has no subject." });

            int courseId = cls.CourseId.Value;

            var record = await db.IndividualClassAttendances.Include(a => a.Topics)
                .FirstOrDefaultAsync(a => a.RequestId == requestId);
            var existingTopicIds = record?.Topics.Select(t => t.TopicId).ToList() ?? new List<int>();

            var topics = await db.CourseTopics
                .Where(t => t.CourseId == courseId
                            && (t.Status == "Active" || (t.Status == "Special" && t.StudentId == cls.StudentId)))
                .OrderBy(t => t.TopicOrder).ThenBy(t => t.TopicId)
                .Select(t => new { t.TopicId, t.TopicName })
                .ToListAsync();

            // Topics already saved on this class stay selectable even if deactivated since.
            if (existingTopicIds.Count > 0)
            {
                var saved = await db.CourseTopics.Where(t => existingTopicIds.Contains(t.TopicId))
                    .OrderBy(t => t.TopicOrder).ThenBy(t => t.TopicId)
                    .Select(t => new { t.TopicId, t.TopicName })
                    .ToListAsync();
                topics.AddRange(saved.Where(t => topics.All(x => x.TopicId != t.TopicId)));
            }

            var covered = await CoveredTopicIds(tutor.TutorId, cls.StudentId, courseId, requestId);
            // A one-to-one make-up: the topics chosen when it was offered.
            var planned = await db.MakeupTopicIds(requestId);
            // A topic study class: the topic the student asked for.
            if (planned.Count == 0)
                planned = await (from r in db.Requests
                                 join t in db.TopicStudyRequests on r.RequestGroupId equals t.RequestGroupId
                                 where r.RequestId == requestId && r.RequestGroupId != null
                                 select t.TopicId).ToListAsync();

            return Ok(new
            {
                makeupTopicIds = planned.Where(id => topics.Any(t => t.TopicId == id)),
                cls.RequestId,
                cls.StudentId,
                StudentName = cls.StudentName ?? "Student",
                cls.CourseId,
                cls.CourseTitle,
                classDate = cls.ClassDate.Value,
                startTime = start,
                endTime = end,
                classStatus = cls.Status,
                teachingMode = tutor.TeachingMode,
                existing = record == null ? null : new
                {
                    record.IndividualAttendanceId,
                    record.AttendanceStatus,
                    record.TutorStatus,
                    record.Remarks,
                    adminDecided = record.AdminDate != null,
                    record.AdminNote,
                    verificationStatus = AttendanceRules.NormalizeVerification(record.VerificationStatus),
                    record.RejectionReason,
                    record.SubmittedDate,
                    record.VerifiedDate,
                    topicIds = existingTopicIds
                },
                topics = topics.Select(t => new
                {
                    t.TopicId,
                    t.TopicName,
                    alreadyCovered = covered.Contains(t.TopicId)
                })
            });
        }

        /// <summary>
        /// Marks (or corrects) the attendance of one individual class and saves the
        /// topics covered. One class can only ever have one record: the UNIQUE index
        /// on request_id plus the idempotent "load, then update" logic below
        /// guarantee it, and the verification round restarts on every resubmission.
        /// </summary>
        [Authorize(Roles = "Tutor")]
        [HttpPost("tutor/individual-classes/{requestId:int}")]
        public async Task<IActionResult> SaveIndividualAttendance(int requestId,
            [FromBody] SaveIndividualAttendanceDto dto)
        {
            if (dto == null) return BadRequest(new { message = "Attendance is required." });

            var tutor = await db.ApprovedTutor(User);
            if (tutor == null) return NotApprovedTutor();

            var status = AttendanceRules.NormalizeStatus(dto.Status);
            if (status == null)
                return BadRequest(new { message = "Attendance must be Present, Absent, Late or Excused." });
            var tutorStatus = TutorStatusOf(dto.TutorStatus);
            if (tutorStatus == null)
                return BadRequest(new { message = "Your own attendance must be Present or Absent." });
            if ((dto.Remarks?.Length ?? 0) > 300)
                return BadRequest(new { message = "Remarks can be at most 300 characters." });

            var topicIds = dto.TopicIds?.Distinct().ToList() ?? new List<int>();
            if (topicIds.Count == 0)
                return BadRequest(new { message = "Select at least one topic covered in this class." });
            if (topicIds.Count > 50)
                return BadRequest(new { message = "Select at most 50 topics." });

            var cls = await (
                from r in db.Requests
                join s in db.Students on r.StudentId equals s.StudentId
                where r.RequestId == requestId && r.TutorId == tutor.TutorId
                select new
                {
                    r.RequestId,
                    StudentId = s.StudentId,
                    r.CourseId,
                    r.ClassDate,
                    r.Time,
                    r.Status
                }).AsNoTracking().FirstOrDefaultAsync();

            if (cls == null) return NotFound(new { message = "Class not found." });
            if (cls.Status != "Accepted" && cls.Status != "Complete")
                return BadRequest(new { message = "Attendance can only be marked on an accepted or completed class." });
            if (cls.ClassDate == null)
                return BadRequest(new { message = "This class has no scheduled date." });
            if (cls.ClassDate.Value > PakistanTime.Today())
                return BadRequest(new { message = "Attendance cannot be marked for a future date." });
            if (cls.CourseId == null)
                return BadRequest(new { message = "This class has no subject." });
            if (!Scheduling.TryRange(cls.Time, out var start, out var end))
                return BadRequest(new { message = "This class has no valid time slot." });

            int courseId = cls.CourseId.Value;
            if (tutorStatus == "Present" && await db.VerifiedAbsence(tutor.TutorId, cls.ClassDate.Value, start))
                return Conflict(new { message = "Your absence from this class is already confirmed." });

            try
            {
                // Serializable: a double-tapped Save button cannot insert two rows.
                await using var transaction =
                    await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

                var record = await db.IndividualClassAttendances.Include(a => a.Topics)
                    .FirstOrDefaultAsync(a => a.RequestId == requestId);
                var alreadyOnRecord = record?.Topics.Select(t => t.TopicId).ToList() ?? new List<int>();
                if (record?.AdminDate != null)
                    return Conflict(new { message = "The Admin has decided this record, so it can no longer be changed." });

                int validTopics = await db.CourseTopics.CountAsync(t =>
                    topicIds.Contains(t.TopicId) && t.CourseId == courseId &&
                    (t.Status == "Active" || (t.Status == "Special" && t.StudentId == cls.StudentId)
                        || alreadyOnRecord.Contains(t.TopicId)));
                if (validTopics != topicIds.Count)
                    return BadRequest(new { message = "One or more topics do not belong to this class's subject." });

                var submittedAt = DateTime.UtcNow;
                bool isNew = record == null;
                if (record == null)
                {
                    record = new IndividualClassAttendance
                    {
                        RequestId = requestId,
                        TutorId = tutor.TutorId,
                        CourseId = courseId,
                        StudentId = cls.StudentId
                    };
                    db.IndividualClassAttendances.Add(record);
                }

                record.ClassDate = cls.ClassDate.Value;
                record.StartTime = start;
                record.EndTime = end;
                record.AttendanceStatus = status;
                record.TutorStatus = tutorStatus;
                record.Remarks = dto.Remarks?.Trim();
                record.MarkedByTutorId = tutor.TutorId;
                record.SubmittedDate = submittedAt;
                record.UpdatedDate = DateTime.UtcNow;

                // Every (re)submission starts a fresh verification round.
                record.VerificationStatus = "Pending";
                record.RejectionReason = null;
                record.VerifiedDate = null;

                foreach (var removed in record.Topics.Where(t => !topicIds.Contains(t.TopicId)).ToList())
                    db.IndividualClassTopics.Remove(removed);
                foreach (var id in topicIds.Where(id => !alreadyOnRecord.Contains(id)))
                    record.Topics.Add(new IndividualClassTopic
                    {
                        TopicId = id,
                        CreatedDate = DateTime.Now
                    });

                // Marking attendance is what completes a one-to-one class.
                var booked = await db.Requests.FirstAsync(r => r.RequestId == requestId);
                booked.Status = "Complete";
                await db.SaveChangesAsync();
                await db.RecalculateEnrolment(requestId);
                await transaction.CommitAsync();

                var courseTitle = await db.Courses.Where(c => c.CourseId == courseId)
                    .Select(c => c.CourseTitle).FirstOrDefaultAsync() ?? "your course";
                var topicNames = await db.TopicNames(topicIds);
                await NotifySafely(() => NotifyAttendanceSubmitted("individual", record.IndividualAttendanceId,
                    record.StudentId, courseId, courseTitle, record.ClassDate, record.AttendanceStatus,
                    topicIds.Select(id => topicNames.GetValueOrDefault(id, "Topic")), submittedAt,
                    record.TutorStatus));

                return Ok(new
                {
                    message = isNew ? "Attendance saved." : "Attendance updated.",
                    record.IndividualAttendanceId,
                    requestId,
                    record.StudentId,
                    record.AttendanceStatus,
                    verificationStatus = "Pending"
                });
            }
            catch (BillingException ex)
            {
                return Conflict(new { message = ex.Message });
            }
            catch (Exception ex) when (ex is DbUpdateException || ex.InnerException is DbUpdateException
                                       || (ex.InnerException?.Message ?? ex.Message)
                                           .Contains("duplicate", StringComparison.OrdinalIgnoreCase)
                                       || (ex.InnerException?.Message ?? ex.Message)
                                           .Contains("deadlock", StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(new { message = "This class was just submitted from another screen. Please refresh." });
            }
        }

        /// <summary>Topics this tutor already covered with this student in this subject.</summary>
        private async Task<HashSet<int>> CoveredTopicIds(int tutorId, int studentId, int courseId,
            int? ignoreRequestId)
        {
            var individual = await (
                from t in db.IndividualClassTopics
                join a in db.IndividualClassAttendances on t.IndividualAttendanceId equals a.IndividualAttendanceId
                where a.TutorId == tutorId && a.StudentId == studentId && a.CourseId == courseId
                      && (ignoreRequestId == null || a.RequestId != ignoreRequestId)
                select t.TopicId).Distinct().ToListAsync();

            var group = await (
                from t in db.GroupClassTopics
                join c in db.GroupClasses on t.GroupClassId equals c.GroupClassId
                join a in db.GroupClassAttendances on c.GroupClassId equals a.GroupClassId
                where c.TutorId == tutorId && a.StudentId == studentId && c.CourseId == courseId
                      && c.Status == "Completed"
                select t.TopicId).Distinct().ToListAsync();

            return individual.Concat(group).ToHashSet();
        }

        // =================================================================
        // Shared read model: one attendance record of either kind
        // =================================================================

        private sealed class AttendanceRecord
        {
            public string Kind { get; init; } = "Group";      // Group | Individual
            public int AttendanceId { get; init; }
            public int? GroupClassId { get; init; }
            public int? RequestId { get; init; }
            public int StudentId { get; init; }
            public int TutorId { get; init; }
            public int CourseId { get; init; }
            public int? StudyGroupId { get; init; }
            public DateOnly ClassDate { get; init; }
            public TimeOnly StartTime { get; init; }
            public TimeOnly EndTime { get; init; }
            public string AttendanceStatus { get; init; } = "Present";
            public string TutorStatus { get; init; } = "Present";
            public bool AdminDecided { get; init; }
            public string? AdminNote { get; init; }
            public string VerificationStatus { get; init; } = "Pending";
            public string? RejectionReason { get; init; }
            public string? Remarks { get; init; }
            public DateTime? SubmittedDate { get; init; }
            public DateTime? VerifiedDate { get; init; }
            public string StudentName { get; set; } = "Student";
            public string TutorName { get; set; } = "Tutor";
            public string CourseTitle { get; set; } = "Course";
            public string? GroupName { get; set; }
            public List<TopicRef> Topics { get; set; } = new();

            public bool CanVerify => VerificationStatus == "Pending";

            // Arrival and lateness of the session this record belongs to.
            public DateTime? ArrivedAt { get; set; }
            public DateTime? EndedAt { get; set; }
            public int MissingMinutes { get; set; }
            public bool TimeInQuestion { get; set; }
        }

        private sealed record TopicRef(int TopicId, string TopicName);

        private async Task<List<AttendanceRecord>> LoadGroupRecords(int? tutorId, int? studentId,
            string? verificationStatus, DateOnly? fromDate, DateOnly? toDate, int? attendanceId = null)
        {
            var wanted = string.IsNullOrWhiteSpace(verificationStatus)
                ? null
                : AttendanceRules.NormalizeVerification(verificationStatus);

            var rows = await (
                from a in db.GroupClassAttendances
                join c in db.GroupClasses on a.GroupClassId equals c.GroupClassId
                where c.Status == "Completed"
                      && (tutorId == null || c.TutorId == tutorId)
                      && (studentId == null || a.StudentId == studentId)
                      && (attendanceId == null || a.AttendanceId == attendanceId)
                      && (fromDate == null || c.ClassDate >= fromDate)
                      && (toDate == null || c.ClassDate <= toDate)
                select new
                {
                    a.AttendanceId,
                    a.GroupClassId,
                    a.StudentId,
                    a.AttendanceStatus,
                    a.VerificationStatus,
                    a.RejectionReason,
                    a.Remarks,
                    a.SubmittedDate,
                    a.VerifiedDate,
                    a.AdminDate,
                    a.AdminNote,
                    c.TutorStatus,
                    c.TutorId,
                    c.CourseId,
                    c.StudyGroupId,
                    c.ClassDate,
                    c.StartTime,
                    c.EndTime
                }).AsNoTracking().ToListAsync();

            var records = rows.Select(r => new AttendanceRecord
            {
                Kind = "Group",
                AttendanceId = r.AttendanceId,
                GroupClassId = r.GroupClassId,
                StudentId = r.StudentId,
                TutorId = r.TutorId,
                CourseId = r.CourseId,
                StudyGroupId = r.StudyGroupId,
                ClassDate = r.ClassDate,
                StartTime = r.StartTime,
                EndTime = r.EndTime,
                AttendanceStatus = r.AttendanceStatus,
                TutorStatus = r.TutorStatus,
                AdminDecided = r.AdminDate != null,
                AdminNote = r.AdminNote,
                VerificationStatus = AttendanceRules.NormalizeVerification(r.VerificationStatus),
                RejectionReason = r.RejectionReason,
                Remarks = r.Remarks,
                SubmittedDate = r.SubmittedDate,
                VerifiedDate = r.VerifiedDate
            }).ToList();

            if (wanted != null) records = records.Where(r => r.VerificationStatus == wanted).ToList();
            if (records.Count == 0) return records;

            var classIds = records.Select(r => r.GroupClassId!.Value).Distinct().ToList();
            var topicRows = await db.GroupClassTopics.Where(t => classIds.Contains(t.GroupClassId))
                .Select(t => new { t.GroupClassId, t.TopicId }).ToListAsync();
            var topicNames = await db.TopicNames(topicRows.Select(t => t.TopicId));

            foreach (var record in records)
                record.Topics = topicRows.Where(t => t.GroupClassId == record.GroupClassId)
                    .Select(t => new TopicRef(t.TopicId, topicNames.GetValueOrDefault(t.TopicId, "Topic")))
                    .ToList();

            await AttachNames(records, records.Select(r => (r.GroupClassId!.Value, r.StudyGroupId!.Value)).ToList());
            return records;
        }

        private async Task<List<AttendanceRecord>> LoadIndividualRecords(int? tutorId, int? studentId,
            string? verificationStatus, DateOnly? fromDate, DateOnly? toDate, int? attendanceId = null)
        {
            var wanted = string.IsNullOrWhiteSpace(verificationStatus)
                ? null
                : AttendanceRules.NormalizeVerification(verificationStatus);

            var rows = await (
                from a in db.IndividualClassAttendances
                where (tutorId == null || a.TutorId == tutorId)
                      && (studentId == null || a.StudentId == studentId)
                      && (attendanceId == null || a.IndividualAttendanceId == attendanceId)
                      && (fromDate == null || a.ClassDate >= fromDate)
                      && (toDate == null || a.ClassDate <= toDate)
                select new
                {
                    a.IndividualAttendanceId,
                    a.RequestId,
                    a.StudentId,
                    a.AttendanceStatus,
                    a.VerificationStatus,
                    a.RejectionReason,
                    a.Remarks,
                    a.SubmittedDate,
                    a.VerifiedDate,
                    a.AdminDate,
                    a.AdminNote,
                    a.TutorStatus,
                    a.TutorId,
                    a.CourseId,
                    a.ClassDate,
                    a.StartTime,
                    a.EndTime
                }).AsNoTracking().ToListAsync();

            var records = rows.Select(r => new AttendanceRecord
            {
                Kind = "Individual",
                AttendanceId = r.IndividualAttendanceId,
                RequestId = r.RequestId,
                StudentId = r.StudentId,
                TutorId = r.TutorId,
                CourseId = r.CourseId,
                ClassDate = r.ClassDate,
                StartTime = r.StartTime,
                EndTime = r.EndTime,
                AttendanceStatus = r.AttendanceStatus,
                TutorStatus = r.TutorStatus,
                AdminDecided = r.AdminDate != null,
                AdminNote = r.AdminNote,
                VerificationStatus = AttendanceRules.NormalizeVerification(r.VerificationStatus),
                RejectionReason = r.RejectionReason,
                Remarks = r.Remarks,
                SubmittedDate = r.SubmittedDate,
                VerifiedDate = r.VerifiedDate
            }).ToList();

            if (wanted != null) records = records.Where(r => r.VerificationStatus == wanted).ToList();
            if (records.Count == 0) return records;

            var ids = records.Select(r => r.AttendanceId).ToList();
            var topicRows = await db.IndividualClassTopics.Where(t => ids.Contains(t.IndividualAttendanceId))
                .Select(t => new { t.IndividualAttendanceId, t.TopicId }).ToListAsync();
            var topicNames = await db.TopicNames(topicRows.Select(t => t.TopicId));

            foreach (var record in records)
                record.Topics = topicRows.Where(t => t.IndividualAttendanceId == record.AttendanceId)
                    .Select(t => new TopicRef(t.TopicId, topicNames.GetValueOrDefault(t.TopicId, "Topic")))
                    .ToList();

            var studentNames = await db.StudentNames(records.Select(r => r.StudentId));
            var tutorNames = await TutorNames(records.Select(r => r.TutorId));
            var courseTitles = await CourseTitles(records.Select(r => r.CourseId));
            foreach (var record in records)
            {
                record.StudentName = studentNames.GetValueOrDefault(record.StudentId, "Student");
                record.TutorName = tutorNames.GetValueOrDefault(record.TutorId, "Tutor");
                record.CourseTitle = courseTitles.GetValueOrDefault(record.CourseId, "Course");
            }
            return records;
        }

        /// <summary>Fills student/tutor/course/group names on group records.</summary>
        /// <summary>Make-up attendance the student is asked to verify (older make-ups were not verified).</summary>
        private async Task<List<AttendanceRecord>> LoadMakeupRecords(int? tutorId, int? studentId,
            string? verificationStatus, DateOnly? fromDate, DateOnly? toDate, int? attendanceId = null)
        {
            var rows = await db.MakeupClassStudents.AsNoTracking()
                .Where(s => s.MakeupClass.Status == "Completed" && s.VerificationStatus != null
                    && s.AttendanceStatus != null
                    && (tutorId == null || s.MakeupClass.TutorId == tutorId)
                    && (studentId == null || s.StudentId == studentId)
                    && (attendanceId == null || s.MakeupStudentId == attendanceId)
                    && (fromDate == null || s.MakeupClass.ClassDate >= fromDate)
                    && (toDate == null || s.MakeupClass.ClassDate <= toDate))
                .Select(s => new
                {
                    Row = s,
                    Class = s.MakeupClass,
                    s.MakeupClass.StudyGroup.GroupName,
                    TopicIds = s.MakeupClass.Topics.Select(t => t.TopicId).ToList()
                }).ToListAsync();
            if (!string.IsNullOrWhiteSpace(verificationStatus))
            {
                var wanted = AttendanceRules.NormalizeVerification(verificationStatus);
                rows = rows.Where(r => r.Row.VerificationStatus == wanted).ToList();
            }
            if (rows.Count == 0) return new();

            var topics = await db.TopicNames(rows.SelectMany(r => r.TopicIds));
            var records = rows.Select(r => new AttendanceRecord
            {
                Kind = "Makeup",
                AttendanceId = r.Row.MakeupStudentId,
                StudentId = r.Row.StudentId,
                TutorId = r.Class.TutorId,
                CourseId = r.Class.CourseId,
                StudyGroupId = r.Class.StudyGroupId,
                ClassDate = r.Class.ClassDate,
                StartTime = r.Class.StartTime,
                EndTime = r.Class.EndTime,
                AttendanceStatus = r.Row.AttendanceStatus!,
                TutorStatus = r.Class.TutorStatus,
                AdminDecided = r.Row.AdminDate != null,
                AdminNote = r.Row.AdminNote,
                VerificationStatus = AttendanceRules.NormalizeVerification(r.Row.VerificationStatus),
                RejectionReason = r.Row.RejectionReason,
                SubmittedDate = r.Row.SubmittedDate,
                VerifiedDate = r.Row.VerifiedDate,
                GroupName = r.GroupName,
                Topics = r.TopicIds.Select(id => new TopicRef(id, topics.GetValueOrDefault(id, "Topic"))).ToList()
            }).ToList();
            await AttachNames(records, new());
            return records;
        }

        private async Task AttachNames(List<AttendanceRecord> records, List<(int GroupClassId, int StudyGroupId)> keys)
        {
            if (records.Count == 0) return;

            var studentNames = await db.StudentNames(records.Select(r => r.StudentId));
            var tutorNames = await TutorNames(records.Select(r => r.TutorId));
            var courseTitles = await CourseTitles(records.Select(r => r.CourseId));
            var groupIds = keys.Select(k => k.StudyGroupId).Distinct().ToList();
            var groupNames = await db.StudyGroups.Where(g => groupIds.Contains(g.StudyGroupId))
                .ToDictionaryAsync(g => g.StudyGroupId, g => g.GroupName);
            var classToGroup = keys.GroupBy(k => k.GroupClassId)
                .ToDictionary(g => g.Key, g => g.First().StudyGroupId);

            foreach (var record in records)
            {
                record.StudentName = studentNames.GetValueOrDefault(record.StudentId, "Student");
                record.TutorName = tutorNames.GetValueOrDefault(record.TutorId, "Tutor");
                record.CourseTitle = courseTitles.GetValueOrDefault(record.CourseId, "Course");
                if (record.GroupClassId != null && classToGroup.TryGetValue(record.GroupClassId.Value, out var groupId))
                    record.GroupName = groupNames.GetValueOrDefault(groupId);
            }
        }

        private async Task<Dictionary<int, string>> TutorNames(IEnumerable<int> tutorIds)
        {
            var ids = tutorIds.Distinct().ToList();
            return await (from t in db.Tutors
                          join u in db.Users on t.UserId equals u.UserId
                          where ids.Contains(t.TutorId)
                          select new { t.TutorId, u.FullName })
                .ToDictionaryAsync(x => x.TutorId, x => x.FullName ?? "Tutor");
        }

        private async Task<Dictionary<int, string>> CourseTitles(IEnumerable<int> courseIds)
        {
            var ids = courseIds.Distinct().ToList();
            return await db.Courses.Where(c => ids.Contains(c.CourseId))
                .ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle ?? "Course");
        }

        /// <summary>The JSON shape every attendance screen consumes.</summary>
        private static object RecordDto(AttendanceRecord r) => new
        {
            kind = r.Kind.ToLowerInvariant(),
            attendanceId = r.AttendanceId,
            groupClassId = r.GroupClassId,
            requestId = r.RequestId,
            studentId = r.StudentId,
            studentName = r.StudentName,
            tutorId = r.TutorId,
            tutorName = r.TutorName,
            courseId = r.CourseId,
            courseTitle = r.CourseTitle,
            studyGroupId = r.StudyGroupId,
            groupName = r.GroupName,
            classDate = r.ClassDate,
            startTime = r.StartTime,
            endTime = r.EndTime,
            attendanceStatus = r.AttendanceStatus,
            tutorStatus = r.TutorStatus,
            adminDecided = r.AdminDecided,
            adminNote = r.AdminNote,
            verificationStatus = r.VerificationStatus,
            rejectionReason = r.RejectionReason,
            remarks = r.Remarks,
            submittedDate = r.SubmittedDate,
            verifiedDate = r.VerifiedDate,
            topics = r.Topics.Select(t => new { t.TopicId, t.TopicName }),
            canVerify = r.CanVerify,
            arrivedAt = r.ArrivedAt,
            endedAt = r.EndedAt,
            missingMinutes = r.MissingMinutes,
            timeInQuestion = r.TimeInQuestion
        };

        private async Task AttachTiming(List<AttendanceRecord> records)
        {
            var tutorIds = records.Select(r => r.TutorId).Distinct().ToList();
            var dates = records.Select(r => r.ClassDate).Distinct().ToList();
            var timings = await db.ClassSessionTimings.AsNoTracking()
                .Where(t => tutorIds.Contains(t.TutorId) && dates.Contains(t.ClassDate)).ToListAsync();
            var incidents = await db.TutorIncidents.AsNoTracking()
                .Where(i => tutorIds.Contains(i.TutorId) && dates.Contains(i.ClassDate)).ToListAsync();
            foreach (var record in records)
            {
                var timing = timings.FirstOrDefault(t => t.TutorId == record.TutorId
                    && t.ClassDate == record.ClassDate && t.StartTime == record.StartTime);
                var session = incidents.Where(i => i.TutorId == record.TutorId
                    && i.ClassDate == record.ClassDate && i.StartTime == record.StartTime).ToList();
                (record.ArrivedAt, record.EndedAt) = (timing?.ArrivedAt, timing?.EndedAt);
                record.MissingMinutes = TutorPerformance.Missing(session);
                record.TimeInQuestion = TutorPerformance.Unresolved(session);
            }
        }

        // =================================================================
        // Attendance history (tutor / student / parent)
        // =================================================================

        private async Task<List<object>> HistoryOf(int? tutorId, int? studentId, string? kind,
            string? verificationStatus, DateOnly? fromDate, DateOnly? toDate)
        {
            var records = new List<AttendanceRecord>();
            var only = (kind ?? "").Trim().ToLowerInvariant();
            if (only is not ("individual" or "makeup"))
                records.AddRange(await LoadGroupRecords(tutorId, studentId, verificationStatus, fromDate, toDate));
            if (only is not ("group" or "makeup"))
                records.AddRange(await LoadIndividualRecords(tutorId, studentId, verificationStatus, fromDate, toDate));
            if (only is not ("group" or "individual"))
                records.AddRange(await LoadMakeupRecords(tutorId, studentId, verificationStatus, fromDate, toDate));

            await AttachTiming(records);
            return records
                .OrderByDescending(r => r.ClassDate).ThenByDescending(r => r.StartTime)
                .Select(RecordDto).ToList();
        }

        /// <summary>Every attendance record this tutor submitted (group + individual).</summary>
        [Authorize(Roles = "Tutor")]
        [HttpGet("tutor/attendance/history")]
        public async Task<IActionResult> TutorHistory([FromQuery] int? studentId,
            [FromQuery] string? kind, [FromQuery] string? verificationStatus,
            [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate)
        {
            var tutor = await db.ApprovedTutor(User);
            if (tutor == null) return NotApprovedTutor();
            return Ok(await HistoryOf(tutor.TutorId, studentId, kind, verificationStatus, fromDate, toDate));
        }

        /// <summary>Submissions of this student that still need their decision.</summary>
        [Authorize(Roles = "Student")]
        [HttpGet("student/attendance/pending")]
        public async Task<IActionResult> StudentPending()
        {
            var studentId = await OwnStudentId();
            if (studentId == null) return NotFound(new { message = "Student not found." });
            return Ok(await HistoryOf(null, studentId.Value, null, "Pending", null, null));
        }

        /// <summary>Full attendance history of the logged-in student (group + individual).</summary>
        [Authorize(Roles = "Student")]
        [HttpGet("student/attendance/history")]
        public async Task<IActionResult> StudentHistory([FromQuery] string? kind,
            [FromQuery] string? verificationStatus,
            [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate)
        {
            var studentId = await OwnStudentId();
            if (studentId == null) return NotFound(new { message = "Student not found." });
            return Ok(await HistoryOf(null, studentId.Value, kind, verificationStatus, fromDate, toDate));
        }

        /// <summary>Attendance history of one of the parent's linked students.</summary>
        [Authorize(Roles = "Parent")]
        [HttpGet("parent/children/{studentId:int}/attendance/history")]
        public async Task<IActionResult> ChildHistory(int studentId, [FromQuery] string? kind,
            [FromQuery] string? verificationStatus,
            [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate)
        {
            if (!await IsMyChild(studentId))
                return StatusCode(403, new { message = "This student does not belong to you." });
            return Ok(await HistoryOf(null, studentId, kind, verificationStatus, fromDate, toDate));
        }

        /// <summary>Submissions of the child that are still waiting for the student.</summary>
        [Authorize(Roles = "Parent")]
        [HttpGet("parent/children/{studentId:int}/attendance/pending")]
        public async Task<IActionResult> ChildPending(int studentId)
        {
            if (!await IsMyChild(studentId))
                return StatusCode(403, new { message = "This student does not belong to you." });
            return Ok(await HistoryOf(null, studentId, null, "Pending", null, null));
        }

        /// <summary>One class record in full detail. Only the people involved may read it.</summary>
        [Authorize(Roles = "Tutor,Student,Parent")]
        [HttpGet("records/{kind}/{attendanceId:int}")]
        public async Task<IActionResult> Record(string kind, int attendanceId)
        {
            bool isIndividual = string.Equals(kind, "individual", StringComparison.OrdinalIgnoreCase);
            bool isGroup = string.Equals(kind, "group", StringComparison.OrdinalIgnoreCase);
            bool isMakeup = string.Equals(kind, "makeup", StringComparison.OrdinalIgnoreCase);
            if (!isIndividual && !isGroup && !isMakeup)
                return BadRequest(new { message = "Attendance kind must be 'group', 'individual' or 'makeup'." });

            var record = isIndividual
                ? (await LoadIndividualRecords(null, null, null, null, null, attendanceId)).FirstOrDefault()
                : isMakeup ? (await LoadMakeupRecords(null, null, null, null, null, attendanceId)).FirstOrDefault()
                : (await LoadGroupRecords(null, null, null, null, null, attendanceId)).FirstOrDefault();
            if (record == null) return NotFound(new { message = "Attendance record not found." });

            if (User.IsInRole("Tutor"))
            {
                var tutor = await db.ApprovedTutor(User);
                if (tutor == null || tutor.TutorId != record.TutorId) return ForbiddenRecord();
            }
            else if (User.IsInRole("Student"))
            {
                var studentId = await OwnStudentId();
                if (studentId == null || studentId.Value != record.StudentId) return ForbiddenRecord();
            }
            else
            {
                if (!await IsMyChild(record.StudentId)) return ForbiddenRecord();
            }

            await AttachTiming(new List<AttendanceRecord> { record });
            return Ok(RecordDto(record));
        }

        private ObjectResult ForbiddenRecord() => StatusCode(403,
            new { message = "This attendance record does not belong to you." });

        // =================================================================
        // Student verification: accept / reject
        // =================================================================

        /// <summary>
        /// The student confirms ("Accepted") or refuses ("Rejected") an attendance
        /// submission. Rejecting requires a reason; the record is kept (never deleted)
        /// and the tutor is notified so the record can be corrected and resubmitted.
        /// </summary>
        [Authorize(Roles = "Student")]
        [HttpPut("student/attendance/{kind}/{attendanceId:int}/verify")]
        public async Task<IActionResult> VerifyAttendance(string kind, int attendanceId,
            [FromBody] VerifyAttendanceDto dto)
        {
            if (dto == null) return BadRequest(new { message = "A decision is required." });

            var studentId = await OwnStudentId();
            if (studentId == null) return NotFound(new { message = "Student not found." });

            var decision = AttendanceRules.NormalizeVerification(dto.Decision);
            var raw = (dto.Decision ?? string.Empty).Trim().ToLowerInvariant();
            if (raw is "accept" or "accepted" or "approve" or "approved") decision = "Accepted";
            if (raw is "reject" or "rejected" or "deny" or "denied") decision = "Rejected";
            if (decision == "Pending")
                return BadRequest(new { message = "Decision must be Accepted or Rejected." });

            string? reason = dto.Reason?.Trim();
            if (decision == "Rejected")
            {
                if ((reason?.Length ?? 0) < AttendanceRules.RejectionReasonMinLength)
                    return BadRequest(new { message = "Please write at least 5 characters explaining the rejection." });
                if (reason!.Length > AttendanceRules.RejectionReasonMaxLength)
                    return BadRequest(new { message = "The rejection reason can be at most 500 characters." });
            }
            else
            {
                reason = null;
            }

            bool isIndividual = string.Equals(kind, "individual", StringComparison.OrdinalIgnoreCase);
            bool isGroup = string.Equals(kind, "group", StringComparison.OrdinalIgnoreCase);
            bool isMakeup = string.Equals(kind, "makeup", StringComparison.OrdinalIgnoreCase);
            if (!isIndividual && !isGroup && !isMakeup)
                return BadRequest(new { message = "Attendance kind must be 'group', 'individual' or 'makeup'." });

            var now = DateTime.UtcNow;
            int tutorId;
            int courseId;
            DateOnly classDate;
            TimeOnly startTime;
            string? previous;
            int? studyGroupId = null, requestId = null;

            // The record and the fee it changes are saved together.
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

            if (isGroup)
            {
                var row = await db.GroupClassAttendances
                    .Include(a => a.GroupClass)
                    .FirstOrDefaultAsync(a => a.AttendanceId == attendanceId);
                if (row == null) return NotFound(new { message = "Attendance record not found." });
                // Students can only verify their own records.
                if (row.StudentId != studentId.Value) return ForbiddenRecord();

                previous = AttendanceRules.NormalizeVerification(row.VerificationStatus);
                if (previous != "Pending")
                    return Conflict(new
                    {
                        message = previous == "Accepted"
                        ? "You have already accepted this attendance."
                        : "You rejected this attendance. Waiting for the tutor to update it."
                    });
                if (decision == "Rejected" && await InFinalFee(new List<int?> { row.GroupFeeId }))
                    return Conflict(new { message = "This class has already been billed, so it can no longer be rejected." });

                row.VerificationStatus = decision;
                row.RejectionReason = reason;
                row.VerifiedDate = now;
                studyGroupId = row.GroupClass.StudyGroupId;
                tutorId = row.GroupClass.TutorId;
                courseId = row.GroupClass.CourseId;
                classDate = row.GroupClass.ClassDate;
                startTime = row.GroupClass.StartTime;
            }
            else if (isMakeup)
            {
                var row = await db.MakeupClassStudents.Include(s => s.MakeupClass)
                    .FirstOrDefaultAsync(s => s.MakeupStudentId == attendanceId && s.VerificationStatus != null);
                if (row == null) return NotFound(new { message = "Attendance record not found." });
                if (row.StudentId != studentId.Value) return ForbiddenRecord();

                previous = AttendanceRules.NormalizeVerification(row.VerificationStatus);
                if (previous != "Pending")
                    return Conflict(new
                    {
                        message = previous == "Accepted"
                        ? "You have already accepted this attendance."
                        : "You rejected this attendance. Waiting for the tutor to update it."
                    });
                if (decision == "Rejected" && await InFinalFee(new List<int?> { row.GroupFeeId }))
                    return Conflict(new { message = "This class has already been billed, so it can no longer be rejected." });

                row.VerificationStatus = decision;
                row.RejectionReason = reason;
                row.VerifiedDate = now;
                studyGroupId = row.MakeupClass.StudyGroupId;
                tutorId = row.MakeupClass.TutorId;
                courseId = row.MakeupClass.CourseId;
                classDate = row.MakeupClass.ClassDate;
                startTime = row.MakeupClass.StartTime;
            }
            else
            {
                var row = await db.IndividualClassAttendances
                    .FirstOrDefaultAsync(a => a.IndividualAttendanceId == attendanceId);
                if (row == null) return NotFound(new { message = "Attendance record not found." });
                if (row.StudentId != studentId.Value) return ForbiddenRecord();

                previous = AttendanceRules.NormalizeVerification(row.VerificationStatus);
                if (previous != "Pending")
                    return Conflict(new
                    {
                        message = previous == "Accepted"
                        ? "You have already accepted this attendance."
                        : "You rejected this attendance. Waiting for the tutor to update it."
                    });

                row.VerificationStatus = decision;
                row.RejectionReason = reason;
                row.VerifiedDate = now;
                requestId = row.RequestId;
                tutorId = row.TutorId;
                courseId = row.CourseId;
                classDate = row.ClassDate;
                startTime = row.StartTime;
            }

            // A late class needs the student's opinion: it decides whether Full Pay is offered.
            var incidents = await db.SessionIncidents(tutorId, classDate, startTime);
            var missing = TutorPerformance.Missing(incidents);
            bool askSatisfied = decision == "Accepted" && (missing > 0 || TutorPerformance.Unresolved(incidents));
            if (askSatisfied && dto.Satisfied == null)
                return BadRequest(new { message = "Your tutor was late. Say whether you were satisfied with the class." });

            try
            {
                await db.SaveChangesAsync();
                if (askSatisfied)
                {
                    var rows = requestId != null
                        ? await db.IndividualClasses(new[] { requestId.Value })
                        : await db.GroupClassRows(studyGroupId!.Value);
                    await db.SyncClasses(rows.Where(r => r.TutorId == tutorId && r.ClassDate == classDate
                                                         && r.Start == startTime).ToList(),
                        (isIndividual ? "individual" : isMakeup ? "makeup" : "group", attendanceId, dto.Satisfied!.Value));
                }
                if (requestId != null) await db.RecalculateEnrolment(requestId.Value);
                if (studyGroupId != null) await db.RecalculateGroup(studyGroupId.Value);
                await transaction.CommitAsync();
            }
            catch (BillingException ex)
            {
                return Conflict(new { message = ex.Message });
            }
            if (requestId != null) await notifications.TryNotifyEarningAddedAsync(requestId.Value);
            await NotifySafely(() => db.EvaluateTutor(tutorId));

            var courseTitle = await db.Courses.Where(c => c.CourseId == courseId)
                .Select(c => c.CourseTitle).FirstOrDefaultAsync() ?? "your course";
            var savedKind = isIndividual ? "individual" : isMakeup ? "makeup" : "group";
            await NotifySafely(() => NotifyVerification(savedKind, attendanceId,
                tutorId, studentId.Value, courseTitle, classDate, decision, reason, now));

            return Ok(new
            {
                message = decision == "Accepted"
                    ? "Attendance accepted."
                    : "Attendance rejected. Your tutor has been notified.",
                kind = savedKind,
                attendanceId,
                verificationStatus = decision,
                rejectionReason = reason
            });
        }

        // =================================================================
        // In-app notifications (reuse NotificationService + Notification table)
        // =================================================================

        private async Task NotifySafely(Func<Task> write)
        {
            try
            {
                await write();
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "An attendance notification could not be saved; the attendance change itself was committed.");
            }
        }

        private static string? TutorStatusOf(string? status) => (status ?? "Present").Trim().ToLowerInvariant() switch
        {
            "present" => "Present",
            "absent" => "Absent",
            _ => null
        };

        /// <summary>Any of these group_fee_id values is a closed fee (or was waived).</summary>
        private async Task<bool> InFinalFee(IReadOnlyCollection<int?> feeIds)
        {
            if (feeIds.Contains(GroupBilling.Waived)) return true;
            var ids = feeIds.Where(id => id > 0).Select(id => id!.Value).ToList();
            return ids.Count > 0
                && await db.StudentCourseFees.AnyAsync(f => ids.Contains(f.FeeId) && f.FinalizedAt != null);
        }

        private static string Trim(string value, int max) =>
            value.Length <= max ? value : value[..(max - 3)] + "...";

        /// <summary>Tutor submitted attendance -> tell the student (in-app only).</summary>
        private async Task NotifyAttendanceSubmitted(string kind, int attendanceId, int studentId,
            int courseId, string courseTitle, DateOnly classDate, string attendanceStatus,
            IEnumerable<string> topicNames, DateTime submittedAt, string tutorStatus)
        {
            var studentUserId = await db.Students.Where(s => s.StudentId == studentId)
                .Select(s => s.UserId).FirstOrDefaultAsync();
            if (studentUserId == null || studentUserId.Value <= 0) return;

            var topics = string.Join(", ", topicNames.Where(t => !string.IsNullOrWhiteSpace(t)));
            var message = $"Your tutor marked you {attendanceStatus} and themselves {tutorStatus} in {courseTitle} on {classDate:dd MMM yyyy}."
                          + (topics.Length > 0 ? $" Topics covered: {topics}." : string.Empty)
                          + " Please accept or reject this attendance.";

            await notifications.CreateAsync(studentUserId.Value, "AttendanceSubmitted",
                "Attendance submitted",
                Trim(message, 1000),
                dedupeKey: $"attendance:submitted:{kind}:{attendanceId}:{studentUserId}:{submittedAt:yyyyMMddHHmmssfff}",
                actionRoute: "StudentAttendanceVerify",
                actionId: attendanceId);
        }

        /// <summary>Student accepted / rejected -> tell the tutor (in-app only).</summary>
        private async Task NotifyVerification(string kind, int attendanceId, int tutorId, int studentId,
            string courseTitle, DateOnly classDate, string decision, string? reason, DateTime verifiedAt)
        {
            var tutorUserId = await db.Tutors.Where(t => t.TutorId == tutorId)
                .Select(t => t.UserId).FirstOrDefaultAsync();
            if (tutorUserId == null || tutorUserId.Value <= 0) return;

            var studentName = (await db.StudentNames(new[] { studentId }))
                .GetValueOrDefault(studentId, "The student");

            bool accepted = decision == "Accepted";
            var message = accepted
                ? $"{studentName} accepted the attendance you submitted for {courseTitle} on {classDate:dd MMM yyyy}."
                : $"{studentName} rejected the attendance you submitted for {courseTitle} on {classDate:dd MMM yyyy}."
                  + $" Reason: {(string.IsNullOrWhiteSpace(reason) ? "No reason given." : reason)}"
                  + " Please review and submit the corrected record.";

            await notifications.CreateAsync(tutorUserId.Value,
                accepted ? "AttendanceAccepted" : "AttendanceRejected",
                accepted ? "Attendance accepted" : "Attendance rejected",
                Trim(message, 1000),
                dedupeKey: $"attendance:{(accepted ? "accepted" : "rejected")}:{kind}:{attendanceId}:{tutorUserId}:{verifiedAt:yyyyMMddHHmmssfff}",
                actionRoute: "TutorAttendanceHistory",
                actionId: attendanceId);
        }
    }
    public class TopicInputDto
    {
        public string? TopicName { get; set; }
        public string? Description { get; set; }
    }

    public class AddTopicsDto
    {
        public List<TopicInputDto>? Topics { get; set; }
    }

    public class UpdateTopicDto
    {
        public string? TopicName { get; set; }
        public string? Description { get; set; }
        public int? TopicOrder { get; set; }
        public string? Status { get; set; }
    }

    public class StudentAttendanceInputDto
    {
        public int StudentId { get; set; }
        public string? Status { get; set; }
        public string? Remarks { get; set; }
    }

    /// <summary>Attendance of one individual class (Visiting or Non-Visiting tutor).</summary>
    public class SaveIndividualAttendanceDto
    {
        // Present | Absent | Late | Excused
        public string? Status { get; set; }
        // The tutor's own: Present | Absent
        public string? TutorStatus { get; set; }
        public string? Remarks { get; set; }
        public List<int>? TopicIds { get; set; }
    }

    /// <summary>Student's decision on a submitted attendance record.</summary>
    public class VerifyAttendanceDto
    {
        // Accepted | Rejected (also accepts Accept/Reject, approve/deny)
        public string? Decision { get; set; }
        // Required when rejecting.
        public string? Reason { get; set; }
        // Required when accepting a class the tutor was late for.
        public bool? Satisfied { get; set; }
    }

    public class SaveGroupClassDto
    {
        public DateOnly ClassDate { get; set; }
        public TimeOnly StartTime { get; set; }
        public TimeOnly EndTime { get; set; }
        public string? TutorStatus { get; set; }
        public string? Remarks { get; set; }
        public List<int>? TopicIds { get; set; }
        public List<StudentAttendanceInputDto>? Attendance { get; set; }
    }

    public class CreateMakeupClassDto
    {
        public int StudyGroupId { get; set; }
        public DateOnly ClassDate { get; set; }
        public TimeOnly StartTime { get; set; }
        public TimeOnly EndTime { get; set; }
        public int? LtRoomId { get; set; }
        public string? Remarks { get; set; }
        public List<int>? TopicIds { get; set; }
        public List<int>? StudentIds { get; set; }
    }

    public class MarkMakeupAttendanceDto
    {
        public string? TutorStatus { get; set; }
        public List<StudentAttendanceInputDto>? Attendance { get; set; }
    }
}
