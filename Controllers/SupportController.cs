using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>FAQs and support tickets. Problems with a person still go to Complaints.</summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class SupportController : ControllerBase
{
    private const int MaxOpenTickets = 5;
    private static readonly string[] Audiences = { "All", "Student", "Tutor", "Parent" };
    private static readonly string[] Categories =
        { "Account", "Payment", "Classes", "App Problem", "Other" };

    private readonly HouseofTutorContext db;
    private readonly NotificationService notifications;

    public SupportController(HouseofTutorContext db, NotificationService notifications)
    {
        this.db = db;
        this.notifications = notifications;
    }

    private static string? TextError(string name, string? text, int max) =>
        string.IsNullOrWhiteSpace(text) ? $"{name} is required."
        : text.Trim().Length > max ? $"{name} can be at most {max} characters."
        : null;

    // ---------- FAQs ----------

    [HttpGet("faqs")]
    public async Task<IActionResult> Faqs()
    {
        var role = Audiences.FirstOrDefault(User.IsInRole);
        var isAdmin = User.IsInRole("Admin");
        return Ok(await db.Faqs.AsNoTracking()
            .Where(f => isAdmin || f.Audience == "All" || f.Audience == role)
            .OrderBy(f => f.FaqId)
            .Select(f => new { f.FaqId, f.Question, f.Answer, f.Audience })
            .ToListAsync());
    }

    private static string? FaqError(FaqDto dto) =>
        TextError("Question", dto.Question, 300)
        ?? TextError("Answer", dto.Answer, 2000)
        ?? (Audiences.Contains(dto.Audience) ? null : "Choose who can see this question.");

    [Authorize(Roles = "Admin")]
    [HttpPost("faqs")]
    public async Task<IActionResult> AddFaq(FaqDto dto)
    {
        if (FaqError(dto) is string error) return BadRequest(new { message = error });
        db.Faqs.Add(new Faq
        {
            Question = dto.Question!.Trim(),
            Answer = dto.Answer!.Trim(),
            Audience = dto.Audience!,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return Ok(new { message = "Question added." });
    }

    [Authorize(Roles = "Admin")]
    [HttpPut("faqs/{id:int}")]
    public async Task<IActionResult> EditFaq(int id, FaqDto dto)
    {
        if (FaqError(dto) is string error) return BadRequest(new { message = error });
        var faq = await db.Faqs.FirstOrDefaultAsync(f => f.FaqId == id);
        if (faq == null) return NotFound(new { message = "Question not found." });
        faq.Question = dto.Question!.Trim();
        faq.Answer = dto.Answer!.Trim();
        faq.Audience = dto.Audience!;
        await db.SaveChangesAsync();
        return Ok(new { message = "Question updated." });
    }

    [Authorize(Roles = "Admin")]
    [HttpDelete("faqs/{id:int}")]
    public async Task<IActionResult> DeleteFaq(int id)
    {
        var faq = await db.Faqs.FirstOrDefaultAsync(f => f.FaqId == id);
        if (faq == null) return NotFound(new { message = "Question not found." });
        db.Faqs.Remove(faq);
        await db.SaveChangesAsync();
        return Ok(new { message = "Question deleted." });
    }

    // ---------- Tickets ----------

    [HttpGet("categories")]
    public IActionResult GetCategories() => Ok(Categories);

    /// <summary>The user's own tickets, or every ticket for an Admin.</summary>
    [HttpGet("tickets")]
    public async Task<IActionResult> Tickets(string? status)
    {
        if (User.UserId() is not int userId) return Unauthorized();
        var isAdmin = User.IsInRole("Admin");
        return Ok(await (
            from t in db.SupportTickets.AsNoTracking()
            join u in db.Users on t.UserId equals u.UserId
            where (isAdmin || t.UserId == userId)
                  && (string.IsNullOrEmpty(status) || t.Status == status)
            orderby t.UpdatedAt descending
            select new
            {
                t.TicketId, t.Category, t.Subject, t.Status, t.CreatedAt, t.UpdatedAt,
                UserName = u.FullName, UserRole = u.Role
            }).ToListAsync());
    }

    [Authorize(Roles = "Student,Tutor,Parent")]
    [HttpPost("tickets")]
    public async Task<IActionResult> OpenTicket(NewTicketDto dto)
    {
        if (User.UserId() is not int userId) return Unauthorized();
        var error = (Categories.Contains(dto.Category) ? null : "Choose a category.")
                    ?? TextError("Subject", dto.Subject, 150)
                    ?? TextError("Message", dto.Message, 2000);
        if (error != null) return BadRequest(new { message = error });
        var open = await db.SupportTickets.CountAsync(t => t.UserId == userId && t.Status != "Closed");
        if (open >= MaxOpenTickets)
            return Conflict(new
            {
                message = $"You already have {MaxOpenTickets} open tickets. Close one first."
            });

        var now = DateTime.UtcNow;
        var ticket = new SupportTicket
        {
            UserId = userId,
            Category = dto.Category!,
            Subject = dto.Subject!.Trim(),
            CreatedAt = now,
            UpdatedAt = now
        };
        // The ticket and its first message are saved together or not at all.
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.SupportTickets.Add(ticket);
        await db.SaveChangesAsync();
        db.SupportTicketReplies.Add(new SupportTicketReply
        {
            TicketId = ticket.TicketId,
            SenderUserId = userId,
            Message = dto.Message!.Trim(),
            CreatedAt = now
        });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return Ok(new { message = "Ticket sent to the Admin.", ticket.TicketId });
    }

    // A ticket is visible to its owner and to Admins only.
    private async Task<SupportTicket?> FindTicket(int id)
    {
        var userId = User.UserId();
        var isAdmin = User.IsInRole("Admin");
        return await db.SupportTickets
            .FirstOrDefaultAsync(t => t.TicketId == id && (isAdmin || t.UserId == userId));
    }

    [HttpGet("tickets/{id:int}")]
    public async Task<IActionResult> Ticket(int id)
    {
        var ticket = await FindTicket(id);
        if (ticket == null) return NotFound(new { message = "Ticket not found." });
        var owner = await db.Users.AsNoTracking().Where(u => u.UserId == ticket.UserId)
            .Select(u => new { u.FullName, u.Role }).FirstOrDefaultAsync();
        var replies = await db.SupportTicketReplies.AsNoTracking()
            .Where(r => r.TicketId == id)
            .OrderBy(r => r.ReplyId)
            .Select(r => new { r.ReplyId, r.IsAdmin, r.Message, r.CreatedAt })
            .ToListAsync();
        return Ok(new
        {
            ticket.TicketId, ticket.Category, ticket.Subject, ticket.Status, ticket.CreatedAt,
            UserName = owner?.FullName, UserRole = owner?.Role, Replies = replies
        });
    }

    [HttpPost("tickets/{id:int}/replies")]
    public async Task<IActionResult> Reply(int id, TicketMessageDto dto)
    {
        if (User.UserId() is not int userId) return Unauthorized();
        if (TextError("Message", dto.Message, 2000) is string error)
            return BadRequest(new { message = error });
        var ticket = await FindTicket(id);
        if (ticket == null) return NotFound(new { message = "Ticket not found." });
        if (ticket.Status == "Closed")
            return Conflict(new { message = "This ticket is closed. Open a new one." });

        var isAdmin = User.IsInRole("Admin");
        var reply = new SupportTicketReply
        {
            TicketId = id,
            SenderUserId = userId,
            IsAdmin = isAdmin,
            Message = dto.Message!.Trim(),
            CreatedAt = DateTime.UtcNow
        };
        db.SupportTicketReplies.Add(reply);
        ticket.Status = isAdmin ? "Answered" : "Open";
        ticket.UpdatedAt = reply.CreatedAt;
        await db.SaveChangesAsync();
        if (isAdmin)
            await notifications.TryCreateAsync(ticket.UserId, "SupportReply", "Support replied",
                $"The Admin replied to your ticket: {ticket.Subject}",
                $"support-reply:{reply.ReplyId}", "SupportTicketDetail", id);
        return Ok(new { message = "Reply sent." });
    }

    [HttpPut("tickets/{id:int}/close")]
    public async Task<IActionResult> Close(int id)
    {
        var ticket = await FindTicket(id);
        if (ticket == null) return NotFound(new { message = "Ticket not found." });
        if (ticket.Status == "Closed")
            return Conflict(new { message = "This ticket is already closed." });
        ticket.Status = "Closed";
        ticket.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return Ok(new { message = "Ticket closed." });
    }
}
