using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// The tutor + course pairs a student has been moved away from by a completed replacement.
/// The old tutor keeps the classes already taught, so those rows must not count as an
/// assignment that can be replaced again. A pair stops being "replaced" once the student has
/// an Accepted class with that tutor again that is today or later.
/// </summary>
public static class ReplacedTutors
{
    public static async Task<HashSet<(int TutorId, int CourseId)>> Replaced(
        this HouseofTutorContext db, int studentId)
    {
        var moved = await db.TutorReplacementRequests.AsNoTracking()
            .Where(r => r.StudentId == studentId && r.Status == "Completed")
            .Select(r => new { r.CurrentTutorId, r.CourseId })
            .ToListAsync();

        var replaced = moved.Select(r => (r.CurrentTutorId, r.CourseId)).ToHashSet();
        if (replaced.Count == 0) return replaced;

        var today = DateOnly.FromDateTime(PakistanTime.Now());
        var current = await db.Requests.AsNoTracking()
            .Where(r => r.StudentId == studentId && r.TutorId != null && r.CourseId != null
                        && r.Status == "Accepted" && (r.ClassDate == null || r.ClassDate >= today))
            .Select(r => new { r.TutorId, r.CourseId })
            .ToListAsync();

        foreach (var c in current)
            replaced.Remove((c.TutorId!.Value, c.CourseId!.Value));

        return replaced;
    }
}
