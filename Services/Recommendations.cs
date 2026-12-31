using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>Who recommended a tutor, as shown to the student who received it.</summary>
public sealed record RecommendedBy(string Name, string? Message);

public static class Recommendations
{
    public const string Asked = "Asked";
    public const string Recommended = "Recommended";
    public const string Declined = "Declined";

    /// <summary>The classes that show a student is learning, or has learned, with a tutor.</summary>
    public static IQueryable<Request> StudiedClasses(this HouseofTutorContext db) =>
        db.CourseClasses().Where(r => (r.Status == "Accepted" || r.Status == "Complete") &&
                               r.StudentId != null && r.TutorId != null && r.CourseId != null);

    /// <summary>Tutors recommended to this student for this course, keyed by tutor id.</summary>
    public static async Task<Dictionary<int, List<RecommendedBy>>> RecommendationsFor(
        this HouseofTutorContext db, int studentId, int courseId)
    {
        var rows = await (
            from x in db.TutorRecommendations.AsNoTracking()
            join s in db.Students on x.RecommenderStudentId equals s.StudentId
            join u in db.Users on s.UserId equals u.UserId
            where x.ReceiverStudentId == studentId && x.CourseId == courseId &&
                  x.Status == Recommended && x.TutorId != null
            orderby x.RecommendedDate descending
            select new { TutorId = x.TutorId!.Value, u.FullName, x.Message }
        ).ToListAsync();

        return rows.GroupBy(x => x.TutorId)
            .ToDictionary(g => g.Key, g => g.Select(x => new RecommendedBy(x.FullName!, x.Message)).ToList());
    }
}
