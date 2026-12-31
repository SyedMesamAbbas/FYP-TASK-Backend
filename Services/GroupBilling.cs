using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// The price of a held group class or make-up class is shared equally by the students who
/// attended it. The price is saved when attendance is first marked, so a later change of the
/// tutor's rate does not change old classes; a class without a saved price is not charged to
/// the group. A group's classes are the group creator's own booked classes (see GroupSchedule),
/// so a class charged to the group is left out of the creator's normal course fee.
/// </summary>
public static class GroupBilling
{
    // Special values of group_fee_id. NULL = not billed yet, above 0 = the fee it was billed in.
    public const int Waived = 0;
    public const int JoinedLater = -1;

    /// <summary>What one student owes for one class. Kind is "group" or "makeup".</summary>
    public sealed record Share(string Kind, int AttendanceId, int StudentId, DateOnly ClassDate, TimeOnly StartTime,
        TimeOnly EndTime, decimal Amount, string Verification, bool AdminDecided, int? FeeId)
    {
        /// <summary>Not yet on any fee.</summary>
        public bool Open => FeeId == null;
        public bool IsMakeup => Kind == "makeup";
        /// <summary>Rejected by the student and waiting for the tutor or the Admin.</summary>
        public bool Disputed => Verification == "Rejected" && !AdminDecided;
        public bool Unverified => Verification == "Pending";
    }

    public static bool Ended(this StudyGroup group) => group.Status is "Completed" or "Cancelled";

    /// <summary>
    /// The group's agreed hourly rate x length of the class. A group without a saved rate uses the
    /// tutor's current rate; null when the tutor has no rate for the course either.
    /// </summary>
    public static async Task<decimal?> SessionPrice(this HouseofTutorContext db, int studyGroupId, int tutorId,
        int courseId, TimeOnly start, TimeOnly end)
    {
        var rate = await db.StudyGroups.AsNoTracking()
            .Where(g => g.StudyGroupId == studyGroupId && g.TutorId == tutorId)
            .Select(g => g.AgreedHourlyRate).FirstOrDefaultAsync()
            ?? await db.CurrentRate(tutorId, courseId);
        return rate == null ? null : EarningsCalculator.Money(rate.Value * (decimal)(end - start).TotalHours);
    }

    /// <summary>The shares of every held class and make-up of the group, billed or not.</summary>
    public static async Task<List<Share>> GroupShares(this HouseofTutorContext db, StudyGroup group)
    {
        var classes = await db.GroupClasses.AsNoTracking().Include(c => c.Attendance)
            .Where(c => c.StudyGroupId == group.StudyGroupId && c.TutorId == group.TutorId
                        && c.Status == "Completed" && c.SessionPrice != null && !c.ChargedIndividually
                        && c.TutorStatus != "Absent")
            .ToListAsync();
        var makeups = await db.MakeupClasses.AsNoTracking().Include(m => m.Students)
            .Where(m => m.StudyGroupId == group.StudyGroupId && m.TutorId == group.TutorId
                        && m.Status == "Completed" && m.SessionPrice != null && m.TutorStatus != "Absent")
            .ToListAsync();

        var shares = new List<Share>();
        foreach (var c in classes)
            Add("group", c.ClassDate, c.StartTime, c.EndTime, c.SessionPrice!.Value, c.Attendance
                .Select(a => (a.AttendanceId, a.StudentId, (string?)a.AttendanceStatus, a.VerificationStatus,
                    a.AdminDate != null, a.GroupFeeId)));
        foreach (var m in makeups)
            Add("makeup", m.ClassDate, m.StartTime, m.EndTime, m.SessionPrice!.Value, m.Students
                .Select(s => (s.MakeupStudentId, s.StudentId, s.AttendanceStatus,
                    // Older make-ups never asked the student.
                    s.VerificationStatus ?? "Accepted", s.AdminDate != null, s.GroupFeeId)));
        // Late classes: an undecided fee waits like an unanswered record, an adjusted one is smaller.
        var choices = await db.ClassFeeChoices.AsNoTracking()
            .Where(c => c.TutorId == group.TutorId && c.ClassKind != "individual"
                        && (c.Choice == null || c.Choice == TutorPerformance.Adjustment)).ToListAsync();
        var byShare = choices.ToDictionary(c => (c.ClassKind, c.AttendanceId));
        for (var i = 0; i < shares.Count; i++)
        {
            if (!byShare.TryGetValue((shares[i].Kind, shares[i].AttendanceId), out var choice)) continue;
            shares[i] = choice.Choice == null
                ? shares[i] with { Verification = "Pending" }
                : shares[i] with
                {
                    Amount = EarningsCalculator.Money(shares[i].Amount * choice.TaughtMinutes / choice.ScheduledMinutes)
                };
        }
        return shares.OrderBy(s => s.ClassDate).ThenBy(s => s.StartTime).ToList();

        // Always splits over the same students in the same order, so billing one student early
        // (they left the group) does not change what the others pay.
        void Add(string kind, DateOnly date, TimeOnly start, TimeOnly end, decimal price,
            IEnumerable<(int Id, int StudentId, string? Status, string? Verification, bool Admin, int? FeeId)> rows)
        {
            var attended = rows.Where(r => AttendanceRules.Attended(r.Status) && r.FeeId != JoinedLater)
                .OrderBy(r => r.StudentId).ToList();
            if (attended.Count == 0) return;
            var parts = EarningsCalculator.Split(price, attended.Select(_ => 1).ToList());
            for (var i = 0; i < attended.Count; i++)
                shares.Add(new Share(kind, attended[i].Id, attended[i].StudentId, date, start, end, parts[i],
                    AttendanceRules.NormalizeVerification(attended[i].Verification), attended[i].Admin,
                    attended[i].FeeId));
        }
    }

    /// <summary>Records the fee (or Waived) on the attendance rows of the shares.</summary>
    public static async Task MarkShares(this HouseofTutorContext db, IReadOnlyCollection<Share> shares, int? feeId)
    {
        var groupIds = shares.Where(s => !s.IsMakeup).Select(s => s.AttendanceId).ToList();
        var makeupIds = shares.Where(s => s.IsMakeup).Select(s => s.AttendanceId).ToList();
        foreach (var row in await db.GroupClassAttendances.Where(a => groupIds.Contains(a.AttendanceId)).ToListAsync())
            row.GroupFeeId = feeId;
        foreach (var row in await db.MakeupClassStudents.Where(s => makeupIds.Contains(s.MakeupStudentId)).ToListAsync())
            row.GroupFeeId = feeId;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Accepted classes booked under the group that were not held. A held group class is kept,
    /// because its booking may still have to be paid in the creator's own course fee.
    /// </summary>
    public static async Task<List<Request>> BookedNotHeld(this HouseofTutorContext db, StudyGroup group)
    {
        var held = await db.GroupClasses.Where(c => c.StudyGroupId == group.StudyGroupId && c.Status == "Completed")
            .Select(c => new { c.ClassDate, c.StartTime }).ToListAsync();
        var booked = await db.Requests
            .Where(r => r.StudyGroupId == group.StudyGroupId && r.Status == "Accepted").ToListAsync();
        return booked.Where(r => !Scheduling.TryRange(r.Time, out var from, out _)
            || !held.Any(h => h.ClassDate == r.ClassDate && h.StartTime == from)).ToList();
    }

    /// <summary>
    /// A student leaves the group: their fee of the accepted classes is closed and payable now;
    /// classes still waiting are billed when settled. Their coming classes are cancelled.
    /// Call inside a serializable transaction.
    /// </summary>
    public static async Task<StudentCourseFee?> LeaveGroup(this HouseofTutorContext db, StudyGroup group, int studentId)
    {
        if (group.Ended()) return null;

        var today = PakistanTime.Today();
        foreach (var booked in (await db.BookedNotHeld(group)).Where(r => r.StudentId == studentId && r.ClassDate >= today))
            booked.Status = "Left";

        var makeups = await db.MakeupClasses.Include(m => m.Students)
            .Where(m => m.StudyGroupId == group.StudyGroupId && m.Status == "Scheduled"
                        && m.Students.Any(s => s.StudentId == studentId && s.InvitationStatus != "Rejected"))
            .ToListAsync();
        foreach (var makeup in makeups)
        {
            var place = makeup.Students.First(s => s.StudentId == studentId);
            place.InvitationStatus = "Rejected";
            place.Remarks = "The student left the group.";
            if (makeup.Students.Any(s => s.InvitationStatus != "Rejected")) continue;
            makeup.Status = "Cancelled";
            await db.SetRoomBookingStatus(makeup, "Cancelled");
        }
        await db.SaveChangesAsync();

        await db.RecalculateGroup(group.StudyGroupId);
        var fee = await db.StudentCourseFees.FirstOrDefaultAsync(f => f.StudyGroupId == group.StudyGroupId
            && f.StudentId == studentId && f.FinalizedAt == null);
        if (fee == null) return null;
        fee.FinalizedAt = DateTime.Now;
        await db.SaveChangesAsync();
        return fee;
    }

    /// <summary>Tells the student and their parents about a group fee or that the group ended.</summary>
    public static async Task NotifyGroupFee(this HouseofTutorContext db, NotificationService notifications,
        int studentId, string title, string text, string key, int? feeId, string? noFeeText = null)
    {
        var studentUser = await db.Students.Where(s => s.StudentId == studentId)
            .Select(s => s.UserId).FirstOrDefaultAsync();
        if (studentUser is int userId)
            await notifications.TryCreateAsync(userId, "GroupFee", title, text, $"{key}:{userId}",
                actionRoute: "StudentFee", actionId: feeId);

        var payingParents = await db.FeeParentUserIds(studentId);
        foreach (var parentId in await db.ParentUserIds(studentId))
        {
            // A parent who does not pay hears only the news without money, if there is any.
            bool pays = payingParents.Contains(parentId);
            if (!pays && noFeeText == null) continue;
            await notifications.TryCreateAsync(parentId, "GroupFee", title, pays ? text : noFeeText!, $"{key}:{parentId}",
                actionRoute: pays ? "ParentChildFee" : null, actionId: pays ? studentId : null);
        }
    }

    /// <summary>
    /// Ids of the given booked classes that are charged to a study group, so they must not be
    /// charged again in the student's own course fee. A class nobody attended is not included.
    /// </summary>
    public static async Task<HashSet<int>> ChargedToGroup(this HouseofTutorContext db,
        IReadOnlyCollection<ClassRef> classes, CancellationToken ct = default)
    {
        var tutorIds = classes.Where(c => c.TutorId != null).Select(c => c.TutorId!.Value).Distinct().ToList();
        if (tutorIds.Count == 0) return new HashSet<int>();

        var held = await db.GroupClasses.AsNoTracking()
            .Where(g => tutorIds.Contains(g.TutorId) && g.Status == "Completed" && !g.ChargedIndividually
                        && g.SessionPrice != null
                        && (g.StudyGroup.Status != "Cancelled" || g.Attendance.Any(a => a.GroupFeeId > 0))
                        && g.Attendance.Any(a => (a.AttendanceStatus == "Present" || a.AttendanceStatus == "Late")
                                                 && (a.GroupFeeId == null || a.GroupFeeId != JoinedLater)))
            .Select(g => new
            {
                g.TutorId, g.CourseId, g.StudyGroupId, g.ClassDate, g.StartTime,
                g.StudyGroup.CreatedByStudentId
            }).ToListAsync(ct);
        if (held.Count == 0) return new HashSet<int>();

        // The tutor cannot hold two classes at once, so date and start time identify the class.
        return classes.Where(c => c.ClassDate != null && Scheduling.TryRange(c.Time, out var from, out _)
                && held.Any(g => g.TutorId == c.TutorId && g.CourseId == c.CourseId
                    && g.ClassDate == c.ClassDate && g.StartTime == from
                    && (c.StudyGroupId == g.StudyGroupId
                        || (c.StudyGroupId == null && c.StudentId == g.CreatedByStudentId))))
            .Select(c => c.RequestId).ToHashSet();
    }

    public static Task<HashSet<int>> ChargedToGroup(this HouseofTutorContext db,
        IEnumerable<Request> classes, CancellationToken ct = default) =>
        db.ChargedToGroup(classes.Select(ClassRef.Of).ToList(), ct);

    /// <summary>True when the course this booked class belongs to is already finalized or left.</summary>
    public static async Task<bool> CourseAlreadyBilled(this HouseofTutorContext db, int requestId)
    {
        var booked = await db.Requests.AsNoTracking().Include(r => r.RequestGroup)
            .FirstOrDefaultAsync(r => r.RequestId == requestId);
        if (booked?.StudentId == null || booked.TutorId == null || booked.CourseId == null) return false;
        if (booked.RequestGroup?.Status == "Left") return true;

        var fee = await db.FindEnrolmentFee(booked.StudentId.Value, booked.TutorId.Value,
            booked.CourseId.Value, booked.RequestGroupId);
        return fee?.FinalizedAt != null;
    }
}

/// <summary>The parts of a booked class needed to find its group class.</summary>
public sealed record ClassRef(int RequestId, int? TutorId, int? StudentId, int? CourseId, int? StudyGroupId,
    DateOnly? ClassDate, string? Time)
{
    public static ClassRef Of(Request r) =>
        new(r.RequestId, r.TutorId, r.StudentId, r.CourseId, r.StudyGroupId, r.ClassDate, r.Time);
}
