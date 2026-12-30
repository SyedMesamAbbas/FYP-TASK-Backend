using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>Messages between a parent and a tutor who teaches the parent's child.</summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "Parent,Tutor")]
public class ParentChatController : ControllerBase
{
    private const int MaxLength = 1000;
    private const int HistorySize = 200;

    private readonly HouseofTutorContext db;
    private readonly NotificationService notifications;

    public ParentChatController(HouseofTutorContext db, NotificationService notifications)
    {
        this.db = db;
        this.notifications = notifications;
    }

    private bool IsParent => User.IsInRole("Parent");

    private sealed record Contact(int UserId, HashSet<int> StudentIds);

    /// <summary>The people this user may write to, with the children they share.</summary>
    private async Task<List<Contact>> Contacts(int me)
    {
        var found = new Dictionary<int, HashSet<int>>();
        void Add(int userId, int studentId)
        {
            if (!found.TryGetValue(userId, out var ids)) found[userId] = ids = new HashSet<int>();
            ids.Add(studentId);
        }

        if (IsParent)
        {
            var childIds = await db.ChildIds(me);
            var booked = await db.Requests.AsNoTracking()
                .Where(r => r.StudentId != null && childIds.Contains(r.StudentId.Value)
                            && (r.Status == "Accepted" || r.Status == "Complete")
                            && r.Tutor!.UserId != null)
                .Select(r => new { UserId = r.Tutor!.UserId!.Value, StudentId = r.StudentId!.Value })
                .Distinct().ToListAsync();
            var grouped = await db.StudyGroupMembers.AsNoTracking()
                .Where(m => childIds.Contains(m.StudentId) && m.Status == "Active"
                            && m.StudyGroup.Status != "Cancelled"
                            && m.StudyGroup.Tutor!.UserId != null)
                .Select(m => new { UserId = m.StudyGroup.Tutor!.UserId!.Value, m.StudentId })
                .Distinct().ToListAsync();
            foreach (var x in booked) Add(x.UserId, x.StudentId);
            foreach (var x in grouped) Add(x.UserId, x.StudentId);
        }
        else if (await db.ActiveTutor(me) is Tutor tutor)
        {
            var studentIds = (await db.Teaching(tutor.TutorId)).Select(x => x.StudentId).Distinct();
            foreach (var studentId in studentIds)
                foreach (var parentId in await db.ParentUserIds(studentId))
                    Add(parentId, studentId);
        }
        return found.Select(x => new Contact(x.Key, x.Value)).ToList();
    }

    private IQueryable<ParentTutorMessage> Thread(int me, int other)
    {
        var (parent, tutor) = IsParent ? (me, other) : (other, me);
        return db.ParentTutorMessages
            .Where(m => m.ParentUserId == parent && m.TutorUserId == tutor);
    }

    [HttpGet("contacts")]
    public async Task<IActionResult> GetContacts()
    {
        if (User.UserId() is not int me) return Unauthorized();
        var contacts = await Contacts(me);
        var userIds = contacts.Select(c => c.UserId).ToList();
        var studentIds = contacts.SelectMany(c => c.StudentIds).Distinct().ToList();
        var isParent = IsParent;

        var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.UserId))
            .ToDictionaryAsync(u => u.UserId, u => u.FullName);
        var children = await db.Students.AsNoTracking()
            .Where(s => studentIds.Contains(s.StudentId))
            .Select(s => new { s.StudentId, s.User!.FullName })
            .ToDictionaryAsync(s => s.StudentId, s => s.FullName);
        var mine = db.ParentTutorMessages.AsNoTracking()
            .Where(m => isParent ? m.ParentUserId == me : m.TutorUserId == me);
        var lastIds = mine.GroupBy(m => isParent ? m.TutorUserId : m.ParentUserId)
            .Select(g => g.Max(m => m.MessageId));
        var last = (await db.ParentTutorMessages.AsNoTracking()
                .Where(m => lastIds.Contains(m.MessageId)).ToListAsync())
            .ToDictionary(m => isParent ? m.TutorUserId : m.ParentUserId);
        var unread = await mine.Where(m => !m.IsRead && m.SenderUserId != me)
            .GroupBy(m => m.SenderUserId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count);

        return Ok(contacts.Select(c =>
            {
                var message = last.GetValueOrDefault(c.UserId);
                return new
                {
                    OtherUserId = c.UserId,
                    OtherName = names.GetValueOrDefault(c.UserId) ?? "User",
                    Children = c.StudentIds.Select(id => children.GetValueOrDefault(id)).OrderBy(n => n),
                    LastMessage = message?.MessageText,
                    LastMessageAt = message?.SentAt,
                    UnreadCount = unread.GetValueOrDefault(c.UserId)
                };
            })
            .OrderByDescending(c => c.LastMessageAt).ThenBy(c => c.OtherName));
    }

    [HttpGet("messages/{otherUserId:int}")]
    public async Task<IActionResult> GetMessages(int otherUserId)
    {
        if (User.UserId() is not int me) return Unauthorized();
        if ((await Contacts(me)).All(c => c.UserId != otherUserId))
            return NotFound(new { message = "You cannot open this conversation." });

        var messages = await Thread(me, otherUserId).AsNoTracking()
            .OrderByDescending(m => m.MessageId).Take(HistorySize)
            .Select(m => new
            {
                m.MessageId, m.MessageText, m.SentAt, m.IsRead, IsMine = m.SenderUserId == me
            }).ToListAsync();
        if (messages.Any(m => !m.IsMine && !m.IsRead))
            await Thread(me, otherUserId).Where(m => m.SenderUserId == otherUserId && !m.IsRead)
                .ExecuteUpdateAsync(set => set.SetProperty(m => m.IsRead, true));

        messages.Reverse();
        var name = await db.Users.AsNoTracking().Where(u => u.UserId == otherUserId)
            .Select(u => u.FullName).FirstOrDefaultAsync();
        return Ok(new { otherName = name ?? "User", messages });
    }

    [HttpPost("messages")]
    public async Task<IActionResult> Send(ParentTutorMessageDto dto)
    {
        if (User.UserId() is not int me) return Unauthorized();
        var text = (dto.MessageText ?? "").Trim();
        if (text == "") return BadRequest(new { message = "Write a message first." });
        if (text.Length > MaxLength)
            return BadRequest(new { message = $"A message can be at most {MaxLength} characters." });
        if ((await Contacts(me)).All(c => c.UserId != dto.OtherUserId))
            return NotFound(new { message = "You cannot write to this person." });

        // One alert until the other person reads the conversation, not one per message.
        var alreadyWaiting = await Thread(me, dto.OtherUserId)
            .AnyAsync(m => m.SenderUserId == me && !m.IsRead);
        var message = new ParentTutorMessage
        {
            ParentUserId = IsParent ? me : dto.OtherUserId,
            TutorUserId = IsParent ? dto.OtherUserId : me,
            SenderUserId = me,
            MessageText = text,
            SentAt = DateTime.UtcNow
        };
        db.ParentTutorMessages.Add(message);
        await db.SaveChangesAsync();

        if (!alreadyWaiting)
        {
            var sender = await db.Users.AsNoTracking().Where(u => u.UserId == me)
                .Select(u => u.FullName).FirstOrDefaultAsync();
            await notifications.TryCreateAsync(dto.OtherUserId, "ParentMessage", "New message",
                $"{sender ?? "Someone"} sent you a message.",
                $"parent-message:{message.MessageId}", "ParentChatThread", me);
        }
        return Ok(new { message.MessageId, message.SentAt });
    }
}
