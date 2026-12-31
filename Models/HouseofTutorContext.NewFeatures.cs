using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models;

// Tables of password reset, help center, parent chat, notification settings, study material
// and feedback replies. Script: NewFeatures.sql.
public partial class HouseofTutorContext
{
    public virtual DbSet<PasswordResetRequest> PasswordResetRequests { get; set; }

    public virtual DbSet<Faq> Faqs { get; set; }

    public virtual DbSet<SupportTicket> SupportTickets { get; set; }

    public virtual DbSet<SupportTicketReply> SupportTicketReplies { get; set; }

    public virtual DbSet<ParentTutorMessage> ParentTutorMessages { get; set; }

    public virtual DbSet<NotificationPreference> NotificationPreferences { get; set; }

    public virtual DbSet<StudyMaterial> StudyMaterials { get; set; }

    public virtual DbSet<FeedbackReply> FeedbackReplies { get; set; }

    public virtual DbSet<TopicFeedback> TopicFeedbacks { get; set; }

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PasswordResetRequest>(entity =>
        {
            entity.ToTable("Password_Reset_Request");
            entity.HasKey(e => e.ResetId);

            entity.Property(e => e.ResetId).HasColumnName("reset_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.CallCode).HasColumnName("call_code");
            entity.Property(e => e.SecretHash).HasColumnName("secret_hash");
            entity.Property(e => e.Status).HasColumnName("status");
            entity.Property(e => e.CreatedAt).HasColumnType("datetime").HasColumnName("created_at");
            entity.Property(e => e.DecidedAt).HasColumnType("datetime").HasColumnName("decided_at");
            entity.Property(e => e.DecidedByUserId).HasColumnName("decided_by_user_id");
            entity.Property(e => e.Remarks).HasColumnName("remarks");
        });

        modelBuilder.Entity<Faq>(entity =>
        {
            entity.ToTable("Faq");
            entity.HasKey(e => e.FaqId);

            entity.Property(e => e.FaqId).HasColumnName("faq_id");
            entity.Property(e => e.Question).HasColumnName("question");
            entity.Property(e => e.Answer).HasColumnName("answer");
            entity.Property(e => e.Audience).HasColumnName("audience");
            entity.Property(e => e.CreatedAt).HasColumnType("datetime").HasColumnName("created_at");
        });

        modelBuilder.Entity<SupportTicket>(entity =>
        {
            entity.ToTable("Support_Ticket");
            entity.HasKey(e => e.TicketId);

            entity.Property(e => e.TicketId).HasColumnName("ticket_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.Category).HasColumnName("category");
            entity.Property(e => e.Subject).HasColumnName("subject");
            entity.Property(e => e.Status).HasColumnName("status");
            entity.Property(e => e.CreatedAt).HasColumnType("datetime").HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnType("datetime").HasColumnName("updated_at");
        });

        modelBuilder.Entity<SupportTicketReply>(entity =>
        {
            entity.ToTable("Support_Ticket_Reply");
            entity.HasKey(e => e.ReplyId);

            entity.Property(e => e.ReplyId).HasColumnName("reply_id");
            entity.Property(e => e.TicketId).HasColumnName("ticket_id");
            entity.Property(e => e.SenderUserId).HasColumnName("sender_user_id");
            entity.Property(e => e.IsAdmin).HasColumnName("is_admin");
            entity.Property(e => e.Message).HasColumnName("message");
            entity.Property(e => e.CreatedAt).HasColumnType("datetime").HasColumnName("created_at");
        });

        modelBuilder.Entity<ParentTutorMessage>(entity =>
        {
            entity.ToTable("Parent_Tutor_Message");
            entity.HasKey(e => e.MessageId);

            entity.Property(e => e.MessageId).HasColumnName("message_id");
            entity.Property(e => e.ParentUserId).HasColumnName("parent_user_id");
            entity.Property(e => e.TutorUserId).HasColumnName("tutor_user_id");
            entity.Property(e => e.SenderUserId).HasColumnName("sender_user_id");
            entity.Property(e => e.MessageText).HasColumnName("message_text");
            entity.Property(e => e.IsRead).HasColumnName("is_read");
            entity.Property(e => e.SentAt).HasColumnType("datetime").HasColumnName("sent_at");
        });

        modelBuilder.Entity<NotificationPreference>(entity =>
        {
            entity.ToTable("Notification_Preference");
            entity.HasKey(e => e.PreferenceId);

            entity.Property(e => e.PreferenceId).HasColumnName("preference_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.Category).HasColumnName("category");
            entity.Property(e => e.IsEnabled).HasColumnName("is_enabled");
        });

        modelBuilder.Entity<StudyMaterial>(entity =>
        {
            entity.ToTable("Study_Material");
            entity.HasKey(e => e.MaterialId);

            entity.Property(e => e.MaterialId).HasColumnName("material_id");
            entity.Property(e => e.TutorId).HasColumnName("tutor_id");
            entity.Property(e => e.CourseId).HasColumnName("course_id");
            entity.Property(e => e.TopicId).HasColumnName("topic_id");
            entity.Property(e => e.Title).HasColumnName("title");
            entity.Property(e => e.Description).HasColumnName("description");
            entity.Property(e => e.OriginalName).HasColumnName("original_name");
            entity.Property(e => e.StoredName).HasColumnName("stored_name");
            entity.Property(e => e.ContentType).HasColumnName("content_type");
            entity.Property(e => e.SizeBytes).HasColumnName("size_bytes");
            entity.Property(e => e.UploadedAt).HasColumnType("datetime").HasColumnName("uploaded_at");
        });

        modelBuilder.Entity<FeedbackReply>(entity =>
        {
            entity.ToTable("Feedback_Reply");
            entity.HasKey(e => e.ReplyId);

            entity.Property(e => e.ReplyId).HasColumnName("reply_id");
            entity.Property(e => e.FeedbackId).HasColumnName("feedback_id");
            entity.Property(e => e.TutorId).HasColumnName("tutor_id");
            entity.Property(e => e.ReplyText).HasColumnName("reply_text");
            entity.Property(e => e.CreatedAt).HasColumnType("datetime").HasColumnName("created_at");
        });
    }
}
