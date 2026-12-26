using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// Teaching levels. A tutor with no Tutor_Course_Level rows for a subject teaches it at
/// Beginner, at the rate in Tutor_Course_Rate. That table keeps the lowest level's rate.
/// </summary>
public static class CourseLevels
{
    public const string Beginner = "Beginner";
    public const string Medium = "Medium";
    public const string Advanced = "Advanced";

    /// <summary>Lowest first.</summary>
    public static readonly string[] All = { Beginner, Medium, Advanced };

    /// <summary>The stored spelling of a level, or null when the text is not a level.</summary>
    public static string? Normalize(string? level) =>
        All.FirstOrDefault(l => string.Equals(l, level?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Advanced needs grade A or B in the subject.</summary>
    public static bool GradeAllows(string level, string? grade) =>
        level != Advanced || grade?.Trim().ToUpperInvariant() is "A" or "B";

    /// <summary>The fee range a tutor of this teaching mode may charge, or null when not set.</summary>
    public static async Task<(decimal Min, decimal Max)?> LevelRange(this HouseofTutorContext db,
        Course course, string level, string? teachingMode)
    {
        if (level == Beginner) return FeeRangeHelper.ResolveApplicableRange(course, teachingMode);

        var row = await db.CourseLevelRanges.AsNoTracking()
            .FirstOrDefaultAsync(r => r.CourseId == course.CourseId && r.Level == level);
        return row == null ? null : FeeRangeHelper.ResolveApplicableRange(AsCourse(row), teachingMode);
    }

    /// <summary>A level range in the shape FeeRangeHelper reads.</summary>
    public static Course AsCourse(CourseLevelRange row) => new()
    {
        CourseId = row.CourseId,
        VisitingAdminSetMinHourlyRate = row.VisitingMinHourlyRate,
        VisitingAdminSetMaxHourlyRate = row.VisitingMaxHourlyRate,
        NonVisitingAdminSetMinHourlyRate = row.NonVisitingMinHourlyRate,
        NonVisitingAdminSetMaxHourlyRate = row.NonVisitingMaxHourlyRate
    };

    /// <summary>The levels one tutor teaches a subject at, with the rate of each.</summary>
    public static async Task<Dictionary<string, decimal>> TutorLevels(this HouseofTutorContext db,
        int tutorId, int courseId, CancellationToken ct = default)
    {
        var rows = await db.TutorCourseLevels.AsNoTracking()
            .Where(l => l.TutorId == tutorId && l.CourseId == courseId)
            .ToDictionaryAsync(l => l.Level, l => l.HourlyRate, ct);
        if (rows.Count > 0) return rows;

        var rate = await db.TutorCourseRates.AsNoTracking()
            .Where(r => r.TutorId == tutorId && r.CourseId == courseId)
            .Select(r => (decimal?)r.HourlyRate).FirstOrDefaultAsync(ct);
        if (rate != null) rows[Beginner] = rate.Value;
        return rows;
    }

    /// <summary>Every tutor who teaches the subject at this level, with that level's rate.</summary>
    public static async Task<Dictionary<int, decimal>> LevelRates(this HouseofTutorContext db,
        int courseId, string level)
    {
        var levels = await db.TutorCourseLevels.AsNoTracking()
            .Where(l => l.CourseId == courseId).ToListAsync();
        var rates = levels.Where(l => l.Level == level).ToDictionary(l => l.TutorId, l => l.HourlyRate);

        if (level == Beginner)
        {
            var withLevels = levels.Select(l => l.TutorId).ToHashSet();
            var older = await db.TutorCourseRates.AsNoTracking()
                .Where(r => r.CourseId == courseId && r.HourlyRate > 0)
                .Select(r => new { r.TutorId, r.HourlyRate }).ToListAsync();
            foreach (var r in older.Where(r => !withLevels.Contains(r.TutorId))) rates[r.TutorId] = r.HourlyRate;
        }

        return rates;
    }

    /// <summary>"Beginner, Medium" for each tutor/subject pair that has level rows or a rate.</summary>
    public static async Task<Dictionary<(int TutorId, int CourseId), List<TutorCourseLevel>>> LevelsFor(
        this HouseofTutorContext db, IReadOnlyCollection<int> tutorIds)
    {
        var rows = await db.TutorCourseLevels.AsNoTracking()
            .Where(l => tutorIds.Contains(l.TutorId)).ToListAsync();
        var result = rows.GroupBy(l => (l.TutorId, l.CourseId))
            .ToDictionary(g => g.Key, g => g.OrderBy(l => Array.IndexOf(All, l.Level)).ToList());

        var rates = await db.TutorCourseRates.AsNoTracking()
            .Where(r => tutorIds.Contains(r.TutorId)).ToListAsync();
        foreach (var r in rates)
            if (!result.ContainsKey((r.TutorId, r.CourseId)))
                result[(r.TutorId, r.CourseId)] = new()
                {
                    new TutorCourseLevel
                    {
                        TutorId = r.TutorId, CourseId = r.CourseId, Level = Beginner, HourlyRate = r.HourlyRate
                    }
                };

        return result;
    }

    /// <summary>Replaces (does not save) the tutor's levels for one subject.</summary>
    public static async Task SetLevels(this HouseofTutorContext db, int tutorId, int courseId,
        IReadOnlyDictionary<string, decimal> levels)
    {
        var old = await db.TutorCourseLevels
            .Where(l => l.TutorId == tutorId && l.CourseId == courseId).ToListAsync();

        foreach (var row in old)
            if (!levels.ContainsKey(row.Level)) db.TutorCourseLevels.Remove(row);

        foreach (var (level, rate) in levels)
        {
            var row = old.FirstOrDefault(l => l.Level == level);
            if (row != null) row.HourlyRate = rate;
            else db.TutorCourseLevels.Add(new TutorCourseLevel
            {
                TutorId = tutorId, CourseId = courseId, Level = level, HourlyRate = rate
            });
        }
    }

    /// <summary>The level of a booking; null for group study and bookings made before levels.</summary>
    public static Task<string?> BookingLevel(this HouseofTutorContext db, int? requestGroupId,
        CancellationToken ct = default) =>
        db.RequestGroups.AsNoTracking().Where(g => g.RequestGroupId == requestGroupId)
            .Select(g => g.Level).FirstOrDefaultAsync(ct);
}
