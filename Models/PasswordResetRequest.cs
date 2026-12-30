namespace HouseofTutorAPI.Models;

public class PasswordResetRequest
{
    public int ResetId { get; set; }

    public int UserId { get; set; }

    // The user reads this code to the Admin on the phone.
    public string CallCode { get; set; } = "";

    // Hash of the secret that only the requesting phone has.
    public string SecretHash { get; set; } = "";

    // Pending, Approved, Rejected or Used
    public string Status { get; set; } = "Pending";

    public DateTime CreatedAt { get; set; }

    public DateTime? DecidedAt { get; set; }

    public int? DecidedByUserId { get; set; }

    public string? Remarks { get; set; }
}

public class PasswordResetStartDto
{
    public string? Email { get; set; }
    public string? Cnic { get; set; }
    public string? Phone { get; set; }
}

public class PasswordResetSecretDto
{
    public string? Secret { get; set; }
}

public class PasswordResetFinishDto
{
    public string? Secret { get; set; }
    public string? NewPassword { get; set; }
}

public class PasswordResetDecisionDto
{
    public bool Approve { get; set; }
    public string? Remarks { get; set; }
}
