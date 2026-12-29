using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    /// <summary>One monitoring case. Admin only: never return it from tutor, student or parent endpoints.</summary>
    [Table("Tutor_Monitoring")]
    public class TutorMonitoring
    {
        [Key, Column("monitoring_id")] public int MonitoringId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("started_by_user_id")] public int StartedByUserId { get; set; }
        [Column("reason", TypeName = "varchar(80)")] public string Reason { get; set; } = null!;
        [Column("description")] public string Description { get; set; } = null!;
        /// <summary>Low | Medium | High</summary>
        [Column("priority", TypeName = "varchar(10)")] public string Priority { get; set; } = "Medium";
        [Column("start_date")] public DateOnly StartDate { get; set; }
        [Column("end_date")] public DateOnly? EndDate { get; set; }
        /// <summary>Active | UnderReview | Suspended | Cleared (closed for good)</summary>
        [ConcurrencyCheck, Column("status", TypeName = "varchar(20)")] public string Status { get; set; } = "Active";
        [Column("resolution")] public string? Resolution { get; set; }
        [Column("resolved_at", TypeName = "datetime2(0)")] public DateTime? ResolvedAt { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
        [Column("updated_at", TypeName = "datetime2(0)")] public DateTime UpdatedAt { get; set; }

        public Tutor Tutor { get; set; } = null!;
        public List<TutorMonitoringHistory> History { get; set; } = new();
    }

    /// <summary>Append-only: status changes, notes, edits and the tutor's own profile changes.</summary>
    [Table("Tutor_Monitoring_History")]
    public class TutorMonitoringHistory
    {
        [Key, Column("history_id")] public int HistoryId { get; set; }
        [Column("monitoring_id")] public int MonitoringId { get; set; }
        /// <summary>Started | StatusChange | Note | Edited | ProfileChange</summary>
        [Column("entry_type", TypeName = "varchar(20)")] public string EntryType { get; set; } = null!;
        [Column("previous_status", TypeName = "varchar(20)")] public string? PreviousStatus { get; set; }
        [Column("new_status", TypeName = "varchar(20)")] public string? NewStatus { get; set; }
        [Column("details")] public string Details { get; set; } = null!;
        [Column("changed_by_user_id")] public int ChangedByUserId { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }

        [ForeignKey(nameof(MonitoringId))] public TutorMonitoring Monitoring { get; set; } = null!;
    }

    public partial class HouseofTutorContext
    {
        public DbSet<TutorMonitoring> TutorMonitorings { get; set; } = null!;
        public DbSet<TutorMonitoringHistory> TutorMonitoringHistories { get; set; } = null!;
    }
}
