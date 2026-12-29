using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    /// <summary>A student's study time, goals and reminder choices.</summary>
    [Table("Study_Preference")]
    public class StudyPreference
    {
        [Key, DatabaseGenerated(DatabaseGeneratedOption.None), Column("student_id")] public int StudentId { get; set; }
        [Column("daily_minutes")] public int DailyMinutes { get; set; }
        /// <summary>For example "Mon,Tue,Wed".</summary>
        [Column("study_days", TypeName = "varchar(30)")] public string StudyDays { get; set; } = "";
        [Column("preferred_time")] public TimeOnly? PreferredTime { get; set; }
        [Column("weekly_goal_minutes")] public int WeeklyGoalMinutes { get; set; }
        [Column("target_date")] public DateOnly? TargetDate { get; set; }
        [Column("remind_daily")] public bool RemindDaily { get; set; } = true;
        [Column("remind_weekly")] public bool RemindWeekly { get; set; } = true;
        [Column("remind_assessments")] public bool RemindAssessments { get; set; } = true;
        [Column("remind_revision")] public bool RemindRevision { get; set; } = true;
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
        [Column("updated_at", TypeName = "datetime2(0)")] public DateTime UpdatedAt { get; set; }
    }

    /// <summary>One self-study task. It is never attendance and never marks a topic as taught.</summary>
    [Table("Study_Task")]
    public class StudyTask
    {
        [Key, Column("study_task_id")] public int StudyTaskId { get; set; }
        [Column("student_id")] public int StudentId { get; set; }
        [Column("course_id")] public int CourseId { get; set; }
        [Column("topic_id")] public int TopicId { get; set; }
        /// <summary>Study | Practice | Revision</summary>
        [Column("activity", TypeName = "varchar(20)")] public string Activity { get; set; } = "Study";
        [Column("task_date")] public DateOnly TaskDate { get; set; }
        [Column("minutes")] public int Minutes { get; set; }
        /// <summary>High | Medium | Low</summary>
        [Column("priority", TypeName = "varchar(10)")] public string Priority { get; set; } = "Medium";
        /// <summary>Pending | Completed | Rescheduled (replaced by a later task) | Removed (subject or topic ended)</summary>
        [ConcurrencyCheck, Column("status", TypeName = "varchar(20)")] public string Status { get; set; } = "Pending";
        [Column("reason")] public string Reason { get; set; } = "";
        /// <summary>The student chose this date, so the planner never moves it.</summary>
        [Column("is_fixed")] public bool IsFixed { get; set; }
        [Column("rescheduled_from_task_id")] public int? RescheduledFromTaskId { get; set; }
        [Column("recommendation_id")] public int? RecommendationId { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
        [Column("completed_at", TypeName = "datetime2(0)")] public DateTime? CompletedAt { get; set; }
        [Column("updated_at", TypeName = "datetime2(0)")] public DateTime UpdatedAt { get; set; }
    }

    /// <summary>Advice from a tutor that the student accepts or dismisses.</summary>
    [Table("Study_Recommendation")]
    public class StudyRecommendation
    {
        [Key, Column("recommendation_id")] public int RecommendationId { get; set; }
        [Column("student_id")] public int StudentId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("course_id")] public int CourseId { get; set; }
        [Column("topic_id")] public int? TopicId { get; set; }
        /// <summary>Practice | Revision | PlanChange | Feedback</summary>
        [Column("kind", TypeName = "varchar(20)")] public string Kind { get; set; } = "Practice";
        [Column("message")] public string? Message { get; set; }
        /// <summary>Pending | Accepted | Dismissed</summary>
        [Column("status", TypeName = "varchar(20)")] public string Status { get; set; } = "Pending";
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
        [Column("responded_at", TypeName = "datetime2(0)")] public DateTime? RespondedAt { get; set; }
    }

    public partial class HouseofTutorContext
    {
        public DbSet<StudyPreference> StudyPreferences { get; set; } = null!;
        public DbSet<StudyTask> StudyTasks { get; set; } = null!;
        public DbSet<StudyRecommendation> StudyRecommendations { get; set; } = null!;
    }
}
