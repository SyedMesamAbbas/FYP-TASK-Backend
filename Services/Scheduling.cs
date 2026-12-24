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
    /// tutor search already counts LT_Room_Booking.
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

        var bookings = await db.LtRoomBookings
            .Where(b => b.LtRoomId == room.LtRoomId && b.Status == "Booked"
                            && (b.ClassDate == null || b.ClassDate == date)
                            && b.StartTime < end && start < b.EndTime)
            .ToListAsync();
        int used = bookings.Count(b => b.ClassDate == date || SameDay(b.Day, date));
        return used >= Math.Max(room.Capacity, 1) ? $"{room.RoomName} is fully booked at this time." : null;
    }

    // Room schedule and request times are free text such as "9:00-10:00 am" or "11:00-12:00 pm".
    private static bool Overlaps(string range, TimeOnly start, TimeOnly end) =>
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

        var rooms = await db.LtRooms.AsNoTracking()
            .Where(r => r.Status == "Active")
            .OrderBy(r => r.LtRoomId)
            .ToListAsync();

        if (rooms.Count == 0) return null;

        var roomIds = rooms.Select(r => r.LtRoomId).ToList();

        var windows = await db.LtRoomSchedules.AsNoTracking()
            .Where(s => roomIds.Contains(s.LtRoomId) && s.Status == "Available")
            .ToListAsync();

        // Recurring bookings (class_date IS NULL) occupy every matching weekday,
        // date specific bookings only their own date.
        var bookings = await db.LtRoomBookings.AsNoTracking()
            .Where(b => roomIds.Contains(b.LtRoomId) && b.Status == "Booked")
            .Select(b => new { b.LtRoomId, b.Day, b.StartTime, b.EndTime, b.ClassDate })
            .ToListAsync();

        foreach (var room in rooms)
        {
            bool roomOpen = windows
                .Where(s => s.LtRoomId == room.LtRoomId && SameDayName(s.Day, day))
                .Where(s => s.StartDate == null || date == null || s.StartDate <= date)
                .Where(s => s.EndDate == null || date == null || s.EndDate >= date)
                .Any(s => WindowCovers(s.Time, start, end));

            if (!roomOpen) continue;

            int booked = bookings.Count(b =>
                b.LtRoomId == room.LtRoomId &&
                Occupies(b.Day, b.ClassDate, b.StartTime, b.EndTime, day, date, start, end));

            int capacity = Math.Max(room.Capacity, 1);
            if (booked >= capacity) continue;

            return new LtRoomOption
            {
                LtRoomId = room.LtRoomId,
                RoomName = room.RoomName,
                Capacity = capacity,
                BookedCount = booked
            };
        }

        return null;
    }

    /// <summary>A room window must fully cover the class slot.</summary>
    private static bool WindowCovers(string range, TimeOnly start, TimeOnly end) =>
        !TryRange(range, out var from, out var to) || (from <= start && to >= end);

    private static bool Occupies(string bookedDay, DateOnly? bookedDate,
        TimeOnly bookedStart, TimeOnly bookedEnd,
        string wantedDay, DateOnly? wantedDate, TimeOnly wantedStart, TimeOnly wantedEnd)
    {
        if (!(bookedStart < wantedEnd && wantedStart < bookedEnd)) return false;

        if (bookedDate.HasValue)
            return wantedDate.HasValue
                ? bookedDate.Value == wantedDate.Value
                : SameDay(bookedDay, bookedDate.Value);

        return SameDayName(bookedDay, wantedDay);
    }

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