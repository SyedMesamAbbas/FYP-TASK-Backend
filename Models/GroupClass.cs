using System;
using System.Collections.Generic;

namespace HouseofTutorAPI.Models;

/// <summary>
/// One conducted LT (Non-Visiting) group study class: the topics covered and
/// the attendance of every student in the group.
/// </summary>
public partial class GroupClass
{
    public int GroupClassId { get; set; }

    public int StudyGroupId { get; set; }

    public int TutorId { get; set; }

    public int CourseId { get; set; }

    public DateOnly ClassDate { get; set; }

    public TimeOnly StartTime { get; set; }

    public TimeOnly EndTime { get; set; }

    // Scheduled | Completed | Cancelled
    public string Status { get; set; } = "Scheduled";

    public string? Remarks { get; set; }

    /// <summary>Present | Absent: whether the tutor held the class.</summary>
    public string TutorStatus { get; set; } = "Present";

    /// <summary>Price on the day attendance was first marked; null = not charged to the group.</summary>
    public decimal? SessionPrice { get; set; }

    /// <summary>The class was already paid in the group creator's course fee.</summary>
    public bool ChargedIndividually { get; set; }

    public DateTime? CreatedDate { get; set; }

    public virtual StudyGroup StudyGroup { get; set; } = null!;

    public virtual ICollection<GroupClassTopic> Topics { get; set; } = new List<GroupClassTopic>();

    public virtual ICollection<GroupClassAttendance> Attendance { get; set; } = new List<GroupClassAttendance>();
}