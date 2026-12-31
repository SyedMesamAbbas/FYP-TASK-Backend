using System.Security.Cryptography;
using System.Text;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>
/// Forgot password without email or SMS. The Admin calls the registered number, checks the
/// code and approves. Only the phone that asked can then set the new password.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class PasswordResetController : ControllerBase
{
    private static int MaxRequestsPerDay => Limits.Current.ResetRequestsPerDay;
    private const int PendingDays = 7;
    private static int ApprovedHours => Limits.Current.ResetApprovedHours;
    private const string CodeLetters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly HouseofTutorContext db;
    private readonly NotificationService notifications;

    public PasswordResetController(HouseofTutorContext db, NotificationService notifications)
    {
        this.db = db;
        this.notifications = notifications;
    }

    private static string Digits(string? text) =>
        new((text ?? "").Where(char.IsDigit).ToArray());

    // 0300..., 92300... and +92 300... are the same number.
    private static string PhoneKey(string? phone)
    {
        var digits = Digits(phone);
        return digits.Length > 10 ? digits[^10..] : digits;
    }

    private static string Hash(string? secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret ?? "")));

    private static string CurrentStatus(PasswordResetRequest r)
    {
        var now = DateTime.UtcNow;
        if (r.Status == "Pending" && r.CreatedAt < now.AddDays(-PendingDays)) return "Expired";
        if (r.Status == "Approved" && r.DecidedAt < now.AddHours(-ApprovedHours)) return "Expired";
        return r.Status;
    }

    // The answer is the same whether the account exists or not.
    [AllowAnonymous]
    [HttpPost("request")]
    public async Task<IActionResult> Start(PasswordResetStartDto dto)
    {
        var email = (dto.Email ?? "").Trim().ToLower();
        var cnic = Digits(dto.Cnic);
        var phone = PhoneKey(dto.Phone);
        if (email == "" || cnic.Length != 13 || phone.Length != 10)
            return BadRequest(new
            {
                message = "Enter your email, 13-digit CNIC and registered mobile number."
            });

        var callCode = RandomNumberGenerator.GetString(CodeLetters, 6);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        var matches = await db.Users.AsNoTracking()
            .Where(u => u.Email != null && u.Email.ToLower() == email && u.Role != "Admin")
            .ToListAsync();
        var user = matches.FirstOrDefault(u =>
            u.AccountStatus is "Active" or "Blocked"
            && Digits(u.Cnic) == cnic && PhoneKey(u.Phone) == phone);

        if (user != null)
        {
            var yesterday = DateTime.UtcNow.AddDays(-1);
            var recent = await db.PasswordResetRequests
                .CountAsync(r => r.UserId == user.UserId && r.CreatedAt > yesterday);
            if (recent < MaxRequestsPerDay)
            {
                db.PasswordResetRequests.Add(new PasswordResetRequest
                {
                    UserId = user.UserId,
                    CallCode = callCode,
                    SecretHash = Hash(secret),
                    CreatedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }
        }

        return Ok(new
        {
            callCode,
            secret,
            message = "If the details are correct, the Admin will call your registered number. "
                      + "Read the code to the Admin."
        });
    }

    [AllowAnonymous]
    [HttpPost("status")]
    public async Task<IActionResult> Status(PasswordResetSecretDto dto)
    {
        var hash = Hash(dto.Secret);
        var request = await db.PasswordResetRequests.AsNoTracking()
            .FirstOrDefaultAsync(r => r.SecretHash == hash);
        // An unknown secret also says Pending, so nobody can find out which accounts exist.
        return Ok(new { status = request == null ? "Pending" : CurrentStatus(request) });
    }

    [AllowAnonymous]
    [HttpPost("finish")]
    public async Task<IActionResult> Finish(PasswordResetFinishDto dto)
    {
        var password = (dto.NewPassword ?? "").Trim();
        if (PasswordRules.Problem(password) is string problem)
            return BadRequest(new { message = problem });

        var hash = Hash(dto.Secret);
        var request = await db.PasswordResetRequests.FirstOrDefaultAsync(r => r.SecretHash == hash);
        if (request == null || CurrentStatus(request) != "Approved")
            return Conflict(new { message = "This request is not approved, or it has expired." });

        var user = await db.Users.FirstOrDefaultAsync(u => u.UserId == request.UserId);
        if (user == null) return NotFound(new { message = "Account not found." });

        // Saved the same way as AuthController saves it.
        user.Password = password;
        request.Status = "Used";
        // Any other open request of this account is no longer needed.
        var others = await db.PasswordResetRequests
            .Where(r => r.UserId == user.UserId && r.ResetId != request.ResetId
                        && (r.Status == "Pending" || r.Status == "Approved"))
            .ToListAsync();
        others.ForEach(r => r.Status = "Rejected");
        await db.SaveChangesAsync();

        await notifications.TryCreateAsync(user.UserId, "PasswordReset", "Password changed",
            "Your password was reset. If this was not you, contact the Admin at once.",
            $"password-reset:{request.ResetId}");
        return Ok(new { message = "Password changed. You can log in with it now." });
    }

    [Authorize(Roles = "Admin")]
    [HttpGet("admin")]
    public async Task<IActionResult> AdminList()
    {
        var rows = await (
            from r in db.PasswordResetRequests.AsNoTracking()
            join u in db.Users on r.UserId equals u.UserId
            orderby r.ResetId descending
            select new { Request = r, u.FullName, u.Email, u.Phone, u.Role }).Take(200).ToListAsync();
        return Ok(rows.Select(x => new
        {
            x.Request.ResetId,
            x.FullName,
            x.Email,
            x.Phone,
            x.Role,
            x.Request.CallCode,
            Status = CurrentStatus(x.Request),
            x.Request.CreatedAt,
            x.Request.DecidedAt,
            x.Request.Remarks
        }));
    }

    [Authorize(Roles = "Admin")]
    [HttpPut("admin/{id:int}/decision")]
    public async Task<IActionResult> Decide(int id, PasswordResetDecisionDto dto)
    {
        var request = await db.PasswordResetRequests.FirstOrDefaultAsync(r => r.ResetId == id);
        if (request == null) return NotFound(new { message = "Request not found." });
        if (CurrentStatus(request) != "Pending")
            return Conflict(new { message = "This request is already closed." });
        var remarks = dto.Remarks?.Trim();
        if (remarks?.Length > 500)
            return BadRequest(new { message = "Remarks can be at most 500 characters." });

        request.Status = dto.Approve ? "Approved" : "Rejected";
        request.DecidedAt = DateTime.UtcNow;
        request.DecidedByUserId = User.UserId();
        request.Remarks = remarks;
        await db.SaveChangesAsync();
        return Ok(new
        {
            message = dto.Approve
                ? $"Approved. The user has {ApprovedHours} hour(s) to set a new password."
                : "Request rejected."
        });
    }
}
