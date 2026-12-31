using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>For a new quiz give the course and either the student or the ended study group.</summary>
public sealed record FinalQuizInput(int CourseId, int? StudentId, int? StudyGroupId, string? Instructions,
    List<QuizQuestionInput>? Questions);
public sealed record FinalQuizRetakeInput(List<int>? StudentIds);
public sealed record FinalQuizSubmitInput(List<QuizAnswerInput>? Answers);

/// <summary>
/// Course completion quiz, its automatic result and the certificate, for Visiting and Non-Visiting
/// tutors. The rules and the pass mark are in Services/FinalQuiz.cs.
/// </summary>
[ApiController]
[Route("api/final-quiz")]
[Authorize]
public sealed class FinalQuizController : ControllerBase
{
    private readonly HouseofTutorContext db;
    private readonly NotificationService notifications;
    private readonly PerformanceReportService performance;
    private readonly ILogger<FinalQuizController> logger;

    public FinalQuizController(HouseofTutorContext db, NotificationService notifications,
        PerformanceReportService performance, ILogger<FinalQuizController> logger)
    {
        this.db = db;
        this.notifications = notifications;
        this.performance = performance;
        this.logger = logger;
    }

    private Task<Tutor?> Me() => db.ActiveTutor(User.UserId());
    private ObjectResult NotTutor() => StatusCode(403, new { message = "Only an approved tutor can manage final quizzes." });
    private NotFoundObjectResult NoQuiz() => NotFound(new { message = "Final quiz not found." });
    private BadRequestObjectResult Bad(string message) => BadRequest(new { message });
    private ConflictObjectResult Busy(string message) => Conflict(new { message });
    private ConflictObjectResult TryAgain() => Busy("Another change happened at the same time. Please try again.");
    private static bool IsClash(Exception ex) =>
        ex is DbUpdateException || (ex as SqlException ?? ex.InnerException as SqlException)?.Number is 1205 or 50001;

    // ------------------------------------------------------------------ Tutor

    /// <summary>Finished courses that still need a quiz, and the tutor's quizzes with their results.</summary>
    [HttpGet("tutor")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> Mine()
    {
        var tutor = await Me();
        if (tutor == null) return NotTutor();
        var open = await db.CoursesWithoutQuiz(tutor.TutorId);
        var quizzes = await db.FinalQuizzes().AsNoTracking().Where(a => a.TutorId == tutor.TutorId)
            .OrderByDescending(a => a.AssessmentId).ToListAsync();
        var attempts = await Attempts(tutor.TutorId);
        var ids = quizzes.Select(q => q.AssessmentId).ToList();
        var counts = await db.QuizQuestions.Where(q => ids.Contains(q.AssessmentId))
            .GroupBy(q => q.AssessmentId).ToDictionaryAsync(g => g.Key, g => g.Count());
        var courseIds = open.Select(c => c.CourseId).Concat(quizzes.Select(q => q.CourseId)).Distinct().ToList();
        var titles = await db.CourseTitles(courseIds);
        var topics = await ActiveTopics(courseIds);
        var names = await db.StudentNames(open.SelectMany(c => c.StudentIds).Concat(attempts.Select(a => a.StudentId)));
        var groupIds = quizzes.Where(q => q.StudyGroupId != null).Select(q => q.StudyGroupId!.Value).ToList();
        var groups = await db.StudyGroups.Where(g => groupIds.Contains(g.StudyGroupId))
            .ToDictionaryAsync(g => g.StudyGroupId, g => g.GroupName);
        var retakes = FinalQuiz.CanRetake(attempts);

        return Ok(new
        {
            passPercentage = FinalQuiz.PassPercentage,
            courses = open.OrderBy(c => titles.GetValueOrDefault(c.CourseId)).Select(c => new
            {
                c.CourseId,
                courseTitle = titles.GetValueOrDefault(c.CourseId, "Untitled course"),
                c.StudyGroupId,
                c.GroupName,
                studentId = c.StudyGroupId == null ? c.StudentIds[0] : (int?)null,
                students = c.StudentIds.Select(s => names.GetValueOrDefault(s, "Student")),
                topics = topics.Where(t => t.CourseId == c.CourseId).Select(t => new { t.TopicId, t.TopicName })
            }),
            quizzes = quizzes.Select(q => new
            {
                quizId = q.AssessmentId,
                q.Title,
                q.CourseId,
                courseTitle = titles.GetValueOrDefault(q.CourseId, "Untitled course"),
                groupName = q.StudyGroupId is int g ? groups.GetValueOrDefault(g) : null,
                q.Status,
                isRetake = q.RetakeOfAssessmentId != null,
                questionCount = counts.GetValueOrDefault(q.AssessmentId),
                date = q.AssessmentDate,
                students = attempts.Where(a => a.AssessmentId == q.AssessmentId).Select(a => new
                {
                    attemptId = a.AssessmentStudentId,
                    a.StudentId,
                    studentName = names.GetValueOrDefault(a.StudentId, "Student"),
                    submitted = a.SubmittedAt != null,
                    percentage = a.SubmittedAt == null ? (decimal?)null
                        : AcademicCalculator.Percentage(a.ObtainedMarks ?? 0, q.TotalMarks),
                    passed = a.SubmittedAt == null ? (bool?)null : !FinalQuiz.Failed(a),
                    canRetake = FinalQuiz.Failed(a)
                                && retakes.Contains((q.RetakeOfAssessmentId ?? q.AssessmentId, a.StudentId))
                })
            })
        });
    }

    /// <summary>The whole quiz with its correct answers, for editing and review.</summary>
    [HttpGet("tutor/{id:int}")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> TutorQuiz(int id)
    {
        var tutor = await Me();
        if (tutor == null) return NotTutor();
        var quiz = await Own(id, tutor.TutorId);
        if (quiz == null) return NoQuiz();
        var questions = await db.QuizQuestions.AsNoTracking().Where(q => q.AssessmentId == id)
            .OrderBy(q => q.QuestionOrder).ToListAsync();
        var topics = await ActiveTopics(new List<int> { quiz.CourseId });
        var names = await db.TopicNames(questions.Select(q => q.TopicId));
        var students = await db.StudentNames(quiz.Students.Select(s => s.StudentId));
        return Ok(new
        {
            quizId = id,
            quiz.Title,
            quiz.CourseId,
            courseTitle = (await db.CourseTitles(new[] { quiz.CourseId })).GetValueOrDefault(quiz.CourseId, "Untitled course"),
            quiz.StudyGroupId,
            quiz.Status,
            quiz.Instructions,
            isRetake = quiz.RetakeOfAssessmentId != null,
            passPercentage = AcademicCalculator.Percentage(quiz.PassingMarks, quiz.TotalMarks),
            students = students.Values,
            topics = topics.Select(t => new { t.TopicId, t.TopicName }),
            questions = questions.Select(q => new
            {
                q.QuestionId, q.TopicId, topicName = names.GetValueOrDefault(q.TopicId, "Topic"), q.QuestionText,
                q.OptionA, q.OptionB, q.OptionC, q.OptionD, q.CorrectOption
            })
        });
    }

    [HttpPost]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> Create(FinalQuizInput input)
    {
        var tutor = await Me();
        if (tutor == null) return NotTutor();
        try
        {
            await using var transaction = await db.LockFinalQuiz("T" + tutor.TutorId);
            var target = (await db.CoursesWithoutQuiz(tutor.TutorId)).FirstOrDefault(c =>
                c.CourseId == input.CourseId && c.StudyGroupId == input.StudyGroupId
                && (c.StudyGroupId != null || c.StudentIds.Contains(input.StudentId ?? 0)));
            if (target == null)
                return Busy("You can create a final quiz only for a course you have completed that has no quiz yet.");
            var topics = await ActiveTopics(new List<int> { target.CourseId });
            if (topics.Count == 0) return Bad("This course has no topics yet. Ask the Admin to add them first.");
            var (error, questions) = FinalQuiz.ReadQuestions(input.Questions, topics.Select(t => t.TopicId).ToList());
            if (error != null) return Bad(error);

            var course = (await db.CourseTitles(new[] { target.CourseId })).GetValueOrDefault(target.CourseId, "Course");
            var quiz = new Assessment
            {
                TutorId = tutor.TutorId,
                CourseId = target.CourseId,
                StudyGroupId = target.StudyGroupId,
                AssessmentType = FinalQuiz.Type,
                Title = $"{course} - Final Quiz",
                AssessmentDate = PakistanTime.Today(),
                CreatedAt = DateTime.UtcNow,
                Students = target.StudentIds.Select(s => new AssessmentStudent { StudentId = s }).ToList()
            };
            var problem = await Save(quiz, input.Instructions, questions);
            if (problem != null) return Bad(problem);
            await transaction.CommitAsync();
            return Ok(new { message = "Draft saved.", quizId = quiz.AssessmentId });
        }
        catch (Exception ex) when (IsClash(ex)) { return TryAgain(); }
    }

    [HttpPut("{id:int}")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> Update(int id, FinalQuizInput input)
    {
        var tutor = await Me();
        if (tutor == null) return NotTutor();
        try
        {
            await using var transaction = await db.LockFinalQuiz("T" + tutor.TutorId);
            var quiz = await Own(id, tutor.TutorId);
            if (quiz == null) return NoQuiz();
            if (quiz.Status != "Draft") return Busy("A published quiz cannot be changed.");
            var allowed = (await ActiveTopics(new List<int> { quiz.CourseId })).Select(t => t.TopicId)
                .Concat(quiz.Topics.Select(t => t.TopicId)).ToList();
            var (error, questions) = FinalQuiz.ReadQuestions(input.Questions, allowed);
            if (error != null) return Bad(error);
            var problem = await Save(quiz, input.Instructions, questions);
            if (problem != null) return Bad(problem);
            await transaction.CommitAsync();
            return Ok(new { message = "Draft saved.", quizId = id });
        }
        catch (Exception ex) when (IsClash(ex)) { return TryAgain(); }
    }

    [HttpDelete("{id:int}")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> Delete(int id)
    {
        var tutor = await Me();
        if (tutor == null) return NotTutor();
        try
        {
            await using var transaction = await db.LockFinalQuiz("T" + tutor.TutorId);
            var quiz = await Own(id, tutor.TutorId);
            if (quiz == null) return NoQuiz();
            if (quiz.Status != "Draft") return Busy("A published quiz cannot be deleted.");
            db.QuizQuestions.RemoveRange(await db.QuizQuestions.Where(q => q.AssessmentId == id).ToListAsync());
            db.AssessmentTopics.RemoveRange(quiz.Topics);
            db.AssessmentStudents.RemoveRange(quiz.Students);
            db.Assessments.Remove(quiz);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return Ok(new { message = "Draft deleted." });
        }
        catch (Exception ex) when (IsClash(ex)) { return TryAgain(); }
    }

    /// <summary>Checks the syllabus is covered, opens the quiz to its students and notifies them.</summary>
    [HttpPost("{id:int}/publish")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> Publish(int id)
    {
        var tutor = await Me();
        if (tutor == null) return NotTutor();
        Assessment? quiz;
        try
        {
            await using var transaction = await db.LockFinalQuiz("T" + tutor.TutorId);
            quiz = await Own(id, tutor.TutorId);
            if (quiz == null) return NoQuiz();
            if (quiz.Status != "Draft") return Busy("This quiz is already published.");
            var covered = quiz.Topics.Select(t => t.TopicId).ToHashSet();
            var missing = (await ActiveTopics(new List<int> { quiz.CourseId }))
                .Where(t => !covered.Contains(t.TopicId)).Select(t => t.TopicName).ToList();
            if (missing.Count > 0)
                return Bad($"The quiz must cover the whole course. Add a question for: {string.Join(", ", missing)}.");

            // The course may have changed since the draft was saved.
            var ids = quiz.Students.Select(s => s.StudentId).ToList();
            var certified = await db.CourseCertificates.Where(c => c.CourseId == quiz.CourseId && ids.Contains(c.StudentId))
                .Select(c => c.StudentId).ToListAsync();
            var finished = quiz.RetakeOfAssessmentId != null ? ids
                : (await db.FinishedCourses(tutor.TutorId))
                    .Where(c => c.CourseId == quiz.CourseId && c.StudyGroupId == quiz.StudyGroupId)
                    .SelectMany(c => c.StudentIds).ToList();
            var gone = quiz.Students.Where(s => certified.Contains(s.StudentId) || !finished.Contains(s.StudentId)).ToList();
            if (gone.Count == quiz.Students.Count)
                return Busy("No student can take this quiz: the course is not completed, or the certificate is already issued.");
            db.AssessmentStudents.RemoveRange(gone);

            quiz.Status = "Published";
            quiz.AssessmentDate = PakistanTime.Today();
            quiz.PublishedAt = quiz.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            quiz.Students.RemoveAll(gone.Contains);
        }
        catch (Exception ex) when (IsClash(ex)) { return TryAgain(); }

        var retake = quiz.RetakeOfAssessmentId != null;
        foreach (var student in quiz.Students)
            await Notify(await StudentUser(student.StudentId), "AssessmentCreated",
                retake ? "Final quiz retake available" : "Course completion quiz available",
                $"\"{quiz.Title}\" is ready. {(retake ? "This is your retake." : "You can take it once.")}",
                $"finalquiz:available:{id}:{student.StudentId}", "StudentFinalQuiz", id);
        return Ok(new { message = $"Quiz published for {quiz.Students.Count} student(s).", quizId = id });
    }

    /// <summary>A draft copy of the quiz for students whose latest attempt failed.</summary>
    [HttpPost("{id:int}/retake")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> Retake(int id, FinalQuizRetakeInput? input = null)
    {
        var tutor = await Me();
        if (tutor == null) return NotTutor();
        try
        {
            await using var transaction = await db.LockFinalQuiz("T" + tutor.TutorId);
            var source = await Own(id, tutor.TutorId);
            if (source == null) return NoQuiz();
            var root = source.RetakeOfAssessmentId ?? id;
            var failed = FinalQuiz.CanRetake(await Attempts(tutor.TutorId)).Where(x => x.RootId == root)
                .Select(x => x.StudentId).ToList();
            var chosen = source.Students.Select(s => s.StudentId).Where(failed.Contains)
                .Where(s => input?.StudentIds == null || input.StudentIds.Contains(s)).ToList();
            if (chosen.Count == 0 || (input?.StudentIds?.Any(s => !chosen.Contains(s)) ?? false))
                return Busy("A retake is only for students who failed and have no other retake waiting.");

            var questions = await db.QuizQuestions.AsNoTracking().Where(q => q.AssessmentId == id)
                .OrderBy(q => q.QuestionOrder).ToListAsync();
            questions.ForEach(q => q.QuestionId = 0);
            var first = root == id ? source.Title
                : await db.FinalQuizzes().Where(a => a.AssessmentId == root).Select(a => a.Title).FirstAsync();
            var quiz = new Assessment
            {
                TutorId = tutor.TutorId,
                CourseId = source.CourseId,
                StudyGroupId = source.StudyGroupId,
                AssessmentType = FinalQuiz.Type,
                Title = first,
                AssessmentDate = PakistanTime.Today(),
                RetakeOfAssessmentId = root,
                CreatedAt = DateTime.UtcNow,
                Students = chosen.Select(s => new AssessmentStudent { StudentId = s }).ToList()
            };
            await Save(quiz, source.Instructions, questions);
            await transaction.CommitAsync();
            return Ok(new { message = "Retake draft created. Review the questions, then publish it.", quizId = quiz.AssessmentId });
        }
        catch (Exception ex) when (IsClash(ex)) { return TryAgain(); }
    }

    [HttpGet("tutor/attempts/{attemptId:int}/performance")]
    [Authorize(Roles = "Tutor")]
    public async Task<IActionResult> TutorPerformance(int attemptId, CancellationToken ct)
    {
        var tutor = await Me();
        if (tutor == null) return NotTutor();
        var attempt = await db.FinalQuizAttempts().AsNoTracking().Include(s => s.Assessment)
            .FirstOrDefaultAsync(s => s.AssessmentStudentId == attemptId && s.Assessment.TutorId == tutor.TutorId, ct);
        if (attempt?.SubmittedAt == null) return NoQuiz();
        var report = await performance.BuildReport(attempt.StudentId, tutor.TutorId, ct);
        var course = report?.Courses.FirstOrDefault(c => c.CourseId == attempt.Assessment.CourseId);
        return Ok(await db.Performance(attempt, true, course == null ? null : new
        {
            course.CompletedClasses,
            course.TotalClasses,
            course.AttendanceRecords,
            course.AttendancePercentage
        }));
    }

    // ---------------------------------------------------------------- Student

    [HttpGet("student")]
    [Authorize(Roles = "Student")]
    public async Task<IActionResult> StudentQuizzes()
    {
        var studentId = await db.StudentIdOf(User.UserId());
        var rows = await db.FinalQuizAttempts().AsNoTracking().Include(s => s.Assessment)
            .Where(s => s.StudentId == studentId && s.Assessment.Status != "Draft")
            .OrderByDescending(s => s.AssessmentId).ToListAsync();
        var titles = await db.CourseTitles(rows.Select(r => r.Assessment.CourseId));
        var tutors = await db.TutorNames(rows.Select(r => r.Assessment.TutorId));
        return Ok(rows.Select(r => new
        {
            quizId = r.AssessmentId,
            r.Assessment.Title,
            courseTitle = titles.GetValueOrDefault(r.Assessment.CourseId, "Untitled course"),
            tutorName = tutors.GetValueOrDefault(r.Assessment.TutorId, "Tutor"),
            date = r.Assessment.AssessmentDate,
            isRetake = r.Assessment.RetakeOfAssessmentId != null,
            totalQuestions = (int)r.Assessment.TotalMarks,
            status = r.SubmittedAt == null ? "Available" : FinalQuiz.Failed(r) ? "Failed" : "Passed",
            percentage = r.SubmittedAt == null ? (decimal?)null
                : AcademicCalculator.Percentage(r.ObtainedMarks ?? 0, r.Assessment.TotalMarks)
        }));
    }

    /// <summary>The questions without their answers. After the attempt only submitted = true is returned.</summary>
    [HttpGet("student/{id:int}")]
    [Authorize(Roles = "Student")]
    public async Task<IActionResult> StudentQuiz(int id)
    {
        var attempt = await MyAttempt(id);
        if (attempt == null) return NoQuiz();
        var quiz = attempt.Assessment;
        var submitted = attempt.SubmittedAt != null;
        var questions = submitted ? new() : await db.QuizQuestions.AsNoTracking()
            .Where(q => q.AssessmentId == id).OrderBy(q => q.QuestionOrder)
            .Select(q => new { q.QuestionId, q.TopicId, q.QuestionText, q.OptionA, q.OptionB, q.OptionC, q.OptionD })
            .ToListAsync();
        var topics = await db.TopicNames(questions.Select(q => q.TopicId));
        return Ok(new
        {
            quizId = id,
            quiz.Title,
            courseTitle = (await db.CourseTitles(new[] { quiz.CourseId })).GetValueOrDefault(quiz.CourseId, "Untitled course"),
            tutorName = (await db.TutorNames(new[] { quiz.TutorId })).GetValueOrDefault(quiz.TutorId, "Tutor"),
            quiz.Instructions,
            isRetake = quiz.RetakeOfAssessmentId != null,
            quiz.TotalMarks,
            passPercentage = AcademicCalculator.Percentage(quiz.PassingMarks, quiz.TotalMarks),
            submitted,
            questions = questions.Select(q => new
            {
                q.QuestionId, topicName = topics.GetValueOrDefault(q.TopicId, "Topic"), q.QuestionText,
                q.OptionA, q.OptionB, q.OptionC, q.OptionD
            })
        });
    }

    /// <summary>Takes only the chosen options. The marks, the result and the certificate are worked out here.</summary>
    [HttpPost("student/{id:int}/submit")]
    [Authorize(Roles = "Student")]
    public async Task<IActionResult> Submit(int id, FinalQuizSubmitInput input)
    {
        var studentId = await db.StudentIdOf(User.UserId());
        if (studentId == null) return NoQuiz();
        AssessmentStudent? attempt;
        CourseCertificate? certificate;
        try
        {
            await using var transaction = await db.LockFinalQuiz("S" + studentId);
            attempt = await MyAttempt(id);
            if (attempt == null) return NoQuiz();
            if (attempt.SubmittedAt != null) return Busy("You have already submitted this quiz.");
            (var error, certificate) = await db.Mark(attempt, input.Answers);
            if (error != null) return Bad(error);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (Exception ex) when (IsClash(ex)) { return TryAgain(); }

        var quiz = attempt.Assessment;
        var passed = !FinalQuiz.Failed(attempt);
        var percentage = AcademicCalculator.Percentage(attempt.ObtainedMarks ?? 0, quiz.TotalMarks);
        var result = $"{attempt.ObtainedMarks:0.##}/{quiz.TotalMarks:0.##} ({percentage:0.##}%), {(passed ? "Pass" : "Fail")}";
        var userId = User.UserId() ?? 0;
        await Notify(userId, "ResultPublished", "Final quiz result", $"\"{quiz.Title}\": {result}.",
            $"finalquiz:result:{attempt.AssessmentStudentId}", "StudentFinalQuizPerformance", id);
        if (certificate != null)
            await Notify(userId, "ResultPublished", "Certificate earned",
                $"Your Course Completion Certificate for {certificate.CourseName} is ready.",
                $"finalquiz:certificate:{certificate.CertificateId}", "MyCertificates", certificate.CertificateId);
        var student = (await db.StudentNames(new[] { attempt.StudentId })).GetValueOrDefault(attempt.StudentId, "Student");
        var tutorUser = await db.Tutors.Where(t => t.TutorId == quiz.TutorId).Select(t => t.UserId).FirstOrDefaultAsync();
        await Notify(tutorUser, "ResultPublished", "Final quiz submitted", $"{student}, \"{quiz.Title}\": {result}.",
            $"finalquiz:submitted:{attempt.AssessmentStudentId}", "TutorFinalQuizPerformance", attempt.AssessmentStudentId);

        return Ok(new
        {
            message = passed ? "Congratulations, you passed the final quiz." : "Your quiz was submitted. You did not pass this time.",
            quizId = id,
            passed,
            percentage,
            certificateId = certificate?.CertificateId
        });
    }

    [HttpGet("student/{id:int}/performance")]
    [Authorize(Roles = "Student")]
    public async Task<IActionResult> StudentPerformance(int id)
    {
        var attempt = await MyAttempt(id);
        return attempt?.SubmittedAt == null ? NoQuiz() : Ok(await db.Performance(attempt, false));
    }

    // ----------------------------------------------------------- Certificates

    [HttpGet("certificates")]
    [Authorize(Roles = "Student")]
    public async Task<IActionResult> Certificates()
    {
        var studentId = await db.StudentIdOf(User.UserId());
        return Ok(await db.CourseCertificates.AsNoTracking().Where(c => c.StudentId == studentId)
            .OrderByDescending(c => c.CertificateId)
            .Select(c => new
            {
                c.CertificateId, c.CertificateNumber, c.CourseName, c.TutorName, c.StudentName,
                c.ObtainedMarks, c.TotalMarks, c.Percentage, c.IssuedAt
            }).ToListAsync());
    }

    [HttpGet("certificates/{id:int}/pdf")]
    [Authorize(Roles = "Student")]
    public async Task<IActionResult> CertificateFile(int id)
    {
        var studentId = await db.StudentIdOf(User.UserId());
        var certificate = await db.CourseCertificates.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CertificateId == id && c.StudentId == studentId);
        return certificate == null
            ? NotFound(new { message = "Certificate not found." })
            : File(CertificatePdf.Create(certificate), ReportExporter.PdfType, $"{certificate.CertificateNumber}.pdf");
    }

    // ----------------------------------------------------------------- Shared

    private Task<Assessment?> Own(int id, int tutorId) => db.FinalQuizzes().Include(a => a.Topics).Include(a => a.Students)
        .FirstOrDefaultAsync(a => a.AssessmentId == id && a.TutorId == tutorId);

    private Task<List<AssessmentStudent>> Attempts(int tutorId) => db.FinalQuizAttempts().AsNoTracking()
        .Include(s => s.Assessment).Where(s => s.Assessment.TutorId == tutorId).ToListAsync();

    private async Task<AssessmentStudent?> MyAttempt(int quizId)
    {
        var studentId = await db.StudentIdOf(User.UserId());
        return await db.FinalQuizAttempts().Include(s => s.Assessment).FirstOrDefaultAsync(s =>
            s.AssessmentId == quizId && s.StudentId == studentId && s.Assessment.Status != "Draft");
    }

    private Task<List<CourseTopic>> ActiveTopics(List<int> courseIds) => db.CourseTopics.AsNoTracking()
        .Where(t => courseIds.Contains(t.CourseId) && t.Status == "Active")
        .OrderBy(t => t.TopicOrder ?? int.MaxValue).ThenBy(t => t.TopicId).ToListAsync();

    // Replaces the questions of a draft. The marks always follow the number of questions.
    private async Task<string?> Save(Assessment quiz, string? instructions, List<QuizQuestion> questions)
    {
        instructions = string.IsNullOrWhiteSpace(instructions) ? null : instructions.Trim();
        if (instructions?.Length > 2000) return "Instructions can have at most 2000 characters.";
        quiz.Instructions = instructions;
        quiz.TotalMarks = questions.Count;
        quiz.PassingMarks = FinalQuiz.PassingMarks(questions.Count);
        if (quiz.AssessmentId == 0) db.Assessments.Add(quiz);
        else
        {
            quiz.UpdatedAt = DateTime.UtcNow;
            db.QuizQuestions.RemoveRange(await db.QuizQuestions.Where(q => q.AssessmentId == quiz.AssessmentId).ToListAsync());
        }
        var wanted = questions.Select(q => q.TopicId).ToHashSet();
        quiz.Topics.RemoveAll(t => !wanted.Contains(t.TopicId));
        foreach (var topicId in wanted.Except(quiz.Topics.Select(t => t.TopicId)).ToList())
            quiz.Topics.Add(new AssessmentTopic { TopicId = topicId });
        await db.SaveChangesAsync();
        questions.ForEach(q => q.AssessmentId = quiz.AssessmentId);
        db.QuizQuestions.AddRange(questions);
        await db.SaveChangesAsync();
        return null;
    }

    private Task<int?> StudentUser(int studentId) =>
        db.Students.Where(s => s.StudentId == studentId).Select(s => s.UserId).FirstOrDefaultAsync();

    // The quiz is already saved, so a failed notification must not fail the request.
    private async Task Notify(int? userId, string type, string title, string message, string key, string route, int id)
    {
        try
        {
            if (userId is int user)
                await notifications.CreateAsync(user, type, title, message, key, actionRoute: route, actionId: id);
        }
        catch (Exception ex) { logger.LogError(ex, "Final quiz notification {Key} failed.", key); }
    }
}
