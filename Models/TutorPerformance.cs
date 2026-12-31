using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

// Script: TutorPerformance.sql (app repo root).
namespace HouseofTutorAPI.Models
{
    [Table("Tutor_Performance_Setting")]
    public class TutorPerformanceSetting
    {
        [Key, DatabaseGenerated(DatabaseGeneratedOption.None), Column("setting_id")] public int SettingId { get; set; }
        /// <summary>Classes before this date are never counted.</summary>
        [Column("started_on")] public DateOnly StartedOn { get; set; }
        [Column("grace_minutes")] public int GraceMinutes { get; set; }
        [Column("window_days")] public int WindowDays { get; set; }
        /// <summary>Days to answer a report or to choose a fee.</summary>
        [Column("response_days")] public int ResponseDays { get; set; }
        [Column("absence_warning")] public int AbsenceWarning { get; set; }
        [Column("absence_official")] public int AbsenceOfficial { get; set; }
        [Column("absence_review")] public int AbsenceReview { get; set; }
        [Column("late_warning")] public int LateWarning { get; set; }
        [Column("late_official")] public int LateOfficial { get; set; }
        [Column("min_feedback")] public int MinFeedback { get; set; }
        [Column("min_rating"), Precision(3, 2)] public decimal MinRating { get; set; }
        [Column("min_complaints")] public int MinComplaints { get; set; }
        [Column("improvement_days")] public int ImprovementDays { get; set; }
    }

    /// <summary>Arrival and end of one session (a group arrival is stored once). Pakistan local time.</summary>
    [Table("Class_Session_Timing")]
    public class ClassSessionTiming
    {
        [Key, Column("timing_id")] public int TimingId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("class_date")] public DateOnly ClassDate { get; set; }
        [Column("start_time")] public TimeOnly StartTime { get; set; }
        [Column("end_time")] public TimeOnly EndTime { get; set; }
        [Column("arrived_at", TypeName = "datetime2(0)")] public DateTime? ArrivedAt { get; set; }
        [Column("ended_at", TypeName = "datetime2(0)")] public DateTime? EndedAt { get; set; }
    }

    [Table("Tutor_Incident")]
    public class TutorIncident
    {
        [Key, Column("incident_id")] public int IncidentId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("class_date")] public DateOnly ClassDate { get; set; }
        [Column("start_time")] public TimeOnly StartTime { get; set; }
        [Column("end_time")] public TimeOnly EndTime { get; set; }
        [Column("class_kind", TypeName = "varchar(10)")] public string ClassKind { get; set; } = "individual";
        /// <summary>Absent | Late | LeftEarly</summary>
        [Column("incident_type", TypeName = "varchar(10)")] public string IncidentType { get; set; } = "Late";
        [Column("minutes")] public int Minutes { get; set; }
        /// <summary>Reported | Disputed | Verified | Dismissed</summary>
        [ConcurrencyCheck, Column("status", TypeName = "varchar(10)")] public string Status { get; set; } = "Reported";
        /// <summary>NULL: recorded from the tutor's own arrival or end tap.</summary>
        [Column("reported_by_user_id")] public int? ReportedByUserId { get; set; }
        [Column("report_note")] public string? ReportNote { get; set; }
        [Column("tutor_reply")] public string? TutorReply { get; set; }
        [Column("admin_user_id")] public int? AdminUserId { get; set; }
        [Column("admin_note")] public string? AdminNote { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
        [Column("verified_at", TypeName = "datetime2(0)")] public DateTime? VerifiedAt { get; set; }
    }

    /// <summary>One student's fee for one late class. Choice NULL = not charged yet.</summary>
    [Table("Class_Fee_Choice")]
    public class ClassFeeChoice
    {
        [Key, Column("choice_id")] public int ChoiceId { get; set; }
        /// <summary>individual | group | makeup</summary>
        [Column("class_kind", TypeName = "varchar(10)")] public string ClassKind { get; set; } = "individual";
        [Column("attendance_id")] public int AttendanceId { get; set; }
        [Column("student_id")] public int StudentId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("class_date")] public DateOnly ClassDate { get; set; }
        [Column("start_time")] public TimeOnly StartTime { get; set; }
        [Column("scheduled_minutes")] public int ScheduledMinutes { get; set; }
        [Column("taught_minutes")] public int TaughtMinutes { get; set; }
        [Column("full_amount"), Precision(10, 2)] public decimal FullAmount { get; set; }
        [Column("adjusted_amount"), Precision(10, 2)] public decimal AdjustedAmount { get; set; }
        [Column("satisfied")] public bool? Satisfied { get; set; }
        /// <summary>Full | Adjustment</summary>
        [ConcurrencyCheck, Column("choice", TypeName = "varchar(10)")] public string? Choice { get; set; }
        /// <summary>Payer | Auto</summary>
        [Column("settled_by", TypeName = "varchar(10)")] public string? SettledBy { get; set; }
        [Column("chosen_by_user_id")] public int? ChosenByUserId { get; set; }
        [Column("chosen_at", TypeName = "datetime2(0)")] public DateTime? ChosenAt { get; set; }
        [Column("due_by", TypeName = "datetime2(0)")] public DateTime? DueBy { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
    }

    [Table("Tutor_Warning")]
    public class TutorWarning
    {
        [Key, Column("warning_id")] public int WarningId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        /// <summary>Attendance | Punctuality | Teaching | Safety</summary>
        [Column("category", TypeName = "varchar(15)")] public string Category { get; set; } = "Punctuality";
        [Column("stage")] public int Stage { get; set; }
        [Column("reason")] public string Reason { get; set; } = "";
        [Column("trigger_key", TypeName = "varchar(80)")] public string TriggerKey { get; set; } = "";
        [Column("monitoring_id")] public int? MonitoringId { get; set; }
        [Column("monitoring_until")] public DateOnly MonitoringUntil { get; set; }
        /// <summary>Open | Improved | Escalated</summary>
        [Column("status", TypeName = "varchar(10)")] public string Status { get; set; } = "Open";
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
    }

    public partial class HouseofTutorContext
    {
        public DbSet<TutorPerformanceSetting> TutorPerformanceSettings { get; set; } = null!;
        public DbSet<ClassSessionTiming> ClassSessionTimings { get; set; } = null!;
        public DbSet<TutorIncident> TutorIncidents { get; set; } = null!;
        public DbSet<ClassFeeChoice> ClassFeeChoices { get; set; } = null!;
        public DbSet<TutorWarning> TutorWarnings { get; set; } = null!;
    }
}
