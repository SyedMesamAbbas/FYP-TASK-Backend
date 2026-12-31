using Microsoft.AspNetCore.DataProtection;

namespace HouseofTutorAPI.Services;

/// <summary>
/// Everything in wwwroot is a private upload (payment proofs, transcripts, course content), so
/// a file is served only through a short-lived link that GET /api/Files/link gives to people
/// who may see it. The link works in an Image component and in the phone's browser, which
/// cannot send the login token.
/// </summary>
public sealed class ProtectedFiles
{
    public const string LinkParameter = "link";
    private static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SignupLifetime = TimeSpan.FromHours(1);

    private readonly ITimeLimitedDataProtector _files;
    private readonly ITimeLimitedDataProtector _signup;

    public ProtectedFiles(IDataProtectionProvider provider)
    {
        _files = provider.CreateProtector("HouseofTutor.FileLink").ToTimeLimitedDataProtector();
        _signup = provider.CreateProtector("HouseofTutor.SignupLocation").ToTimeLimitedDataProtector();
    }

    /// <summary>Stored value (path, or full URL) as a clean path: "/PaymentProofs/x.jpg". Null when not usable.</summary>
    public static string? CleanPath(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var text = stored.Trim().Replace('\\', '/');
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
            text = Uri.UnescapeDataString(uri.AbsolutePath);
        }
        text = "/" + text.TrimStart('/');
        return text.Contains("..") || text.Contains("//") ? null : text;
    }

    /// <summary>The path with a signature that expires; the caller has checked access.</summary>
    public string Link(string cleanPath) =>
        string.Join('/', cleanPath.Split('/').Select(Uri.EscapeDataString))
        + $"?{LinkParameter}=" + Uri.EscapeDataString(_files.Protect(cleanPath, LinkLifetime));

    /// <summary>A profile photo stays loadable while a list is open; it shows only a face.</summary>
    public string PhotoLink(string cleanPath) =>
        string.Join('/', cleanPath.Split('/').Select(Uri.EscapeDataString))
        + $"?{LinkParameter}=" + Uri.EscapeDataString(_files.Protect(cleanPath, TimeSpan.FromHours(12)));

    public bool HasValidLink(HttpRequest request) =>
        Read(_files, request.Query[LinkParameter]) is string path
        && string.Equals(path, request.Path.Value, StringComparison.Ordinal);

    /// <summary>Lets a user who has just registered, and is not signed in yet, save their own location.</summary>
    public string SignupToken(int userId) => _signup.Protect(userId.ToString(), SignupLifetime);

    public int? SignupUser(string? token) => int.TryParse(Read(_signup, token), out var id) ? id : null;

    private static string? Read(ITimeLimitedDataProtector protector, string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try { return protector.Unprotect(token); }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }
}
