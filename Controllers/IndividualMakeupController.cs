using System.Data;
using System.Globalization;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>
/// Make-up classes of one-to-one courses (Visiting and Non-Visiting). The tutor proposes a
/// time, the student accepts or rejects it. A make-up is a normal booked class that points
/// at the missed one; it is charged only when both attend.
/// </summary>
[ApiController]
[Authorize]
[Route("api/[controller]")]
public sealed class IndividualMakeupController(HouseofTutorContext db, NotificationService notifications)
    : ControllerBase
{
    /// <summary>A make-up in one of these states already covers the missed class.</summary>
    private static readonly string[] Covering = { "RequestedByTutor", "Accepted", "Complete" };

    /// <summary>
    /// Missed classes of the tutor without a make-up: the tutor or the student was absent,
    /// or the student took leave. A make-up that was missed is listed again itself.
    /// </summary>
    [Authorize(Roles = "Tutor")]
    [HttpGet("tutor/missed")]
    public async Task<IActionResult> Missed()
    {
        var tutor = await db.ApprovedTutor(User);
        if (tutor == null) return NotApproved();
        var classes = await MissedClasses(tutor.TutorId);
        var names = await db.TopicNames(classes.SelectMany(c => c.TopicIds));
        return Ok(classes.Select(c => new
        {
            c.RequestId,
            c.StudentId,
            c.StudentName,
            c.CourseId,
            c.CourseTitle,
            c.ClassDate,
            c.Time,
            c.Reason,
            c.OnLeave,
            Topics = c.TopicIds.Select(id => new { TopicId = id, TopicName = names.GetValueOrDefault(id, "Topic") })
        }));
    }

    [Authorize(Roles = "Tutor")]
    [HttpPost("tutor/{requestId:int}")]
    public async Task<IActionResult> Create(int requestId, [FromBody] IndividualMakeupDto dto)
    {
        try { return await Offered(requestId, dto); }
        catch (Exception ex) when (ClassRules.IsDeadlock(ex)) { return Conflict(new { message = ClassRules.Busy }); }
    }

    private async Task<IActionResult> Offered(int requestId, IndividualMakeupDto dto)
    {
        var tutor = await db.ApprovedTutor(User);
        if (tutor == null) return NotApproved();
        if (dto == null || dto.StartTime >= dto.EndTime)
            return BadRequest(new { message = "End time must be after start time." });
        if (dto.ClassDate.ToDateTime(dto.StartTime) <= PakistanTime.Now())
            return BadRequest(new { message = "The make-up class must be scheduled in the future." });
        if (!SlotFormat.IsStandard(dto.StartTime, dto.EndTime))
            return BadRequest(new { message = SlotFormat.NotASlot });

        // Serializable: a double tap cannot book two make-ups for one class.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

        var classes = await MissedClasses(tutor.TutorId);
        var chosenClass = classes.FirstOrDefault(c => c.RequestId == requestId);
        if (chosenClass == null)
            return Conflict(new { message = "This class does not need a make-up, or already has one." });

        // Only this student's missed topics of this subject. They are required when there are any.
        var open = classes.Where(c => c.StudentId == chosenClass.StudentId && c.CourseId == chosenClass.CourseId)
            .SelectMany(c => c.TopicIds).ToHashSet();
        var topicIds = dto.TopicIds?.Distinct().ToList() ?? new List<int>();
        if (topicIds.Any(id => !open.Contains(id)))
            return BadRequest(new { message = "Choose only topics this student missed in this subject." });
        if (open.Count > 0 && !topicIds.Any(chosenClass.TopicIds.Contains))
            return BadRequest(new { message = "Select at least one topic missed in this class." });
        var missed = await db.Requests.AsNoTracking().FirstAsync(r => r.RequestId == requestId);

        var clash = await db.FindClassClash(tutor.TutorId, new[] { missed.StudentId!.Value },
            new[] { new ClassSession(dto.ClassDate, dto.StartTime, dto.EndTime) });
        if (clash != null) return Conflict(new { message = clash });
        // The room is booked when the student accepts; there must be one to offer.
        if (tutor.TeachingMode == "Non-Visiting"
            && (await db.LoadRoomBoard(dto.ClassDate)).RoomFor(tutor.TutorId, dto.ClassDate, dto.StartTime, dto.EndTime) == null)
            return Conflict(new { message = NoRoom });

        var makeup = new Request
        {
            StudentId = missed.StudentId,
            TutorId = missed.TutorId,
            CourseId = missed.CourseId,
            Day = dto.ClassDate.DayOfWeek.ToString(),
            Time = string.Create(CultureInfo.InvariantCulture,
                $"{dto.StartTime:hh:mm tt}-{dto.EndTime:hh:mm tt}").ToLowerInvariant(),
            ClassDate = dto.ClassDate,
            Status = "RequestedByTutor",
            RequestType = "Makeup",
            MakeupForRequestId = missed.RequestId,
            RequestDate = DateTime.Now,
            LearningMode = missed.LearningMode,
            LearningDuration = missed.LearningDuration,
            LearningDurationUnit = missed.LearningDurationUnit,
            RequestGroupId = missed.RequestGroupId,
            TutorSequence = missed.TutorSequence
        };
        db.Requests.Add(makeup);
        await db.SaveChangesAsync();
        db.RequestMakeupTopics.AddRange(topicIds.Select(id =>
            new RequestMakeupTopic { RequestId = makeup.RequestId, TopicId = id }));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        var topicNames = (await db.TopicNames(topicIds)).Values.OrderBy(n => n).ToList();
        var about = topicNames.Count == 0 ? "" : $" Topics: {string.Join(", ", topicNames)}.";
        if (about.Length > 500) about = about[..500];

        var studentUserId = await db.Students.Where(s => s.StudentId == makeup.StudentId)
            .Select(s => s.UserId).FirstOrDefaultAsync();
        if (studentUserId is int userId)
            await notifications.TryCreateAsync(userId, "MakeupScheduled", "Make-up class offered",
                $"Your tutor offered a make-up class on {dto.ClassDate:ddd, dd MMM yyyy} at {makeup.Time}. " +
                "Please accept or reject it." + about,
                $"onetoone-makeup:offered:{makeup.RequestId}:{userId}",
                actionRoute: "IndividualMakeups", actionId: makeup.RequestId);

        return Ok(new { message = "Make-up class sent to the student.", makeup.RequestId });
    }

    /// <summary>Offers still waiting for the student.</summary>
    [Authorize(Roles = "Tutor,Student")]
    [HttpGet("offers")]
    public async Task<IActionResult> Offers()
    {
        var userId = User.UserId();
        var asTutor = User.IsInRole("Tutor");
        var rows = await (
            from r in db.Requests.AsNoTracking()
            join s in db.Students on r.StudentId equals (int?)s.StudentId
            join su in db.Users on s.UserId equals (int?)su.UserId
            join t in db.Tutors on r.TutorId equals (int?)t.TutorId
            join tu in db.Users on t.UserId equals (int?)tu.UserId
            join c in db.Courses on r.CourseId equals (int?)c.CourseId
            where r.RequestType == "Makeup" && r.Status == "RequestedByTutor"
                  && (asTutor ? t.UserId == userId : s.UserId == userId)
            orderby r.ClassDate
            select new
            {
                r.RequestId,
                StudentName = su.FullName,
                TutorName = tu.FullName,
                c.CourseTitle,
                r.ClassDate,
                r.Time,
                MissedDate = db.Requests.Where(m => m.RequestId == r.MakeupForRequestId)
                    .Select(m => m.ClassDate).FirstOrDefault()
            }).ToListAsync();

        var ids = rows.Select(r => r.RequestId).ToList();
        var chosen = await db.RequestMakeupTopics.AsNoTracking().Where(t => ids.Contains(t.RequestId)).ToListAsync();
        var names = await db.TopicNames(chosen.Select(t => t.TopicId));
        return Ok(rows.Select(r => new
        {
            r.RequestId,
            r.StudentName,
            r.TutorName,
            r.CourseTitle,
            r.ClassDate,
            r.Time,
            r.MissedDate,
            Topics = chosen.Where(t => t.RequestId == r.RequestId)
                .Select(t => names.GetValueOrDefault(t.TopicId, "Topic")).OrderBy(n => n)
        }));
    }

    [Authorize(Roles = "Student")]
    [HttpPut("student/{requestId:int}/accept")]
    public Task<IActionResult> Accept(int requestId) => Answer(requestId, true);

    [Authorize(Roles = "Student")]
    [HttpPut("student/{requestId:int}/reject")]
    public Task<IActionResult> Reject(int requestId) => Answer(requestId, false);

    /// <summary>The tutor withdraws an offer the student has not answered.</summary>
    [Authorize(Roles = "Tutor")]
    [HttpPut("tutor/{requestId:int}/cancel")]
    public async Task<IActionResult> Cancel(int requestId)
    {
        var offer = await Offer(requestId);
        if (offer == null || !await db.IsOwnTutorClass(User, offer))
            return NotFound(new { message = "Make-up offer not found." });
        offer.Status = "Cancelled";
        await db.SaveChangesAsync();
        return Ok(new { message = "Make-up offer withdrawn." });
    }

    private async Task<IActionResult> Answer(int requestId, bool accept)
    {
        try { return await Decide(requestId, accept); }
        catch (Exception ex) when (ClassRules.IsDeadlock(ex)) { return Conflict(new { message = ClassRules.Busy }); }
    }

    private async Task<IActionResult> Decide(int requestId, bool accept)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var offer = await Offer(requestId);
        if (offer == null || !await db.IsOwnStudentClass(User, offer))
            return NotFound(new { message = "Make-up offer not found." });

        if (accept)
        {
            if (!ClassRules.TryClassTime(offer.Time, out var start, out var end)
                || offer.ClassDate!.Value.ToDateTime(start) <= PakistanTime.Now())
                return Conflict(new { message = "This time has already passed. Ask your tutor for a new one." });
            var clash = await db.FindClassClash(offer.TutorId, new[] { offer.StudentId!.Value },
                new[] { new ClassSession(offer.ClassDate.Value, start, end) });
            if (clash != null) return Conflict(new { message = clash });

            var mode = await db.Tutors.Where(t => t.TutorId == offer.TutorId).Select(t => t.TeachingMode).FirstOrDefaultAsync();
            if (mode == "Non-Visiting")
            {
                var date = offer.ClassDate.Value;
                var room = (await db.LoadRoomBoard(date)).RoomFor(offer.TutorId!.Value, date, start, end);
                if (room == null) return Conflict(new { message = NoRoom });
                var booking = Scheduling.NewRecurringLtRoomBooking(new LtRoomOption { LtRoomId = room.LtRoomId },
                    offer.TutorId.Value, offer.CourseId!.Value, offer.StudentId, null, date.DayOfWeek.ToString(), start, end);
                booking.ClassDate = date;
                db.LtRoomBookings.Add(booking);
            }
        }

        offer.Status = accept ? "Accepted" : "Rejected";
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        var tutorUserId = await db.Tutors.Where(t => t.TutorId == offer.TutorId)
            .Select(t => t.UserId).FirstOrDefaultAsync();
        if (tutorUserId is int userId)
            await notifications.TryCreateAsync(userId, "MakeupScheduled",
                accept ? "Make-up class accepted" : "Make-up class rejected",
                $"The student {(accept ? "accepted" : "rejected")} the make-up class on {offer.ClassDate:dd MMM yyyy}.",
                $"onetoone-makeup:{offer.Status!.ToLowerInvariant()}:{offer.RequestId}:{userId}",
                actionRoute: "IndividualMakeups", actionId: offer.RequestId);

        return Ok(new { message = accept ? "Make-up class booked." : "Make-up class rejected." });
    }

    private const string NoRoom = "No LT room is free at this time. Choose another time.";

    private Task<Request?> Offer(int requestId) => db.Requests.FirstOrDefaultAsync(r =>
        r.RequestId == requestId && r.RequestType == "Makeup" && r.Status == "RequestedByTutor");

    private sealed record MissedClass(int RequestId, int StudentId, string StudentName, int CourseId,
        string CourseTitle, DateOnly? ClassDate, string? Time, string Reason, bool OnLeave, List<int> TopicIds);

    private async Task<List<MissedClass>> MissedClasses(int tutorId)
    {
        var requests = await db.Requests.AsNoTracking().Include(r => r.RequestGroup)
            .Where(r => r.TutorId == tutorId && r.StudentId != null && r.CourseId != null && r.StudyGroupId == null)
            .ToListAsync();
        var ids = requests.Select(r => r.RequestId).ToList();

        var records = await db.IndividualClassAttendances.AsNoTracking()
            .Where(a => ids.Contains(a.RequestId))
            .ToDictionaryAsync(a => a.RequestId);
        var onLeave = (await db.Set<ClassCancellationRequest>()
                .Where(c => ids.Contains(c.RequestId) && c.Status == "Approved")
                .Select(c => c.RequestId).ToListAsync())
            .ToHashSet();
        var covered = requests.Where(r => r.MakeupForRequestId != null && Covering.Contains(r.Status))
            .Select(r => r.MakeupForRequestId!.Value).ToHashSet();

        var missed = new List<(Request Class, string Reason)>();
        foreach (var r in requests.Where(r => !covered.Contains(r.RequestId) && r.RequestGroup?.Status != "Left"))
        {
            if (records.TryGetValue(r.RequestId, out var a))
            {
                // A disputed record has to be settled first.
                if (AttendanceRules.NormalizeVerification(a.VerificationStatus) == "Rejected" && a.AdminDate == null)
                    continue;
                if (a.TutorStatus == "Absent") missed.Add((r, "You were absent"));
                else if (!AttendanceRules.Attended(a.AttendanceStatus)) missed.Add((r, "Student was absent"));
            }
            else if (r.Status == "Cancelled" && onLeave.Contains(r.RequestId))
                missed.Add((r, "Student took leave"));
        }

        var names = await db.StudentNames(missed.Select(m => m.Class.StudentId!.Value));
        var courseIds = missed.Select(m => m.Class.CourseId!.Value).Distinct().ToList();
        var courses = await db.Courses.Where(c => courseIds.Contains(c.CourseId))
            .ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle ?? "Course");

        var topics = await MissedTopics(missed.Select(m => m.Class).ToList(), records);
        var result = new List<MissedClass>();
        foreach (var (cls, reason) in missed.OrderByDescending(m => m.Class.ClassDate))
        {
            // A finalized course takes no more classes.
            if (await db.CourseAlreadyBilled(cls.RequestId)) continue;
            result.Add(new MissedClass(cls.RequestId, cls.StudentId!.Value,
                names.GetValueOrDefault(cls.StudentId!.Value, "Student"), cls.CourseId!.Value,
                courses.GetValueOrDefault(cls.CourseId!.Value, "Course"), cls.ClassDate, cls.Time, reason,
                !records.ContainsKey(cls.RequestId), topics[cls.RequestId]));
        }
        return result;
    }

    /// <summary>
    /// Topics to make up for each missed class: the ones saved on its attendance, or for a
    /// class on leave the subject's active topics. Topics the student attended since, or that
    /// are in a make-up still to be held, are left out.
    /// </summary>
    private async Task<Dictionary<int, List<int>>> MissedTopics(
        List<Request> missed, Dictionary<int, IndividualClassAttendance> records)
    {
        var studentIds = missed.Select(r => r.StudentId!.Value).Distinct().ToList();
        var courseIds = missed.Select(r => r.CourseId!.Value).Distinct().ToList();

        var taught = await (
            from t in db.IndividualClassTopics
            join a in db.IndividualClassAttendances on t.IndividualAttendanceId equals a.IndividualAttendanceId
            where studentIds.Contains(a.StudentId) && courseIds.Contains(a.CourseId)
            select new { a.RequestId, a.StudentId, a.CourseId, a.AttendanceStatus, a.TutorStatus, t.TopicId })
            .ToListAsync();
        var done = taught
            .Where(x => x.TutorStatus != "Absent" && AttendanceRules.Attended(x.AttendanceStatus))
            .Select(x => (x.StudentId, x.CourseId, x.TopicId)).ToHashSet();

        var pending = await db.Requests.AsNoTracking()
            .Where(r => r.MakeupForRequestId != null && r.StudentId != null && r.CourseId != null
                        && studentIds.Contains(r.StudentId.Value) && courseIds.Contains(r.CourseId.Value)
                        && Covering.Contains(r.Status)
                        && !db.IndividualClassAttendances.Any(a => a.RequestId == r.RequestId))
            .Select(r => new { r.RequestId, StudentId = r.StudentId!.Value, CourseId = r.CourseId!.Value })
            .ToListAsync();
        foreach (var m in pending)
            foreach (var topicId in await db.MakeupTopicIds(m.RequestId))
                done.Add((m.StudentId, m.CourseId, topicId));

        var subjectTopics = (await db.CourseTopics.AsNoTracking()
                .Where(t => courseIds.Contains(t.CourseId) && t.Status == "Active")
                .OrderBy(t => t.TopicOrder).ThenBy(t => t.TopicId)
                .Select(t => new { t.CourseId, t.TopicId }).ToListAsync())
            .ToLookup(t => t.CourseId, t => t.TopicId);
        var saved = taught.ToLookup(x => x.RequestId, x => x.TopicId);

        return missed.ToDictionary(r => r.RequestId, r =>
            // A verified no-show has no topics saved, so the subject's topics are offered.
            (saved.Contains(r.RequestId) ? saved[r.RequestId] : subjectTopics[r.CourseId!.Value])
            .Where(id => !done.Contains((r.StudentId!.Value, r.CourseId!.Value, id))).ToList());
    }

    private ObjectResult NotApproved() =>
        StatusCode(403, new { message = "Only an approved tutor can do this." });
}

public sealed class IndividualMakeupDto
{
    public DateOnly ClassDate { get; set; }
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }
    public List<int>? TopicIds { get; set; }
}
