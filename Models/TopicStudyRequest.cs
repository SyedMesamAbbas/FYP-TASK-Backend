using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    // A request to study one topic. Script: TopicStudyRequests.sql.

    [Table("Topic_Study_Request")]
    public class TopicStudyRequest
    {
        [Key, Column("topic_request_id")] public int TopicRequestId { get; set; }
        [Column("student_id")] public int StudentId { get; set; }
        [Column("tutor_id")] public int TutorId { get; set; }
        [Column("course_id")] public int CourseId { get; set; }
        [Column("topic_id")] public int TopicId { get; set; }
        [Column("level", TypeName = "varchar(20)")] public string Level { get; set; } = "";
        [Column("problem")] public string? Problem { get; set; }
        [Column("sessions")] public int SessionCount { get; set; }
        [Column("hourly_rate", TypeName = "decimal(10,2)")] public decimal HourlyRate { get; set; }
        [Column("fee_multiplier", TypeName = "decimal(4,2)")] public decimal FeeMultiplier { get; set; }
        [Column("estimated_fee", TypeName = "decimal(10,2)")] public decimal EstimatedFee { get; set; }
        [ConcurrencyCheck, Column("status", TypeName = "varchar(10)")] public string Status { get; set; } = "";
        [Column("reason")] public string? Reason { get; set; }
        [Column("request_group_id")] public int? RequestGroupId { get; set; }
        [Column("created_at", TypeName = "datetime2(0)")] public DateTime CreatedAt { get; set; }
        [Column("responded_at", TypeName = "datetime2(0)")] public DateTime? RespondedAt { get; set; }
        public List<TopicStudySession> Sessions { get; set; } = new();
    }

    [Table("Topic_Study_Session")]
    public class TopicStudySession
    {
        [Key, Column("session_id")] public int SessionId { get; set; }
        [Column("topic_request_id")] public int TopicRequestId { get; set; }
        [Column("class_date")] public DateOnly ClassDate { get; set; }
        [Column("time", TypeName = "varchar(20)")] public string Time { get; set; } = "";
        [Column("is_suggestion")] public bool IsSuggestion { get; set; }
        [ForeignKey(nameof(TopicRequestId))] public TopicStudyRequest Request { get; set; } = null!;
    }

    public partial class HouseofTutorContext
    {
        public DbSet<TopicStudyRequest> TopicStudyRequests { get; set; } = null!;
        public DbSet<TopicStudySession> TopicStudySessions { get; set; } = null!;

        /// <summary>
        /// Classes of course bookings. Topic study classes are extra help: they must not count
        /// as the student having, progressing in or finishing the course.
        /// </summary>
        public IQueryable<Request> CourseClasses() => Requests.Where(r =>
            !TopicStudyRequests.Any(t => t.RequestGroupId != null && t.RequestGroupId == r.RequestGroupId));

        public Task<bool> IsTopicStudyGroup(int? requestGroupId) => requestGroupId == null
            ? Task.FromResult(false)
            : TopicStudyRequests.AnyAsync(t => t.RequestGroupId == requestGroupId);
    }
}
