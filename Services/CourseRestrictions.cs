using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>Ratings and upheld complaints of one tutor in one course.</summary>
public sealed record CourseEvidence(
    int RatingCount, decimal? AverageRating, int ComplaintCount, DateTime? LatestAt)
{
    public bool Fails(CourseRestrictionSetting s) =>
        (RatingCount >= s.MinFeedback && AverageRating < s.MinRating) || ComplaintCount >= s.MinComplaints;

    /// <summary>Figures only: never names a student.</summary>
    public string Summary() =>
        (RatingCount == 0 ? "No ratings" : $"Average {AverageRating:0.0} of 5 from {RatingCount} rating(s)")
        + $", {ComplaintCount} upheld complaint(s)";
}

/// <summary>
/// Restriction of one tutor's one course. A restriction is in force while EndedAt is null; it
/// only blocks new bookings, so existing classes, attendance, fees and payments are untouched.
/// </summary>
public static class CourseRestrictionRules
{
    public const string NotificationType = "CourseRestriction";
    public const string Blocked = "This tutor is not taking new bookings for this subject.";

    /// <summary>Complaint reasons that need the Admin's attention at once.</summary>
    public static readonly string[] SeriousReasons =
        { "Harassment / Inappropriate Behavior", "Misbehavior / Misconduct" };

    public static Task<bool> IsCourseRestricted(this HouseofTutorContext db, int tutorId, int courseId) =>
        db.CourseRestrictions.AnyAsync(r => r.TutorId == tutorId && r.CourseId == courseId && r.EndedAt == null);

    public static async Task<string?> RestrictionProblem(this HouseofTutorContext db, int? tutorId, int? courseId) =>
        tutorId is int t && courseId is int c && await db.IsCourseRestricted(t, c) ? Blocked : null;

    public static async Task<CourseRestrictionSetting> RestrictionSettings(this HouseofTutorContext db) =>
        await db.CourseRestrictionSettings.FirstOrDefaultAsync() ?? new CourseRestrictionSetting();

    /// <summary>Complaints against this tutor about a class of this course, not withdrawn.</summary>
    public static IQueryable<Complaint> CourseComplaints(this HouseofTutorContext db, int tutorId, int courseId) =>
        db.Complaints.Where(c => c.WithdrawnAt == null
            && db.Tutors.Any(t => t.TutorId == tutorId && t.UserId == c.AccusedUserId)
            && db.Requests.Any(r => r.RequestId == c.RelatedRequestId && r.TutorId == tutorId && r.CourseId == courseId));

    public static async Task<CourseEvidence> Evidence(this HouseofTutorContext db, int tutorId, int courseId,
        CourseRestrictionSetting settings, DateTime now, DateTime? since)
    {
        var ratingsFrom = Later(now.AddDays(-settings.FeedbackDays), since);
        var complaintsFrom = Later(now.AddDays(-settings.ComplaintDays), since);

        // One rating per enrolment is enforced by Feedback itself, so none is counted twice.
        var ratings = await db.Feedbacks.AsNoTracking()
            .Where(f => f.TutorId == tutorId && f.CourseId == courseId && f.FeedbackBy == "Student"
                        && f.Rating != null && f.FeedbackDate >= ratingsFrom)
            .Select(f => new { f.Rating, f.FeedbackDate })
            .ToListAsync();
        var complaints = await db.CourseComplaints(tutorId, courseId).AsNoTracking()
            .Where(c => c.Status == "Resolved" && c.IsUpheld && c.CreatedAt >= complaintsFrom)
            .Select(c => c.ResolvedAt)
            .ToListAsync();

        return new CourseEvidence(
            ratings.Count,
            ratings.Count == 0 ? null : Math.Round((decimal)ratings.Average(r => r.Rating!.Value), 2),
            complaints.Count,
            ratings.Select(r => r.FeedbackDate).Concat(complaints).Max());
    }

    private static DateTime Later(DateTime from, DateTime? since) => since > from ? since.Value : from;

    /// <summary>Applies a restriction, records it and tells the tutor, Admins and students.</summary>
    public static async Task<CourseRestriction> Restrict(this HouseofTutorContext db, NotificationService notifications,
        int tutorId, int courseId, string source, string reason, int? days, CourseEvidence evidence, int? adminUserId)
    {
        var now = DateTime.UtcNow;
        var restriction = new CourseRestriction
        {
            TutorId = tutorId,
            CourseId = courseId,
            Source = source,
            Reason = reason,
            StartAt = now,
            EndAt = days is int d ? now.AddDays(d) : null,
            CreatedByUserId = adminUserId,
            AverageRating = evidence.AverageRating,
            RatingCount = evidence.RatingCount,
            ComplaintCount = evidence.ComplaintCount
        };
        db.CourseRestrictions.Add(restriction);
        db.CourseRestrictionHistories.Add(Entry(restriction, "Restricted",
            $"{source}: {reason} ({(days == null ? "until restored" : $"{days} days")})", adminUserId));
        await db.SaveChangesAsync();

        var names = await db.PairNames(tutorId, courseId);
        var how = source == "Automatic" ? "automatically" : "by the Admin";
        var until = restriction.EndAt is DateTime end ? $"until {end.AddHours(5):dd MMM yyyy}" : "until the Admin restores it";
        await notifications.ToTutor(db, tutorId, "Course restricted",
            $"{names.Course} was restricted {how} {until}. {reason} You can ask for restoration from your home screen. " +
            "Your other courses and existing classes continue.",
            $"restriction:{restriction.RestrictionId}");
        await notifications.ToAdmins(db, "Course restriction applied",
            $"{names.Tutor}'s {names.Course} was restricted {how}.", $"restriction:{restriction.RestrictionId}");

        var affected = await db.StudentsWithClasses(tutorId, courseId).ToListAsync();
        foreach (var userId in await db.Students.Where(s => affected.Contains(s.StudentId) && s.UserId != null)
                     .Select(s => (int)s.UserId!).ToListAsync())
            await notifications.TryCreateAsync(userId, NotificationType, "Your tutor's course is restricted",
                $"{names.Tutor}'s {names.Course} is restricted. Open your home screen to stay or replace the tutor.",
                $"restriction:{restriction.RestrictionId}:student:{userId}", "StudentRestrictions", restriction.RestrictionId);
        return restriction;
    }

    /// <summary>Lifts a restriction. Evidence seen until now is not counted again.</summary>
    public static async Task Lift(this HouseofTutorContext db, NotificationService notifications,
        CourseRestriction restriction, string endType, string? note, int? adminUserId)
    {
        var now = DateTime.UtcNow;
        restriction.EndedAt = now;
        restriction.EndType = endType;
        restriction.EndNote = note;
        restriction.EndedByUserId = adminUserId;
        if (restriction.RequestStatus is "Pending" or "MoreInfo") restriction.RequestStatus = "Approved";

        var check = await db.CheckOf(restriction.TutorId, restriction.CourseId);
        check.FailCount = 0;
        check.LastFailedAt = null;
        check.EvidenceSince = now;
        db.CourseRestrictionHistories.Add(Entry(restriction, endType, note ?? "The restriction period ended.", adminUserId));
        await db.SaveChangesAsync();

        var names = await db.PairNames(restriction.TutorId, restriction.CourseId);
        await notifications.ToTutor(db, restriction.TutorId, "Course restored",
            $"{names.Course} can receive new bookings again.", $"restriction:{restriction.RestrictionId}:ended");
    }

    public static CourseRestrictionHistory Entry(CourseRestriction restriction, string action, string details, int? userId) =>
        new()
        {
            Restriction = restriction,
            Action = action,
            Details = details.Length > 2000 ? details[..2000] : details,
            ChangedByUserId = userId,
            CreatedAt = DateTime.UtcNow
        };

    private static async Task<CoursePerformanceCheck> CheckOf(this HouseofTutorContext db, int tutorId, int courseId)
    {
        var check = await db.CoursePerformanceChecks.FindAsync(tutorId, courseId);
        if (check == null)
            db.CoursePerformanceChecks.Add(check = new CoursePerformanceCheck { TutorId = tutorId, CourseId = courseId });
        return check;
    }

    /// <summary>Students who still have accepted classes ahead with this tutor in this course.</summary>
    public static IQueryable<int> StudentsWithClasses(this HouseofTutorContext db, int tutorId, int courseId)
    {
        var today = PakistanTime.Today();
        return db.Requests.Where(r => r.TutorId == tutorId && r.CourseId == courseId && r.Status == "Accepted"
                                      && r.StudentId != null && (r.ClassDate == null || r.ClassDate >= today))
            .Select(r => r.StudentId!.Value).Distinct();
    }

    public static async Task<(string Tutor, string Course, int? TutorUserId)> PairNames(
        this HouseofTutorContext db, int tutorId, int courseId)
    {
        var tutor = await db.Tutors.Where(t => t.TutorId == tutorId)
            .Select(t => new { t.UserId, t.User!.FullName }).FirstOrDefaultAsync();
        var course = await db.Courses.Where(c => c.CourseId == courseId).Select(c => c.CourseTitle).FirstOrDefaultAsync();
        return (tutor?.FullName ?? "The tutor", course ?? "A course", tutor?.UserId);
    }

    public static async Task ToTutor(this NotificationService notifications, HouseofTutorContext db, int tutorId,
        string title, string message, string key)
    {
        var userId = await db.Tutors.Where(t => t.TutorId == tutorId).Select(t => t.UserId).FirstOrDefaultAsync();
        if (userId is int user)
            await notifications.TryCreateAsync(user, NotificationType, title, Short(message), $"{key}:{user}",
                "TutorRestrictions", tutorId);
    }

    public static async Task ToAdmins(this NotificationService notifications, HouseofTutorContext db,
        string title, string message, string key)
    {
        var admins = await db.Users.Where(u => u.Role == "Admin" && u.AccountStatus == "Active")
            .Select(u => u.UserId).ToListAsync();
        foreach (var admin in admins)
            await notifications.TryCreateAsync(admin, NotificationType, title, Short(message), $"{key}:admin{admin}",
                "AdminRestrictions", admin);
    }

    private static string Short(string message) => message.Length > 990 ? message[..990] : message;

    /// <summary>Ends restrictions whose time is over, then (when enabled) evaluates every tutor course.</summary>
    public static async Task RunRestrictionChecks(this HouseofTutorContext db, NotificationService notifications,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var expired = await db.CourseRestrictions.Where(r => r.EndedAt == null && r.EndAt <= now).ToListAsync(ct);
        foreach (var restriction in expired)
        {
            // A serious complaint still being looked at keeps the course restricted.
            var open = await db.CourseComplaints(restriction.TutorId, restriction.CourseId).AnyAsync(c =>
                (c.Status == "Pending" || c.Status == "UnderReview")
                && (c.IsSerious || SeriousReasons.Contains(c.ComplaintReason)), ct);
            if (!open) await db.Lift(notifications, restriction, "Expired", null, null);
        }

        var settings = await db.RestrictionSettings();
        if (!settings.AutoEnabled) return;

        var from = now.AddDays(-settings.FeedbackDays);
        var rated = await db.Feedbacks
            .Where(f => f.FeedbackBy == "Student" && f.TutorId != null && f.CourseId != null && f.FeedbackDate >= from)
            .Select(f => new { TutorId = f.TutorId!.Value, CourseId = f.CourseId!.Value })
            .Distinct().ToListAsync(ct);
        var complained = await (
            from c in db.Complaints
            join r in db.Requests on c.RelatedRequestId equals (int?)r.RequestId
            where c.Status == "Resolved" && c.IsUpheld && c.WithdrawnAt == null && r.TutorId != null && r.CourseId != null
            select new { TutorId = r.TutorId!.Value, CourseId = r.CourseId!.Value }).Distinct().ToListAsync(ct);
        var failing = await db.CoursePerformanceChecks.Where(c => c.FailCount > 0)
            .Select(c => new { c.TutorId, c.CourseId }).ToListAsync(ct);

        foreach (var pair in rated.Concat(complained).Concat(failing).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if (await db.IsCourseRestricted(pair.TutorId, pair.CourseId)
                || !await db.TutorCourses.AnyAsync(t => t.TutorId == pair.TutorId && t.CourseId == pair.CourseId, ct))
                continue;

            var check = await db.CheckOf(pair.TutorId, pair.CourseId);
            var evidence = await db.Evidence(pair.TutorId, pair.CourseId, settings, now, check.EvidenceSince);
            if (!evidence.Fails(settings))
            {
                check.FailCount = 0;
                check.LastFailedAt = null;
                await db.SaveChangesAsync(ct);
                continue;
            }

            // A further failure needs time to improve and something new since the last one.
            if (check.FailCount > 0 && (check.LastFailedAt > now.AddDays(-settings.DaysBetween)
                                        || !(evidence.LatestAt > check.LastFailedAt)))
                continue;
            check.FailCount++;
            check.LastFailedAt = now;
            await db.SaveChangesAsync(ct);

            var names = await db.PairNames(pair.TutorId, pair.CourseId);
            if (check.FailCount >= settings.FailuresNeeded)
                await db.Restrict(notifications, pair.TutorId, pair.CourseId, "Automatic",
                    $"{evidence.Summary()}.", settings.RestrictionDays, evidence, null);
            else
                await notifications.ToTutor(db, pair.TutorId, "Course performance warning",
                    $"{names.Course}: {evidence.Summary()}. If it does not improve, new bookings for this course " +
                    "can be restricted. Review your feedback and complaints.",
                    $"restriction-warning:{pair.TutorId}:{pair.CourseId}:{now:yyyyMMddHHmmss}");
        }
    }
}

/// <summary>Runs the checks at start-up and every hour, so no screen has to be opened.</summary>
public sealed class CourseRestrictionService(IServiceScopeFactory scopes, ILogger<CourseRestrictionService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<HouseofTutorContext>().RunRestrictionChecks(
                    scope.ServiceProvider.GetRequiredService<NotificationService>(), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Course restriction checks failed. Is CourseRestrictions.sql run on the database?");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
