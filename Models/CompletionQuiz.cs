namespace HouseofTutorAPI.Models;

/// <summary>A question of a course completion quiz (an <see cref="Assessment"/> of type CompletionQuiz).</summary>
public sealed class QuizQuestion
{
    public int QuestionId { get; set; }
    public int AssessmentId { get; set; }
    public int TopicId { get; set; }
    public int QuestionOrder { get; set; }
    public string QuestionText { get; set; } = "";
    public string OptionA { get; set; } = "";
    public string OptionB { get; set; } = "";
    public string OptionC { get; set; } = "";
    public string OptionD { get; set; } = "";
    /// <summary>A, B, C or D. Never sent to a student before the quiz is submitted.</summary>
    public string CorrectOption { get; set; } = "";
}

/// <summary>What a student chose. The attempt itself is the Assessment_Student row.</summary>
public sealed class QuizAnswer
{
    public int AnswerId { get; set; }
    public int AssessmentStudentId { get; set; }
    public int QuestionId { get; set; }
    public string SelectedOption { get; set; } = "";
    public bool IsCorrect { get; set; }
}

/// <summary>One per student and course, created together with a passing result.</summary>
public sealed class CourseCertificate
{
    public int CertificateId { get; set; }
    public string CertificateNumber { get; set; } = "";
    public int StudentId { get; set; }
    public int CourseId { get; set; }
    public int TutorId { get; set; }
    public int AssessmentStudentId { get; set; }
    public string StudentName { get; set; } = "";
    public string CourseName { get; set; } = "";
    public string TutorName { get; set; } = "";
    public decimal ObtainedMarks { get; set; }
    public decimal TotalMarks { get; set; }
    public decimal Percentage { get; set; }
    /// <summary>Pakistan time.</summary>
    public DateTime IssuedAt { get; set; }
}
