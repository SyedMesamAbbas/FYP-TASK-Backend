using System;

namespace HouseofTutorAPI.Models;

/// <summary>A student invited to a make-up class.</summary>
public partial class MakeupClassStudent
{
    public int MakeupStudentId { get; set; }

    public int MakeupClassId { get; set; }

    public int StudentId { get; set; }

    // Invited | Rejected (released / cancelled)
    public string InvitationStatus { get; set; } = "Invited";

    // Present | Absent | Late | Excused (filled when the class is completed)
    public string? AttendanceStatus { get; set; }

    public DateTime? SelectedDate { get; set; }

    public string? Remarks { get; set; }

    /// <summary>The group fee this was billed in; see GroupBilling for the special values.</summary>
    public int? GroupFeeId { get; set; }

    // Pending | Accepted | Rejected; null = the student was not asked (older classes)
    public string? VerificationStatus { get; set; }

    public string? RejectionReason { get; set; }

    public DateTime? SubmittedDate { get; set; }

    public DateTime? VerifiedDate { get; set; }

    /// <summary>Admin's final decision or correction of this record.</summary>
    public int? AdminUserId { get; set; }

    public string? AdminNote { get; set; }

    public DateTime? AdminDate { get; set; }

    public virtual MakeupClass MakeupClass { get; set; } = null!;
}