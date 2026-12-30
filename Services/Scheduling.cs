using System.Globalization;
using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>An active LT room that still has free capacity for one weekly slot.</summary>
public sealed class LtRoomOption
{
    public int LtRoomId { get; init; }

    public string RoomName { get; init; } = "";

    public int Capacity { get; init; }

    public int BookedCount { get; init; }

    public int RemainingCapacity => Capacity - BookedCount;
}

/// <summary>Where a class is held, and the study group it belongs to.</summary>
public sealed record ClassPlace(string RoomName, int? StudyGroupId, string? GroupName);

/// <summary>The one set of LT room rules. Load it with <see cref="Scheduling.LoadRoomBoard"/>.</summary>
public sealed class LtRoomBoard
{
    private readonly List<LtRoomSchedule> _windows;
    private readonly List<LtRoomBooking> _bookings;
    private readonly List<(int TutorId, DateOnly Date, TimeOnly Start, TimeOnly End, bool Moved)> _classes = new();

    public List<LtRoom> Rooms { get; }

    public LtRoomBoard(List<LtRoom> rooms, List<LtRoomSchedule> windows, List<LtRoomBooking> bookings, List<Request> classes)
    {
        (Rooms, _windows, _bookings) = (rooms, windows, bookings);
        foreach (var c in classes)
            if (ClassRules.TryClassTime(c.Time, out var start, out var end))
                _classes.Add((c.TutorId!.Value, c.ClassDate!.Value, start, end, c.Status == "Rescheduled"));
    }

    /// <summary>The room's opening times on a weekday, for a date or for every week.</summary>
    public IEnumerable<LtRoomSchedule> Windows(LtRoom room, string? day, DateOnly? date, string status = "Available") =>
        _windows.Where(s => s.LtRoomId == room.LtRoomId && s.Status == status && Scheduling.SameDayName(s.Day, day)
            && (s.StartDate == null || date == null || s.StartDate <= date)
            && (s.EndDate == null || date == null || s.EndDate >= date));

    public bool IsOpen(LtRoom room, string? day, DateOnly? date, TimeOnly start, TimeOnly end) =>
        Windows(room, day, date).Any(s => Scheduling.WindowCovers(s.Time, start, end));

    /// <summary>
    /// A weekly booking does not hold the room on a date whose class was moved away.
    /// The tutor teaches one class at a time, so tutor, date and time identify the class.
    /// </summary>
    private bool MovedAway(LtRoomBooking b, DateOnly date)
    {
        var there = _classes.Where(c => c.TutorId == b.TutorId && c.Date == date
            && c.Start < b.EndTime && b.StartTime < c.End).ToList();
        return there.Count > 0 && there.All(c => c.Moved);
    }

    private List<LtRoomBooking> Occupying(LtRoom room, string? day, DateOnly? date, TimeOnly start, TimeOnly end) =>
        _bookings.Where(b => b.LtRoomId == room.LtRoomId && b.StartTime < end && start < b.EndTime
            && (b.ClassDate is DateOnly booked
                ? date == null ? Scheduling.SameDayName(day, booked.DayOfWeek.ToString()) : booked == date
                : Scheduling.SameDayName(b.Day, day) && (date == null || !MovedAway(b, date.Value)))).ToList();

    /// <summary>The usual rule: fewer bookings than the capacity, and no moved class in the room.</summary>
    public bool CanShare(LtRoom room, string? day, DateOnly? date, TimeOnly start, TimeOnly end, out int booked)
    {
        var there = Occupying(room, day, date, start, end);
        booked = there.Count;
        return booked < Math.Max(room.Capacity, 1) && !there.Any(IsMovedClass);
    }

    /// <summary>A one-date booking of a student's class. Make-up bookings carry only a study group.</summary>
    private static bool IsMovedClass(LtRoomBooking b) => b.ClassDate != null && b.StudentId != null;

    /// <summary>
    /// First room a moved class can have to itself: open, a seat for everyone and no other class.
    /// The tutor's own bookings do not count, because the tutor was already found free.
    /// </summary>
    public LtRoom? RoomFor(int tutorId, int seats, DateOnly date, TimeOnly start, TimeOnly end)
    {
        var day = date.DayOfWeek.ToString();
        return Rooms.FirstOrDefault(room => room.Capacity >= seats && IsOpen(room, day, date, start, end)
            && !Windows(room, day, date, "Unavailable").Any(s => Scheduling.Overlaps(s.Time, start, end))
            && Occupying(room, day, date, start, end).All(b => b.TutorId == tutorId));
    }
}

/// <summary>Time-clash and LT room checks shared by attendance and make-up classes.</summary>
public static class Scheduling
{
    /// <summary>Existing data stores days as "Mon" or "Monday".</summary>
    public static bool SameDay(string? day, DateOnly date) =>
        day != null && day.Trim().StartsWith(date.DayOfWeek.ToString()[..3], StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the tutor already has a group class or make-up class that
    /// overlaps the given slot. Used to stop double-booking a tutor.
    /// </summary>
    public static async Task<string?> ClassClash(this HouseofTutorContext db, int tutorId, DateOnly date,
        TimeOnly start, TimeOnly end, int? ignoreGroupClassId = null)
    {
        if (await db.GroupClasses.AnyAsync(c => c.TutorId == tutorId && c.ClassDate == date
                && c.Status != "Cancelled" && c.GroupClassId != ignoreGroupClassId
                && c.StartTime < end && start < c.EndTime))
            return "You already have a group class at this date and time.";

        if (await db.MakeupClasses.AnyAsync(m => m.TutorId == tutorId && m.ClassDate == date
                && m.Status != "Cancelled" && m.StartTime < end && start < m.EndTime))
            return "You already have a make-up class at this date and time.";

        return null;
    }

    /// <summary>
    /// LT_Room.capacity is the number of bookings a room can hold at once, matching how
    /// tutor search already counts LT_Room_Booking. A room held by a moved class is not shared.
    /// </summary>
    public static async Task<string?> RoomProblem(this HouseofTutorContext db, LtRoom room, DateOnly date,
        TimeOnly start, TimeOnly end)
    {
        if (room.Status != "Active") return $"{room.RoomName} is not active.";

        var blocked = await db.LtRoomSchedules
            .Where(s => s.LtRoomId == room.LtRoomId && s.Status == "Unavailable").ToListAsync();
        if (blocked.Any(s => SameDay(s.Day, date)
                && (s.StartDate == null || s.StartDate <= date)
                && (s.EndDate == null || s.EndDate >= date)
                && Overlaps(s.Time, start, end)))
            return $"{room.RoomName} is marked unavailable at this time.";

        var board = await db.LoadRoomBoard(date);
        return board.CanShare(room, date.DayOfWeek.ToString(), date, start, end, out _)
            ? null : $"{room.RoomName} is fully booked at this time.";
    }

    // Room schedule and request times are free text such as "9:00-10:00 am" or "11:00-12:00 pm".
    internal static bool Overlaps(string range, TimeOnly start, TimeOnly end) =>
        !TryRange(range, out var from, out var to) || (from < end && start < to);

    /// <summary>Parses "10:00-11:00 am" (and the other stored formats) into a time range.</summary>
    public static bool TryRange(string? range, out TimeOnly from, out TimeOnly to)
    {
        from = to = default;
        var parts = (range ?? "").ToLowerInvariant().Replace(" ", "").Replace("–", "-").Split('-');
        if (parts.Length != 2) return false;

        var suffix = parts[1].EndsWith("pm") ? "pm" : parts[1].EndsWith("am") ? "am" : "";
        if (!TryTime(parts[1], out to)) return false;
        var first = parts[0].EndsWith("m") ? parts[0] : parts[0] + suffix;
        if (!TryTime(first, out from)) return false;
        // "11:00-12:00 pm" starts in the morning.
        if (from >= to && from.Hour >= 12) from = from.AddHours(-12);
        return from < to;
    }

    private static bool TryTime(string value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value, new[] { "h:mmtt", "htt", "H:mm" },
            CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    // ---------------------------------------------------------------------
    // LT room booking for Non-Visiting tutor classes
    //
    // A Non-Visiting tutor class is held in an LT room, so requesting that
    // tutor also needs an LT room. The room is picked with exactly the rules
    // the tutor search already applies (Student/search-non-visiting-tutors):
    //   * only rooms with status "Active"
    //   * the room must be open ("Available") on that weekday and inside the
    //     requested time
    //   * the number of concurrent "Booked" bookings must be below capacity
    // ---------------------------------------------------------------------

    /// <summary>Compares "Mon"/"Monday" style day names.</summary>
    public static bool SameDayName(string? left, string? right)
    {
        var a = DayKey(left);
        return a.Length > 0 && a == DayKey(right);
    }

    private static string DayKey(string? day)
    {
        var value = (day ?? "").Trim();
        return value.Length >= 3 ? value[..3].ToLowerInvariant() : value.ToLowerInvariant();
    }

    /// <summary>
    /// First active LT room with free capacity for <paramref name="start"/>-<paramref name="end"/>
    /// on <paramref name="day"/>. <paramref name="date"/> may be null for a
    /// recurring weekly booking.
    /// </summary>
    public static async Task<LtRoomOption?> FindAvailableLtRoom(this HouseofTutorContext db,
        string? day, TimeOnly start, TimeOnly end, DateOnly? date = null)
    {
        if (string.IsNullOrWhiteSpace(day) || end <= start) return null;
        var board = await db.LoadRoomBoard(date ?? PakistanTime.Today());

        foreach (var room in board.Rooms)
        {
            if (!board.IsOpen(room, day, date, start, end)) continue;
            if (!board.CanShare(room, day, date, start, end, out var booked)) continue;

            return new LtRoomOption
            {
                LtRoomId = room.LtRoomId,
                RoomName = room.RoomName,
                Capacity = Math.Max(room.Capacity, 1),
                BookedCount = booked
            };
        }

        return null;
    }

    /// <summary>Rooms, opening times and bookings, read once so many dates can be checked.</summary>
    public static async Task<LtRoomBoard> LoadRoomBoard(this HouseofTutorContext db, DateOnly from)
    {
        var rooms = await db.LtRooms.AsNoTracking().Where(r => r.Status == "Active")
            .OrderBy(r => r.LtRoomId).ToListAsync();
        var windows = await db.LtRoomSchedules.AsNoTracking().ToListAsync();
        // A date that has passed no longer holds a room.
        var bookings = await db.LtRoomBookings.AsNoTracking()
            .Where(b => b.Status == "Booked" && (b.ClassDate == null || b.ClassDate >= from)).ToListAsync();
        var weeklyTutors = bookings.Where(b => b.ClassDate == null).Select(b => b.TutorId).Distinct().ToList();
        var classes = await db.Requests.AsNoTracking()
            .Where(r => r.TutorId != null && weeklyTutors.Contains(r.TutorId.Value) && r.ClassDate >= from
                        && (r.Status == "Rescheduled" || r.Status == "Accepted" || r.Status == "Complete"))
            .ToListAsync();
        return new LtRoomBoard(rooms, windows, bookings, classes);
    }

    /// <summary>A room window must fully cover the class slot.</summary>
    internal static bool WindowCovers(string range, TimeOnly start, TimeOnly end) =>
        !TryRange(range, out var from, out var to) || (from <= start && to >= end);

    /// <summary>
    /// True when this tutor/course/student already holds a recurring booking for
    /// the same weekly slot, so accepting twice cannot double book the room.
    /// </summary>
    public static async Task<bool> HasRecurringLtRoomBooking(this HouseofTutorContext db,
        int tutorId, int courseId, int? studentId, int? studyGroupId,
        string? day, TimeOnly start, TimeOnly end)
    {
        var rows = await db.LtRoomBookings.AsNoTracking()
            .Where(b => b.TutorId == tutorId && b.CourseId == courseId
                        && b.Status == "Booked" && b.ClassDate == null
                        && b.StudentId == studentId && b.StudyGroupId == studyGroupId)
            .Select(b => new { b.Day, b.StartTime, b.EndTime })
            .ToListAsync();

        return rows.Any(b => SameDayName(b.Day, day) && b.StartTime == start && b.EndTime == end);
    }

    /// <summary>
    /// Books a room for one weekly slot of the course (recurring: class_date is
    /// left NULL so the room is held every week until it is released).
    /// </summary>
    public static LtRoomBooking NewRecurringLtRoomBooking(LtRoomOption room,
        int tutorId, int courseId, int? studentId, int? studyGroupId,
        string day, TimeOnly start, TimeOnly end) => new()
        {
            LtRoomId = room.LtRoomId,
            TutorId = tutorId,
            CourseId = courseId,
            StudentId = studentId,
            StudyGroupId = studyGroupId,
            Day = day.Trim(),
            StartTime = start,
            EndTime = end,
            ClassDate = null,
            Status = "Booked",
            CreatedDate = PakistanTime.Now()
        };

    /// <summary>The room booked for one date only, when the class was moved there. The caller saves.</summary>
    public static async Task FreeDatedLtRoom(this HouseofTutorContext db, Request cls)
    {
        if (cls.StudentId == null || cls.ClassDate == null || !ClassRules.TryClassTime(cls.Time, out var start, out _)) return;
        var rows = await db.LtRoomBookings.Where(b => b.TutorId == cls.TutorId && b.CourseId == cls.CourseId
            && b.StudentId == cls.StudentId && b.ClassDate == cls.ClassDate && b.StartTime == start
            && b.Status == "Booked").ToListAsync();
        foreach (var row in rows) row.Status = "Cancelled";
    }

    /// <summary>
    /// The LT room and study group of each class, for class lists. A room booked for the date comes
    /// before the weekly one. Nothing is returned for a Visiting tutor's one-to-one class.
    /// </summary>
    public static async Task<Dictionary<int, ClassPlace>> ClassPlaces(this HouseofTutorContext db, IEnumerable<int> requestIds)
    {
        var ids = requestIds.Distinct().ToList();
        var classes = await db.Requests.AsNoTracking()
            .Where(r => ids.Contains(r.RequestId) && r.TutorId != null
                        && (r.Status == "Accepted" || r.Status == "Complete")
                        && r.Tutor!.TeachingMode == "Non-Visiting").ToListAsync();
        var tutorIds = classes.Select(r => r.TutorId!.Value).Distinct().ToList();
        var groups = await db.StudyGroups.AsNoTracking()
            .Where(g => g.TutorId != null && tutorIds.Contains(g.TutorId.Value) && g.Status != "Cancelled").ToListAsync();
        var bookings = await db.LtRoomBookings.AsNoTracking().Include(b => b.LtRoom)
            .Where(b => tutorIds.Contains(b.TutorId) && b.Status != "Cancelled").ToListAsync();

        var result = new Dictionary<int, ClassPlace>();
        foreach (var r in classes)
        {
            var mine = groups.Where(g => g.TutorId == r.TutorId && g.CourseId == r.CourseId
                && (g.StudyGroupId == r.StudyGroupId || (r.StudyGroupId == null && g.CreatedByStudentId == r.StudentId))).ToList();
            string? room = null;
            if (r.ClassDate is DateOnly date && ClassRules.TryClassTime(r.Time, out var start, out var end))
                room = bookings.Where(b => b.TutorId == r.TutorId && b.CourseId == r.CourseId
                        && (b.StudentId == r.StudentId || (b.StudentId == null && mine.Any(g => g.StudyGroupId == b.StudyGroupId)))
                        && (b.ClassDate == date || (b.ClassDate == null && SameDay(b.Day, date)))
                        && b.StartTime <= start && b.EndTime >= end)
                    .OrderBy(b => b.ClassDate == null).ThenBy(b => b.Status == "Booked" ? 0 : 1)
                    .Select(b => b.LtRoom.RoomName).FirstOrDefault();
            var group = mine.FirstOrDefault(g => !g.Ended());
            result[r.RequestId] = new ClassPlace(room ?? "Not assigned yet", group?.StudyGroupId, group?.GroupName);
        }
        return result;
    }

    /// <summary>
    /// Frees the room again: used when a course is completed or a student leaves
    /// the course. Status only allows Booked / Cancelled / Completed.
    /// </summary>
    public static async Task<int> ReleaseLtRoomBookings(this HouseofTutorContext db,
        int tutorId, int courseId, int? studentId, string newStatus = "Completed")
    {
        var query = db.LtRoomBookings.Where(b =>
            b.TutorId == tutorId && b.CourseId == courseId && b.Status == "Booked");

        if (studentId.HasValue) query = query.Where(b => b.StudentId == studentId);

        var rows = await query.ToListAsync();
        foreach (var row in rows) row.Status = newStatus;

        return rows.Count;
    }
}