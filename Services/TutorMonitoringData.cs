using HouseofTutorAPI.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// One line of a tutor's activity. When DateOnly is true the app saved no time for the event,
/// so At is only the class day.
/// </summary>
public sealed record MonitoringActivity(
    string Category, string Title, string? Details, DateTime At, bool DateOnly = false, bool Attention = false);

/// <summary>Reads a monitored tutor's activity from the existing tables. Nothing is copied.</summary>
public static class TutorMonitoringData
{
    public static readonly string[] Categories =
        { "Requests", "Classes", "Attendance", "Courses", "Payments", "Feedback", "Complaints", "Profile" };

    // Saved with DateTime.UtcNow, DateTime.Now and PakistanTime.Now() respectively.
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static DateTime Local(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Local).ToUniversalTime();
    public static DateTime Pakistan(DateTime value) => Utc(value.AddHours(-5));
    private static DateTime Day(DateOnly value) => Pakistan(value.ToDateTime(TimeOnly.MinValue));

    /// <summary>Everything recorded about the tutor, newest first.</summary>
    public static async Task<List<MonitoringActivity>> TutorActivity(
        this HouseofTutorContext db, int tutorId, CancellationToken ct)
    {
        var list = new List<MonitoringActivity>();
        var userId = await db.Tutors.Where(t => t.TutorId == tutorId).Select(t => t.UserId).FirstOrDefaultAsync(ct);

        await AddRequestsAndClasses(db, tutorId, list, ct);
        await AddAttendance(db, tutorId, list, ct);
        await AddCourses(db, tutorId, list, ct);
        await AddPayments(db, tutorId, list, ct);

        var feedback = await db.Feedbacks.AsNoTracking()
            .Where(f => f.TutorId == tutorId && f.FeedbackBy == "Student" && f.FeedbackDate != null)
            .Select(f => new { f.Rating, f.Comment, f.FeedbackDate, Student = f.Student!.User!.FullName, Course = f.Course!.CourseTitle })
            .ToListAsync(ct);
        list.AddRange(feedback.Select(f => new MonitoringActivity("Feedback", $"Rated {f.Rating ?? 0} of 5 by {f.Student}",
            $"{f.Course}: {f.Comment}", Utc(f.FeedbackDate!.Value), Attention: f.Rating <= 2)));

        var complaints = await (
            from c in db.Complaints.AsNoTracking()
            join u in db.Users.AsNoTracking() on c.ComplainantUserId equals u.UserId
            where c.AccusedUserId == userId
            select new { c.ComplaintId, c.ComplaintReason, c.OtherReason, c.Status, c.CreatedAt, c.WithdrawnAt, u.FullName, u.Role })
            .ToListAsync(ct);
        list.AddRange(complaints.Select(c => new MonitoringActivity("Complaints",
            $"Complaint #{c.ComplaintId} by {c.Role} {c.FullName}",
            $"{c.OtherReason ?? c.ComplaintReason} · {(c.WithdrawnAt != null ? "Withdrawn" : c.Status)}",
            Utc(c.CreatedAt), Attention: c.WithdrawnAt == null)));

        var profile = await db.TutorMonitoringHistories.AsNoTracking()
            .Where(h => h.EntryType == "ProfileChange" && h.Monitoring.TutorId == tutorId)
            .Select(h => new { h.Details, h.CreatedAt }).ToListAsync(ct);
        list.AddRange(profile.Select(p => new MonitoringActivity("Profile", "Profile changed", p.Details, Utc(p.CreatedAt))));

        return list.OrderByDescending(a => a.At).ToList();
    }

    private static async Task AddRequestsAndClasses(
        HouseofTutorContext db, int tutorId, List<MonitoringActivity> list, CancellationToken ct)
    {
        var requests = await db.Requests.AsNoTracking().Where(r => r.TutorId == tutorId)
            .Select(r => new
            {
                r.RequestId, r.RequestGroupId, r.ParentRequestId, r.MakeupForRequestId, r.RequestType, r.InitiatedBy,
                r.Status, r.RequestDate, r.ClassDate, r.OriginalClassDate, r.Time,
                Student = r.Student!.User!.FullName, Course = r.Course!.CourseTitle
            }).ToListAsync(ct);

        // The student's notification is the only record of when the tutor answered.
        var answers = (await db.Notifications.AsNoTracking()
                .Where(n => (n.NotificationType == "RequestAccepted" || n.NotificationType == "RequestRejected")
                            && n.RelatedRequestId != null
                            && db.Requests.Any(r => r.RequestId == n.RelatedRequestId && r.TutorId == tutorId))
                .Select(n => new { n.RelatedRequestId, n.CreatedAt }).ToListAsync(ct))
            .GroupBy(n => n.RelatedRequestId!.Value).ToDictionary(g => g.Key, g => g.Min(n => n.CreatedAt));

        // One booking has a row per class; it is one request.
        foreach (var booking in requests
                     .Where(r => r.ParentRequestId == null && r.MakeupForRequestId == null && r.Status != "Queued")
                     .GroupBy(r => r.RequestGroupId is int g ? (true, g) : (false, r.RequestId)))
        {
            var first = booking.OrderBy(r => r.RequestId).First();
            var answered = booking.Where(r => answers.ContainsKey(r.RequestId)).Select(r => answers[r.RequestId])
                .Cast<DateTime?>().Min();
            if (answered == null && first.RequestDate == null) continue;

            var outcome = booking.All(r => r.Status == "Pending") ? "received"
                : booking.All(r => r.Status is "Rejected") ? "rejected"
                : booking.All(r => r.Status is "Expired") ? "expired without an answer"
                : "accepted";
            list.Add(new("Requests", $"Request {outcome}",
                $"{first.Student} · {first.Course}{(outcome == "accepted" ? $" · {booking.Count()} class(es) scheduled" : "")}",
                answered is DateTime at ? Utc(at) : Local(first.RequestDate!.Value),
                Attention: outcome.StartsWith("expired")));
        }

        foreach (var r in requests.Where(r => r.ParentRequestId != null && r.RequestDate != null
                                              && r.RequestType is "Reschedule" or "Preschedule"))
            list.Add(new("Classes", $"{r.RequestType} asked by {(r.InitiatedBy ?? "unknown").ToLowerInvariant()}",
                $"{r.Student} · {r.Course} · {r.OriginalClassDate:dd MMM yyyy} to {r.ClassDate:dd MMM yyyy} {r.Time} · "
                + (r.Status switch
                {
                    "RequestedByTutor" or "RequestedByStudent" or "AwaitingGroup" => "Waiting",
                    "Rejected" => "Rejected",
                    _ => "Accepted"
                }), Local(r.RequestDate!.Value)));

        foreach (var r in requests.Where(r => r.MakeupForRequestId != null && r.ParentRequestId == null && r.RequestDate != null))
            list.Add(new("Classes", "Make-up class scheduled",
                $"{r.Student} · {r.Course} · {r.ClassDate:dd MMM yyyy} {r.Time}", Local(r.RequestDate!.Value)));

        var cancellations = await (
            from c in db.ClassCancellationRequests.AsNoTracking()
            join r in db.Requests on c.RequestId equals r.RequestId
            where r.TutorId == tutorId
            select new { c.RequestId, c.InitiatedByRole, c.Reason, c.Status, c.RequestedAt, c.DecidedAt }).ToListAsync(ct);
        var byId = requests.ToDictionary(r => r.RequestId);
        foreach (var c in cancellations)
        {
            var r = byId[c.RequestId];
            list.Add(new("Classes", $"Cancellation asked by {c.InitiatedByRole.ToLowerInvariant()}: {c.Status.ToLowerInvariant()}",
                $"{r.Student} · {r.Course} · {r.ClassDate:dd MMM yyyy} · {c.Reason}", Utc(c.DecidedAt ?? c.RequestedAt)));
        }

        var explained = cancellations.Where(c => c.Status == "Approved").Select(c => c.RequestId).ToHashSet();
        foreach (var r in requests.Where(r => r.ClassDate != null))
        {
            if (r.Status == "Cancelled" && !explained.Contains(r.RequestId))
                list.Add(new("Classes", "Class cancelled", $"{r.Student} · {r.Course} · {r.Time}",
                    Day(r.ClassDate!.Value), DateOnly: true, Attention: true));
            else if (r.Status == "Complete")
                list.Add(new("Classes", "Class completed", $"{r.Student} · {r.Course} · {r.Time}",
                    Day(r.ClassDate!.Value), DateOnly: true));
        }

        var makeups = await db.MakeupClasses.AsNoTracking()
            .Where(m => m.TutorId == tutorId && m.CreatedDate != null)
            .Select(m => new { m.ClassDate, m.Status, m.CreatedDate, m.StudyGroup.GroupName }).ToListAsync(ct);
        list.AddRange(makeups.Select(m => new MonitoringActivity("Classes", "Group make-up class scheduled",
            $"{m.GroupName} · {m.ClassDate:dd MMM yyyy} · {m.Status}", Pakistan(m.CreatedDate!.Value))));

        var leaves = await db.TutorLeaves.AsNoTracking().Where(l => l.TutorId == tutorId).ToListAsync(ct);
        list.AddRange(leaves.Select(l => new MonitoringActivity("Classes", "Leave added",
            (l.WeekDay != null ? $"Every {l.WeekDay}" : $"{l.StartDate:dd MMM yyyy} to {l.EndDate:dd MMM yyyy}") + $" · {l.Reason}",
            Pakistan(l.CreatedAt))));
    }

    private static async Task AddAttendance(
        HouseofTutorContext db, int tutorId, List<MonitoringActivity> list, CancellationToken ct)
    {
        var individual = await (
            from a in db.IndividualClassAttendances.AsNoTracking()
            join s in db.Students on a.StudentId equals s.StudentId
            join c in db.Courses on a.CourseId equals c.CourseId
            where a.TutorId == tutorId && a.SubmittedDate != null
            select new
            {
                a.ClassDate, a.AttendanceStatus, a.TutorStatus, a.VerificationStatus, a.RejectionReason, a.SubmittedDate,
                Student = s.User!.FullName, c.CourseTitle
            }).ToListAsync(ct);
        list.AddRange(individual.Select(a => new MonitoringActivity("Attendance", "Attendance marked",
            $"{a.Student} · {a.CourseTitle} · class of {a.ClassDate:dd MMM yyyy} · tutor {a.TutorStatus}, student {a.AttendanceStatus}"
            + (a.VerificationStatus == "Rejected" ? $" · rejected by the student: {a.RejectionReason}" : ""),
            Utc(a.SubmittedDate!.Value), Attention: a.VerificationStatus == "Rejected" || a.TutorStatus == "Absent")));

        var groups = await db.GroupClasses.AsNoTracking()
            .Where(c => c.TutorId == tutorId && c.Attendance.Any())
            .Select(c => new
            {
                c.ClassDate, c.TutorStatus, c.CreatedDate, c.StudyGroup.GroupName,
                Submitted = c.Attendance.Max(a => a.SubmittedDate),
                Total = c.Attendance.Count,
                Absent = c.Attendance.Count(a => a.AttendanceStatus == "Absent"),
                Rejected = c.Attendance.Count(a => a.VerificationStatus == "Rejected")
            }).ToListAsync(ct);
        list.AddRange(groups.Where(g => g.Submitted != null || g.CreatedDate != null).Select(g => new MonitoringActivity(
            "Attendance", "Group attendance marked",
            $"{g.GroupName} · class of {g.ClassDate:dd MMM yyyy} · tutor {g.TutorStatus} · {g.Total} student(s), {g.Absent} absent"
            + (g.Rejected > 0 ? $" · rejected by {g.Rejected} student(s)" : ""),
            g.Submitted is DateTime at ? Utc(at) : Local(g.CreatedDate!.Value),
            Attention: g.Rejected > 0 || g.TutorStatus == "Absent")));
    }

    private static async Task AddCourses(
        HouseofTutorContext db, int tutorId, List<MonitoringActivity> list, CancellationToken ct)
    {
        var evidence = await db.TutorCourseEvidences.AsNoTracking()
            .Where(e => e.TutorId == tutorId && e.UploadedDate != null)
            .Select(e => new { e.EvidenceType, e.UploadedDate, e.VerificationStatus, Course = e.TutorCourse.Course.CourseTitle })
            .ToListAsync(ct);
        list.AddRange(evidence.Select(e => new MonitoringActivity("Courses", "Course document uploaded",
            $"{e.Course} · {e.EvidenceType} · {e.VerificationStatus}", Utc(e.UploadedDate!.Value))));

        var assessments = await (
            from a in db.Assessments.AsNoTracking()
            join c in db.Courses on a.CourseId equals c.CourseId
            where a.TutorId == tutorId
            select new { a.AssessmentType, a.Title, a.Status, a.CreatedAt, c.CourseTitle }).ToListAsync(ct);
        list.AddRange(assessments.Select(a => new MonitoringActivity("Courses", $"{a.AssessmentType} created",
            $"{a.Title} · {a.CourseTitle} · {a.Status}", Utc(a.CreatedAt))));

        var replacements = await (
            from r in db.TutorReplacementRequests.AsNoTracking()
            join s in db.Students on r.StudentId equals s.StudentId
            join c in db.Courses on r.CourseId equals c.CourseId
            where r.CurrentTutorId == tutorId
            select new { r.Reason, r.Status, r.RequestDate, Student = s.User!.FullName, c.CourseTitle }).ToListAsync(ct);
        list.AddRange(replacements.Select(r => new MonitoringActivity("Courses", "Student asked for another tutor",
            $"{r.Student} · {r.CourseTitle} · {r.Reason} · {r.Status}", Utc(r.RequestDate), Attention: true)));

        var left = await (
            from l in db.CourseLeaveSettlements.AsNoTracking()
            join s in db.Students on l.StudentId equals s.StudentId
            join c in db.Courses on l.CourseId equals c.CourseId
            where l.TutorId == tutorId
            select new { l.InitiatedByRole, l.CompletedClassCount, l.CreatedDate, Student = s.User!.FullName, c.CourseTitle }).ToListAsync(ct);
        list.AddRange(left.Select(l => new MonitoringActivity("Courses", $"Course left by the {l.InitiatedByRole.ToLowerInvariant()}",
            $"{l.Student} · {l.CourseTitle} · {l.CompletedClassCount} class(es) held", Utc(l.CreatedDate),
            Attention: l.InitiatedByRole == "Tutor")));
    }

    private static async Task AddPayments(
        HouseofTutorContext db, int tutorId, List<MonitoringActivity> list, CancellationToken ct)
    {
        var payments = await db.Payments.AsNoTracking()
            .Where(p => p.Fee != null && p.Fee.TutorId == tutorId)
            .Select(p => new
            {
                p.Amount, p.PaymentDate, p.PaymentStatus, p.ReviewedAt, p.ReviewedByTutorId, p.RejectionReason,
                Student = p.Fee!.Student.User!.FullName, Course = p.Fee.Course.CourseTitle
            }).ToListAsync(ct);
        foreach (var p in payments)
        {
            var about = $"Rs {p.Amount ?? 0:N0} · {p.Student} · {p.Course}";
            if (p.PaymentDate != null)
                list.Add(new("Payments", "Payment submitted to the tutor", about, Local(p.PaymentDate.Value)));
            if (p.ReviewedAt != null)
                list.Add(new("Payments", $"Payment {p.PaymentStatus.ToLowerInvariant()} by {(p.ReviewedByTutorId != null ? "the tutor" : "an Admin")}",
                    about + (string.IsNullOrWhiteSpace(p.RejectionReason) ? "" : $" · {p.RejectionReason}"),
                    Utc(p.ReviewedAt.Value), Attention: p.PaymentStatus == "Rejected"));
        }
    }

    /// <summary>
    /// Adds the unsaved profile changes to the tutor's open monitoring case, if there is one.
    /// Call just before saving; the caller saves.
    /// </summary>
    public static async Task RecordProfileChange(this HouseofTutorContext db, Tutor tutor)
    {
        db.ChangeTracker.DetectChanges();
        var changes = new List<string>();

        void Compare(object? entity, string property, string label, bool showValues = true)
        {
            if (entity == null) return;
            var entry = db.Entry(entity).Property(property);
            string before = $"{entry.OriginalValue}", after = $"{entry.CurrentValue}";
            if (before == after) return;
            changes.Add(showValues
                ? $"{label}: {(before == "" ? "empty" : before)} to {(after == "" ? "empty" : after)}"
                : $"{label} changed");
        }

        Compare(tutor.User, nameof(User.FullName), "Name");
        Compare(tutor.User, nameof(User.Phone), "Phone number", showValues: false);
        Compare(tutor.User, nameof(User.Cnic), "CNIC", showValues: false);
        Compare(tutor, nameof(Tutor.Qualification), "Qualification");
        Compare(tutor, nameof(Tutor.Experience), "Experience");
        Compare(tutor, nameof(Tutor.Radius), "Radius (KM)");
        Compare(tutor, nameof(Tutor.TeachOutsideRadius), "Teaches outside radius");
        Compare(tutor, nameof(Tutor.MaximumExtendedRadius), "Extended radius (KM)");
        Compare(tutor, nameof(Tutor.Location), "Location");
        if (changes.Count == 0 || tutor.UserId is not int userId) return;

        try
        {
            var caseId = await db.TutorMonitorings
                .Where(m => m.TutorId == tutor.TutorId && m.Status != "Cleared")
                .Select(m => (int?)m.MonitoringId).FirstOrDefaultAsync();
            if (caseId == null) return;

            var details = string.Join("; ", changes);
            db.TutorMonitoringHistories.Add(new TutorMonitoringHistory
            {
                MonitoringId = caseId.Value,
                EntryType = "ProfileChange",
                Details = details.Length > 2000 ? details[..2000] : details,
                ChangedByUserId = userId,
                CreatedAt = DateTime.UtcNow
            });
        }
        // TutorMonitoring.sql has not been run on this database: profile editing must still work.
        catch (SqlException ex) when (ex.Number == 208) { }
    }
}
