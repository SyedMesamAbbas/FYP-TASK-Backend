namespace HouseofTutorAPI.Models;

public class FeedbackReply
{
    public int ReplyId { get; set; }

    public int FeedbackId { get; set; }

    public int TutorId { get; set; }

    public string ReplyText { get; set; } = "";

    public DateTime CreatedAt { get; set; }
}

public class FeedbackReplyDto
{
    public string? ReplyText { get; set; }
}
