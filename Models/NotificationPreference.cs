namespace HouseofTutorAPI.Models;

public class NotificationPreference
{
    public int PreferenceId { get; set; }

    public int UserId { get; set; }

    public string Category { get; set; } = "";

    public bool IsEnabled { get; set; }
}

public class NotificationPreferenceDto
{
    public string? Category { get; set; }
    public bool IsEnabled { get; set; }
}
