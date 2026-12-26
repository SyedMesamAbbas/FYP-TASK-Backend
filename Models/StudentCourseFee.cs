using System;
using System.Collections.Generic;

namespace HouseofTutorAPI.Models;

public partial class StudentCourseFee
{
    public int FeeId { get; set; }

    public int StudentId { get; set; }

    public int TutorId { get; set; }

    public int CourseId { get; set; }

    public decimal TotalFee { get; set; }

    public DateTime? CreatedDate { get; set; }

    public string FeeResponsibility { get; set; } = null!;

    /// <summary>The enrolment (Request_Group) this fee belongs to.</summary>
    public int? RequestGroupId { get; set; }

    /// <summary>When the course was finalized or left; null while the fee is provisional.</summary>
    public DateTime? FinalizedAt { get; set; }

    /// <summary>Set only on a study group fee; such a row belongs to no enrolment.</summary>
    public int? StudyGroupId { get; set; }

    /// <summary>The number of sessions charged in a study group fee.</summary>
    public int? GroupSessions { get; set; }

    public virtual StudyGroup? StudyGroup { get; set; }

    public virtual RequestGroup? RequestGroup { get; set; }

    public virtual Course Course { get; set; } = null!;

    public virtual ICollection<Payment> Payments { get; set; } = new List<Payment>();

    public virtual Student Student { get; set; } = null!;

    public virtual Tutor Tutor { get; set; } = null!;
}