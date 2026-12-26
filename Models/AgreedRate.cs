using System;

namespace HouseofTutorAPI.Models;

/// <summary>The tutor's hourly rate on the day they accepted one booking.</summary>
public partial class AgreedRate
{
    public int RequestGroupId { get; set; }

    public int TutorId { get; set; }

    public decimal HourlyRate { get; set; }

    /// <summary>1, or 2 in the extended radius; null = a booking older than this table.</summary>
    public decimal? FeeMultiplier { get; set; }

    public DateTime AgreedDate { get; set; }
}
