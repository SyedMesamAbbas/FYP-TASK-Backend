using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    // Restriction of one course of a tutor. Script: CourseRestrictions.sql. All times are UTC.

    [Table("Course_Restriction")]
    public class CourseRestriction
    {
        [Key, Column("restriction_id")] public int RestrictionId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("course_id")] public int CourseId { get; set; }
        [Column("source", TypeName = "varchar(10)")] public string Source { get; set; } = "";
        [Column("reason")] public string Reason { get; set; } = "";
        [Column("start_at", TypeName = "datetime2(0)")] public DateTime StartAt { get; set; }
        [Column("end_at", TypeName = "datetime2(0)")] public DateTime? EndAt { get; set; }
        [ConcurrencyCheck, Column("ended_at", TypeName = "datetime2(0)")] public DateTime? EndedAt { get; set; }
        [Column("end_type", TypeName = "varchar(10)")] public string? EndType { get; set; }
        [Column("ended_by_user_id")] public int? EndedByUserId { get; set; }
        [Column("end_note")] public string? EndNote { get; set; }
        [Column("created_by_user_id")] public int? CreatedByUserId { get; set; }
        [Column("average_rating", TypeName = "decimal(3,2)")] public decimal? AverageRating { get; set; }
        [Column("rating_count")] public int RatingCount { get; set; }
        [Column("complaint_count")] public int ComplaintCount { get; set; }
        [Column("request_status", TypeName = "varchar(10)")] public string? RequestStatus { get; set; }
        [Column("request_message")] public string? RequestMessage { get; set; }
        [Column("request_reply")] public string? RequestReply { get; set; }
        [Column("requested_at", TypeName = "datetime2(0)")] public DateTime? RequestedAt { get; set; }
    }

    [Table("Course_Restriction_History")]
    public class CourseRestrictionHistory
    {
        [Key, Column("history_id")] public int HistoryId { get; set; }
        [Column("restriction_id")] public int RestrictionId { get; set; }
        [Column("action", TypeName = "varchar(30)")] public string Action { get; set; } = "";
        [Column("details")] public string Details { get; set; } = "";
        [Column("changed_by_user_id")] public int? ChangedByUserId { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }

        [ForeignKey(nameof(RestrictionId))] public CourseRestriction Restriction { get; set; } = null!;
    }

    [Table("Course_Restriction_Setting")]
    public class CourseRestrictionSetting
    {
        [Key, Column("setting_id"), DatabaseGenerated(DatabaseGeneratedOption.None)] public byte SettingId { get; set; } = 1;
        [Column("auto_enabled")] public bool AutoEnabled { get; set; }
        [Column("min_feedback")] public int MinFeedback { get; set; } = 5;
        [Column("min_rating", TypeName = "decimal(3,2)")] public decimal MinRating { get; set; } = 2.5m;
        [Column("feedback_days")] public int FeedbackDays { get; set; } = 90;
        [Column("failures_needed")] public int FailuresNeeded { get; set; } = 2;
        [Column("days_between")] public int DaysBetween { get; set; } = 7;
        [Column("min_complaints")] public int MinComplaints { get; set; } = 2;
        [Column("complaint_days")] public int ComplaintDays { get; set; } = 90;
        [Column("restriction_days")] public int? RestrictionDays { get; set; } = 30;
        [Column("updated_by_user_id")] public int? UpdatedByUserId { get; set; }
        [Column("updated_at", TypeName = "datetime2(0)")] public DateTime? UpdatedAt { get; set; }
    }

    [Table("Course_Performance_Check"), PrimaryKey(nameof(TutorId), nameof(CourseId))]
    public class CoursePerformanceCheck
    {
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("course_id")] public int CourseId { get; set; }
        [Column("fail_count")] public int FailCount { get; set; }
        [Column("last_failed_at", TypeName = "datetime2(0)")] public DateTime? LastFailedAt { get; set; }
        [Column("evidence_since", TypeName = "datetime2(0)")] public DateTime? EvidenceSince { get; set; }
    }

    [Table("Course_Restriction_Stay"), PrimaryKey(nameof(RestrictionId), nameof(StudentId))]
    public class CourseRestrictionStay
    {
        [Column("restriction_id")] public int RestrictionId { get; set; }
        [Column("student_id")] public int StudentId { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
    }

    public partial class HouseofTutorContext
    {
        public DbSet<CourseRestriction> CourseRestrictions { get; set; } = null!;
        public DbSet<CourseRestrictionHistory> CourseRestrictionHistories { get; set; } = null!;
        public DbSet<CourseRestrictionSetting> CourseRestrictionSettings { get; set; } = null!;
        public DbSet<CoursePerformanceCheck> CoursePerformanceChecks { get; set; } = null!;
        public DbSet<CourseRestrictionStay> CourseRestrictionStays { get; set; } = null!;
    }
}
