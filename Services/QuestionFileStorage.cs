namespace HouseofTutorAPI.Services;

/// <summary>
/// The tutor's question paper for an assessment: at most one file, kept outside wwwroot
/// in a folder named after the assessment, so the database needs no new column.
/// </summary>
public sealed class QuestionFileStorage
{
    private readonly string root;
    public QuestionFileStorage(IWebHostEnvironment env) =>
        root = Path.Combine(env.ContentRootPath, "PrivateUploads", "Questions");

    private string Folder(int assessmentId) => Path.Combine(root, assessmentId.ToString());

    private const string Uploading = ".uploading";

    /// <summary>Full path of the newest file, or null if none was attached.</summary>
    public string? Find(int assessmentId) =>
        Directory.Exists(Folder(assessmentId))
            ? Directory.EnumerateFiles(Folder(assessmentId))
                .Where(f => !f.EndsWith(Uploading, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault()
            : null;

    public string? Name(int assessmentId) => Path.GetFileName(Find(assessmentId));

    /// <summary>Replaces any earlier file. Validate with SubmissionStorage.Validate first.</summary>
    public async Task Save(int assessmentId, IFormFile file)
    {
        var name = Path.GetFileName(file.FileName);
        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length > 100) name = stem[..100] + extension;

        Directory.CreateDirectory(Folder(assessmentId));
        var target = Path.Combine(Folder(assessmentId), name);
        var temporary = Path.Combine(Folder(assessmentId), Guid.NewGuid().ToString("N") + Uploading);
        try
        {
            // The earlier file stays until the new one is completely written and in place.
            await using (var stream = File.Create(temporary))
                await file.CopyToAsync(stream);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }

        foreach (var old in Directory.EnumerateFiles(Folder(assessmentId)))
        {
            if (old.EndsWith(Uploading, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(old), name, StringComparison.OrdinalIgnoreCase)) continue;
            // A file being downloaded right now cannot be removed; Find still returns the newer one.
            try { File.Delete(old); }
            catch (IOException) { }
        }
    }

    public void Delete(int assessmentId)
    {
        if (Directory.Exists(Folder(assessmentId))) Directory.Delete(Folder(assessmentId), true);
    }
}