using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;
using Request = HouseofTutorAPI.Models.Request;

namespace HouseofTutorAPI.Services;

/// <summary>A date and time at which an LT room is free for the class.</summary>
public sealed record RoomSuggestion(DateOnly Date, string Time, string StartTime, string RoomName);

public sealed record MoveResult(int Code, string Message, Request? Move = null, Request? Original = null,
    string? RoomName = null, List<RoomSuggestion>? Suggestions = null)
{
    public bool Ok => Code == 200;
    public static MoveResult Fail(string message, int code = 400) => new(code, message);
}

/// <summary>What has to be known to move one class: its rows, everyone in it and the LT rooms.</summary>
public sealed class MovePlan
{
    public required Request Original { get; init; }
    public required List<Request> Originals { get; init; }
    /// <summary>The student who booked the class and, for a study group, its other active members.</summary>
    public required List<int> People { get; init; }
    public required List<int> GroupIds { get; init; }
    /// <summary>Classes these students have in their other study groups.</summary>
    public required List<ScheduledClass> OtherGroupClasses { get; init; }
    /// <summary>Null when the tutor is Visiting and no LT room is needed.</summary>
    public LtRoomBoard? Rooms { get; init; }
    public bool IsGroup => People.Count > 1;
}

/// <summary>
/// Rescheduling and prescheduling, the same for students and tutors. The original class stays booked
/// until everybody asked has accepted; only then is the LT room booked for the new date.
/// A study group's class is one Request of the student who created the group. That row's move carries the
/// tutor's answer. Each other person asked has an answer row without a tutor or course, so it never
/// counts as a class.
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

    private static bool IsOpen(Request r) => r.Status is ByStudent or ByTutor or TutorLeaves.AwaitingGroup;

    // ------------------------------------------------------------ Who and where

    /// <summary>The acting student's id when the class is theirs or their study group's, otherwise null.</summary>
    public static async Task<int?> StudentInClass(this HouseofTutorContext db, System.Security.Claims.ClaimsPrincipal user, Request cls)
    {
        var userId = user.UserId();
        var id = await db.Students.Where(s => s.UserId == userId).Select(s => (int?)s.StudentId).FirstOrDefaultAsync();
        if (userId == null || id == null) return null;
        if (cls.StudentId == id) return id;
        var groups = await db.GroupsOf(cls);
        return await db.StudyGroupMembers.AnyAsync(m => groups.Contains(m.StudyGroupId) && m.StudentId == id && m.Status == "Active")
            ? id : null;
    }

    /// <summary>The running study groups this class belongs to, by the same rule as GroupSchedule.</summary>
    private static Task<List<int>> GroupsOf(this HouseofTutorContext db, Request cls) =>
        db.StudyGroups.Where(g => g.TutorId == cls.TutorId && g.CourseId == cls.CourseId
                && g.Status != "Completed" && g.Status != "Cancelled"
                && (g.StudyGroupId == cls.StudyGroupId || (cls.StudyGroupId == null && g.CreatedByStudentId == cls.StudentId)))
            .Select(g => g.StudyGroupId).ToListAsync();

    public static async Task<MovePlan> PlanMove(this HouseofTutorContext db, Request original)
    {
        var originals = original.StudyGroupId == null || original.Status != "Accepted"
            ? new List<Request> { original }
            : await db.Requests.Where(r => r.StudyGroupId == original.StudyGroupId && r.TutorId == original.TutorId
                    && r.ClassDate == original.ClassDate && r.Time == original.Time && r.Status == "Accepted").ToListAsync();
        var groupIds = await db.GroupsOf(original);
        var members = await db.StudyGroupMembers.Where(m => groupIds.Contains(m.StudyGroupId) && m.Status == "Active")
            .Select(m => m.StudentId).ToListAsync();
        var people = originals.Where(o => o.StudentId != null).Select(o => o.StudentId!.Value).Union(members).ToList();

        var otherGroups = await db.StudyGroups.AsNoTracking()
            .Where(g => !groupIds.Contains(g.StudyGroupId) && g.Status != "Completed" && g.Status != "Cancelled"
                        && db.StudyGroupMembers.Any(m => m.StudyGroupId == g.StudyGroupId && m.Status == "Active"
                                                        && people.Contains(m.StudentId))).ToListAsync();
        var otherClasses = new List<ScheduledClass>();
        foreach (var g in otherGroups) otherClasses.AddRange(await db.ScheduledClasses(g));

        var mode = await db.Tutors.Where(t => t.TutorId == original.TutorId).Select(t => t.TeachingMode).FirstOrDefaultAsync();
        return new MovePlan
        {
            Original = original, Originals = originals, People = people, GroupIds = groupIds,
            OtherGroupClasses = otherClasses.Where(c => c.RequestId != original.RequestId).ToList(),
            Rooms = string.Equals(mode, "Non-Visiting", StringComparison.OrdinalIgnoreCase)
                ? await db.LoadRoomBoard(PakistanTime.Today()) : null
        };
    }

    /// <summary>Why the tutor or one of the students cannot attend at the new time, or null.</summary>
    private static async Task<string?> MoveClash(this HouseofTutorContext db, MovePlan plan, DateOnly date, string? time)
    {
        var who = plan.IsGroup ? "A member of the group" : "The student";
        foreach (var o in plan.Originals)
            if (await db.RescheduleClash(o, date, time) is string clash) return clash.Replace("The student", who);
        if (!ClassRules.TryClassTime(time, out var start, out var end)) return "The class time is not valid.";

        if (plan.IsGroup && await db.FindClassClash(null, plan.People, new[] { new ClassSession(date, start, end) },
                plan.Originals.Select(o => o.RequestId).ToList()) is string busy)
            return busy.Replace("The student", who);
        return plan.OtherGroupClasses.Any(c => c.ClassDate == date && c.StartTime < end && start < c.EndTime)
            ? $"{who} already has a group class at that time." : null;
    }

    private static LtRoom? RoomFor(MovePlan plan, DateOnly date, string? time) =>
        ClassRules.TryClassTime(time, out var start, out var end)
            ? plan.Rooms!.RoomFor(plan.Original.TutorId!.Value, plan.People.Count, date, start, end) : null;

    /// <summary>True when everyone is free and, if one is needed, an LT room is too. Used for the free slot lists.</summary>
    public static async Task<bool> CanMoveTo(this HouseofTutorContext db, MovePlan plan, DateOnly date, string? time) =>
        (plan.Rooms == null || RoomFor(plan, date, time) != null) && await db.MoveClash(plan, date, time) == null;

    /// <summary>True when every student has this weekly slot in their schedule.</summary>
    public static async Task<bool> InEveryonesSchedule(this HouseofTutorContext db, MovePlan plan, DateOnly date, string? time)
    {
        var slots = await db.StudentSchedules.AsNoTracking().Where(s => s.StudentId != null && plan.People.Contains(s.StudentId.Value)).ToListAsync();
        return plan.People.All(id => slots.Any(s => s.StudentId == id && Scheduling.SameDay(s.Day, date) && Slot(s.Time) == Slot(time)));
    }

    /// <summary>Up to five times with a free LT room: first on the wanted date, then on the nearest allowed dates.</summary>
    private static async Task<List<RoomSuggestion>> SuggestRoomTimes(this HouseofTutorContext db, MovePlan plan,
        string type, DateOnly wanted, string? wantedTime)
    {
        var found = new List<RoomSuggestion>();
        var original = plan.Original;
        if (plan.Rooms == null || original.ClassDate is not DateOnly originalDate) return found;
        ClassRules.TryClassTime(wantedTime, out var near, out _);
        var today = PakistanTime.Today();
        bool Allowed(DateOnly d) => type == "Reschedule" ? d > today && d > originalDate : d >= today && d < originalDate;

        var checks = 0;
        foreach (var date in Enumerable.Range(0, 61).SelectMany(i => i == 0 ? new[] { 0 } : new[] { i, -i })
                     .Select(wanted.AddDays).Where(Allowed))
        {
            var starts = new HashSet<TimeOnly>();
            foreach (var room in plan.Rooms.Rooms.Where(r => r.Capacity >= plan.People.Count))
                foreach (var window in plan.Rooms.Windows(room, date.DayOfWeek.ToString(), date))
                    if (Scheduling.TryRange(window.Time, out var from, out var to))
                        for (var s = from.ToTimeSpan(); s < to.ToTimeSpan(); s += TimeSpan.FromMinutes(30))
                            starts.Add(TimeOnly.FromTimeSpan(s));

            var sameDay = 0;
            foreach (var start in starts.OrderBy(s => Math.Abs((s - near).TotalMinutes) is var gap && gap > 720 ? 1440 - gap : gap).ThenBy(s => s))
            {
                var time = ManualTime(original.Time ?? "", start.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), out _);
                if (time == null || !SlotFormat.IsStandard(time) || RoomFor(plan, date, time) is not LtRoom room) continue;
                if (++checks > 60) return found;
                if (await db.MoveClash(plan, date, time) != null) continue;
                found.Add(new RoomSuggestion(date, time, start.ToString("HH\\:mm"), room.RoomName));
                if (found.Count == 5) return found;
                if (++sameDay == (date == wanted ? 3 : 1)) break;
            }
        }
        return found;
    }

    private static async Task<MoveResult> NoRoom(this HouseofTutorContext db, MovePlan plan, string type, DateOnly date,
        string? time, bool answering)
    {
        var times = await db.SuggestRoomTimes(plan, type, date, time);
        var text = $"No LT room is available for {plan.People.Count} student(s) on {date:ddd, dd MMM yyyy} at {time}. ";
        if (answering) text += "The class stays at its original time. Reject this request and ask for another time. ";
        text += times.Count == 0
            ? "No other free time was found in the coming weeks. Ask the Admin to add LT room times."
            : "Free times: " + string.Join("; ", times.Select(t => $"{t.Date:ddd, dd MMM yyyy} {t.Time} ({t.RoomName})")) + ".";
        return new MoveResult(409, text, Suggestions: times);
    }

    /// <summary>
    /// One move is decided at a time, and nothing is kept unless it succeeds, so two people cannot
    /// get the same LT room or answer the same request twice. If the database has to choose between this
    /// and someone reading, this gives way and tries again, so <paramref name="work"/> must be repeatable.
    /// </summary>
    private static async Task<MoveResult> OneAtATime(this HouseofTutorContext db, Func<Task<MoveResult>> work)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                await db.Database.ExecuteSqlRawAsync(
                    "SET DEADLOCK_PRIORITY LOW; DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'ClassMoves', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000; IF @r < 0 THROW 50001, 'deadlock: class moves are busy', 1;");
                var result = await work();
                if (result.Ok) await transaction.CommitAsync();
                else
                {
                    await transaction.RollbackAsync();
                    db.ChangeTracker.Clear();
                }
                return result;
            }
            catch (Exception ex) when (ex is DbUpdateException || ex.InnerException is DbUpdateException
                                       || (ex.InnerException?.Message ?? ex.Message).Contains("deadlock", StringComparison.OrdinalIgnoreCase))
            {
                db.ChangeTracker.Clear();
                if (attempt == 3) return MoveResult.Fail("Another change happened at the same time. Please try again.", 409);
            }
        }
    }

    // ------------------------------------------------------------ Asking

    /// <param name="actingStudentId">The student who asks; null when the tutor asks.</param>
    public static async Task<MoveResult> ProposeClassMove(this HouseofTutorContext db, NotificationService notifications,
        Request original, DateOnly newDate, string? time, string? day, string type, bool manual, string role, int? actingStudentId = null)
    {
        var moves = new List<Request>();
        var originalDate = default(DateOnly);
        var result = await db.OneAtATime(async () =>
        {
            await db.Entry(original).ReloadAsync();
            if (!IsMoveType(type)) return MoveResult.Fail("Choose Reschedule or Preschedule.");
            if (original.ClassDate is not DateOnly booked) return MoveResult.Fail("Original class date is missing.");
            originalDate = booked;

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
                // Reading its own result again gives the same time, so this may be repeated.
                time = ManualTime(original.Time ?? "", time, out var error);
                if (error != null) return MoveResult.Fail(error);
            }
            else
            {
                if (newDate.DayOfWeek != originalDate.DayOfWeek || (day != null && !Scheduling.SameDay(day, newDate)))
                    return MoveResult.Fail("Selected date must have the same weekday as the original class.");
            }
            if (!SlotFormat.IsStandard(time)) return MoveResult.Fail(SlotFormat.NotASlot);

            var plan = await db.PlanMove(original);
            var ids = plan.Originals.Select(r => (int?)r.RequestId).ToList();
            var earlier = await db.Requests.Where(r => ids.Contains(r.ParentRequestId)
                    && (r.RequestType == "Reschedule" || r.RequestType == "Preschedule")
                    && (r.Status == "Pending" || r.Status == ByStudent || r.Status == ByTutor || r.Status == TutorLeaves.AwaitingGroup))
                .ToListAsync();
            if (earlier.Any(r => r.TutorId != null)) return MoveResult.Fail("A request to move this class is already pending.");
            foreach (var row in earlier) row.Status = "Expired";   // answers to a request that was withdrawn
            if (await db.AlreadyHeld(plan)) return MoveResult.Fail("Attendance of this class is already marked, so it cannot be moved.");

            if (!manual)
            {
                var tutorSlots = await db.Schedules.AsNoTracking().Where(s => s.TutorId == original.TutorId).ToListAsync();
                if (!tutorSlots.Any(s => Scheduling.SameDay(s.Day, newDate) && Slot(s.Time) == Slot(time))
                    || !await db.InEveryonesSchedule(plan, newDate, time))
                    return MoveResult.Fail(plan.IsGroup
                        ? "Selected slot is not available for the tutor and all group members."
                        : "Selected slot is not available for both tutor and student.");
            }
            if (await db.MoveClash(plan, newDate, time) is string clash) return MoveResult.Fail(clash);
            var room = plan.Rooms == null ? null : RoomFor(plan, newDate, time);
            if (plan.Rooms != null && room == null) return await db.NoRoom(plan, type, newDate, time, false);

            var now = DateTime.Now;
            string AskedBy(int? studentId) => role == "Tutor" ? "Tutor" : studentId == actingStudentId ? "Student" : "Member";
            moves = plan.Originals.Select(o => new Request
            {
                StudentId = o.StudentId, TutorId = o.TutorId, CourseId = o.CourseId,
                Day = newDate.DayOfWeek.ToString(), Time = time, ClassDate = newDate, OriginalClassDate = originalDate,
                // In a group this row waits for the tutor only; the students answer on their own rows.
                Status = role == "Student" && o.RequestId == original.RequestId ? ByStudent
                    : plan.IsGroup ? TutorLeaves.AwaitingGroup : ByTutor,
                InitiatedBy = AskedBy(o.StudentId), RequestType = type, ParentRequestId = o.RequestId,
                MakeupForRequestId = o.MakeupForRequestId, RequestDate = now, LearningMode = o.LearningMode,
                LearningDuration = o.LearningDuration, LearningDurationUnit = o.LearningDurationUnit,
                RequestGroupId = o.RequestGroupId, TutorSequence = o.TutorSequence, StudyGroupId = o.StudyGroupId
            }).ToList();
            if (plan.IsGroup)
                moves.AddRange(plan.People
                    .Where(id => id != actingStudentId || id != original.StudentId)
                    .Select(id => new Request
                    {
                        StudentId = id, StudyGroupId = plan.GroupIds.First(),
                        Day = newDate.DayOfWeek.ToString(), Time = time, ClassDate = newDate, OriginalClassDate = originalDate,
                        Status = id == actingStudentId ? TutorLeaves.AwaitingGroup : ByTutor,
                        InitiatedBy = AskedBy(id), RequestType = type, RequestDate = now,
                        ParentRequestId = (plan.Originals.FirstOrDefault(o => o.StudentId == id) ?? original).RequestId
                    }));
            db.Requests.AddRange(moves);
            await db.SaveChangesAsync();

            var mine = moves.First(m => m.ParentRequestId == original.RequestId && m.TutorId != null);
            return new MoveResult(200, $"{type} request sent. The class stays as booked until "
                + (plan.IsGroup ? "the tutor and all group members have accepted." : "it is accepted.")
                + (room == null ? "" : $" {room.RoomName} is free at this time and is booked when the request is accepted."),
                mine, original, room?.RoomName);
        });
        if (!result.Ok) return result;

        var who = await db.NameOf(result.Move!, role, actingStudentId);
        var course = await db.CourseName(original.CourseId);
        var text = $"{who} asks to {type.ToLowerInvariant()} your {course} {(moves.Any(m => m.TutorId == null) ? "group " : "")}class "
                   + $"from {originalDate:dd MMM yyyy} {original.Time} to {newDate:ddd, dd MMM yyyy} {time}. Status: Pending.";
        foreach (var (userId, moveId) in await db.Participants(moves))
            if (userId != await db.ActorUser(result.Move!, role, actingStudentId))
                await notifications.TryCreateAsync(userId, "ClassRescheduled", $"{type} request", text,
                    $"move:asked:{moveId}:{userId}", "Notification", moveId);
        return result;
    }

    /// <summary>True when the tutor has marked attendance of the class for its study group.</summary>
    private static async Task<bool> AlreadyHeld(this HouseofTutorContext db, MovePlan plan) =>
        ClassRules.TryClassTime(plan.Original.Time, out var start, out _)
        && await db.GroupClasses.AnyAsync(c => plan.GroupIds.Contains(c.StudyGroupId) && c.Status == "Completed"
            && c.ClassDate == plan.Original.ClassDate && c.StartTime == start);

    // ------------------------------------------------------------ Answering

    /// <summary>All unanswered rows of the move that this class is part of.</summary>
    private static async Task<List<Request>> OpenRows(this HouseofTutorContext db, MovePlan plan)
    {
        var ids = plan.Originals.Select(o => (int?)o.RequestId).Append(plan.Original.RequestId).ToList();
        return await db.Requests.Where(r => ids.Contains(r.ParentRequestId)
                && (r.RequestType == "Reschedule" || r.RequestType == "Preschedule" || r.RequestType == "Makeup")
                && (r.Status == ByStudent || r.Status == ByTutor || r.Status == TutorLeaves.AwaitingGroup)).ToListAsync();
    }

    /// <summary>The other side's answer. The caller has checked that the request is theirs.</summary>
    public static async Task<MoveResult> AnswerClassMove(this HouseofTutorContext db, NotificationService notifications,
        Request move, string role, bool accept)
    {
        var rows = new List<Request>();
        var people = new List<int>();
        var decided = false;
        var result = await db.OneAtATime(async () =>
        {
            await db.Entry(move).ReloadAsync();
            if (move.Status != (role == "Student" ? ByTutor : ByStudent))
                return MoveResult.Fail("This request is not waiting for your answer.", 409);
            var original = await db.Requests.FirstOrDefaultAsync(x => x.RequestId == move.ParentRequestId);
            if (original == null) return MoveResult.Fail("Original class not found.", 404);

            var plan = await db.PlanMove(original);
            people = plan.People;
            rows = await db.OpenRows(plan);
            if (rows.All(r => r.RequestId != move.RequestId)) rows.Add(move);
            if (rows.All(r => r.TutorId == null)) return MoveResult.Fail("This request was withdrawn.", 409);

            if (!accept)
            {
                foreach (var row in rows) row.Status = "Rejected";
                // Requests sent before this change had already marked the original "Rescheduled".
                if (original.Status == "Rescheduled") original.Status = "Accepted";
                await db.SaveChangesAsync();
                decided = true;
                return new MoveResult(200, "Request rejected", move, original);
            }

            if (original.Status is not ("Accepted" or "Rescheduled" or "Cancelled"))
                return MoveResult.Fail("The original class has already been held.", 409);
            var last = rows.All(r => r.RequestId == move.RequestId || r.Status == TutorLeaves.AwaitingGroup);
            var outcome = await db.MoveNow(plan, rows, last);
            if (outcome is not null && !outcome.Ok) return outcome;
            if (!last)
            {
                move.Status = TutorLeaves.AwaitingGroup;
                await db.SaveChangesAsync();
                return new MoveResult(200, "Accepted. The class moves when everyone has accepted.", move, original);
            }
            decided = true;
            return new MoveResult(200, $"{move.RequestType} accepted successfully."
                + (outcome?.RoomName == null ? "" : $" LT room: {outcome.RoomName}."), move, original, outcome?.RoomName);
        });
        if (result.Ok && decided)
            await db.TellAnswer(notifications, rows, move, role == "Tutor" ? null : move.StudentId, role == "Tutor",
                accept, result.RoomName, people);
        return result;
    }

    /// <summary>
    /// Checks the new time once more. With <paramref name="finish"/> the class moves: the room of the old date
    /// is released, the new one booked, and the old class marked, all in the caller's transaction.
    /// </summary>
    private static async Task<MoveResult?> MoveNow(this HouseofTutorContext db, MovePlan plan, List<Request> rows, bool finish)
    {
        var lead = rows.First(r => r.TutorId != null);
        var date = lead.ClassDate ?? default;
        if (await db.AlreadyHeld(plan)) return MoveResult.Fail("Attendance of this class is already marked, so it cannot be moved.", 409);
        if (await db.MoveClash(plan, date, lead.Time) is string clash) return MoveResult.Fail(clash, 409);
        var room = plan.Rooms == null ? null : RoomFor(plan, date, lead.Time);
        if (plan.Rooms != null && room == null)
            return await db.NoRoom(plan, lead.RequestType ?? "Reschedule", date, lead.Time, true);
        if (!finish) return null;

        foreach (var parent in plan.Originals)
        {
            await db.FreeDatedLtRoom(parent);
            parent.Status = "Rescheduled";
        }
        // Answer rows have done their job. "Expired" keeps them out of every class list and fee.
        foreach (var row in rows) row.Status = row.TutorId != null ? "Accepted" : "Expired";
        if (room != null && ClassRules.TryClassTime(lead.Time, out var start, out var end))
        {
            var booking = Scheduling.NewRecurringLtRoomBooking(
                new LtRoomOption { LtRoomId = room.LtRoomId }, lead.TutorId!.Value, lead.CourseId!.Value, lead.StudentId,
                plan.IsGroup ? plan.GroupIds.First() : lead.StudyGroupId, date.DayOfWeek.ToString(), start, end);
            booking.ClassDate = date;
            db.LtRoomBookings.Add(booking);
        }
        await db.SaveChangesAsync();
        return new MoveResult(200, "", lead, plan.Original, room?.RoomName);
    }

    /// <summary>
    /// Students who are no longer in the group are not waited for. If only their answer was missing,
    /// the class moves now, or stays as it is when that is no longer possible. Call after the group change is saved.
    /// </summary>
    public static async Task ForgetGroupAnswers(this HouseofTutorContext db, NotificationService notifications,
        int studyGroupId, IReadOnlyCollection<int> studentIds)
    {
        var open = await db.Requests.AsNoTracking().Where(r => r.StudyGroupId == studyGroupId && r.TutorId == null
                && r.StudentId != null && studentIds.Contains(r.StudentId.Value) && r.ParentRequestId != null
                && (r.Status == ByTutor || r.Status == TutorLeaves.AwaitingGroup))
            .Select(r => new { r.RequestId, r.ParentRequestId }).ToListAsync();
        foreach (var classId in open.Select(r => r.ParentRequestId!.Value).Distinct())
        {
            var leaving = open.Where(r => r.ParentRequestId == classId).Select(r => r.RequestId).ToList();
            var rows = new List<Request>();
            MovePlan? plan = null;
            // First try to move; if the time or room has gone, the second round closes the request.
            foreach (var close in new[] { false, true })
            {
                var decided = false;
                var result = await db.OneAtATime(async () =>
                {
                    var original = await db.Requests.FirstAsync(r => r.RequestId == classId);
                    plan = await db.PlanMove(original);
                    rows = await db.OpenRows(plan);
                    // The student whose own booking this is stays part of the class.
                    foreach (var row in rows.Where(r => leaving.Contains(r.RequestId) && r.StudentId != original.StudentId)) row.Status = "Expired";
                    rows = rows.Where(IsOpen).ToList();
                    await db.SaveChangesAsync();
                    if (rows.All(r => r.TutorId == null) || rows.Any(r => r.Status is ByStudent or ByTutor))
                        return new MoveResult(200, "");
                    decided = true;
                    if (!close) return (await db.MoveNow(plan, rows, true))!;
                    foreach (var row in rows) row.Status = "Rejected";
                    await db.SaveChangesAsync();
                    return new MoveResult(200, "");
                });
                if (!result.Ok) continue;
                if (decided)
                    await db.TellAnswer(notifications, rows, rows.First(r => r.TutorId != null), null, false, !close, result.RoomName, plan!.People);
                break;
            }
        }
    }

    /// <summary>A cancelled class takes its unanswered move requests and its one-date LT room with it. The caller saves.</summary>
    public static async Task CloseOpenMoves(this HouseofTutorContext db, Request original)
    {
        await db.FreeDatedLtRoom(original);
        var open = await db.Requests.Where(r => r.ParentRequestId == original.RequestId
                && (r.RequestType == "Reschedule" || r.RequestType == "Preschedule")
                && (r.Status == ByStudent || r.Status == ByTutor || r.Status == TutorLeaves.AwaitingGroup))
            .ToListAsync();
        foreach (var move in open)
        {
            if (move.StudyGroupId != null && move.TutorId != null)
                foreach (var other in await db.GroupMoveOf(move)) other.Status = "Rejected";
            move.Status = "Rejected";
        }
    }

    private static async Task<string> CourseName(this HouseofTutorContext db, int? courseId) =>
        await db.Courses.Where(c => c.CourseId == courseId).Select(c => c.CourseTitle).FirstOrDefaultAsync() ?? "course";

    private static async Task<int?> ActorUser(this HouseofTutorContext db, Request move, string role, int? studentId) =>
        role == "Student"
            ? await db.Students.Where(s => s.StudentId == (studentId ?? move.StudentId)).Select(s => s.UserId).FirstOrDefaultAsync()
            : await db.Tutors.Where(t => t.TutorId == move.TutorId).Select(t => t.UserId).FirstOrDefaultAsync();

    private static async Task<string> NameOf(this HouseofTutorContext db, Request move, string role, int? studentId)
    {
        var userId = await db.ActorUser(move, role, studentId);
        return await db.Users.Where(u => u.UserId == userId).Select(u => u.FullName).FirstOrDefaultAsync() ?? role;
    }

    /// <summary>Every student and the tutor of the move, once each, with the row they see.</summary>
    private static async Task<List<(int UserId, int MoveId)>> Participants(this HouseofTutorContext db, List<Request> moves)
    {
        var result = new List<(int, int)>();
        foreach (var mine in moves.Where(m => m.StudentId != null).GroupBy(m => m.StudentId))
        {
            var userId = await db.Students.Where(s => s.StudentId == mine.Key).Select(s => s.UserId).FirstOrDefaultAsync();
            if (userId != null) result.Add((userId.Value, mine.OrderBy(m => m.TutorId != null).First().RequestId));
        }
        var lead = moves.First(m => m.TutorId != null);
        var tutorUser = await db.Tutors.Where(t => t.TutorId == lead.TutorId).Select(t => t.UserId).FirstOrDefaultAsync();
        if (tutorUser != null) result.Add((tutorUser.Value, lead.RequestId));
        return result;
    }

    /// <summary>Tells everyone except the person who answered, and the parents of a group that moved.</summary>
    private static async Task TellAnswer(this HouseofTutorContext db, NotificationService notifications,
        List<Request> rows, Request answered, int? actingStudentId, bool byTutor, bool moved, string? roomName, List<int> people)
    {
        var lead = rows.First(r => r.TutorId != null);
        var course = await db.CourseName(lead.CourseId);
        var original = await db.Requests.AsNoTracking().Where(r => r.RequestId == lead.ParentRequestId)
            .Select(r => r.Time).FirstOrDefaultAsync();
        var text = $"{lead.RequestType} of the {course} {(people.Count > 1 ? "group " : "")}class from {lead.OriginalClassDate:dd MMM yyyy} {original} "
                   + $"to {lead.ClassDate:ddd, dd MMM yyyy} {lead.Time}: "
                   + (!moved ? "Rejected. The class stays at its original time."
                       : "Accepted. The class has moved." + (roomName == null ? "" : $" LT room: {roomName}."));
        var actor = byTutor ? await db.ActorUser(lead, "Tutor", null)
            : actingStudentId == null ? null : await db.ActorUser(lead, "Student", actingStudentId);
        foreach (var (userId, moveId) in await db.Participants(rows))
        {
            if (userId == actor) continue;
            await notifications.TryCreateAsync(userId, "ClassRescheduled", "Schedule request answered", text,
                $"move:answer:{moveId}:{answered.RequestId}:{userId}", "Notification", moveId);
        }
        if (!moved || people.Count < 2) return;

        // Someone who joined after the request was sent, and the parents, see only the result.
        var told = (await db.Participants(rows)).Select(p => p.UserId).ToHashSet();
        foreach (var studentId in people)
        {
            var also = await db.ParentUserIds(studentId);
            if (await db.Students.Where(s => s.StudentId == studentId).Select(s => s.UserId).FirstOrDefaultAsync() is int own) also.Add(own);
            foreach (var userId in also.Where(told.Add))
                await notifications.TryCreateAsync(userId, "ClassRescheduled", "Group class moved", text,
                    $"move:moved:{lead.RequestId}:{userId}");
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
        // The class row of a move decides its state; a group member's own row only holds their answer.
        var related = await db.Requests.AsNoTracking().Where(r => r.ParentRequestId != null && parentIds.Contains(r.ParentRequestId.Value)
                && (r.RequestType == "Reschedule" || r.RequestType == "Preschedule")).ToListAsync();
        Request LeadOf(Request row) => row.TutorId != null ? row
            : related.FirstOrDefault(r => r.TutorId != null && r.ParentRequestId == row.ParentRequestId && r.RequestDate == row.RequestDate) ?? row;
        var places = await db.ClassPlaces(rows.Select(r => LeadOf(r).RequestId));

        var mineFirst = role == "Student" ? ByTutor : ByStudent;
        var groups = rows.GroupBy(r => role == "Student" ? $"{r.ParentRequestId}|{r.RequestDate:O}"
            : r.StudyGroupId == null ? $"{r.RequestId}"
            : $"{r.StudyGroupId}|{r.RequestType}|{r.ClassDate}|{r.Time}|{r.OriginalClassDate}|{r.RequestDate:yyyyMMddHHmm}");

        return groups.Select(g =>
        {
            var row = g.OrderBy(r => r.TutorId == null ? 0 : 1).ThenBy(r => r.Status == mineFirst ? 0 : 1).First();
            var lead = LeadOf(row);
            var others = related.Where(r => r.ParentRequestId == row.ParentRequestId && r.RequestDate == row.RequestDate).ToList();
            var isGroup = row.StudyGroupId != null || others.Any(r => r.TutorId == null);
            var parent = parents.GetValueOrDefault(row.ParentRequestId!.Value);
            var open = lead.TutorId != null && g.Select(LeadOf).Any(IsOpen);
            var passed = row.ClassDate is DateOnly d && ClassRules.TryClassTime(row.Time, out var start, out _)
                         && d.ToDateTime(start) <= PakistanTime.Now();
            var status = open ? (passed ? "Expired" : "Pending")
                : lead.Status == "Rejected" ? "Rejected"
                : lead.TutorId == null || lead.Status is "Cancelled" or "Left" or "Expired" ? "Expired"
                : "Accepted";
            var by = row.InitiatedBy ?? (row.Status == ByStudent ? "Student" : row.Status == ByTutor ? "Tutor" : null);
            return (object)new
            {
                requestId = row.RequestId,
                type = row.RequestType,
                status,
                initiatedBy = by == "Member" ? "Group member" : by,
                canRespond = status == "Pending" && row.Status == mineFirst,
                waitingForOthers = status == "Pending" && row.Status != mineFirst && isGroup,
                isGroup,
                course = lead.CourseId is int c ? courses.GetValueOrDefault(c) : null,
                otherName = role == "Student"
                    ? tutorNames.GetValueOrDefault(lead.TutorId ?? 0)
                    : string.Join(", ", g.Concat(others).Select(r => studentNames.GetValueOrDefault(r.StudentId ?? 0)).Where(n => n != null).Distinct()),
                originalDate = row.OriginalClassDate ?? parent?.ClassDate,
                originalTime = parent?.Time,
                proposedDate = row.ClassDate,
                proposedTime = row.Time,
                roomName = status == "Accepted" ? places.GetValueOrDefault(lead.RequestId)?.RoomName : null,
                requestedAt = row.RequestDate
            };
        }).ToList();
    }
}
