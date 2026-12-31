using System.Data;
using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>A change would make a fee smaller than what has already been paid towards it.</summary>
public sealed class BillingException(string message) : Exception(message);

/// <summary>
/// The fee grows class by class. Each enrolment (and each student of a study group) has one
/// running fee (finalized_at = NULL) that is worked out again whenever attendance changes, so
/// it can be paid after every class or all at once at the end.
/// </summary>
public static class AttendanceBilling
{
    // ------------------------------------------------------------ Which classes are free

    /// <summary>
    /// Ids among these one-to-one classes that are not charged: the attendance does not allow
    /// it, or it is not marked or accepted yet.
    /// </summary>
    public static async Task<HashSet<int>> FreeClassIds(this HouseofTutorContext db,
        IReadOnlyCollection<int> requestIds, CancellationToken ct = default)
    {
        var ids = requestIds.Distinct().ToList();
        var classes = await (from r in db.Requests
                             join t in db.Tutors on r.TutorId equals (int?)t.TutorId
                             where ids.Contains(r.RequestId)
                             select new { r.RequestId, r.AttendanceRequired, r.MakeupForRequestId, t.TeachingMode })
            .ToListAsync(ct);
        var records = await db.IndividualClassAttendances.AsNoTracking()
            .Where(a => ids.Contains(a.RequestId))
            .Select(a => new { a.RequestId, a.TutorStatus, a.AttendanceStatus, a.VerificationStatus })
            .ToDictionaryAsync(a => a.RequestId, ct);

        var free = classes.Where(c => !(records.TryGetValue(c.RequestId, out var a)
                ? AttendanceRules.Chargeable(a.TutorStatus, a.AttendanceStatus, a.VerificationStatus,
                    c.TeachingMode, c.MakeupForRequestId != null)
                : !c.AttendanceRequired))
            .Select(c => c.RequestId).ToHashSet();
        // A late class is not charged until its fee choice is settled.
        free.UnionWith(await db.HeldClassIds(ids, ct));
        return free;
    }

    /// <summary>Booked classes that count towards the course (not replaced, cancelled or left).</summary>
    public static List<Request> LiveClasses(IReadOnlyCollection<Request> classes)
    {
        var replaced = EnrolmentFees.ReplacedClassIds(classes);
        replaced.UnionWith(EnrolmentFees.OpenMoveIds(classes));
        return classes.Where(c => c.Status is not ("Cancelled" or "Rejected" or "Expired" or "Rescheduled")
                                  && !(c.StudyGroupId != null && c.Status == "Left")
                                  && !replaced.Contains(c.RequestId))
            .ToList();
    }

    // ------------------------------------------------------------ One-to-one

    /// <summary>Hours and money of one enrolment as attendance stands now.</summary>
    public static async Task<(decimal Hours, decimal Total)> EnrolmentCharge(this HouseofTutorContext db,
        int studentId, int tutorId, int courseId, int? requestGroupId, IReadOnlyCollection<Request> classes,
        decimal hourlyRate, CancellationToken ct = default)
    {
        var completed = LiveClasses(classes).Where(c => c.Status == "Complete").ToList();
        var groupClassIds = await db.ChargedToGroup(completed, ct);
        var free = await db.FreeClassIds(completed.Select(c => c.RequestId).ToList(), ct);

        var factors = await db.ClassFactors(completed.Select(c => c.RequestId).ToList(), ct);

        decimal hours = 0;
        foreach (var cls in completed.Where(c => !groupClassIds.Contains(c.RequestId) && !free.Contains(c.RequestId)))
        {
            if (!ClassRules.TryClassTime(cls.Time, out var start, out var end))
                throw new BillingException(
                    $"The class on {cls.ClassDate:dd MMM yyyy} has an unreadable time. Correct it first.");
            hours += (decimal)(end - start).TotalHours * factors.GetValueOrDefault(cls.RequestId, 1m);
        }

        var late = await db.LateCancellationFees(classes.Select(c => c.RequestId), ct);
        // Fee differences the Admin approved for a tutor replacement.
        var adjustment = await db.TutorReplacementRequests.AsNoTracking()
            .Where(r => r.StudentId == studentId && r.AssignedTutorId == tutorId && r.CourseId == courseId
                        && r.RequestGroupId == requestGroupId && r.FinancialStatus == "Approved")
            .SumAsync(r => (decimal?)r.FeeDifference, ct) ?? 0m;

        return (hours, Math.Max(0m, EarningsCalculator.Money(hours * hourlyRate + late) + adjustment));
    }

    /// <summary>
    /// Brings the running fee of one enrolment up to date. A finalized fee is only changed
    /// when the Admin corrects a record (includeFinalized).
    /// </summary>
    public static async Task RecalculateEnrolment(this HouseofTutorContext db, int requestId,
        bool includeFinalized = false, CancellationToken ct = default)
    {
        var cls = await db.Requests.AsNoTracking().Include(r => r.RequestGroup)
            .FirstOrDefaultAsync(r => r.RequestId == requestId, ct);
        if (cls?.StudentId is not int studentId || cls.TutorId is not int tutorId || cls.CourseId is not int courseId)
            return;
        var classes = await db.Requests.AsNoTracking()
            .Where(r => r.StudentId == studentId && r.TutorId == tutorId && r.CourseId == courseId
                        && r.RequestGroupId == cls.RequestGroupId)
            .ToListAsync(ct);
        await db.SyncClasses(await db.IndividualClasses(classes.Select(r => r.RequestId).ToList()));
        var fee = await db.FindEnrolmentFee(studentId, tutorId, courseId, cls.RequestGroupId, ct);
        // A course that was left is settled, but a class the student had not answered yet is
        // still added when it is accepted. Only the Admin can make a settled fee smaller.
        bool left = cls.RequestGroup?.Status == "Left";
        if (fee?.FinalizedAt != null && !includeFinalized && !left) return;

        var rate = await db.CourseRate(cls.RequestGroupId, tutorId, studentId, courseId);
        if (rate == null) return;

        var (_, total) = await db.EnrolmentCharge(studentId, tutorId, courseId, cls.RequestGroupId,
            classes, rate.Charged, ct);
        if (fee == null)
        {
            if (total <= 0) return;
            fee = new StudentCourseFee
            {
                StudentId = studentId,
                TutorId = tutorId,
                CourseId = courseId,
                RequestGroupId = cls.RequestGroupId,
                FeeResponsibility = await db.FeeResponsibility(studentId, ct),
                CreatedDate = DateTime.Now
            };
            db.StudentCourseFees.Add(fee);
        }
        else
        {
            if (left && !includeFinalized && fee.FinalizedAt != null) total = Math.Max(total, fee.TotalFee);
            await db.EnsureCoversPayments(fee.FeeId, total, ct);
        }

        fee.TotalFee = total;
        await db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------ Study groups

    /// <summary>Brings the group fees of every student of the group up to date.</summary>
    public static async Task RecalculateGroup(this HouseofTutorContext db, int studyGroupId,
        bool includeFinalized = false, CancellationToken ct = default)
    {
        var group = await db.StudyGroups.FirstOrDefaultAsync(g => g.StudyGroupId == studyGroupId, ct);
        if (group?.TutorId is not int tutorId) return;

        await db.SyncClasses(await db.GroupClassRows(studyGroupId));
        var shares = await db.GroupShares(group);
        var fees = await db.StudentCourseFees
            .Where(f => f.StudyGroupId == studyGroupId && f.TutorId == tutorId).ToListAsync(ct);
        var studentIds = shares.Select(s => s.StudentId).Concat(fees.Select(f => f.StudentId)).Distinct();

        foreach (var studentId in studentIds.ToList())
        {
            var mine = shares.Where(s => s.StudentId == studentId).ToList();
            var running = fees.FirstOrDefault(f => f.StudentId == studentId && f.FinalizedAt == null);

            if (includeFinalized)
                foreach (var done in fees.Where(f => f.StudentId == studentId && f.FinalizedAt != null))
                {
                    var billed = mine.Where(s => s.FeeId == done.FeeId).ToList();
                    if (billed.Count == 0) continue;
                    // Fees billed before this update also hold classes the student never answered.
                    var due = billed.Where(s => s.Verification != "Rejected").ToList();
                    var amount = due.Sum(s => s.Amount);
                    await db.EnsureCoversPayments(done.FeeId, amount, ct);
                    done.TotalFee = amount;
                    done.GroupSessions = due.Count;
                }

            var open = mine.Where(s => s.Open || (running != null && s.FeeId == running.FeeId)).ToList();
            var charged = open.Where(s => s.Verification == "Accepted").ToList();
            var total = charged.Sum(s => s.Amount);

            if (running == null)
            {
                if (total <= 0) continue;
                running = new StudentCourseFee
                {
                    StudentId = studentId,
                    TutorId = tutorId,
                    CourseId = group.CourseId,
                    StudyGroupId = studyGroupId,
                    FeeResponsibility = await db.FeeResponsibility(studentId, ct),
                    CreatedDate = DateTime.Now,
                    // An ended group gets no more classes, so its fee is final at once.
                    FinalizedAt = group.Ended() ? DateTime.Now : null
                };
                db.StudentCourseFees.Add(running);
            }
            else await db.EnsureCoversPayments(running.FeeId, total, ct);

            running.TotalFee = total;
            running.GroupSessions = charged.Count;
            await db.SaveChangesAsync(ct);

            await db.MarkShares(open.Where(s => s.Verification != "Accepted").ToList(), null);
            await db.MarkShares(charged, running.FeeId);
        }
        await db.SaveChangesAsync(ct);
    }

    private static async Task<string> FeeResponsibility(this HouseofTutorContext db, int studentId,
        CancellationToken ct)
    {
        var payer = await db.Students.Where(s => s.StudentId == studentId)
            .Select(s => s.FeeResponsibility).FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(payer) ? "Parent" : payer;
    }

    /// <summary>Money already paid, or waiting for the tutor to confirm, must stay covered.</summary>
    public static async Task EnsureCoversPayments(this HouseofTutorContext db, int feeId, decimal total,
        CancellationToken ct = default)
    {
        var paid = await db.Payments
            .Where(p => p.FeeId == feeId && (p.PaymentStatus == "Accepted" || p.TutorStatus == "Received"
                                             || (p.PaymentStatus == "Pending" && p.TutorStatus == "Pending")))
            .SumAsync(p => (decimal?)p.Amount, ct) ?? 0m;
        if (total < paid)
            throw new BillingException(
                $"Rs {paid:N0} has already been paid for this fee, so it cannot be reduced to Rs {total:N0}.");
    }

    // ------------------------------------------------------------ Finalizing

    /// <summary>
    /// Why the completed classes of a course cannot be finalized yet: attendance not marked,
    /// not answered by the student, or rejected and not settled. Null when nothing is open.
    /// </summary>
    public static async Task<string?> AttendanceBlocker(this HouseofTutorContext db,
        IReadOnlyCollection<Request> liveClasses)
    {
        var classes = liveClasses.Where(c => c.AttendanceRequired).ToList();
        var ids = classes.Select(c => c.RequestId).ToList();
        var records = await db.IndividualClassAttendances.AsNoTracking()
            .Where(a => ids.Contains(a.RequestId))
            .ToDictionaryAsync(a => a.RequestId);

        var unmarked = new List<Request>();
        foreach (var cls in classes.Where(c => !records.ContainsKey(c.RequestId)))
            if (!await db.HeldAsGroupClass(cls))
                unmarked.Add(cls);

        int waiting = records.Values.Count(a => AttendanceRules.NormalizeVerification(a.VerificationStatus) == "Pending");
        int disputed = records.Values.Count(a =>
            AttendanceRules.NormalizeVerification(a.VerificationStatus) == "Rejected" && a.AdminDate == null);

        int undecided = (await db.HeldClassIds(liveClasses.Select(c => c.RequestId).ToList())).Count;

        var problems = new List<string>();
        if (undecided > 0) problems.Add($"{undecided} late class(es) are waiting for the fee choice");
        if (unmarked.Count > 0) problems.Add($"{unmarked.Count} class(es) have no attendance");
        if (waiting > 0) problems.Add($"{waiting} record(s) are waiting for the student");
        if (disputed > 0) problems.Add($"{disputed} rejected record(s) are not settled");
        return problems.Count == 0 ? null : $"{string.Join(", ", problems)}.";
    }

    /// <summary>The booked class was marked on a study group's attendance instead.</summary>
    public static async Task<bool> HeldAsGroupClass(this HouseofTutorContext db, Request cls)
    {
        if (cls.ClassDate is not DateOnly date || !ClassRules.TryClassTime(cls.Time, out var start, out _))
            return false;
        return await db.GroupClasses.AnyAsync(g => g.TutorId == cls.TutorId && g.ClassDate == date
            && g.StartTime == start && g.Status == "Completed"
            && (g.StudyGroupId == cls.StudyGroupId
                || (cls.StudyGroupId == null && g.StudyGroup.CreatedByStudentId == cls.StudentId)));
    }

    // ------------------------------------------------------------ No answer = accepted

    /// <summary>Accepts records the student has not answered within the allowed days.</summary>
    public static async Task AutoAccept(this HouseofTutorContext db, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = now.AddDays(-AttendanceRules.AutoAcceptDays);

        var individual = await db.IndividualClassAttendances
            .Where(a => a.VerificationStatus == "Pending" && a.SubmittedDate != null && a.SubmittedDate <= cutoff)
            .ToListAsync(ct);
        var group = await db.GroupClassAttendances.Include(a => a.GroupClass)
            .Where(a => a.VerificationStatus == "Pending" && a.SubmittedDate != null && a.SubmittedDate <= cutoff)
            .ToListAsync(ct);
        var makeup = await db.MakeupClassStudents.Include(a => a.MakeupClass)
            .Where(a => a.VerificationStatus == "Pending" && a.SubmittedDate != null && a.SubmittedDate <= cutoff)
            .ToListAsync(ct);
        if (individual.Count + group.Count + makeup.Count == 0) return;

        foreach (var a in individual) (a.VerificationStatus, a.VerifiedDate) = ("Accepted", now);
        foreach (var a in group) (a.VerificationStatus, a.VerifiedDate) = ("Accepted", now);
        foreach (var a in makeup) (a.VerificationStatus, a.VerifiedDate) = ("Accepted", now);
        await db.SaveChangesAsync(ct);

        foreach (var requestId in individual.Select(a => a.RequestId))
            await db.RecalculateEnrolment(requestId, ct: ct);
        foreach (var studyGroupId in group.Select(a => a.GroupClass.StudyGroupId)
                     .Concat(makeup.Select(a => a.MakeupClass.StudyGroupId)).Distinct())
            await db.RecalculateGroup(studyGroupId, ct: ct);
    }
}

/// <summary>Runs the automatic acceptance every hour.</summary>
public sealed class AttendanceAutoAcceptService(IServiceScopeFactory scopes,
    ILogger<AttendanceAutoAcceptService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<HouseofTutorContext>();
                await using var transaction =
                    await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, stoppingToken);
                await db.AutoAccept(stoppingToken);
                await transaction.CommitAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Unanswered attendance could not be accepted.");
            }
            await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
        }
    }
}
