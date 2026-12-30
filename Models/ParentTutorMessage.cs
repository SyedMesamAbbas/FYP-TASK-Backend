namespace HouseofTutorAPI.Models;

public class ParentTutorMessage
{
    public int MessageId { get; set; }

    public int ParentUserId { get; set; }

    public int TutorUserId { get; set; }

    public int SenderUserId { get; set; }

    public string MessageText { get; set; } = "";

    public bool IsRead { get; set; }

    public DateTime SentAt { get; set; }
}

public class ParentTutorMessageDto
{
    public int OtherUserId { get; set; }
    public string? MessageText { get; set; }
}
