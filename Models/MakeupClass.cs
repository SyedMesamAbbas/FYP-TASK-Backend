using System;
using System.Collections.Generic;

namespace HouseofTutorAPI.Models;

/// <summary>
/// A make-up class a Non-Visiting tutor schedules for the topics a student
/// missed. A student is "required" until they attend it (or are released).
/// </summary>
public partial class MakeupClass
{
    public int MakeupClassId { get; set; }

    public int TutorId { get; set; }

    public int CourseId { get; set; }

    public int StudyGroupId { get; set; }

    public DateOnly ClassDate { get; set; }

    public TimeOnly StartTime { get; set; }

    public TimeOnly EndTime { get; set; }

    // Scheduled | Completed | Cancelled
    public string Status { get; set; } = "Scheduled";

    public string? Remarks { get; set; }

    /// <summary>Present | Absent: whether the tutor held the class.</summary>
    public string TutorStatus { get; set; } = "Present";

    /// <summary>Price on the day attendance was first marked; null = free.</summary>
    public decimal? SessionPrice { get; set; }

    public DateTime? CreatedDate { get; set; }

    public virtual StudyGroup StudyGroup { get; set; } = null!;

    public virtual ICollection<MakeupClassTopic> Topics { get; set; } = new List<MakeupClassTopic>();

    public virtual ICollection<MakeupClassStudent> Students { get; set; } = new List<MakeupClassStudent>();
}