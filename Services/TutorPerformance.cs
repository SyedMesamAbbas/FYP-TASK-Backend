using System.Data;
using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>A booked class of a tutor, whatever its type. A group session has several students.</summary>
public sealed record BookedSession(int TutorId, DateOnly ClassDate, TimeOnly Start, TimeOnly End, string Kind,
    int CourseId, List<int> StudentIds);

/// <summary>One student's attendance of one class, of any of the three attendance tables.</summary>
public sealed record AttendedClass(string Kind, int AttendanceId, int TutorId, int StudentId, DateOnly ClassDate,
    TimeOnly Start, TimeOnly End, string TutorStatus, string StudentStatus, string Verification, decimal Full,
    bool Chargeable, DateTime? VerifiedDate);

/// <summary>
/// The one place for punctuality, absence, late-class fees and tutor warnings. Normal, make-up,
/// one-to-one and group classes all come through here; a session is identified by the tutor,
/// date and start time, because a tutor cannot hold two classes at once.
/// </summary>
public static class TutorPerformance
{
    public const string Reported = "Reported", Disputed = "Disputed", Verified = "Verified", Dismissed = "Dismissed";
    public const string Absent = "Absent", Late = "Late", LeftEarly = "LeftEarly";
    public const string Full = "Full", Adjustment = "Adjustment";

    /// <summary>Minutes before the start from which the tutor can mark arrival.</summary>
    public const int ArriveEarlyMinutes = 15;

    public static async Task<TutorPerformanceSetting> PerformanceSettings(this HouseofTutorContext db,
        CancellationToken ct = default) =>
        await db.TutorPerformanceSettings.FirstOrDefaultAsync(ct)
        ?? throw new InvalidOperationException("Run TutorPerformance.sql before starting the API.");

    public static int Minutes(TimeOnly start, TimeOnly end) => (int)(end - start).TotalMinutes;

    public static DateTime At(DateOnly date, TimeOnly time) => date.ToDateTime(time);

    // ------------------------------------------------------------ Booked sessions

    /// <summary>Classes the tutor has booked between two dates, without cancelled, moved or leave classes.</summary>
    public static async Task<List<BookedSession>> BookedSessions(this HouseofTutorContext db, int tutorId,
        DateOnly from, DateOnly to)
    {
        var requests = await db.Requests.AsNoTracking()
            .Where(r => r.TutorId == tutorId && r.StudentId != null && r.CourseId != null
                        && r.ClassDate >= from && r.ClassDate <= to
                        && (r.Status == "Accepted" || r.Status == "Complete"))
            .ToListAsync();
        var ids = requests.Select(r => (int?)r.RequestId).ToList();
        var children = await db.Requests.AsNoTracking().Where(r => ids.Contains(r.ParentRequestId)).ToListAsync();
        var replaced = EnrolmentFees.ReplacedClassIds(requests.Concat(children).DistinctBy(r => r.RequestId).ToList());

        var rows = new List<(DateOnly Date, TimeOnly Start, TimeOnly End, string Kind, int CourseId, int StudentId)>();
        foreach (var r in requests.Where(r => !replaced.Contains(r.RequestId)))
            if (Scheduling.TryRange(r.Time, out var start, out var end))
                rows.Add((r.ClassDate!.Value, start, end, r.StudyGroupId != null ? "group" : "individual",
                    r.CourseId!.Value, r.StudentId!.Value));

        var groupIds = requests.Where(r => r.StudyGroupId != null).Select(r => r.StudyGroupId!.Value).Distinct().ToList();
        var members = await db.StudyGroupMembers.AsNoTracking()
            .Where(m => groupIds.Contains(m.StudyGroupId) && m.Status == "Active")
            .Select(m => new { m.StudyGroupId, m.StudentId }).ToListAsync();
        foreach (var r in requests.Where(r => r.StudyGroupId != null && !replaced.Contains(r.RequestId)))
            if (Scheduling.TryRange(r.Time, out var start, out var end))
                rows.AddRange(members.Where(m => m.StudyGroupId == r.StudyGroupId)
                    .Select(m => (r.ClassDate!.Value, start, end, "group", r.CourseId!.Value, m.StudentId)));

        var makeups = await db.MakeupClasses.AsNoTracking().Include(m => m.Students)
            .Where(m => m.TutorId == tutorId && m.Status != "Cancelled" && m.ClassDate >= from && m.ClassDate <= to)
            .ToListAsync();
        foreach (var m in makeups)
            rows.AddRange(m.Students.Where(s => s.InvitationStatus != "Rejected")
                .Select(s => (m.ClassDate, m.StartTime, m.EndTime, "makeup", m.CourseId, s.StudentId)));

        var leave = await db.LeaveCalendarOf(tutorId);
        return rows.Where(r => !leave.IsOff(r.Date, r.Start, r.End))
            .GroupBy(r => (r.Date, r.Start))
            .Select(g => new BookedSession(tutorId, g.Key.Date, g.Key.Start, g.First().End,
                g.Any(r => r.Kind == "makeup") ? "makeup" : g.Any(r => r.Kind == "group") ? "group" : "individual",
                g.First().CourseId, g.Select(r => r.StudentId).Distinct().ToList()))
            .OrderBy(s => s.ClassDate).ThenBy(s => s.Start)
            .ToList();
    }

    // ------------------------------------------------------------ Notifications

    /// <summary>Adds (does not save) an in-app notification, once per user and key.</summary>
    public static async Task AddNotice(this HouseofTutorContext db, int? userId, string type, string title,
        string message, string key, string? route = null, int? actionId = null)
    {
        if (userId is not int id || id <= 0) return;
        var dedupe = $"{key}:{id}";
        if (db.Notifications.Local.Any(n => n.UserId == id && n.DedupeKey == dedupe)
            || await db.Notifications.AnyAsync(n => n.UserId == id && n.DedupeKey == dedupe)) return;
        db.Notifications.Add(new Notification
        {
            UserId = id,
            NotificationType = type,
            Title = title,
            Message = message.Length > 500 ? message[..497] + "..." : message,
            IsRead = false,
            CreatedAt = DateTime.UtcNow,
            DedupeKey = dedupe,
            ActionRoute = route,
            ActionId = actionId
        });
    }

    public static Task<int?> TutorUserId(this HouseofTutorContext db, int tutorId) =>
        db.Tutors.Where(t => t.TutorId == tutorId).Select(t => t.UserId).FirstOrDefaultAsync();

    public static Task<int?> StudentUserId(this HouseofTutorContext db, int studentId) =>
        db.Students.Where(s => s.StudentId == studentId).Select(s => s.UserId).FirstOrDefaultAsync();

    public static async Task<bool> ParentPays(this HouseofTutorContext db, int studentId) =>
        await db.Students.AnyAsync(s => s.StudentId == studentId && s.FeeResponsibility == "ByParent");

    // ------------------------------------------------------------ Attendance rows

    /// <summary>Attendance rows of one-to-one classes, with the full price of each.</summary>
    public static async Task<List<AttendedClass>> IndividualClasses(this HouseofTutorContext db,
        IReadOnlyCollection<int> requestIds)
    {
        var rows = await (from a in db.IndividualClassAttendances
                          join r in db.Requests on a.RequestId equals r.RequestId
                          join t in db.Tutors on a.TutorId equals t.TutorId
                          where requestIds.Contains(a.RequestId)
                          select new { a, r.RequestGroupId, r.MakeupForRequestId, t.TeachingMode }).ToListAsync();
        var result = new List<AttendedClass>();
        var rates = new Dictionary<(int?, int, int, int), decimal>();
        foreach (var x in rows)
        {
            var key = (x.RequestGroupId, x.a.TutorId, x.a.StudentId, x.a.CourseId);
            if (!rates.TryGetValue(key, out var rate))
                rates[key] = rate = (await db.CourseRate(x.RequestGroupId, x.a.TutorId, x.a.StudentId, x.a.CourseId))?.Charged ?? 0;
            var verification = AttendanceRules.NormalizeVerification(x.a.VerificationStatus);
            result.Add(new AttendedClass("individual", x.a.IndividualAttendanceId, x.a.TutorId, x.a.StudentId,
                x.a.ClassDate, x.a.StartTime, x.a.EndTime, x.a.TutorStatus, x.a.AttendanceStatus, verification,
                EarningsCalculator.Money(rate * Minutes(x.a.StartTime, x.a.EndTime) / 60m),
                AttendanceRules.Chargeable(x.a.TutorStatus, x.a.AttendanceStatus, verification, x.TeachingMode,
                    x.MakeupForRequestId != null), x.a.VerifiedDate));
        }
        return result;
    }

    /// <summary>Attendance rows of a study group's classes and make-ups, with each student's share.</summary>
    public static async Task<List<AttendedClass>> GroupClassRows(this HouseofTutorContext db, int studyGroupId)
    {
        var classes = await db.GroupClasses.Include(c => c.Attendance)
            .Where(c => c.StudyGroupId == studyGroupId && c.Status == "Completed").ToListAsync();
        var makeups = await db.MakeupClasses.Include(m => m.Students)
            .Where(m => m.StudyGroupId == studyGroupId && m.Status == "Completed").ToListAsync();
        var result = new List<AttendedClass>();

        foreach (var c in classes)
            Add("group", c.TutorId, c.ClassDate, c.StartTime, c.EndTime, c.TutorStatus,
                c.ChargedIndividually ? null : c.SessionPrice,
                c.Attendance.Select(a => (a.AttendanceId, a.StudentId, (string?)a.AttendanceStatus,
                    a.VerificationStatus, a.GroupFeeId, a.VerifiedDate)));
        foreach (var m in makeups)
            Add("makeup", m.TutorId, m.ClassDate, m.StartTime, m.EndTime, m.TutorStatus, m.SessionPrice,
                m.Students.Where(s => s.AttendanceStatus != null)
                    .Select(s => (s.MakeupStudentId, s.StudentId, s.AttendanceStatus,
                        (string?)(s.VerificationStatus ?? "Accepted"), s.GroupFeeId, s.VerifiedDate)));
        return result;

        void Add(string kind, int tutorId, DateOnly date, TimeOnly start, TimeOnly end, string tutorStatus,
            decimal? price,
            IEnumerable<(int Id, int StudentId, string? Status, string? Verification, int? FeeId, DateTime? At)> rows)
        {
            var all = rows.ToList();
            var sharing = all.Where(r => AttendanceRules.Attended(r.Status) && r.FeeId != GroupBilling.JoinedLater)
                .OrderBy(r => r.StudentId).ToList();
            var parts = price == null || sharing.Count == 0
                ? new List<decimal>()
                : EarningsCalculator.Split(price.Value, sharing.Select(_ => 1).ToList());
            foreach (var r in all)
            {
                var index = sharing.FindIndex(s => s.Id == r.Id);
                var verification = AttendanceRules.NormalizeVerification(r.Verification);
                result.Add(new AttendedClass(kind, r.Id, tutorId, r.StudentId, date, start, end, tutorStatus,
                    r.Status ?? "Absent", verification, index < 0 || parts.Count == 0 ? 0 : parts[index],
                    index >= 0 && parts.Count > 0 && tutorStatus != "Absent" && verification == "Accepted"
                    && r.FeeId != GroupBilling.Waived, r.At));
            }
        }
    }

    // ------------------------------------------------------------ Incidents and fee choices

    /// <summary>
    /// Brings incidents and late-class fee choices in line with the attendance. Safe to repeat.
    /// Called before a fee is worked out, so every way of accepting attendance comes through here.
    /// <paramref name="answer"/> is only given when a student answers about their own row.
    /// </summary>
    public static async Task SyncClasses(this HouseofTutorContext db, IReadOnlyCollection<AttendedClass> rows,
        (string Kind, int AttendanceId, bool Satisfied)? answer = null)
    {
        if (rows.Count == 0) return;
        var settings = await db.PerformanceSettings();

        foreach (var session in rows.GroupBy(r => (r.TutorId, r.ClassDate, r.Start)))
        {
            var first = session.First();
            if (first.ClassDate < settings.StartedOn) continue;
            var incidents = await db.TutorIncidents
                .Where(i => i.TutorId == first.TutorId && i.ClassDate == first.ClassDate && i.StartTime == first.Start)
                .ToListAsync();

            // The tutor's absence on an accepted record is a verified absence, unless on leave.
            if (session.Any(r => r.TutorStatus == "Absent" && r.Verification == "Accepted")
                && incidents.All(i => i.IncidentType != Absent)
                && !(await db.LeaveCalendarOf(first.TutorId)).IsOff(first.ClassDate, first.Start, first.End))
            {
                var absence = new TutorIncident
                {
                    TutorId = first.TutorId, ClassDate = first.ClassDate, StartTime = first.Start, EndTime = first.End,
                    ClassKind = first.Kind, IncidentType = Absent, Minutes = Minutes(first.Start, first.End),
                    Status = Verified, CreatedAt = DateTime.UtcNow, VerifiedAt = DateTime.UtcNow
                };
                db.TutorIncidents.Add(absence);
                incidents.Add(absence);
                await db.NotifyIncident(absence);
            }

            // The tutor's own record also confirms a student's no-show report.
            if (session.Any(r => r.TutorStatus == "Absent" && r.Verification == "Accepted"))
                foreach (var report in incidents.Where(i => i.IncidentType == Absent && i.Status is Reported or Disputed))
                {
                    (report.Status, report.VerifiedAt) = (Verified, DateTime.UtcNow);
                    await db.NotifyIncident(report);
                }

            // A tap is confirmed once a student accepts and nobody's rejection is still open.
            if (session.Any(r => r.Verification == "Accepted" && r.TutorStatus != "Absent")
                && session.All(r => r.Verification != "Rejected"))
                foreach (var tap in incidents.Where(i => i.ReportedByUserId == null && i.Status == Reported))
                {
                    (tap.Status, tap.VerifiedAt) = (Verified, DateTime.UtcNow);
                    await db.NotifyIncident(tap);
                }

            var missing = Missing(incidents);
            var unresolved = Unresolved(incidents);
            // A student who accepted the class before anyone reported a delay keeps what was accepted.
            var reportedAt = incidents.Where(i => i.IncidentType != Absent && i.ReportedByUserId != null)
                .Select(i => (DateTime?)i.CreatedAt).Min();
            var tapped = incidents.Any(i => i.IncidentType != Absent && i.ReportedByUserId == null && i.Status != Dismissed);
            foreach (var row in session)
            {
                if (!tapped && row.VerifiedDate < reportedAt) continue;
                await db.SyncChoice(row, missing, unresolved,
                    answer is { } a && a.Kind == row.Kind && a.AttendanceId == row.AttendanceId ? a.Satisfied : null,
                    settings);
            }
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Minutes of a session not taught: confirmed lateness and leaving early.</summary>
    public static int Missing(IEnumerable<TutorIncident> session) =>
        session.Where(i => i.IncidentType != Absent
                           && (i.Status == Verified || (i.ReportedByUserId == null && i.Status == Reported)))
            .Sum(i => i.Minutes);

    /// <summary>A report or dispute about the length of the class is still open.</summary>
    public static bool Unresolved(IEnumerable<TutorIncident> session) =>
        session.Any(i => i.IncidentType != Absent
                         && (i.Status == Disputed || (i.ReportedByUserId != null && i.Status == Reported)));

    public static Task<List<TutorIncident>> SessionIncidents(this HouseofTutorContext db, int tutorId, DateOnly date,
        TimeOnly start) =>
        db.TutorIncidents.AsNoTracking()
            .Where(i => i.TutorId == tutorId && i.ClassDate == date && i.StartTime == start).ToListAsync();

    private static async Task SyncChoice(this HouseofTutorContext db, AttendedClass row, int missing,
        bool unresolved, bool? satisfied, TutorPerformanceSetting settings)
    {
        var choice = await db.ClassFeeChoices.FirstOrDefaultAsync(c =>
            c.ClassKind == row.Kind && c.AttendanceId == row.AttendanceId);
        if (!row.Chargeable || row.Full <= 0 || (missing <= 0 && !unresolved))
        {
            if (choice != null) db.ClassFeeChoices.Remove(choice);
            return;
        }

        var scheduled = Minutes(row.Start, row.End);
        var taught = Math.Max(0, scheduled - Math.Min(missing, scheduled));
        if (choice == null)
        {
            choice = new ClassFeeChoice
            {
                ClassKind = row.Kind, AttendanceId = row.AttendanceId, StudentId = row.StudentId,
                TutorId = row.TutorId, ClassDate = row.ClassDate, StartTime = row.Start,
                Satisfied = satisfied, CreatedAt = DateTime.UtcNow
            };
            db.ClassFeeChoices.Add(choice);
        }
        choice.Satisfied ??= satisfied;
        choice.ScheduledMinutes = scheduled;
        choice.TaughtMinutes = taught;
        choice.FullAmount = row.Full;
        choice.AdjustedAmount = EarningsCalculator.Money(row.Full * taught / scheduled);

        if (choice.Choice != null) return;
        if (unresolved)
        {
            choice.DueBy = null;
            return;
        }
        // Only a student who was satisfied is offered Full Pay; otherwise the adjustment applies.
        if (choice.Satisfied != true)
        {
            (choice.Choice, choice.SettledBy, choice.ChosenAt, choice.DueBy) =
                (Adjustment, "Auto", DateTime.UtcNow, null);
            return;
        }
        if (choice.DueBy != null) return;
        choice.DueBy = DateTime.UtcNow.AddDays(settings.ResponseDays);
        await db.NotifyPendingChoice(choice);
    }

    private static async Task NotifyPendingChoice(this HouseofTutorContext db, ClassFeeChoice c)
    {
        var text = $"Your tutor taught {c.TaughtMinutes} of {c.ScheduledMinutes} minutes on {c.ClassDate:dd MMM yyyy}. "
                   + $"Choose Full Pay (Rs {c.FullAmount:N0}) or Fee Adjustment (Rs {c.AdjustedAmount:N0}) "
                   + "before the deadline, otherwise the adjusted fee applies.";
        var key = $"feechoice:pending:{c.ClassKind}:{c.AttendanceId}";
        if (await db.ParentPays(c.StudentId))
            foreach (var parent in await db.ParentUserIds(c.StudentId))
                await db.AddNotice(parent, "FeeChoice", "Choose the fee of a late class", text, key,
                    "ParentChildFee", c.StudentId);
        else
            await db.AddNotice(await db.StudentUserId(c.StudentId), "FeeChoice", "Choose the fee of a late class",
                text, key, "StudentFee");
    }

    private static async Task NotifyIncident(this HouseofTutorContext db, TutorIncident i)
    {
        var (title, text) = i.IncidentType switch
        {
            Absent => ("Absence recorded", $"You were recorded absent for the class on {i.ClassDate:dd MMM yyyy}."),
            LeftEarly => ("Early departure recorded", $"You ended the class on {i.ClassDate:dd MMM yyyy} {i.Minutes} minutes early."),
            _ => ("Late arrival recorded", $"You arrived {i.Minutes} minutes late for the class on {i.ClassDate:dd MMM yyyy}.")
        };
        await db.AddNotice(await db.TutorUserId(i.TutorId), "TutorWarning", title, text,
            $"incident:{i.TutorId}:{i.ClassDate:yyyyMMdd}:{i.StartTime:HHmm}:{i.IncidentType}", "TutorRecord");
    }

    // ------------------------------------------------------------ Effect on fees

    /// <summary>One-to-one classes still waiting for a fee choice: not charged yet.</summary>
    public static async Task<List<int>> HeldClassIds(this HouseofTutorContext db, IReadOnlyCollection<int> requestIds,
        CancellationToken ct = default) =>
        await (from c in db.ClassFeeChoices
               join a in db.IndividualClassAttendances on c.AttendanceId equals a.IndividualAttendanceId
               where c.ClassKind == "individual" && c.Choice == null && requestIds.Contains(a.RequestId)
               select a.RequestId).ToListAsync(ct);

    /// <summary>The part of the price charged for one-to-one classes that were adjusted (others are 1).</summary>
    public static async Task<Dictionary<int, decimal>> ClassFactors(this HouseofTutorContext db,
        IReadOnlyCollection<int> requestIds, CancellationToken ct = default)
    {
        var rows = await (from c in db.ClassFeeChoices
                          join a in db.IndividualClassAttendances on c.AttendanceId equals a.IndividualAttendanceId
                          where c.ClassKind == "individual" && c.Choice == Adjustment && requestIds.Contains(a.RequestId)
                          select new { a.RequestId, c.TaughtMinutes, c.ScheduledMinutes }).ToListAsync(ct);
        return rows.ToDictionary(r => r.RequestId, r => (decimal)r.TaughtMinutes / r.ScheduledMinutes);
    }

    /// <summary>A course or group is being closed: undecided fees take the adjustment now.</summary>
    public static async Task SettleChoices(this HouseofTutorContext db, IReadOnlyCollection<ClassFeeChoice> choices)
    {
        foreach (var c in choices.Where(c => c.Choice == null))
            (c.Choice, c.SettledBy, c.ChosenAt) = (Adjustment, "Auto", DateTime.UtcNow);
        await db.SaveChangesAsync();
    }

    /// <summary>Works out again every fee touched by one session, after its incidents changed.</summary>
    public static async Task RecalculateSession(this HouseofTutorContext db, int tutorId, DateOnly date,
        TimeOnly start, bool includeFinalized = false)
    {
        var requestIds = await db.IndividualClassAttendances
            .Where(a => a.TutorId == tutorId && a.ClassDate == date && a.StartTime == start)
            .Select(a => a.RequestId).ToListAsync();
        foreach (var requestId in requestIds)
            await db.RecalculateEnrolment(requestId, includeFinalized);

        var groups = await db.GroupClasses.Where(c => c.TutorId == tutorId && c.ClassDate == date && c.StartTime == start)
            .Select(c => c.StudyGroupId)
            .Union(db.MakeupClasses.Where(m => m.TutorId == tutorId && m.ClassDate == date && m.StartTime == start)
                .Select(m => m.StudyGroupId)).ToListAsync();
        foreach (var groupId in groups)
            await db.RecalculateGroup(groupId, includeFinalized);
    }

    // ------------------------------------------------------------ A verified no-show

    /// <summary>
    /// Records the tutor as absent in the normal attendance tables, so the class is free and the
    /// existing make-up rules apply. Call inside a transaction.
    /// </summary>
    public static async Task RecordNoShow(this HouseofTutorContext db, TutorIncident incident)
    {
        var now = DateTime.UtcNow;
        var (tutorId, date, start, end) = (incident.TutorId, incident.ClassDate, incident.StartTime, incident.EndTime);

        var makeup = await db.MakeupClasses.Include(m => m.Students).FirstOrDefaultAsync(m =>
            m.TutorId == tutorId && m.ClassDate == date && m.StartTime == start && m.Status != "Cancelled");
        if (makeup != null)
        {
            makeup.TutorStatus = "Absent";
            makeup.Status = "Completed";
            foreach (var s in makeup.Students.Where(s => s.InvitationStatus != "Rejected"))
            {
                s.AttendanceStatus ??= "Present";
                (s.VerificationStatus, s.VerifiedDate, s.SubmittedDate) = ("Accepted", now, s.SubmittedDate ?? now);
            }
            await db.SetRoomBookingStatus(makeup, "Completed");
            await db.SaveChangesAsync();
            await db.RecalculateGroup(makeup.StudyGroupId, includeFinalized: true);
            return;
        }

        var booked = (await db.Requests.Where(r => r.TutorId == tutorId && r.ClassDate == date
                && r.StudentId != null && r.CourseId != null && (r.Status == "Accepted" || r.Status == "Complete"))
                .ToListAsync())
            .Where(r => Scheduling.TryRange(r.Time, out var from, out _) && from == start).ToList();

        var grouped = booked.FirstOrDefault(r => r.StudyGroupId != null);
        if (grouped != null)
        {
            var groupId = grouped.StudyGroupId!.Value;
            var cls = await db.GroupClasses.Include(c => c.Attendance).FirstOrDefaultAsync(c =>
                c.StudyGroupId == groupId && c.ClassDate == date && c.StartTime == start && c.Status == "Completed");
            if (cls == null)
            {
                cls = new GroupClass
                {
                    StudyGroupId = groupId, TutorId = tutorId, CourseId = grouped.CourseId!.Value,
                    ClassDate = date, StartTime = start, EndTime = end, Status = "Completed",
                    SessionPrice = await db.SessionPrice(groupId, tutorId, grouped.CourseId!.Value, start, end),
                    CreatedDate = DateTime.Now
                };
                foreach (var studentId in await db.StudyGroupMembers
                             .Where(m => m.StudyGroupId == groupId && m.Status == "Active")
                             .Select(m => m.StudentId).ToListAsync())
                    cls.Attendance.Add(new GroupClassAttendance
                    {
                        StudentId = studentId, AttendanceStatus = "Present",
                        MarkedByTutorId = tutorId, MarkedDate = DateTime.Now
                    });
                db.GroupClasses.Add(cls);
            }
            cls.TutorStatus = "Absent";
            foreach (var a in cls.Attendance)
                (a.VerificationStatus, a.VerifiedDate, a.SubmittedDate) = ("Accepted", now, a.SubmittedDate ?? now);
            await db.SaveChangesAsync();
            await db.RecalculateGroup(groupId, includeFinalized: true);
            return;
        }

        foreach (var r in booked)
        {
            var record = await db.IndividualClassAttendances.FirstOrDefaultAsync(a => a.RequestId == r.RequestId);
            if (record == null)
            {
                record = new IndividualClassAttendance
                {
                    RequestId = r.RequestId, TutorId = tutorId, CourseId = r.CourseId!.Value,
                    StudentId = r.StudentId!.Value, ClassDate = date, StartTime = start, EndTime = end,
                    AttendanceStatus = "Present", MarkedByTutorId = tutorId, SubmittedDate = now
                };
                db.IndividualClassAttendances.Add(record);
            }
            record.TutorStatus = "Absent";
            (record.VerificationStatus, record.VerifiedDate, record.UpdatedDate) = ("Accepted", now, now);
            record.RejectionReason = null;
            r.Status = "Complete";
            await db.SaveChangesAsync();
            await db.RecalculateEnrolment(r.RequestId, includeFinalized: true);
        }
    }

    /// <summary>True when an absence of this session is verified, so it cannot be marked Present.</summary>
    public static Task<bool> VerifiedAbsence(this HouseofTutorContext db, int tutorId, DateOnly date, TimeOnly start) =>
        db.TutorIncidents.AnyAsync(i => i.TutorId == tutorId && i.ClassDate == date && i.StartTime == start
                                        && i.IncidentType == Absent && i.Status == Verified);

    /// <summary>Verifies a student's report and applies it. Call inside a transaction.</summary>
    public static async Task VerifyIncident(this HouseofTutorContext db, TutorIncident incident)
    {
        (incident.Status, incident.VerifiedAt) = (Verified, DateTime.UtcNow);
        await db.SaveChangesAsync();
        await db.NotifyIncident(incident);
        if (incident.IncidentType == Absent)
            await db.RecordNoShow(incident);
        else
            await db.RecalculateSession(incident.TutorId, incident.ClassDate, incident.StartTime, includeFinalized: true);
        await db.SaveChangesAsync();
    }

    // ------------------------------------------------------------ Warnings and escalation

    /// <summary>What a tutor did inside the rolling window, punctuality and teaching kept apart.</summary>
    public sealed record Evidence(List<TutorIncident> Absences, List<TutorIncident> Lates,
        List<int> Ratings, int UpheldComplaints);

    public static async Task<Evidence> TutorEvidence(this HouseofTutorContext db, int tutorId,
        TutorPerformanceSetting settings, DateTime? after = null)
    {
        var from = PakistanTime.Today().AddDays(-settings.WindowDays);
        if (from < settings.StartedOn) from = settings.StartedOn;
        var since = from.ToDateTime(TimeOnly.MinValue);
        if (after > since) since = after.Value;

        var incidents = await db.TutorIncidents.AsNoTracking()
            .Where(i => i.TutorId == tutorId && i.Status == Verified && i.ClassDate >= from).ToListAsync();
        var ratings = await db.TopicFeedbacks.AsNoTracking()
            .Where(f => f.TutorId == tutorId && f.FeedbackBy == "Student" && f.FeedbackDate >= since)
            .Select(f => f.Rating).ToListAsync();
        var userId = await db.TutorUserId(tutorId);
        var complaints = await db.Complaints.CountAsync(c => c.AccusedUserId == userId && c.Status == "Resolved"
            && c.IsUpheld && c.WithdrawnAt == null && c.ResolvedAt >= since);

        return new Evidence(incidents.Where(i => i.IncidentType == Absent).ToList(),
            incidents.Where(i => i.IncidentType != Absent).ToList(), ratings, complaints);
    }

    /// <summary>Gives the warnings the tutor has earned. Each incident is warned about once.</summary>
    public static async Task EvaluateTutor(this HouseofTutorContext db, int tutorId, CancellationToken ct = default)
    {
        var s = await db.PerformanceSettings(ct);
        var evidence = await db.TutorEvidence(tutorId, s);
        var warnings = await db.TutorWarnings.Where(w => w.TutorId == tutorId).ToListAsync(ct);

        // Attendance and punctuality: the stage follows the number of incidents in the window.
        await Staged("Attendance", evidence.Absences, evidence.Absences.Count switch
        {
            var n when n >= s.AbsenceReview => 4,
            var n when n >= s.AbsenceOfficial => 3,
            var n when n >= s.AbsenceWarning => 2,
            _ => 0
        }, "verified absences");
        await Staged("Punctuality", evidence.Lates, evidence.Lates.Count switch
        {
            var n when n >= s.LateOfficial => 3,
            var n when n >= s.LateWarning => 2,
            _ => 0
        }, "late arrivals or early departures");

        // Teaching quality: after a warning, only newer feedback counts.
        var last = warnings.Where(w => w.Category == "Teaching").OrderByDescending(w => w.WarningId).FirstOrDefault();
        var today = PakistanTime.Today();
        if (last == null || last.MonitoringUntil < today)
        {
            var fresh = last == null ? evidence : await db.TutorEvidence(tutorId, s, last.CreatedAt);
            var average = fresh.Ratings.Count == 0 ? 0 : (decimal)fresh.Ratings.Average();
            var poor = fresh.Ratings.Count >= s.MinFeedback && average < s.MinRating;
            if (poor || fresh.UpheldComplaints >= s.MinComplaints)
            {
                var reason = poor
                    ? $"Average topic rating {average:0.0} from {fresh.Ratings.Count} ratings."
                    : $"{fresh.UpheldComplaints} upheld complaints.";
                await db.Warn(tutorId, "Teaching", last == null ? 2 : 3, reason, $"T:{today:yyyyMMdd}", s, ct);
            }
        }

        // Read again, so a warning given just now counts against the older one.
        warnings = await db.TutorWarnings.Where(w => w.TutorId == tutorId).ToListAsync(ct);
        foreach (var w in warnings.Where(w => w.Status == "Open" && w.MonitoringUntil < today))
        {
            var again = warnings.Any(x => x.Category == w.Category && x.WarningId > w.WarningId)
                        || (w.Category == "Attendance" && evidence.Absences.Any(i => i.VerifiedAt > w.CreatedAt))
                        || (w.Category == "Punctuality" && evidence.Lates.Any(i => i.VerifiedAt > w.CreatedAt));
            w.Status = again ? "Escalated" : "Improved";
        }
        await db.SaveChangesAsync(ct);

        async Task Staged(string category, List<TutorIncident> incidents, int stage, string what)
        {
            if (stage == 0) return;
            var latest = incidents.OrderByDescending(i => i.VerifiedAt).ThenByDescending(i => i.IncidentId).First();
            await db.Warn(tutorId, category, stage,
                $"{incidents.Count} {what} in {s.WindowDays} days (latest {latest.ClassDate:dd MMM yyyy}).",
                $"{category[0]}:{latest.IncidentId}", s, ct);
        }
    }

    /// <summary>Saves one warning (once per key); stage 3 and above goes to Tutor Monitoring.</summary>
    public static async Task Warn(this HouseofTutorContext db, int tutorId, string category, int stage,
        string reason, string key, TutorPerformanceSetting settings, CancellationToken ct = default)
    {
        if (await db.TutorWarnings.AnyAsync(w => w.TutorId == tutorId && w.TriggerKey == key, ct)) return;
        var warning = new TutorWarning
        {
            TutorId = tutorId, Category = category, Stage = stage, Reason = reason, TriggerKey = key,
            MonitoringUntil = PakistanTime.Today().AddDays(settings.ImprovementDays), Status = "Open",
            CreatedAt = DateTime.UtcNow
        };
        if (stage >= 3)
            warning.MonitoringId = await db.OpenCase(tutorId, category, stage, reason, warning.MonitoringUntil, ct);
        db.TutorWarnings.Add(warning);

        var title = stage >= 3 ? "Official warning" : "Warning";
        var message = $"{category}: {reason}" + (stage >= 3 ? " The Admin is now monitoring this." : "");
        await db.AddNotice(await db.TutorUserId(tutorId), "TutorWarning", title, message, $"warning:{key}", "TutorRecord");
        if (stage >= 3)
        {
            var name = await db.Tutors.Where(t => t.TutorId == tutorId).Select(t => t.User!.FullName).FirstOrDefaultAsync(ct);
            var advice = stage >= 4 ? " Review whether to restrict new bookings." : "";
            foreach (var admin in await db.Users.Where(u => u.Role == "Admin" && u.AccountStatus == "Active")
                         .Select(u => u.UserId).ToListAsync(ct))
                await db.AddNotice(admin, "TutorWarning", $"Tutor needs review: {name}",
                    $"{category}: {reason}{advice}", $"warning:{tutorId}:{key}", "AdminTutorMonitoring");
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Opens a monitoring case, or adds to the open one. No case blocks an account by itself.</summary>
    private static async Task<int?> OpenCase(this HouseofTutorContext db, int tutorId, string category, int stage,
        string reason, DateOnly until, CancellationToken ct)
    {
        var admin = await db.Users.Where(u => u.Role == "Admin").OrderBy(u => u.UserId)
            .Select(u => (int?)u.UserId).FirstOrDefaultAsync(ct);
        if (admin == null) return null;

        var now = DateTime.UtcNow;
        var priority = stage >= 4 || category == "Safety" ? "High" : "Medium";
        var text = $"Automatic ({category}, stage {stage}): {reason}";
        var open = await db.TutorMonitorings.Include(m => m.History)
            .FirstOrDefaultAsync(m => m.TutorId == tutorId && m.Status != "Cleared", ct);
        if (open == null)
        {
            var today = PakistanTime.Today();
            open = new TutorMonitoring
            {
                TutorId = tutorId, StartedByUserId = admin.Value,
                Reason = category is "Attendance" or "Punctuality" ? "Attendance Issues"
                    : category == "Safety" ? "Harassment / Inappropriate Behavior" : "Other",
                Description = text, Priority = priority, StartDate = today, EndDate = until,
                Status = "Active", CreatedAt = now, UpdatedAt = now
            };
            open.History.Add(new TutorMonitoringHistory
            {
                EntryType = "Started", NewStatus = "Active", Details = text, ChangedByUserId = admin.Value, CreatedAt = now
            });
            db.TutorMonitorings.Add(open);
        }
        else
        {
            if (priority == "High") open.Priority = "High";
            if (open.EndDate != null && open.EndDate < until) open.EndDate = until;
            open.UpdatedAt = now;
            open.History.Add(new TutorMonitoringHistory
            {
                EntryType = "Note", Details = text, ChangedByUserId = admin.Value, CreatedAt = now
            });
        }
        await db.SaveChangesAsync(ct);
        return open.MonitoringId;
    }

    /// <summary>A verified serious complaint goes to the Admin at once, whatever the counts are.</summary>
    public static async Task SeriousComplaint(this HouseofTutorContext db, Complaint complaint)
    {
        var tutorId = await db.Tutors.Where(t => t.UserId == complaint.AccusedUserId)
            .Select(t => (int?)t.TutorId).FirstOrDefaultAsync();
        if (tutorId == null) return;
        await db.Warn(tutorId.Value, "Safety", 4, $"Serious complaint #{complaint.ComplaintId} was upheld.",
            $"S:{complaint.ComplaintId}", await db.PerformanceSettings());
    }

    // ------------------------------------------------------------ Time limits

    /// <summary>Counts unanswered reports, applies overdue fee choices and checks warnings.</summary>
    public static async Task RunPerformanceDeadlines(this HouseofTutorContext db, ILogger logger,
        CancellationToken ct = default)
    {
        var settings = await db.PerformanceSettings(ct);
        var now = DateTime.UtcNow;
        var reportCutoff = now.AddDays(-settings.ResponseDays);

        var unanswered = await db.TutorIncidents
            .Where(i => i.Status == Reported && i.ReportedByUserId != null && i.CreatedAt <= reportCutoff)
            .Select(i => i.IncidentId).ToListAsync(ct);
        foreach (var id in unanswered)
            await Attempt(async () =>
            {
                var incident = await db.TutorIncidents.FirstAsync(i => i.IncidentId == id, ct);
                if (incident.Status == Reported) await db.VerifyIncident(incident);
            });

        var overdue = await db.ClassFeeChoices.Where(c => c.Choice == null && c.DueBy != null && c.DueBy <= now)
            .Select(c => c.ChoiceId).ToListAsync(ct);
        foreach (var id in overdue)
            await Attempt(async () =>
            {
                var choice = await db.ClassFeeChoices.FirstAsync(c => c.ChoiceId == id, ct);
                if (choice.Choice != null) return;
                (choice.Choice, choice.SettledBy, choice.ChosenAt) = (Adjustment, "Auto", now);
                await db.SaveChangesAsync(ct);
                await db.RecalculateSession(choice.TutorId, choice.ClassDate, choice.StartTime);
            });

        var from = PakistanTime.Today().AddDays(-settings.WindowDays);
        var tutors = await db.TutorIncidents.Where(i => i.ClassDate >= from).Select(i => i.TutorId)
            .Union(db.TopicFeedbacks.Where(f => f.ClassDate >= from && f.FeedbackBy == "Student").Select(f => f.TutorId))
            .Union(db.TutorWarnings.Where(w => w.Status == "Open").Select(w => w.TutorId))
            .ToListAsync(ct);
        foreach (var tutorId in tutors)
            await Attempt(() => db.EvaluateTutor(tutorId, ct));

        // Each item is its own transaction, so one failure does not hold back the others.
        async Task Attempt(Func<Task> work)
        {
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await work();
                await transaction.CommitAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "A tutor performance deadline could not be applied.");
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
    }
}

/// <summary>Runs the performance deadlines every hour.</summary>
public sealed class TutorPerformanceService(IServiceScopeFactory scopes, ILogger<TutorPerformanceService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<HouseofTutorContext>();
                await db.RunPerformanceDeadlines(logger, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Tutor performance deadlines could not be run.");
            }
            await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
        }
    }
}
