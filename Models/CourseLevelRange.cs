namespace HouseofTutorAPI.Models;

/// <summary>Admin fee ranges of a subject for Medium or Advanced (Beginner is on Course).</summary>
public partial class CourseLevelRange
{
    public int CourseId { get; set; }

    public string Level { get; set; } = null!;

    public decimal? VisitingMinHourlyRate { get; set; }

    public decimal? VisitingMaxHourlyRate { get; set; }

    public decimal? NonVisitingMinHourlyRate { get; set; }

    public decimal? NonVisitingMaxHourlyRate { get; set; }
}
