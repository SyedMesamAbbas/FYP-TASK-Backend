namespace HouseofTutorAPI.Models;

/// <summary>One level a tutor teaches a subject at, with its hourly rate.</summary>
public partial class TutorCourseLevel
{
    public int TutorId { get; set; }

    public int CourseId { get; set; }

    public string Level { get; set; } = null!;

    public decimal HourlyRate { get; set; }
}
