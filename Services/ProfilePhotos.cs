using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// Optional profile photos. They are private uploads under wwwroot, shown through the same signed
/// links as other files. The app gets a ready link wherever a tutor or profile is returned.
/// </summary>
public static class ProfilePhotos
{
    public const string Folder = "ProfileImages";
    public const long MaxBytes = 5 * 1024 * 1024;

    private static ProtectedFiles? _files;

    public static void Use(ProtectedFiles files) => _files = files;

    /// <summary>A link the app can load, or null when there is no photo.</summary>
    public static string? Link(string? stored) =>
        _files != null && ProtectedFiles.CleanPath(stored) is string path ? _files.PhotoLink(path) : null;

    /// <summary>Photo links of the tutors who have one, by tutor id.</summary>
    public static async Task<Dictionary<int, string?>> TutorPhotos(this HouseofTutorContext db)
    {
        var rows = await (
            from t in db.Tutors.AsNoTracking()
            join u in db.Users on t.UserId equals (int?)u.UserId
            where u.ProfileImage != null
            select new { t.TutorId, u.ProfileImage }).ToListAsync();
        return rows.ToDictionary(r => r.TutorId, r => Link(r.ProfileImage));
    }

    /// <summary>JPG or PNG, judged by the first bytes rather than the name the phone sends.</summary>
    public static string? Extension(IFormFile file)
    {
        var head = new byte[8];
        using var stream = file.OpenReadStream();
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        ReadOnlySpan<byte> bytes = head.AsSpan(0, read);
        if (bytes.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return ".jpg";
        return bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 }) ? ".png" : null;
    }
}
