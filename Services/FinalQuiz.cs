using System.Security.Cryptography;
using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace HouseofTutorAPI.Services;

public sealed record QuizQuestionInput(int TopicId, string? QuestionText, string? OptionA, string? OptionB,
    string? OptionC, string? OptionD, string? CorrectOption);

public sealed record QuizAnswerInput(int QuestionId, string? Option);

/// <summary>A finished one-to-one course (one student) or an ended study group.</summary>
public sealed record FinishedCourse(int CourseId, int? StudyGroupId, string? GroupName, List<int> StudentIds);

/// <summary>Rules of the course completion quiz: who gets one, how it is marked, who earns a certificate.</summary>
public static class FinalQuiz
{
    /// <summary>The pass mark of a new or re-saved draft quiz, in percent. A published quiz keeps its own.</summary>
    public static decimal PassPercentage => Limits.Current.QuizPassPercentage;

    /// <summary>Assessment.assessment_type of these quizzes.</summary>
    public const string Type = "CompletionQuiz";

    public const int MaxQuestions = 100;

    /// <summary>One mark per question.</summary>
    public static decimal PassingMarks(int questions) => questions * PassPercentage / 100m;

    // The context hides these quizzes from every other query; only these two look past that filter.
    public static IQueryable<Assessment> FinalQuizzes(this HouseofTutorContext db) =>
        db.Assessments.IgnoreQueryFilters().Where(a => a.AssessmentType == Type);

    public static IQueryable<AssessmentStudent> FinalQuizAttempts(this HouseofTutorContext db) =>
        db.AssessmentStudents.IgnoreQueryFilters().Where(s => s.Assessment.AssessmentType == Type);

    /// <summary>Changes with the same key run one after another.</summary>
    public static async Task<IDbContextTransaction> LockFinalQuiz(this HouseofTutorContext db, string key)
    {
        var transaction = await db.Database.BeginTransactionAsync();
        var resource = "FinalQuiz:" + key;
        await db.Database.ExecuteSqlInterpolatedAsync($@"
            DECLARE @r int;
            EXEC @r = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
            IF @r < 0 THROW 50001, 'The quiz is busy.', 1;");
        return transaction;
    }

    /// <summary>
    /// Courses this tutor has finished, Visiting or Non-Visiting. One-to-one: every active class of an
    /// enrolment is complete (the rule of mark-course-done) and this tutor taught it last.
    /// Group: the tutor ended it; members who attended at least one of its classes are included.
    /// </summary>
    public static async Task<List<FinishedCourse>> FinishedCourses(this HouseofTutorContext db, int tutorId)
    {
        var groups = await db.StudyGroups.AsNoTracking()
            .Where(g => g.TutorId == tutorId && g.Status == "Completed")
            .Select(g => new { g.StudyGroupId, g.CourseId, g.GroupName }).ToListAsync();
        var groupIds = groups.Select(g => g.StudyGroupId).ToList();
        var attended = await (
            from a in db.GroupClassAttendances.AsNoTracking()
            join c in db.GroupClasses.AsNoTracking() on a.GroupClassId equals c.GroupClassId
            join m in db.StudyGroupMembers.AsNoTracking()
                on new { c.StudyGroupId, a.StudentId } equals new { m.StudyGroupId, m.StudentId }
            where groupIds.Contains(c.StudyGroupId) && c.Status != "Cancelled" && c.TutorStatus != "Absent"
                  && m.Status == "Active" && a.VerificationStatus != "Rejected"
                  && (a.AttendanceStatus == "Present" || a.AttendanceStatus == "Late")
            select new { c.StudyGroupId, a.StudentId }).Distinct().ToListAsync();
        var finished = groups.Select(g => new FinishedCourse(g.CourseId, g.StudyGroupId, g.GroupName,
                attended.Where(a => a.StudyGroupId == g.StudyGroupId).Select(a => a.StudentId).ToList()))
            .Where(g => g.StudentIds.Count > 0).ToList();
        var found = finished.SelectMany(g => g.StudentIds.Select(s => (g.CourseId, s))).ToHashSet();

        var taught = await db.CourseClasses().AsNoTracking()
            .Where(r => r.TutorId == tutorId && r.StudentId != null && r.CourseId != null
                        && (r.Status == "Accepted" || r.Status == "Complete"))
            .Select(r => new { StudentId = r.StudentId!.Value, CourseId = r.CourseId!.Value, Enrolment = r.RequestGroupId })
            .Distinct().ToListAsync();
        var studentIds = taught.Select(t => t.StudentId).Distinct().ToList();
        var courseIds = taught.Select(t => t.CourseId).Distinct().ToList();
        var classes = (await db.Requests.AsNoTracking()
                .Where(r => studentIds.Contains(r.StudentId!.Value) && courseIds.Contains(r.CourseId!.Value))
                .ToListAsync())
            .ToLookup(r => (r.StudentId, r.CourseId, r.RequestGroupId));
        var left = (await db.RequestGroups.AsNoTracking()
            .Where(g => studentIds.Contains(g.StudentId) && g.Status == "Left")
            .Select(g => g.RequestGroupId).ToListAsync()).ToHashSet();

        foreach (var t in taught)
        {
            if (found.Contains((t.CourseId, t.StudentId))) continue;
            if (t.Enrolment is int id && left.Contains(id)) continue;
            var rows = classes[(t.StudentId, t.CourseId, t.Enrolment)].ToList();
            var replaced = EnrolmentFees.ReplacedClassIds(rows);
            var live = rows.Where(c =>
                c.Status is not ("Cancelled" or "Rejected" or "Expired" or "Rescheduled")
                && !(c.StudyGroupId != null && c.Status == "Left")
                && !replaced.Contains(c.RequestId)
                // of another tutor only the classes that were really booked
                && (c.TutorId == tutorId || c.Status is "Accepted" or "Complete")).ToList();
            if (live.Count == 0 || live.Any(c => c.Status != "Complete")) continue;
            var last = live.OrderBy(c => c.ClassDate).ThenBy(c => c.RequestId).Last();
            // A course taken twice counts once.
            if (last.TutorId == tutorId && found.Add((t.CourseId, t.StudentId)))
                finished.Add(new FinishedCourse(t.CourseId, null, null, new List<int> { t.StudentId }));
        }
        return finished;
    }

    /// <summary>
    /// Finished courses that still need a quiz: students who already have one from this tutor
    /// (a failed one is retaken instead) or who hold the certificate are left out.
    /// </summary>
    public static async Task<List<FinishedCourse>> CoursesWithoutQuiz(this HouseofTutorContext db, int tutorId)
    {
        var finished = await db.FinishedCourses(tutorId);
        var quizzed = await db.FinalQuizAttempts().Where(s => s.Assessment.TutorId == tutorId)
            .Select(s => new { s.Assessment.CourseId, s.StudentId }).ToListAsync();
        var students = finished.SelectMany(f => f.StudentIds).Distinct().ToList();
        var certified = await db.CourseCertificates.Where(c => students.Contains(c.StudentId))
            .Select(c => new { c.CourseId, c.StudentId }).ToListAsync();
        var done = quizzed.Concat(certified).Select(x => (x.CourseId, x.StudentId)).ToHashSet();
        return finished
            .Select(f => f with { StudentIds = f.StudentIds.Where(s => !done.Contains((f.CourseId, s))).ToList() })
            .Where(f => f.StudentIds.Count > 0).ToList();
    }

    public static bool Failed(AssessmentStudent s) => s.SubmittedAt != null && s.ObtainedMarks < s.Assessment.PassingMarks;

    /// <summary>
    /// Students of these quizzes whose latest attempt failed, as (first quiz, student).
    /// A retake that is still a draft or not taken yet closes the list for its students.
    /// </summary>
    public static HashSet<(int RootId, int StudentId)> CanRetake(IEnumerable<AssessmentStudent> attempts) =>
        attempts.GroupBy(s => (RootId: s.Assessment.RetakeOfAssessmentId ?? s.AssessmentId, s.StudentId))
            .Where(g => Failed(g.MaxBy(s => s.AssessmentId)!))
            .Select(g => g.Key).ToHashSet();

    /// <summary>Checks the questions a tutor sent. Returns the problem, or null and the rows to save.</summary>
    public static (string? Error, List<QuizQuestion> Questions) ReadQuestions(
        List<QuizQuestionInput>? input, ICollection<int> topicIds)
    {
        var questions = new List<QuizQuestion>();
        if (input == null || input.Count == 0) return ("Add at least one question.", questions);
        if (input.Count > MaxQuestions) return ($"A quiz can have at most {MaxQuestions} questions.", questions);
        foreach (var (q, i) in input.Select((q, i) => (q, i + 1)))
        {
            var text = q?.QuestionText?.Trim() ?? "";
            var options = new[] { q?.OptionA, q?.OptionB, q?.OptionC, q?.OptionD }
                .Select(o => o?.Trim() ?? "").ToArray();
            var correct = q?.CorrectOption?.Trim().ToUpperInvariant() ?? "";
            if (text.Length is 0 or > 1000) return ($"Question {i}: write the question (at most 1000 characters).", questions);
            if (options.Any(o => o.Length is 0 or > 300))
                return ($"Question {i}: fill in all four options (at most 300 characters each).", questions);
            if (options.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4)
                return ($"Question {i}: the four options must be different.", questions);
            if (correct is not ("A" or "B" or "C" or "D")) return ($"Question {i}: choose the correct answer.", questions);
            if (!topicIds.Contains(q!.TopicId)) return ($"Question {i}: choose a topic of this course.", questions);
            questions.Add(new QuizQuestion
            {
                TopicId = q.TopicId, QuestionOrder = i, QuestionText = text, OptionA = options[0],
                OptionB = options[1], OptionC = options[2], OptionD = options[3], CorrectOption = correct
            });
        }
        return (null, questions);
    }

    /// <summary>
    /// Marks an attempt and, on a pass, adds the certificate. The caller holds the student's lock and
    /// saves once, so answers, result and certificate are stored together or not at all.
    /// </summary>
    public static async Task<(string? Error, CourseCertificate? Certificate)> Mark(this HouseofTutorContext db,
        AssessmentStudent attempt, List<QuizAnswerInput>? answers)
    {
        var quiz = attempt.Assessment;
        var questions = await db.QuizQuestions.AsNoTracking()
            .Where(q => q.AssessmentId == quiz.AssessmentId).ToListAsync();
        var chosen = new Dictionary<int, string>();
        foreach (var answer in answers ?? new())
        {
            var option = answer?.Option?.Trim().ToUpperInvariant();
            if (option is not ("A" or "B" or "C" or "D")) return ("Choose A, B, C or D for every question.", null);
            if (!chosen.TryAdd(answer!.QuestionId, option)) return ("Give one answer per question.", null);
        }
        if (chosen.Keys.Any(id => questions.All(q => q.QuestionId != id)))
            return ("An answer does not belong to this quiz.", null);
        if (chosen.Count < questions.Count)
            return ($"Answer every question before submitting ({chosen.Count} of {questions.Count} answered).", null);

        var correct = 0;
        foreach (var q in questions)
        {
            var right = chosen[q.QuestionId] == q.CorrectOption;
            if (right) correct++;
            db.QuizAnswers.Add(new QuizAnswer
            {
                AssessmentStudentId = attempt.AssessmentStudentId, QuestionId = q.QuestionId,
                SelectedOption = chosen[q.QuestionId], IsCorrect = right
            });
        }
        var now = PakistanTime.Now();
        attempt.ObtainedMarks = correct;
        attempt.SubmittedAt = now;
        attempt.MarkedAt = attempt.ResultPublishedAt = DateTime.UtcNow;

        if (Failed(attempt) || await db.CourseCertificates.AnyAsync(c =>
                c.StudentId == attempt.StudentId && c.CourseId == quiz.CourseId))
            return (null, null);

        string number;
        do number = $"HOT-{now:yyyy}-{RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZ23456789", 8)}";
        while (await db.CourseCertificates.AnyAsync(c => c.CertificateNumber == number));
        var certificate = new CourseCertificate
        {
            CertificateNumber = number,
            StudentId = attempt.StudentId,
            CourseId = quiz.CourseId,
            TutorId = quiz.TutorId,
            AssessmentStudentId = attempt.AssessmentStudentId,
            StudentName = (await db.StudentNames(new[] { attempt.StudentId })).GetValueOrDefault(attempt.StudentId, "Student"),
            CourseName = (await db.CourseTitles(new[] { quiz.CourseId })).GetValueOrDefault(quiz.CourseId, "Course"),
            TutorName = (await db.TutorNames(new[] { quiz.TutorId })).GetValueOrDefault(quiz.TutorId, "Tutor"),
            ObtainedMarks = correct,
            TotalMarks = quiz.TotalMarks,
            Percentage = AcademicCalculator.Percentage(correct, quiz.TotalMarks),
            IssuedAt = now
        };
        db.CourseCertificates.Add(certificate);
        return (null, certificate);
    }

    /// <summary>
    /// The Final Quiz Performance of one submitted attempt. The right answers are included for the tutor,
    /// and for a student who has passed; after a fail a retake may ask the same questions again.
    /// </summary>
    public static async Task<object> Performance(this HouseofTutorContext db, AssessmentStudent attempt,
        bool forTutor, object? course = null)
    {
        var quiz = attempt.Assessment;
        var rootId = quiz.RetakeOfAssessmentId ?? quiz.AssessmentId;
        var questions = await db.QuizQuestions.AsNoTracking().Where(q => q.AssessmentId == quiz.AssessmentId)
            .OrderBy(q => q.QuestionOrder).ToListAsync();
        var answers = await db.QuizAnswers.AsNoTracking()
            .Where(a => a.AssessmentStudentId == attempt.AssessmentStudentId).ToDictionaryAsync(a => a.QuestionId);
        var attempts = await db.FinalQuizAttempts().AsNoTracking().Include(s => s.Assessment)
            .Where(s => s.StudentId == attempt.StudentId && s.SubmittedAt != null
                        && (s.AssessmentId == rootId || s.Assessment.RetakeOfAssessmentId == rootId))
            .OrderBy(s => s.AssessmentId).ToListAsync();
        var topicNames = await db.TopicNames(questions.Select(q => q.TopicId));
        var settings = await db.Settings();
        var certificate = await db.CourseCertificates.AsNoTracking()
            .Where(c => c.StudentId == attempt.StudentId && c.CourseId == quiz.CourseId)
            .Select(c => new { c.CertificateId, c.CertificateNumber, c.IssuedAt, c.AssessmentStudentId })
            .FirstOrDefaultAsync();
        var reveal = forTutor || attempts.Any(s => !Failed(s));
        var correct = answers.Values.Count(a => a.IsCorrect);
        bool Right(QuizQuestion q) => answers.GetValueOrDefault(q.QuestionId)?.IsCorrect == true;

        return new
        {
            attemptId = attempt.AssessmentStudentId,
            quizId = quiz.AssessmentId,
            quiz.Title,
            courseName = (await db.CourseTitles(new[] { quiz.CourseId })).GetValueOrDefault(quiz.CourseId, "Course"),
            tutorName = (await db.TutorNames(new[] { quiz.TutorId })).GetValueOrDefault(quiz.TutorId, "Tutor"),
            studentName = (await db.StudentNames(new[] { attempt.StudentId })).GetValueOrDefault(attempt.StudentId, "Student"),
            isRetake = quiz.RetakeOfAssessmentId != null,
            attempt.SubmittedAt,
            totalQuestions = questions.Count,
            correctAnswers = correct,
            incorrectAnswers = questions.Count - correct,
            attempt.ObtainedMarks,
            quiz.TotalMarks,
            quiz.PassingMarks,
            passPercentage = AcademicCalculator.Percentage(quiz.PassingMarks, quiz.TotalMarks),
            percentage = AcademicCalculator.Percentage(attempt.ObtainedMarks ?? 0, quiz.TotalMarks),
            passed = !Failed(attempt),
            topics = questions.GroupBy(q => q.TopicId).Select(g =>
            {
                var percentage = AcademicCalculator.Percentage(g.Count(Right), g.Count());
                return new
                {
                    topicId = g.Key,
                    topicName = topicNames.GetValueOrDefault(g.Key, "Topic"),
                    totalQuestions = g.Count(),
                    correctAnswers = g.Count(Right),
                    percentage,
                    status = AcademicCalculator.TopicStatus(percentage, settings.WeakThreshold, settings.StrongThreshold)
                };
            }),
            weakBelow = settings.WeakThreshold,
            questions = questions.Select(q => new
            {
                q.QuestionId,
                q.QuestionText,
                topicName = topicNames.GetValueOrDefault(q.TopicId, "Topic"),
                q.OptionA, q.OptionB, q.OptionC, q.OptionD,
                selectedOption = answers.GetValueOrDefault(q.QuestionId)?.SelectedOption,
                isCorrect = Right(q),
                correctOption = reveal ? q.CorrectOption : null
            }),
            attempts = attempts.Select((s, i) => new
            {
                attemptId = s.AssessmentStudentId,
                quizId = s.AssessmentId,
                number = i + 1,
                s.SubmittedAt,
                percentage = AcademicCalculator.Percentage(s.ObtainedMarks ?? 0, s.Assessment.TotalMarks),
                passed = !Failed(s)
            }),
            certificate = certificate?.AssessmentStudentId == attempt.AssessmentStudentId
                ? new { certificate.CertificateId, certificate.CertificateNumber, certificate.IssuedAt } : null,
            course
        };
    }
}
