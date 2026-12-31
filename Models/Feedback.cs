using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HouseofTutorAPI.Models;

public partial class Feedback
{
    public int FeedbackId { get; set; }

    public int? StudentId { get; set; }

    public int? TutorId { get; set; }

    public int? CourseId { get; set; }

    public int? Rating { get; set; }

    public string? Comment { get; set; }

    public DateTime? FeedbackDate { get; set; }

    public string? FeedbackBy { get; set; }

    /// <summary>The enrolment rated; null on feedback saved before enrolments were recorded.</summary>
    public int? RequestGroupId { get; set; }

    public virtual Course? Course { get; set; }

    public virtual Student? Student { get; set; }

    public virtual Tutor? Tutor { get; set; }
}
/// <summary>Feedback on one topic of one class, in one direction. Script: TopicFeedback.sql.</summary>
[Table("Topic_Feedback")]
public class TopicFeedback
{
    [Key, Column("topic_feedback_id")] public int TopicFeedbackId { get; set; }
    [Column("student_id")] public int StudentId { get; set; }
    [Column("tutor_id")] public int TutorId { get; set; }
    [Column("course_id")] public int CourseId { get; set; }
    [Column("topic_id")] public int TopicId { get; set; }
    [Column("class_kind", TypeName = "varchar(10)")] public string ClassKind { get; set; } = "";
    [Column("class_id")] public int ClassId { get; set; }
    [Column("class_date")] public DateOnly ClassDate { get; set; }
    [Column("feedback_by", TypeName = "varchar(10)")] public string FeedbackBy { get; set; } = "";
    [Column("rating")] public int Rating { get; set; }
    [Column("comment", TypeName = "varchar(255)")] public string Comment { get; set; } = "";
    [Column("feedback_date", TypeName = "datetime")] public DateTime FeedbackDate { get; set; }
}
