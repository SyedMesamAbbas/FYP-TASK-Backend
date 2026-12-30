using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    /// <summary>The plan of one scheduled class. Its tutor, student, course and date are those of the class.</summary>
    [Table("Lesson_Plan")]
    public class LessonPlan
    {
        [Key, Column("lesson_plan_id")] public int LessonPlanId { get; set; }
        [Column("request_id")] public int RequestId { get; set; }
        /// <summary>Empty for a one-to-one class.</summary>
        [Column("study_group_id")] public int? StudyGroupId { get; set; }
        [Column("topic_id")] public int TopicId { get; set; }
        [Column("title")] public string Title { get; set; } = "";
        [Column("description")] public string? Description { get; set; }
        [Column("planned_minutes")] public int PlannedMinutes { get; set; }
        [Column("actual_minutes")] public int? ActualMinutes { get; set; }
        [Column("fully_covered")] public bool? FullyCovered { get; set; }
        /// <summary>Shown to the student.</summary>
        [Column("remarks")] public string? Remarks { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
        [Column("updated_at", TypeName = "datetime2(0)")] public DateTime UpdatedAt { get; set; }
        /// <summary>Empty until the tutor saves the progress after the class.</summary>
        [Column("progress_updated_at", TypeName = "datetime2(0)")] public DateTime? ProgressUpdatedAt { get; set; }

        public Request Request { get; set; } = null!;
        public StudyGroup? StudyGroup { get; set; }
        [InverseProperty(nameof(LessonPlanObjective.Lesson))]
        public List<LessonPlanObjective> Objectives { get; set; } = new();
    }

    /// <summary>A learning objective, stored once with the lesson it was first planned for.</summary>
    [Table("Lesson_Objective")]
    public class LessonObjective
    {
        [Key, Column("objective_id")] public int ObjectiveId { get; set; }
        [Column("original_lesson_id")] public int OriginalLessonId { get; set; }
        [Column("objective_text")] public string Text { get; set; } = "";
        [ForeignKey(nameof(OriginalLessonId))] public LessonPlan OriginalLesson { get; set; } = null!;
    }

    /// <summary>An objective in one of the lessons it was part of, with the status it had there.</summary>
    [Table("Lesson_Plan_Objective"), PrimaryKey(nameof(LessonPlanId), nameof(ObjectiveId))]
    public class LessonPlanObjective
    {
        [Column("lesson_plan_id")] public int LessonPlanId { get; set; }
        [Column("objective_id")] public int ObjectiveId { get; set; }
        [Column("objective_order")] public int Order { get; set; }
        /// <summary>Pending | Partially Completed | Completed</summary>
        [Column("status", TypeName = "varchar(20)")] public string Status { get; set; } = "Pending";
        [Column("status_updated_at", TypeName = "datetime2(0)")] public DateTime? StatusUpdatedAt { get; set; }
        [ForeignKey(nameof(LessonPlanId))] public LessonPlan Lesson { get; set; } = null!;
        [ForeignKey(nameof(ObjectiveId))] public LessonObjective Objective { get; set; } = null!;
    }

    /// <summary>One change of the progress. No objective means a change of duration, coverage or remarks.</summary>
    [Table("Lesson_Progress_Log")]
    public class LessonProgressLog
    {
        [Key, Column("log_id")] public int LogId { get; set; }
        [Column("lesson_plan_id")] public int LessonPlanId { get; set; }
        [Column("objective_id")] public int? ObjectiveId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("old_status", TypeName = "varchar(20)")] public string? OldStatus { get; set; }
        [Column("new_status", TypeName = "varchar(20)")] public string? NewStatus { get; set; }
        [Column("note")] public string? Note { get; set; }
        [Column("changed_at", TypeName = "datetime2(0)")] public DateTime ChangedAt { get; set; }
    }

    public partial class HouseofTutorContext
    {
        public virtual DbSet<LessonPlan> LessonPlans { get; set; } = null!;
        public virtual DbSet<LessonObjective> LessonObjectives { get; set; } = null!;
        public virtual DbSet<LessonPlanObjective> LessonPlanObjectives { get; set; } = null!;
        public virtual DbSet<LessonProgressLog> LessonProgressLogs { get; set; } = null!;
    }
}
