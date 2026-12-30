using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    /// <summary>
    /// What a tutor wrote about one student after one class. The class is identified by student,
    /// tutor, course, date and start time; it is separate from the star ratings in Feedback.
    /// </summary>
    [Table("Class_Feedback")]
    public class ClassFeedback
    {
        [Key, Column("class_feedback_id")] public int ClassFeedbackId { get; set; }
        [Column("student_id")] public int StudentId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("course_id")] public int CourseId { get; set; }
        [Column("request_id")] public int RequestId { get; set; }
        /// <summary>Empty for a one-to-one class.</summary>
        [Column("study_group_id")] public int? StudyGroupId { get; set; }
        [Column("class_date")] public DateOnly ClassDate { get; set; }
        [Column("start_time", TypeName = "time(0)")] public TimeOnly StartTime { get; set; }
        /// <summary>The main topic of the class, if the tutor chose one.</summary>
        [Column("topic_id")] public int? TopicId { get; set; }
        [Column("understanding", TypeName = "varchar(20)")] public string Understanding { get; set; } = "";
        /// <summary>Empty when no homework was given.</summary>
        [Column("homework", TypeName = "varchar(20)")] public string? Homework { get; set; }
        [Column("participation", TypeName = "varchar(20)")] public string Participation { get; set; } = "";
        [Column("homework_comment")] public string? HomeworkComment { get; set; }
        [Column("participation_comment")] public string? ParticipationComment { get; set; }
        [Column("suggestions")] public string? Suggestions { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
        [Column("updated_at", TypeName = "datetime2(0)")] public DateTime UpdatedAt { get; set; }

        public List<ClassFeedbackWeakArea> WeakAreas { get; set; } = new();
    }

    [Table("Class_Feedback_Weak_Area"), PrimaryKey(nameof(ClassFeedbackId), nameof(TopicId))]
    public class ClassFeedbackWeakArea
    {
        [Column("class_feedback_id")] public int ClassFeedbackId { get; set; }
        [Column("topic_id")] public int TopicId { get; set; }
        [Column("note")] public string Note { get; set; } = "";
    }

    public partial class HouseofTutorContext
    {
        public virtual DbSet<ClassFeedback> ClassFeedbacks { get; set; } = null!;
        public virtual DbSet<ClassFeedbackWeakArea> ClassFeedbackWeakAreas { get; set; } = null!;
    }
}
