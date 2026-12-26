using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>A tutor the student has already studied with and rated well.</summary>
public sealed record RatedTutor(int Rating, string? CourseTitle);

/// <summary>Who tutor search puts first as "your previous tutors".</summary>
public static class PreviousTutors
{
    /// <summary>4 = good, 5 = excellent.</summary>
    public const int GoodRating = 4;

    /// <summary>
    /// Tutors whose latest feedback from this student (for any course) is good or better,
    /// keyed by tutor id. A later poor rating removes the tutor.
    /// </summary>
    public static async Task<Dictionary<int, RatedTutor>> RatedPreviousTutors(this HouseofTutorContext db,
        int studentId)
    {
        var feedback = await db.Feedbacks.AsNoTracking()
            .Where(f => f.StudentId == studentId && f.FeedbackBy == "Student" && f.TutorId != null)
            .Select(f => new
            {
                TutorId = f.TutorId!.Value,
                f.Rating,
                f.FeedbackDate,
                f.FeedbackId,
                CourseTitle = f.Course != null ? f.Course.CourseTitle : null
            })
            .ToListAsync();

        return feedback
            .GroupBy(f => f.TutorId)
            .Select(g => g.OrderByDescending(f => f.FeedbackDate).ThenByDescending(f => f.FeedbackId).First())
            .Where(f => f.Rating >= GoodRating)
            .ToDictionary(f => f.TutorId, f => new RatedTutor(f.Rating!.Value, f.CourseTitle));
    }
}
