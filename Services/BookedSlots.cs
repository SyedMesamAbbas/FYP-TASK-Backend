using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// The weekly slots held by accepted classes that are still to come. They stay in the
/// student's and tutor's schedule whatever the app sends when the schedule is saved.
/// </summary>
public static class BookedSlots
{
    public static async Task<List<(string Day, string Time)>> OfStudent(HouseofTutorContext db, int studentId) =>
        await Read(db.Requests.Where(r => r.StudentId == studentId));

    public static async Task<List<(string Day, string Time)>> OfTutor(HouseofTutorContext db, int tutorId) =>
        await Read(db.Requests.Where(r => r.TutorId == tutorId));

    /// <summary>The booked slots that are not among <paramref name="present"/>.</summary>
    public static List<(string Day, string Time)> Missing(IEnumerable<(string Day, string Time)> booked,
        IEnumerable<(string? Day, string? Time)> present)
    {
        var keys = present.Select(s => Key(s.Day, s.Time)).ToHashSet();
        return booked.Where(s => !keys.Contains(Key(s.Day, s.Time))).ToList();
    }

    private static async Task<List<(string Day, string Time)>> Read(IQueryable<Request> requests)
    {
        var today = DateOnly.FromDateTime(PakistanTime.Now());
        var rows = await requests.AsNoTracking()
            .Where(r => r.Status == "Accepted" && (r.ClassDate == null || r.ClassDate >= today))
            .Select(r => new { r.Day, r.Time })
            .ToListAsync();

        return rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Day) && !string.IsNullOrWhiteSpace(r.Time))
            .Select(r => (Day: SlotFormat.Day(r.Day)!, Time: SlotFormat.Time(r.Time)!))
            .DistinctBy(s => Key(s.Day, s.Time))
            .ToList();
    }

    private static string Key(string? day, string? time) =>
        $"{SlotFormat.Day(day)}|{SlotFormat.Time(time)?.Replace(" ", "")}".ToLowerInvariant();
}
