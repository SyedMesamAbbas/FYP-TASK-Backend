namespace HouseofTutorAPI.Models;

public class StudyMaterial
{
    public int MaterialId { get; set; }

    public int TutorId { get; set; }

    public int CourseId { get; set; }

    // Empty means the file is about the whole course.
    public int? TopicId { get; set; }

    public string Title { get; set; } = "";

    public string? Description { get; set; }

    public string OriginalName { get; set; } = "";

    // Never sent to the app.
    public string StoredName { get; set; } = "";

    public string ContentType { get; set; } = "";

    public int SizeBytes { get; set; }

    public DateTime UploadedAt { get; set; }
}

public class StudyMaterialForm
{
    public int CourseId { get; set; }
    public int? TopicId { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public IFormFile? File { get; set; }
}
