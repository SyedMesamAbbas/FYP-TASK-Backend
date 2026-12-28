namespace HouseofTutorAPI.Services;

/// <summary>Assignment files live outside wwwroot, so they are only reachable through an authorized API.</summary>
public sealed class SubmissionStorage
{
    public const int MaxFiles = 5;
    public const long MaxBytes = 10 * 1024 * 1024;

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png"
    };

    private readonly string root;
    public SubmissionStorage(IWebHostEnvironment env) =>
        root = Path.Combine(env.ContentRootPath, "PrivateUploads", "Submissions");

    public static string? Validate(IReadOnlyCollection<IFormFile> files)
    {
        if (files.Count == 0) return "Choose at least one file.";
        if (files.Count > MaxFiles) return $"Upload at most {MaxFiles} files.";
        foreach (var file in files)
        {
            var name = Path.GetFileName(file.FileName);
            if (file.Length == 0) return $"{name} is empty.";
            if (file.Length > MaxBytes) return $"{name} is larger than 10 MB.";
            if (!Types.ContainsKey(Path.GetExtension(name)))
                return $"{name}: allowed types are {string.Join(", ", Types.Keys)}.";
            if (!ContentMatches(file, Path.GetExtension(name).ToLowerInvariant()))
                return $"{name}: the file content does not match its type.";
        }
        return null;
    }

    /// <summary>
    /// Checks the first bytes of the file. The MIME type sent by a client is only a claim
    /// (the app sends a generic one), so the content itself is checked.
    /// </summary>
    private static bool ContentMatches(IFormFile file, string extension)
    {
        var buffer = new byte[1024];
        using var stream = file.OpenReadStream();
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        ReadOnlySpan<byte> head = buffer.AsSpan(0, read);

        return extension switch
        {
            ".pdf" => head.IndexOf("%PDF-"u8) >= 0,
            ".jpg" or ".jpeg" => head.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }),
            ".png" => head.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 }),
            _ => false
        };
    }

    /// <summary>The stored name is random; the user's file name is only kept as a label.</summary>
    public async Task<(string Stored, string Original, string ContentType)> Save(IFormFile file)
    {
        Directory.CreateDirectory(root);
        var original = Path.GetFileName(file.FileName);
        if (original.Length > 200) original = original[^200..];
        var extension = Path.GetExtension(original).ToLowerInvariant();
        var stored = Guid.NewGuid().ToString("N") + extension;
        await using var target = File.Create(Path.Combine(root, stored));
        await file.CopyToAsync(target);
        return (stored, original, Types[extension]);
    }

    public string? Find(string storedName)
    {
        var path = Path.Combine(root, Path.GetFileName(storedName));
        return File.Exists(path) ? path : null;
    }

    public void Delete(string storedName)
    {
        var path = Find(storedName);
        if (path != null) File.Delete(path);
    }
}
















































//namespace HouseofTutorAPI.Services;

///// <summary>Assignment files live outside wwwroot, so they are only reachable through an authorized API.</summary>
//public sealed class SubmissionStorage
//{
//    public const int MaxFiles = 5;
//    public const long MaxBytes = 10 * 1024 * 1024;

//    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
//    {
//        [".pdf"] = "application/pdf",
//        [".jpg"] = "image/jpeg",
//        [".jpeg"] = "image/jpeg",
//        [".png"] = "image/png"
//    };

//    private readonly string root;
//    public SubmissionStorage(IWebHostEnvironment env) =>
//        root = Path.Combine(env.ContentRootPath, "PrivateUploads", "Submissions");

//    public static string? Validate(IReadOnlyCollection<IFormFile> files)
//    {
//        if (files.Count == 0) return "Choose at least one file.";
//        if (files.Count > MaxFiles) return $"Upload at most {MaxFiles} files.";
//        foreach (var file in files)
//        {
//            var name = Path.GetFileName(file.FileName);
//            if (file.Length == 0) return $"{name} is empty.";
//            if (file.Length > MaxBytes) return $"{name} is larger than 10 MB.";
//            if (!Types.ContainsKey(Path.GetExtension(name)) || !ContentMatches(file))
//                return $"{name}: only PDF, JPG, JPEG and PNG files are allowed.";
//        }
//        return null;
//    }

//    /// <summary>The first bytes must fit the extension, so a renamed Word file is refused.</summary>
//    private static bool ContentMatches(IFormFile file)
//    {
//        byte[] start = Path.GetExtension(file.FileName).ToLowerInvariant() switch
//        {
//            ".pdf" => "%PDF"u8.ToArray(),
//            ".png" => new byte[] { 0x89, 0x50, 0x4E, 0x47 },
//            _ => new byte[] { 0xFF, 0xD8, 0xFF }
//        };
//        var head = new byte[start.Length];
//        using var stream = file.OpenReadStream();
//        return stream.ReadAtLeast(head, head.Length, false) == head.Length && head.AsSpan().SequenceEqual(start);
//    }

//    /// <summary>The stored name is random; the user's file name is only kept as a label.</summary>
//    public async Task<(string Stored, string Original, string ContentType)> Save(IFormFile file)
//    {
//        Directory.CreateDirectory(root);
//        var original = Path.GetFileName(file.FileName);
//        if (original.Length > 200) original = original[^200..];
//        var extension = Path.GetExtension(original).ToLowerInvariant();
//        var stored = Guid.NewGuid().ToString("N") + extension;
//        await using var target = File.Create(Path.Combine(root, stored));
//        await file.CopyToAsync(target);
//        return (stored, original, Types[extension]);
//    }

//    public string? Find(string storedName)
//    {
//        var path = Path.Combine(root, Path.GetFileName(storedName));
//        return File.Exists(path) ? path : null;
//    }

//    public void Delete(string storedName)
//    {
//        var path = Find(storedName);
//        if (path != null) File.Delete(path);
//    }
//}
