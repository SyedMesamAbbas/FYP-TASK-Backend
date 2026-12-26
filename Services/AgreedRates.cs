using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>What a student pays per hour: the tutor's rate x the extended radius multiplier.</summary>
public sealed record CourseRate(decimal HourlyRate, decimal Multiplier)
{
    public decimal Charged => HourlyRate * Multiplier;
}

/// <summary>
/// The hourly rate is saved when a tutor accepts a booking and used for the whole course, so
/// a later change of the tutor's rate or radius affects only new bookings.
/// </summary>
public static class AgreedRates
{
    /// <summary>
    /// Adds (does not save) the tutor's current rate for this booking. A rate that was already
    /// agreed for this booking and tutor is kept.
    /// </summary>
    public static async Task AgreeRate(this HouseofTutorContext db, int? requestGroupId, int? tutorId,
        int? studentId, int? courseId)
    {
        if (requestGroupId is not int groupId || tutorId is not int tutor) return;
        if (await db.AgreedRates.AnyAsync(a => a.RequestGroupId == groupId && a.TutorId == tutor)) return;

        var rate = await db.CurrentRate(tutor, courseId, level: await db.BookingLevel(groupId));
        if (rate == null) return;

        db.AgreedRates.Add(new AgreedRate
        {
            RequestGroupId = groupId,
            TutorId = tutor,
            HourlyRate = rate.Value,
            FeeMultiplier = await db.RadiusMultiplier(tutor, studentId),
            AgreedDate = DateTime.Now
        });
    }

    /// <summary>The rate this student pays, or null when the tutor has no rate for the course.</summary>
    public static async Task<CourseRate?> CourseRate(this HouseofTutorContext db, int? requestGroupId, int tutorId,
        int? studentId, int? courseId, CancellationToken ct = default)
    {
        var agreed = await db.AgreedRates.AsNoTracking()
            .FirstOrDefaultAsync(a => a.RequestGroupId == requestGroupId && a.TutorId == tutorId, ct);
        var rate = agreed?.HourlyRate
            ?? await db.CurrentRate(tutorId, courseId, ct, await db.BookingLevel(requestGroupId, ct));
        return rate == null
            ? null
            : new CourseRate(rate.Value, agreed?.FeeMultiplier ?? await db.RadiusMultiplier(tutorId, studentId, ct));
    }

    /// <summary>
    /// The tutor's hourly rate for the course today, or null when none is set. Without a level
    /// (group study, older bookings) it is the rate in Tutor_Course_Rate.
    /// </summary>
    public static async Task<decimal?> CurrentRate(this HouseofTutorContext db, int tutorId, int? courseId,
        CancellationToken ct = default, string? level = null)
    {
        if (level != null && courseId is int course
            && (await db.TutorLevels(tutorId, course, ct)).TryGetValue(level, out var levelRate))
            return levelRate;

        return await db.TutorCourseRates.AsNoTracking()
            .Where(r => r.TutorId == tutorId && r.CourseId == courseId)
            .Select(r => (decimal?)r.HourlyRate).FirstOrDefaultAsync(ct);
    }

    // Visiting tutors who also teach outside their radius charge double for a student there.
    private static async Task<decimal> RadiusMultiplier(this HouseofTutorContext db, int tutorId, int? studentId,
        CancellationToken ct = default)
    {
        var tutor = await db.Tutors.AsNoTracking().FirstOrDefaultAsync(t => t.TutorId == tutorId, ct);
        if (tutor == null || !tutor.TeachOutsideRadius) return 1m;

        var student = await db.Students.AsNoTracking().Where(s => s.StudentId == studentId)
            .Select(s => new { s.Latitude, s.Longitude }).FirstOrDefaultAsync(ct);
        return ExtendedRadiusPolicy.GetFeeMultiplier(
            ExtendedRadiusPolicy.EvaluateMatch(tutor, student?.Latitude, student?.Longitude));
    }
}
