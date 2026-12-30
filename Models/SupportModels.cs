namespace HouseofTutorAPI.Models;

public class Faq
{
    public int FaqId { get; set; }

    public string Question { get; set; } = "";

    public string Answer { get; set; } = "";

    // All, Student, Tutor or Parent
    public string Audience { get; set; } = "All";

    public DateTime CreatedAt { get; set; }
}

public class SupportTicket
{
    public int TicketId { get; set; }

    public int UserId { get; set; }

    public string Category { get; set; } = "";

    public string Subject { get; set; } = "";

    // Open (waiting for Admin), Answered or Closed
    public string Status { get; set; } = "Open";

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

public class SupportTicketReply
{
    public int ReplyId { get; set; }

    public int TicketId { get; set; }

    public int SenderUserId { get; set; }

    public bool IsAdmin { get; set; }

    public string Message { get; set; } = "";

    public DateTime CreatedAt { get; set; }
}

public class FaqDto
{
    public string? Question { get; set; }
    public string? Answer { get; set; }
    public string? Audience { get; set; }
}

public class NewTicketDto
{
    public string? Category { get; set; }
    public string? Subject { get; set; }
    public string? Message { get; set; }
}

public class TicketMessageDto
{
    public string? Message { get; set; }
}
