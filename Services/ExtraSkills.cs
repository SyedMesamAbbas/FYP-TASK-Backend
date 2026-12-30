using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

public class ExtraSkillDto
{
    // Set when editing a skill that is already saved.
    public int? SkillId { get; set; }

    public string? SkillName { get; set; }

    public bool CertificateDone { get; set; }

    // May be left out when the saved certificate stays.
    public IFormFile? CertificateFile { get; set; }

    public bool DiplomaDone { get; set; }

    // May be left out when the saved transcript stays.
    public IFormFile? DiplomaFile { get; set; }
}

public class SaveExtraSkillsDto
{
    // How many skills the app sent. A mismatch means the upload was damaged, so nothing is changed.
    public int? SkillCount { get; set; }

    public List<ExtraSkillDto>? Skills { get; set; }
}

public sealed record ExtraSkillInfo(int skill_id, int course_id, string course_name, string skill_name,
    bool certificate_done, string? certificate_file_name, string? certificate_file_path,
    bool diploma_done, string? diploma_file_name, string? diploma_file_path);

/// <summary>Optional extra skills, certificates and diplomas a tutor adds to a subject.</summary>
public static class ExtraSkills
{
    public const int MaxPerSubject = 10;
    public const int MaxNameLength = 150;
    public const string Folder = "/uploads/tutor-extra-skills/";

    public static Task<List<TutorExtraSkill>> SubjectSkills(this HouseofTutorContext db, int tutorId, int courseId) =>
        db.TutorExtraSkills.Where(s => s.TutorId == tutorId && s.CourseId == courseId).ToListAsync();

    /// <summary>
    /// What is wrong with the skills sent, or null. `saved` are the subject's saved skills;
    /// `keepOthers` says the ones not sent will stay.
    /// </summary>
    public static string? Check(IReadOnlyCollection<ExtraSkillDto> sent, IReadOnlyCollection<TutorExtraSkill> saved,
        bool keepOthers)
    {
        var sentIds = sent.Where(s => s.SkillId != null).Select(s => s.SkillId!.Value).ToList();
        if (sentIds.Distinct().Count() != sentIds.Count || sentIds.Any(id => saved.All(s => s.SkillId != id)))
            return "This extra skill was not found in your subject. Refresh and try again.";

        var staying = keepOthers ? saved.Where(s => !sentIds.Contains(s.SkillId)).ToList() : new();
        if (sent.Count + staying.Count > MaxPerSubject)
            return $"You can add at most {MaxPerSubject} extra skills to a subject.";

        var names = staying.Select(s => s.SkillName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in sent)
        {
            var name = item.SkillName?.Trim() ?? "";
            if (name.Length is 0 or > MaxNameLength)
                return $"Enter a name for every extra skill (maximum {MaxNameLength} characters).";
            if (!names.Add(name)) return $"The extra skill \"{name}\" is added more than once.";

            var row = saved.FirstOrDefault(s => s.SkillId == item.SkillId);
            var error = CheckFile(item.CertificateDone, item.CertificateFile, row?.CertificateFilePath, "certificate", name)
                ?? CheckFile(item.DiplomaDone, item.DiplomaFile, row?.DiplomaFilePath, "diploma transcript", name);
            if (error != null) return error;
        }

        return null;
    }

    private static string? CheckFile(bool done, IFormFile? file, string? savedPath, string what, string skill)
    {
        if (!done) return null;
        if (file == null) return savedPath == null ? $"Upload the {what} for {skill}." : null;
        return SubmissionStorage.Validate(new[] { file });
    }

    /// <summary>
    /// Puts checked skills on the context (does not save). New files are written and added to `written`,
    /// to delete if saving fails. Returns the files no longer used, to delete after saving.
    /// </summary>
    public static async Task<List<string>> SetExtraSkills(this HouseofTutorContext db, string webRoot,
        int tutorId, int courseId, IReadOnlyCollection<ExtraSkillDto> sent,
        IReadOnlyCollection<TutorExtraSkill> saved, bool keepOthers, List<string> written)
    {
        var unused = new List<string>();

        void Drop(string? path)
        {
            if (path != null) unused.Add(FullPath(webRoot, path));
        }

        if (!keepOthers)
            foreach (var row in saved.Where(s => sent.All(x => x.SkillId != s.SkillId)))
            {
                Drop(row.CertificateFilePath);
                Drop(row.DiplomaFilePath);
                db.TutorExtraSkills.Remove(row);
            }

        async Task<(string? Name, string? Path)> Document(bool done, IFormFile? file, string? name, string? path)
        {
            if (done && file == null) return (name, path);
            Drop(path);
            return done ? await Write(webRoot, tutorId, courseId, file!, written) : (null, null);
        }

        foreach (var item in sent)
        {
            var row = saved.FirstOrDefault(s => s.SkillId == item.SkillId);
            if (row == null)
            {
                row = new TutorExtraSkill { TutorId = tutorId, CourseId = courseId, CreatedDate = PakistanTime.Now() };
                db.TutorExtraSkills.Add(row);
            }

            row.SkillName = item.SkillName!.Trim();
            row.CertificateDone = item.CertificateDone;
            (row.CertificateFileName, row.CertificateFilePath) = await Document(
                item.CertificateDone, item.CertificateFile, row.CertificateFileName, row.CertificateFilePath);
            row.DiplomaDone = item.DiplomaDone;
            (row.DiplomaFileName, row.DiplomaFilePath) = await Document(
                item.DiplomaDone, item.DiplomaFile, row.DiplomaFileName, row.DiplomaFilePath);
        }

        return unused;
    }

    private static async Task<(string?, string?)> Write(string webRoot, int tutorId, int courseId,
        IFormFile file, List<string> written)
    {
        var original = Path.GetFileName(file.FileName);
        if (original.Length > 200) original = original[^200..];

        var path = $"{Folder}Tutor_{tutorId}_Course_{courseId}_{Guid.NewGuid():N}" +
            Path.GetExtension(original).ToLowerInvariant();
        var full = FullPath(webRoot, path);

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        written.Add(full);
        await using var stream = new FileStream(full, FileMode.CreateNew, FileAccess.Write);
        await file.CopyToAsync(stream);
        return (original, path);
    }

    private static string FullPath(string webRoot, string path) =>
        Path.Combine(webRoot, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    /// <summary>A file that cannot be deleted is left behind; the saved data is already correct.</summary>
    public static void DeleteFiles(IEnumerable<string> fullPaths)
    {
        foreach (var path in fullPaths)
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Skills of each tutor. Students get only the subjects the Admin has verified.</summary>
    public static async Task<Dictionary<int, List<ExtraSkillInfo>>> ExtraSkillsFor(this HouseofTutorContext db,
        IReadOnlyCollection<int> tutorIds, bool verifiedOnly)
    {
        var rows = await (
            from s in db.TutorExtraSkills.AsNoTracking()
            join tc in db.TutorCourses on new { s.TutorId, s.CourseId } equals new { tc.TutorId, tc.CourseId }
            join c in db.Courses on s.CourseId equals c.CourseId
            where tutorIds.Contains(s.TutorId) && (!verifiedOnly || tc.GradeVerificationStatus == "Verified")
            orderby c.CourseTitle, s.SkillId
            select new { Skill = s, c.CourseTitle }).ToListAsync();

        return rows.GroupBy(r => r.Skill.TutorId).ToDictionary(g => g.Key, g => g.Select(r => new ExtraSkillInfo(
            r.Skill.SkillId, r.Skill.CourseId, r.CourseTitle, r.Skill.SkillName,
            r.Skill.CertificateDone, r.Skill.CertificateFileName, r.Skill.CertificateFilePath,
            r.Skill.DiplomaDone, r.Skill.DiplomaFileName, r.Skill.DiplomaFilePath)).ToList());
    }

    /// <summary>The owner, or a student when the tutor and subject can appear in the tutor search.</summary>
    public static Task<bool> MaySeeExtraSkillFile(this HouseofTutorContext db, string path, int userId) => (
        from s in db.TutorExtraSkills
        join tc in db.TutorCourses on new { s.TutorId, s.CourseId } equals new { tc.TutorId, tc.CourseId }
        join t in db.Tutors on s.TutorId equals t.TutorId
        join u in db.Users on t.UserId equals u.UserId
        where (s.CertificateFilePath == path || s.DiplomaFilePath == path)
            && (t.UserId == userId
                || (tc.GradeVerificationStatus == "Verified"
                    && (t.Status == "Approved" || t.Status == "Active")
                    && u.AccountStatus == "Active"
                    && db.Students.Any(x => x.UserId == userId)))
        select s.SkillId).AnyAsync();
}
