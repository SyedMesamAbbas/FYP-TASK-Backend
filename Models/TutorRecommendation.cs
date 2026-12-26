namespace HouseofTutorAPI.Models;

/// <summary>A tutor recommended by one student to another, or the question asking for one.</summary>
public class TutorRecommendation
{
    public int RecommendationId { get; set; }

    public int ReceiverStudentId { get; set; }

    public int RecommenderStudentId { get; set; }

    public int CourseId { get; set; }

    public int? TutorId { get; set; }

    public string? Message { get; set; }

    /// <summary>Asked, Recommended or Declined.</summary>
    public string Status { get; set; } = null!;

    public DateTime? AskedDate { get; set; }

    public DateTime? RecommendedDate { get; set; }
}
