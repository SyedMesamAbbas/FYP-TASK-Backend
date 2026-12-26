namespace HouseofTutorAPI.Services;

/// <summary>The password rules, shared by sign up and change password.</summary>
public static class PasswordRules
{
    /// <summary>Returns what is wrong with the password, or null when it is fine.</summary>
    public static string? Problem(string password)
    {
        if (password.Length < 8)
            return "Password must be at least 8 characters long.";
        if (password.Length > 100)
            return "Password can be at most 100 characters long.";
        if (!password.Any(char.IsUpper))
            return "Password must contain at least one capital letter (A-Z).";
        if (!password.Any(char.IsLower))
            return "Password must contain at least one small letter (a-z).";
        if (!password.Any(char.IsDigit))
            return "Password must contain at least one number (0-9).";
        if (!password.Any(c => !char.IsLetterOrDigit(c)))
            return "Password must contain at least one special character (@, #, $, !, etc.).";
        return null;
    }
}

public class ChangePasswordDto
{
    public string? OldPassword { get; set; }
    public string? NewPassword { get; set; }
}
