namespace HouseofTutorAPI.Models;

/// <summary>An extra skill of a tutor in one subject, with its optional certificate and diploma.</summary>
public partial class TutorExtraSkill
{
    public int SkillId { get; set; }

    public int TutorId { get; set; }

    public int CourseId { get; set; }

    public string SkillName { get; set; } = null!;

    public bool CertificateDone { get; set; }

    public string? CertificateFileName { get; set; }

    public string? CertificateFilePath { get; set; }

    public bool DiplomaDone { get; set; }

    public string? DiplomaFileName { get; set; }

    public string? DiplomaFilePath { get; set; }

    public DateTime CreatedDate { get; set; }
}
