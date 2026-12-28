using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;
using Request = HouseofTutorAPI.Models.Request;

namespace HouseofTutorAPI.Services;

public sealed record MoveResult(int Code, string Message, Request? Move = null, Request? Original = null)
{
    public bool Ok => Code == 200;
    public static MoveResult Fail(string message, int code = 400) => new(code, message);
}

/// <summary>
/// Rescheduling and prescheduling, the same for students and tutors. The original class stays booked
/// until the other side accepts. A group class has one request per member.
/// </summary>
public static class ClassMoves
{
    public const string ByStudent = "RequestedByStudent";
    public const string ByTutor = "RequestedByTutor";

    private static bool IsMoveType(string? type) => type is "Reschedule" or "Preschedule";
    private static string Slot(string? time) => (SlotFormat.Time(time) ?? "").Replace(" ", "").ToLowerInvariant();

    /// <summary>The new time, with the same length as the original class so the fee does not change.</summary>
    private static string? ManualTime(string originalTime, string? entered, out string? error)
    {
        error = null;
        TimeOnly start;
        if (ClassRules.TryClassTime(entered, out var from, out _)) start = from;
        else if (!TimeOnly.TryParse(entered, out start)) { error = "Choose a valid time."; return null; }

        var length = ClassRules.TryClassTime(originalTime, out var s, out var e) ? e - s : TimeSpan.FromHours(1);
        var end = start.Add(length, out var days);
        if (days != 0) { error = "The class must end on the same day."; return null; }
        return SlotFormat.Time(string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{0:h:mm tt}-{1:h:mm tt}", start, end).ToLowerInvariant());
    }

    public static async Task<MoveResult> ProposeClassMove(this HouseofTutorContext db, NotificationService notifications,
        Request original, DateOnly newDate, string? time, string? day, string type, bool manual, string role)
    {
        if (!IsMoveType(type)) return MoveResult.Fail("Choose Reschedule or Preschedule.");
        if (original.ClassDate is not DateOnly originalDate) return MoveResult.Fail("Original class date is missing.");

        // A tutor may also give a cancelled class a new date, while the course is still running.
        var wasCancelled = original.Status == "Cancelled" && role == "Tutor" && type == "Reschedule";
        if (original.Status != "Accepted" && !wasCancelled)
            return MoveResult.Fail("Only accepted (upcoming) classes can be rescheduled or pre-scheduled.");
        if (wasCancelled)
        {
            var courseLeft = await db.RequestGroups.AnyAsync(g => g.RequestGroupId == original.RequestGroupId && g.Status == "Left");
            var fee = await db.FindEnrolmentFee(original.StudentId ?? 0, original.TutorId ?? 0, original.CourseId ?? 0, original.RequestGroupId);
            if (courseLeft || fee?.FinalizedAt != null)
                return MoveResult.Fail("This course is no longer running, so its cancelled classes cannot be rescheduled.");
        }
        if (string.IsNullOrWhiteSpace(time)) return MoveResult.Fail("Choose a time.");

        var today = DateOnly.FromDateTime(PakistanTime.Now());
        if (type == "Reschedule" && (newDate <= today || newDate <= originalDate))
            return MoveResult.Fail("Rescheduled date must be after today and the original class date.");
        if (type == "Preschedule" && (newDate < today || newDate >= originalDate))
            return MoveResult.Fail("Pre-scheduled date must be before the original class date and not in the past.");

        if (manual)
        {
            time = ManualTime(original.Time ?? "", time, out var error);
            if (error != null) return MoveResult.Fail(error);
        }
        else
        {
            if (newDate.DayOfWeek != originalDate.DayOfWeek || (day != null && !Scheduling.SameDay(day, newDate)))
                return MoveResult.Fail("Selected date must have the same weekday as the original class.");
        }

        var originals = original.StudyGroupId == null || wasCancelled
            ? new List<Request> { original }
            : await db.Requests.Where(r => r.StudyGroupId == original.StudyGroupId && r.TutorId == original.TutorId
                    && r.ClassDate == originalDate && r.Time == original.Time && r.Status == "Accepted").ToListAsync();
        var ids = originals.Select(r => (int?)r.RequestId).ToList();

        if (await db.Requests.AnyAsync(r => ids.Contains(r.ParentRequestId)
                && (r.RequestType == "Reschedule" || r.RequestType == "Preschedule")
                && (r.Status == "Pending" || r.Status == ByStudent || r.Status == ByTutor || r.Status == TutorLeaves.AwaitingGroup)))
            return MoveResult.Fail("A request to move this class is already pending.");

        if (!manual)
        {
            var tutorSlots = await db.Schedules.AsNoTracking().Where(s => s.TutorId == original.TutorId).ToListAsync();
            if (!tutorSlots.Any(s => Scheduling.SameDay(s.Day, newDate) && Slot(s.Time) == Slot(time)))
                return MoveResult.Fail("Selected slot is not available for both tutor and student.");
            foreach (var member in originals)
            {
                var theirs = await db.StudentSchedules.AsNoTracking().Where(s => s.StudentId == member.StudentId).ToListAsync();
                if (!theirs.Any(s => Scheduling.SameDay(s.Day, newDate) && Slot(s.Time) == Slot(time)))
                    return MoveResult.Fail("Selected slot is not available for both tutor and student.");
            }
        }
        foreach (var member in originals)
        {
            var clash = await db.RescheduleClash(member, newDate, time);
            if (clash != null) return MoveResult.Fail(clash);
        }
        var moves = originals.Select(o => new Request
        {
            StudentId = o.StudentId, TutorId = o.TutorId, CourseId = o.CourseId,
            Day = newDate.DayOfWeek.ToString(), Time = time, ClassDate = newDate, OriginalClassDate = originalDate,
            // A student's own row waits for the tutor; other members' rows wait for those members.
            Status = role == "Student" && o.RequestId == original.RequestId ? ByStudent : ByTutor,
            InitiatedBy = role, RequestType = type, ParentRequestId = o.RequestId,
            MakeupForRequestId = o.MakeupForRequestId, RequestDate = DateTime.Now, LearningMode = o.LearningMode,
            LearningDuration = o.LearningDuration, LearningDurationUnit = o.LearningDurationUnit,
            RequestGroupId = o.RequestGroupId, TutorSequence = o.TutorSequence, StudyGroupId = o.StudyGroupId
        }).ToList();
        db.Requests.AddRange(moves);
        await db.SaveChangesAsync();

        var mine = moves.First(m => m.ParentRequestId == original.RequestId);
        var who = await db.NameOf(mine, role);
        var course = await db.CourseName(mine.CourseId);
        var text = $"{who} asks to {type.ToLowerInvariant()} your {course} class from {originalDate:dd MMM yyyy} {original.Time} "
                   + $"to {newDate:ddd, dd MMM yyyy} {time}. Status: Pending.";
        foreach (var (userId, moveId) in await db.Participants(moves, role == "Student" ? mine.StudentId : null, role))
            await notifications.TryCreateAsync(userId, "ClassRescheduled", $"{type} request", text,
                $"move:asked:{moveId}:{userId}", "Notification", moveId);

        return new MoveResult(200, $"{type} request sent. The class stays as booked until it is accepted.", mine, original);
    }

    /// <summary>The other side's answer. The caller has checked that the request is theirs.</summary>
    public static async Task<MoveResult> AnswerClassMove(this HouseofTutorContext db, NotificationService notifications,
        Request move, string role, bool accept)
    {
        if (move.Status != (role == "Student" ? ByTutor : ByStudent))
            return MoveResult.Fail("This request is not waiting for your answer.", 409);
        var original = await db.Requests.FirstOrDefaultAsync(x => x.RequestId == move.ParentRequestId);
        if (original == null) return MoveResult.Fail("Original class not found.", 404);

        var group = IsMoveType(move.RequestType) && move.StudyGroupId != null && TutorLeaves.IsOpenMove(move, original);
        if (!accept)
        {
            var refused = group ? await db.GroupMoveOf(move) : new List<Request> { move };
            foreach (var row in refused) row.Status = "Rejected";
            // Requests sent before this change had already marked the original "Rescheduled".
            if (original.Status == "Rescheduled") original.Status = "Accepted";
            await db.SaveChangesAsync();
            await db.TellAnswer(notifications, refused, move, role, "Rejected. The class stays at its original time.");
            return new MoveResult(200, "Request rejected", move, original);
        }

        if (original.Status is not ("Accepted" or "Rescheduled" or "Cancelled"))
            return MoveResult.Fail("The original class has already been held.", 409);
        var clash = await db.RescheduleClash(original, move.ClassDate ?? default, move.Time, move.RequestId);
        if (clash != null) return MoveResult.Fail(clash, 409);

        var rows = new List<Request> { move };
        if (group)
        {
            move.Status = TutorLeaves.AwaitingGroup;
            await db.SaveChangesAsync();
            rows = await db.GroupMoveOf(move);
            if (rows.Any(r => r.Status is ByStudent or ByTutor))
                return new MoveResult(200, "Accepted. The class moves when everyone has accepted.", move, original);
        }

        var parentIds = rows.Select(r => r.ParentRequestId).ToList();
        var originals = await db.Requests.Where(r => parentIds.Contains(r.RequestId)).ToListAsync();
        foreach (var row in rows)
        {
            var parent = originals.First(o => o.RequestId == row.ParentRequestId);
            var again = await db.RescheduleClash(parent, row.ClassDate ?? default, row.Time, row.RequestId);
            if (again != null) return MoveResult.Fail(again, 409);
        }
        foreach (var row in rows) row.Status = "Accepted";
        foreach (var parent in originals) parent.Status = "Rescheduled";
        await db.SaveChangesAsync();
        await db.TellAnswer(notifications, rows, move, role, "Accepted. The class has moved.");
        return new MoveResult(200, $"{move.RequestType} accepted successfully", move, original);
    }

    /// <summary>A cancelled class takes its unanswered move requests with it. The caller saves.</summary>
    public static async Task CloseOpenMoves(this HouseofTutorContext db, Request original)
    {
        var open = await db.Requests.Where(r => r.ParentRequestId == original.RequestId
                && (r.RequestType == "Reschedule" || r.RequestType == "Preschedule")
                && (r.Status == ByStudent || r.Status == ByTutor || r.Status == TutorLeaves.AwaitingGroup))
            .ToListAsync();
        foreach (var move in open)
        {
            if (move.StudyGroupId != null)
                foreach (var other in await db.GroupMoveOf(move)) other.Status = "Rejected";
            move.Status = "Rejected";
        }
    }

    private static async Task<string> CourseName(this HouseofTutorContext db, int? courseId) =>
        await db.Courses.Where(c => c.CourseId == courseId).Select(c => c.CourseTitle).FirstOrDefaultAsync() ?? "course";

    private static async Task<string> NameOf(this HouseofTutorContext db, Request move, string role)
    {
        var userId = role == "Student"
            ? await db.Students.Where(s => s.StudentId == move.StudentId).Select(s => (int?)s.UserId).FirstOrDefaultAsync()
            : await db.Tutors.Where(t => t.TutorId == move.TutorId).Select(t => (int?)t.UserId).FirstOrDefaultAsync();
        return await db.Users.Where(u => u.UserId == userId).Select(u => u.FullName).FirstOrDefaultAsync() ?? role;
    }

    /// <summary>Everyone in the request except the person acting, with their own request row.</summary>
    private static async Task<List<(int UserId, int MoveId)>> Participants(this HouseofTutorContext db,
        List<Request> moves, int? actingStudentId, string actingRole)
    {
        var result = new List<(int, int)>();
        foreach (var move in moves.Where(m => m.StudentId != actingStudentId))
        {
            var userId = await db.Students.Where(s => s.StudentId == move.StudentId).Select(s => (int?)s.UserId).FirstOrDefaultAsync();
            if (userId != null) result.Add((userId.Value, move.RequestId));
        }
        if (actingRole == "Student")
        {
            var tutorId = moves[0].TutorId;
            var userId = await db.Tutors.Where(t => t.TutorId == tutorId).Select(t => (int?)t.UserId).FirstOrDefaultAsync();
            var row = moves.FirstOrDefault(m => m.StudentId == actingStudentId) ?? moves[0];
            if (userId != null) result.Add((userId.Value, row.RequestId));
        }
        return result;
    }

    private static async Task TellAnswer(this HouseofTutorContext db, NotificationService notifications,
        List<Request> rows, Request answered, string role, string outcome)
    {
        var course = await db.CourseName(answered.CourseId);
        var original = await db.Requests.AsNoTracking().Where(r => r.RequestId == answered.ParentRequestId)
            .Select(r => r.Time).FirstOrDefaultAsync();
        var text = $"{answered.RequestType} of the {course} class from {answered.OriginalClassDate:dd MMM yyyy} {original} "
                   + $"to {answered.ClassDate:ddd, dd MMM yyyy} {answered.Time}: {outcome}";
        // Tell the others, including whoever asked; the person answering already knows.
        var tutorUser = await db.Tutors.Where(t => t.TutorId == answered.TutorId).Select(t => (int?)t.UserId).FirstOrDefaultAsync();
        var actor = role == "Tutor"
            ? tutorUser
            : await db.Students.Where(s => s.StudentId == answered.StudentId).Select(s => (int?)s.UserId).FirstOrDefaultAsync();
        foreach (var (userId, moveId) in await db.Participants(rows, null, "Student"))
        {
            if (userId == actor) continue;
            await notifications.TryCreateAsync(userId, "ClassRescheduled", "Schedule request answered", text,
                $"move:answer:{moveId}:{answered.RequestId}:{userId}", "Notification", moveId);
        }
    }

    /// <summary>Requests to show one person, newest first. One entry per group move for the tutor.</summary>
    public static async Task<List<object>> ScheduleRequests(this HouseofTutorContext db, string role, int id)
    {
        var rows = await db.Requests.AsNoTracking()
            .Where(r => r.ParentRequestId != null && (r.RequestType == "Reschedule" || r.RequestType == "Preschedule")
                        && (role == "Student" ? r.StudentId == id : r.TutorId == id))
            .OrderByDescending(r => r.RequestDate).Take(200).ToListAsync();
        var parentIds = rows.Select(r => r.ParentRequestId!.Value).ToList();
        var parents = await db.Requests.AsNoTracking().Where(r => parentIds.Contains(r.RequestId))
            .ToDictionaryAsync(r => r.RequestId);
        var courses = await db.Courses.AsNoTracking().ToDictionaryAsync(c => c.CourseId, c => c.CourseTitle);
        var tutorNames = await (from t in db.Tutors join u in db.Users on t.UserId equals u.UserId
                                select new { t.TutorId, u.FullName }).ToDictionaryAsync(x => x.TutorId, x => x.FullName);
        var studentNames = await (from s in db.Students join u in db.Users on s.UserId equals u.UserId
                                  select new { s.StudentId, u.FullName }).ToDictionaryAsync(x => x.StudentId, x => x.FullName);

        var mineFirst = role == "Student" ? ByTutor : ByStudent;
        var groups = rows.GroupBy(r => r.StudyGroupId == null || role == "Student"
            ? $"{r.RequestId}"
            : $"{r.StudyGroupId}|{r.RequestType}|{r.ClassDate}|{r.Time}|{r.OriginalClassDate}|{r.RequestDate:yyyyMMddHHmm}");

        return groups.Select(g =>
        {
            var row = g.OrderBy(r => r.Status == mineFirst ? 0 : 1).First();
            var parent = parents.GetValueOrDefault(row.ParentRequestId!.Value);
            var open = g.Any(r => r.Status is ByStudent or ByTutor or TutorLeaves.AwaitingGroup);
            var passed = row.ClassDate is DateOnly d && ClassRules.TryClassTime(row.Time, out var start, out _)
                         && d.ToDateTime(start) <= PakistanTime.Now();
            var status = open ? (passed ? "Expired" : "Pending")
                : row.Status == "Rejected" ? "Rejected"
                : row.Status is "Cancelled" or "Left" or "Expired" ? "Expired"
                : "Accepted";
            var by = row.InitiatedBy ?? (row.Status == ByStudent ? "Student" : row.Status == ByTutor ? "Tutor" : null);
            return (object)new
            {
                requestId = row.RequestId,
                type = row.RequestType,
                status,
                initiatedBy = by,
                canRespond = status == "Pending" && row.Status == mineFirst,
                waitingForOthers = status == "Pending" && row.Status != mineFirst && row.StudyGroupId != null,
                isGroup = row.StudyGroupId != null,
                course = row.CourseId is int c ? courses.GetValueOrDefault(c) : null,
                otherName = role == "Student"
                    ? tutorNames.GetValueOrDefault(row.TutorId ?? 0)
                    : string.Join(", ", g.Select(r => studentNames.GetValueOrDefault(r.StudentId ?? 0)).Where(n => n != null).Distinct()),
                originalDate = row.OriginalClassDate ?? parent?.ClassDate,
                originalTime = parent?.Time,
                proposedDate = row.ClassDate,
                proposedTime = row.Time,
                requestedAt = row.RequestDate
            };
        }).ToList();
    }
}
