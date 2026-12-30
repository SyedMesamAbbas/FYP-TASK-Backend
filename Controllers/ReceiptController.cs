using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>A PDF receipt for a payment that was confirmed.</summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "Student,Parent")]
public class ReceiptController : ControllerBase
{
    private readonly HouseofTutorContext db;

    public ReceiptController(HouseofTutorContext db) => this.db = db;

    [HttpGet("{paymentId:int}")]
    public async Task<IActionResult> Get(int paymentId)
    {
        if (User.UserId() is not int userId) return Unauthorized();

        // The same rule as the fee screens: only the one who pays sees the money.
        var studentIds = User.IsInRole("Parent")
            ? await db.FeeChildIds(userId)
            : await db.Students
                .Where(s => s.UserId == userId && s.FeeResponsibility != "ByParent")
                .Select(s => s.StudentId).ToListAsync();
        var p = await db.Payments.AsNoTracking()
            .Where(x => x.PaymentId == paymentId && studentIds.Contains(x.Fee!.StudentId))
            .Select(x => new
            {
                x.Amount, x.PaymentStatus, x.PaymentDate, x.ReviewedAt, x.TransactionReference,
                x.PaidToBankName, x.PaidToAccountHolder,
                Student = x.Fee!.Student.User!.FullName,
                Tutor = x.Fee.Tutor.User!.FullName,
                Course = x.Fee.Course.CourseTitle,
                Group = x.Fee.StudyGroup == null ? null : x.Fee.StudyGroup.GroupName,
                PaidBy = db.Users.Where(u => u.UserId == x.SubmittedByUserId)
                    .Select(u => u.FullName).FirstOrDefault()
            }).FirstOrDefaultAsync();
        if (p == null) return NotFound(new { message = "Payment not found." });
        if (p.PaymentStatus != "Accepted")
            return Conflict(new { message = "A receipt is available after the payment is confirmed." });

        var number = $"HOT-{paymentId:D6}";
        var report = new FinancialReport("HOUSE OF TUTOR - PAYMENT RECEIPT",
            new List<(string, object?)>
            {
                ("Receipt number", number),
                ("Student", p.Student),
                ("Paid by", p.PaidBy ?? p.Student),
                ("Tutor", p.Tutor),
                ("Course", p.Course),
                ("Study group", p.Group),
                ("Amount (Rs)", p.Amount ?? 0m),
                ("Payment date", p.PaymentDate),
                ("Confirmed on", p.ReviewedAt?.AddHours(5)),
                ("Transaction reference", p.TransactionReference),
                ("Paid to", string.Join(", ", new[] { p.PaidToAccountHolder, p.PaidToBankName }
                    .Where(x => !string.IsNullOrWhiteSpace(x)))),
                ("Status", "Confirmed")
            }.Where(line => $"{line.Item2}" != "").ToList(),
            new List<ReportTable>());
        return File(ReportExporter.Pdf(report), ReportExporter.PdfType, $"Receipt_{number}.pdf");
    }
}
