using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HouseofTutorAPI.Services;

/// <summary>What a visitor types: the CNIC or the certificate number, always with the name and the course.</summary>
public sealed record VerificationInput(string? Cnic, string? CertificateNumber, string? StudentName, int? CourseId);

public sealed record VerifiedAssessment(decimal ObtainedMarks, decimal TotalMarks, decimal Percentage, string Result);

/// <summary>Everything the public may see. Never add ids, CNIC, contact details, fees or other courses here.</summary>
public sealed record VerificationResult(string Result, string Title, string Message)
{
    public string? StudentName { get; init; }
    public string? CourseName { get; init; }
    public string? CourseStatus { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? CompletionDate { get; init; }
    public string? TutorName { get; init; }
    public string? CertificateNumber { get; init; }
    public VerifiedAssessment? FinalAssessment { get; init; }
}

/// <summary>
/// Public verification of one student in one course. It only reads.
/// Completed means: the tutor finalized the course, or a certificate exists, or a study group
/// the student attended has ended. Being registered or enrolled is never reported as completed.
/// </summary>
public static class StudentVerification
{
    public const int MaxFailedAttempts = 5;
    public const int MaxNameLength = 150;
    private static readonly TimeSpan FailedAttemptWindow = TimeSpan.FromHours(1);

    private sealed class Counter { public int Used; }

    // One answer for an unknown CNIC and for a wrong name, so nobody can test which CNICs are registered.
    private static readonly VerificationResult Failed = new("VERIFICATION_FAILED", "Verification Failed",
        "The details do not match a student record. Please check the CNIC and the full name.");

    private static readonly VerificationResult InvalidCertificate = new("CERTIFICATE_NOT_VALID", "Certificate Not Valid",
        "No certificate matches this number, student name and course.");

    private static string Clean(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool SameName(string? a, string b) => string.Equals(Clean(a), b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gives the input ready to use, or the message to show.</summary>
    public static (string? Error, VerificationInput Input) Read(VerificationInput? input)
    {
        var cnic = (input?.Cnic ?? "").Replace("-", "").Replace(" ", "");
        var number = (input?.CertificateNumber ?? "").Trim().ToUpperInvariant();
        var name = Clean(input?.StudentName);
        var clean = new VerificationInput(cnic, number, name, input?.CourseId);

        if (cnic == "" && number == "") return ("Enter the student's CNIC or the certificate number.", clean);
        if (cnic != "" && (cnic.Length != 13 || !cnic.All(char.IsAsciiDigit)))
            return ("The CNIC must have 13 digits.", clean);
        if (number.Length > 40) return ("Enter the certificate number as printed on the certificate.", clean);
        if (name == "") return ("Enter the student's full name.", clean);
        if (name.Length > MaxNameLength) return ("The student name is too long.", clean);
        if (input?.CourseId is not > 0) return ("Select a course.", clean);
        return (null, clean);
    }

    /// <summary>
    /// Verifies input that passed <see cref="Read"/>. Null means too many failed attempts for this
    /// CNIC; they are counted the same whether or not the CNIC exists.
    /// </summary>
    public static async Task<VerificationResult?> VerifyStudent(this HouseofTutorContext db, IMemoryCache cache,
        VerificationInput input, string courseName, CancellationToken ct)
    {
        if (input.Cnic == "") return await db.Verify(input, courseName, ct);

        Counter attempts;
        lock (Failed)
            attempts = cache.GetOrCreate("verify-student:" + input.Cnic, e =>
            {
                e.AbsoluteExpirationRelativeToNow = FailedAttemptWindow;
                return new Counter();
            })!;

        // Reserved before the check, so attempts sent at the same moment are counted too.
        if (Interlocked.Increment(ref attempts.Used) > MaxFailedAttempts)
        {
            Interlocked.Decrement(ref attempts.Used);
            return null;
        }
        VerificationResult? result = null;
        try
        {
            return result = await db.Verify(input, courseName, ct);
        }
        finally
        {
            if (result != Failed) Interlocked.Decrement(ref attempts.Used);
        }
    }

    private static async Task<VerificationResult> Verify(this HouseofTutorContext db, VerificationInput input,
        string courseName, CancellationToken ct)
    {
        var courseId = input.CourseId!.Value;
        int? studentId = null;
        string? studentName = null;

        if (input.Cnic != "")
        {
            var people = await (from s in db.Students.AsNoTracking()
                                join u in db.Users.AsNoTracking() on s.UserId equals u.UserId
                                where u.Role == "Student" && u.Cnic != null && u.Cnic.Replace("-", "") == input.Cnic
                                      && (u.AccountStatus == "Active" || u.AccountStatus == "Blocked")
                                select new { s.StudentId, u.FullName }).ToListAsync(ct);
            var matches = people.Where(p => SameName(p.FullName, input.StudentName!)).ToList();
            if (matches.Count != 1) return Failed;
            studentId = matches[0].StudentId;
            studentName = Clean(matches[0].FullName);
        }

        CourseCertificate? certificate;
        if (input.CertificateNumber != "")
        {
            certificate = await db.CourseCertificates.AsNoTracking().FirstOrDefaultAsync(c =>
                c.CertificateNumber == input.CertificateNumber && c.CourseId == courseId, ct);
            if (certificate == null || !SameName(certificate.StudentName, input.StudentName!)
                || (studentId != null && certificate.StudentId != studentId))
                return InvalidCertificate;
            studentId = certificate.StudentId;
            studentName ??= Clean(certificate.StudentName);
        }
        else
            certificate = await db.CourseCertificates.AsNoTracking().FirstOrDefaultAsync(c =>
                c.StudentId == studentId && c.CourseId == courseId, ct);

        var result = await db.Status(studentId!.Value, courseId, certificate, ct);
        return result.Result == "NO_MATCHING_RECORD"
            ? result with { CourseName = courseName }
            : result with { StudentName = studentName, CourseName = courseName };
    }

    private static async Task<VerificationResult> Status(this HouseofTutorContext db, int studentId, int courseId,
        CourseCertificate? certificate, CancellationToken ct)
    {
        var today = PakistanTime.Today();

        // A fee is also finalized when a course is left, or only to charge a late cancellation.
        // Neither is a completion.
        var completed = (await db.StudentCourseFees.AsNoTracking()
                .Where(f => f.StudentId == studentId && f.CourseId == courseId && f.FinalizedAt != null
                            && f.StudyGroupId == null && (f.RequestGroup == null || f.RequestGroup.Status != "Left")
                            && db.Requests.Any(r => r.StudentId == studentId && r.CourseId == courseId && r.Status == "Complete"
                                && (f.RequestGroupId == null || r.RequestGroupId == f.RequestGroupId)))
                .Select(f => new { f.TutorId, f.FinalizedAt }).ToListAsync(ct))
            .Select(f => (f.TutorId, Date: DateOnly.FromDateTime(f.FinalizedAt!.Value))).ToList();

        var memberships = await db.StudyGroupMembers.AsNoTracking().Include(m => m.StudyGroup)
            .Where(m => m.StudentId == studentId && m.StudyGroup.CourseId == courseId).ToListAsync(ct);
        var groupIds = memberships.Select(m => m.StudyGroupId).ToList();
        var attended = await db.GroupClassAttendances.AsNoTracking()
            .Where(a => a.StudentId == studentId && groupIds.Contains(a.GroupClass.StudyGroupId)
                        && a.GroupClass.Status != "Cancelled" && a.GroupClass.TutorStatus != "Absent"
                        && a.VerificationStatus != "Rejected"
                        && (a.AttendanceStatus == "Present" || a.AttendanceStatus == "Late"))
            .Select(a => new { a.GroupClass.StudyGroupId, a.GroupClass.ClassDate }).ToListAsync(ct);

        var ended = memberships.Where(m => m.Status == "Active" && m.StudyGroup.Status == "Completed"
                                           && m.StudyGroup.TutorId != null).Select(m => m.StudyGroup).ToList();
        foreach (var tutorId in ended.Select(g => g.TutorId!.Value).Distinct())
        {
            var finished = (await db.FinishedCourses(tutorId))
                .Where(f => f.StudyGroupId != null && f.StudentIds.Contains(studentId))
                .Select(f => f.StudyGroupId!.Value).ToHashSet();
            foreach (var group in ended.Where(g => g.TutorId == tutorId && finished.Contains(g.StudyGroupId)))
            {
                var closed = await db.StudentCourseFees.AsNoTracking()
                    .Where(f => f.StudyGroupId == group.StudyGroupId && f.StudentId == studentId)
                    .Select(f => f.FinalizedAt).FirstOrDefaultAsync(ct);
                completed.Add((tutorId, closed is DateTime at
                    ? DateOnly.FromDateTime(at)
                    : attended.Where(a => a.StudyGroupId == group.StudyGroupId).Max(a => a.ClassDate)));
            }
        }

        if (certificate != null || completed.Count > 0)
        {
            // With a certificate, show the completion it was given for.
            var own = completed.Where(c => certificate == null || c.TutorId == certificate.TutorId)
                .OrderBy(c => c.Date).ToList();
            var tutorName = certificate?.TutorName
                ?? (await db.TutorNames(new[] { own[0].TutorId })).GetValueOrDefault(own[0].TutorId);
            return new("COURSE_COMPLETED", "Student Verified - Course Completed",
                "House of Tutor records confirm that this student completed the course.")
            {
                CourseStatus = "Completed",
                CompletionDate = own.Count > 0 ? own[0].Date : DateOnly.FromDateTime(certificate!.IssuedAt),
                TutorName = tutorName,
                CertificateNumber = certificate?.CertificateNumber,
                FinalAssessment = certificate == null ? null
                    : new(certificate.ObtainedMarks, certificate.TotalMarks, certificate.Percentage, "Passed")
            };
        }

        var requests = await db.Requests.AsNoTracking().Include(r => r.RequestGroup)
            .Where(r => r.StudentId == studentId && r.CourseId == courseId).ToListAsync(ct);
        var replaced = EnrolmentFees.ReplacedClassIds(requests);
        var classes = requests.Where(r => r.TutorId != null && r.Status is "Accepted" or "Complete"
                                          && r.RequestGroup?.Status != "Left" && !replaced.Contains(r.RequestId)).ToList();
        var single = classes.Where(r => r.StudyGroupId == null).ToList();

        var held = single.Where(r => r.Status == "Complete").Select(r => r.ClassDate).ToList();
        var coming = single.Where(r => r.Status == "Accepted" && r.ClassDate >= today).Select(r => r.ClassDate).ToList();
        var waiting = single.Any(r => r.Status == "Accepted");

        foreach (var m in memberships.Where(m => m.Status == "Active" && !m.StudyGroup.Ended()))
        {
            held.AddRange(attended.Where(a => a.StudyGroupId == m.StudyGroupId).Select(a => (DateOnly?)a.ClassDate));
            held.AddRange(classes.Where(r => r.StudyGroupId == m.StudyGroupId && r.Status == "Complete")
                .Select(r => r.ClassDate));
            if (m.StudyGroup.TutorId != null)
                coming.AddRange((await db.ScheduledClasses(m.StudyGroup))
                    .Where(c => c.Status == "Accepted" && c.ClassDate >= today).Select(c => (DateOnly?)c.ClassDate));
            waiting = true; // a group is finished only when its tutor ends it
        }

        if (held.Count > 0 || coming.Count > 0)
            return new("CURRENTLY_STUDYING", "Student Verified - Currently Studying",
                "This student is studying the course. It has not been completed.")
            {
                CourseStatus = held.Count == 0 ? "Enrolled, first class not held yet"
                    : waiting ? "Classes in progress"
                    : "All classes held, waiting for the tutor to confirm completion",
                StartDate = held.Concat(coming).Min()
            };

        var status =
            single.Count > 0 ? "Enrolled, but no class has been held"
            : requests.Any(r => r.RequestGroup?.Status == "Left") ? "Left the course before completing it"
            : memberships.Any(m => m.Status != "Active") ? "Left the study group before completing the course"
            : memberships.Any(m => m.StudyGroup.Ended()) ? "The study group ended without a confirmed completion"
            : memberships.Count > 0 ? "Joined a study group, but no class has been held"
            : await db.StudentCourses.AsNoTracking().AnyAsync(c => c.StudentId == studentId && c.CourseId == courseId, ct)
                ? "Registered for the course, but classes have not started"
            : null;

        return status == null
            ? new("NO_MATCHING_RECORD", "No Matching Record", "This student has no enrollment record for the selected course.")
            : new("COURSE_NOT_COMPLETED", "Student Verified - Course Not Completed",
                "This student has a record for the course, but completion is not confirmed.") { CourseStatus = status };
    }
}
