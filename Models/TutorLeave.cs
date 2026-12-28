using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    /// <summary>A holiday (start to end date) or, when WeekDay is set, a weekly day off.</summary>
    [Table("Tutor_Leave")]
    public class TutorLeave
    {
        [Key, Column("leave_id")] public int LeaveId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("start_date")] public DateOnly StartDate { get; set; }
        [Column("end_date")] public DateOnly? EndDate { get; set; }
        /// <summary>Null times mean the whole day.</summary>
        [Column("start_time")] public TimeOnly? StartTime { get; set; }
        [Column("end_time")] public TimeOnly? EndTime { get; set; }
        [Column("week_day")] public string? WeekDay { get; set; }
        [Column("reason")] public string Reason { get; set; } = "Other";
        [Column("note")] public string? Note { get; set; }
        [Column("created_at")] public DateTime CreatedAt { get; set; }
    }

    public partial class HouseofTutorContext
    {
        public DbSet<TutorLeave> TutorLeaves { get; set; } = null!;
    }
}
