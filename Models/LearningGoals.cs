using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    /// <summary>A student's weekly or monthly target. Progress is read from recorded activity, not stored here.</summary>
    [Table("Learning_Goal")]
    public class LearningGoal
    {
        [Key, Column("goal_id")] public int GoalId { get; set; }
        [Column("student_id")] public int StudentId { get; set; }
        [Column("course_id")] public int CourseId { get; set; }
        [Column("title")] public string Title { get; set; } = "";
        [Column("description")] public string? Description { get; set; }
        /// <summary>Weekly | Monthly</summary>
        [Column("period", TypeName = "varchar(10)")] public string Period { get; set; } = "Weekly";
        /// <summary>Classes | StudyHours | StudyTasks | Topics | Assignments | Other</summary>
        [Column("activity", TypeName = "varchar(20)")] public string Activity { get; set; } = "Classes";
        /// <summary>Whole units; hours for StudyHours.</summary>
        [Column("target_value")] public int TargetValue { get; set; }
        /// <summary>Typed by the student. Used only by Other goals.</summary>
        [Column("manual_value")] public int ManualValue { get; set; }
        [Column("start_date")] public DateOnly StartDate { get; set; }
        [Column("end_date")] public DateOnly EndDate { get; set; }
        [Column("completed_at", TypeName = "datetime2(0)")] public DateTime? CompletedAt { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
        [Column("updated_at", TypeName = "datetime2(0)")] public DateTime UpdatedAt { get; set; }
    }

    /// <summary>An earned badge; the definitions are in GoalRules.</summary>
    [Table("Student_Badge"), PrimaryKey(nameof(StudentId), nameof(BadgeCode))]
    public class StudentBadge
    {
        [Column("student_id")] public int StudentId { get; set; }
        [Column("badge_code", TypeName = "varchar(30)")] public string BadgeCode { get; set; } = "";
        [Column("earned_at", TypeName = "datetime2(0)")] public DateTime EarnedAt { get; set; }
    }

    public partial class HouseofTutorContext
    {
        public DbSet<LearningGoal> LearningGoals { get; set; } = null!;
        public DbSet<StudentBadge> StudentBadges { get; set; } = null!;
    }

    public sealed class LearningGoalInput
    {
        public string? Title { get; set; }
        public string? Description { get; set; }
        public int CourseId { get; set; }
        public string? Period { get; set; }
        public string? Activity { get; set; }
        public int TargetValue { get; set; }
        public DateOnly StartDate { get; set; }
        public DateOnly EndDate { get; set; }
    }

    public sealed class GoalProgressInput { public int Value { get; set; } }
}
