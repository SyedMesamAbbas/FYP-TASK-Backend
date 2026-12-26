using System;

namespace HouseofTutorAPI.Models;

/// <summary>A message from the admin to everyone or to one role.</summary>
public partial class Announcement
{
    public int AnnouncementId { get; set; }

    public string Title { get; set; } = null!;

    public string Message { get; set; } = null!;

    // All | Student | Tutor | Parent
    public string Audience { get; set; } = "All";

    public DateTime CreatedDate { get; set; }
}
