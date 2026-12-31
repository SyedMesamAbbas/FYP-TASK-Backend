using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Data;
using System.Text.Json.Serialization;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public sealed class ComplaintController : ControllerBase
{
    private static readonly string[] EligibleRequestStatuses =
    {
        "Accepted", "Complete", "Completed", "Cancelled", "Rescheduled", "Missed"
    };

    private static readonly string[] ComplaintStatuses =
    {
        "Pending", "UnderReview", "Resolved", "Rejected"
    };

    private static readonly string[] ComplaintReasons =
    {
        "Misbehavior / Misconduct",
        "Unprofessional Behavior",
        "Payment Issues",
        "Attendance Issues",
        "Harassment / Inappropriate Behavior",
        "Violation of Terms and Conditions",
        "Communication Issues",
        "Other"
    };

    // Only these may be edited or deleted by the person who submitted them.
    private static readonly string[] OpenStatuses = { "Pending", "UnderReview" };

    private readonly HouseofTutorContext _db;
    private readonly NotificationService _notifications;

    public ComplaintController(HouseofTutorContext db, NotificationService notifications)
    {
        _db = db;
        _notifications = notifications;
    }

    /// <summary>Returns the people the caller may complain about, from accepted or historical classes.</summary>
    [HttpGet("eligible-people")]
    [Authorize(Roles = "Student,Tutor,Parent")]
    public async Task<IActionResult> GetEligiblePeople(CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized(new { success = false, message = "Invalid user token." });

        List<EligibleRequestRow> rows;
        string otherRole;
        // Tutors may also complain about the parents of their students.
        var parentRows = new List<EligibleRequestRow>();

        if (string.Equals(user.Role, "Student", StringComparison.OrdinalIgnoreCase))
        {
            var studentId = await _db.Students.AsNoTracking()
                .Where(s => s.UserId == user.UserId)
                .Select(s => (int?)s.StudentId)
                .SingleOrDefaultAsync(cancellationToken);
            if (studentId is null)
                return Forbid();

            otherRole = "Tutor";
            rows = await _db.Requests.AsNoTracking()
                .Where(r => r.StudentId == studentId.Value &&
                            r.TutorId.HasValue &&
                            r.Tutor != null &&
                            r.Tutor.UserId.HasValue &&
                            r.Tutor.User != null &&
                            r.Status != null &&
                            EligibleRequestStatuses.Contains(r.Status))
                .Select(r => new EligibleRequestRow
                {
                    OtherUserId = r.Tutor!.UserId!.Value,
                    OtherName = r.Tutor.User!.FullName ?? "Tutor",
                    RequestId = r.RequestId,
                    CourseName = r.Course != null ? r.Course.CourseTitle : null,
                    ClassDate = r.ClassDate,
                    Day = r.Day,
                    Time = r.Time,
                    Status = r.Status
                })
                .ToListAsync(cancellationToken);
        }
        else if (string.Equals(user.Role, "Tutor", StringComparison.OrdinalIgnoreCase))
        {
            var tutorId = await _db.Tutors.AsNoTracking()
                .Where(t => t.UserId == user.UserId)
                .Select(t => (int?)t.TutorId)
                .SingleOrDefaultAsync(cancellationToken);
            if (tutorId is null)
                return Forbid();

            otherRole = "Student";
            rows = await _db.Requests.AsNoTracking()
                .Where(r => r.TutorId == tutorId.Value &&
                            r.StudentId.HasValue &&
                            r.Student != null &&
                            r.Student.UserId.HasValue &&
                            r.Student.User != null &&
                            r.Status != null &&
                            EligibleRequestStatuses.Contains(r.Status))
                .Select(r => new EligibleRequestRow
                {
                    OtherUserId = r.Student!.UserId!.Value,
                    OtherName = r.Student.User!.FullName ?? "Student",
                    StudentId = r.StudentId!.Value,
                    RequestId = r.RequestId,
                    CourseName = r.Course != null ? r.Course.CourseTitle : null,
                    ClassDate = r.ClassDate,
                    Day = r.Day,
                    Time = r.Time,
                    Status = r.Status
                })
                .ToListAsync(cancellationToken);

            var parents = new List<(int ParentUserId, EligibleRequestRow Row)>();
            foreach (var student in rows.GroupBy(r => r.StudentId))
            {
                foreach (var parentUserId in await _db.ParentUserIds(student.Key))
                    parents.AddRange(student.Select(row => (parentUserId, row)));
            }

            foreach (var parent in parents.GroupBy(p => p.ParentUserId))
            {
                var children = string.Join(", ", parent.Select(p => p.Row.OtherName).Distinct());
                parentRows.AddRange(parent.Select(p => new EligibleRequestRow
                {
                    OtherUserId = parent.Key,
                    OtherName = $"Parent of {children}",
                    RequestId = p.Row.RequestId,
                    CourseName = $"{p.Row.CourseName ?? "Class"} ({p.Row.OtherName})",
                    ClassDate = p.Row.ClassDate,
                    Day = p.Row.Day,
                    Time = p.Row.Time,
                    Status = p.Row.Status
                }));
            }
        }
        else if (string.Equals(user.Role, "Parent", StringComparison.OrdinalIgnoreCase))
        {
            // The tutors of the parent's own children.
            var childIds = await _db.ChildIds(user.UserId);

            otherRole = "Tutor";
            rows = await _db.Requests.AsNoTracking()
                .Where(r => r.StudentId.HasValue &&
                            childIds.Contains(r.StudentId.Value) &&
                            r.Tutor != null &&
                            r.Tutor.UserId.HasValue &&
                            r.Tutor.User != null &&
                            r.Status != null &&
                            EligibleRequestStatuses.Contains(r.Status))
                .Select(r => new EligibleRequestRow
                {
                    OtherUserId = r.Tutor!.UserId!.Value,
                    OtherName = r.Tutor.User!.FullName ?? "Tutor",
                    RequestId = r.RequestId,
                    // The child's name tells classes of brothers and sisters apart.
                    CourseName = (r.Course != null ? r.Course.CourseTitle : "Class")
                                 + " (" + (r.Student!.User!.FullName ?? "Student") + ")",
                    ClassDate = r.ClassDate,
                    Day = r.Day,
                    Time = r.Time,
                    Status = r.Status
                })
                .ToListAsync(cancellationToken);
        }
        else
        {
            return Forbid();
        }

        var parentIds = parentRows.Select(r => r.OtherUserId).ToHashSet();
        var people = rows.Concat(parentRows)
            .GroupBy(r => r.OtherUserId)
            .Select(g => new
            {
                user_id = g.Key,
                full_name = g.First().OtherName,
                role = parentIds.Contains(g.Key) ? "Parent" : otherRole,
                requests = g.GroupBy(r => r.RequestId)
                    .Select(rg => rg.First())
                    .OrderByDescending(r => r.ClassDate)
                    .ThenByDescending(r => r.RequestId)
                    .Select(r => new
                    {
                        request_id = r.RequestId,
                        course_name = r.CourseName,
                        class_date = r.ClassDate,
                        day = r.Day,
                        time = r.Time,
                        request_status = r.Status
                    })
                    .ToList()
            })
            .OrderBy(p => p.full_name)
            .ToList();

        return Ok(new { success = true, data = people });
    }

    /// <summary>Creates a complaint against a party with an existing or historical class relationship.</summary>
    [HttpPost]
    [Authorize(Roles = "Student,Tutor,Parent")]
    public async Task<IActionResult> SubmitComplaint(
        [FromBody] CreateComplaintRequest request,
        CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized(new { success = false, message = "Invalid user token." });

        var complainantRole = NormalizeUserRole(user.Role);
        if (complainantRole is not ("Student" or "Tutor" or "Parent"))
            return Forbid();

        if (request is null)
            return BadRequest(new { success = false, message = "Complaint data is required." });

        var (content, contentError) = ReadContent(
            request.ComplaintReason, request.OtherReason, request.ComplaintDescription);
        if (content is null)
            return BadRequest(new { success = false, message = contentError });
        var (reason, otherReason, description) = content.Value;

        var relationshipError = await CheckRelationshipAsync(
            user, complainantRole, request.AccusedUserId, request.RelatedRequestId, cancellationToken);
        if (relationshipError is not null)
            return BadRequest(new { success = false, message = relationshipError });

        var now = DateTime.UtcNow;
        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var duplicateExists = await _db.Complaints.AnyAsync(c =>
            c.ComplainantUserId == user.UserId &&
            c.AccusedUserId == request.AccusedUserId &&
            c.RelatedRequestId == request.RelatedRequestId &&
            c.ComplaintReason == reason &&
            c.CreatedAt >= now.AddMinutes(-5) &&
            c.WithdrawnAt == null &&
            (c.Status == "Pending" || c.Status == "UnderReview"),
            cancellationToken);
        if (duplicateExists)
            return Conflict(new { success = false, message = "A matching complaint was submitted recently. Please wait before submitting it again." });
        var complaint = new Complaint
        {
            ComplainantUserId = user.UserId,
            AccusedUserId = request.AccusedUserId,
            RelatedRequestId = request.RelatedRequestId,
            ComplaintReason = reason,
            OtherReason = otherReason,
            ComplaintDescription = description,
            Status = "Pending",
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.Complaints.Add(complaint);
        await _db.SaveChangesAsync(cancellationToken);

        _db.ComplaintStatusHistories.Add(new ComplaintStatusHistory
        {
            ComplaintId = complaint.ComplaintId,
            PreviousStatus = null,
            NewStatus = "Pending",
            AdminResponse = null,
            ChangedByUserId = user.UserId,
            ChangedByRole = complainantRole,
            CreatedAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (CourseRestrictionRules.SeriousReasons.Contains(complaint.ComplaintReason))
            await TellAdminsIfTutor(complaint, "filed");

        return CreatedAtAction(
            nameof(GetMyComplaintDetails),
            new { id = complaint.ComplaintId },
            new
            {
                success = true,
                complaint_id = complaint.ComplaintId,
                status = complaint.Status,
                message = "Complaint submitted successfully."
            });
    }

    /// <summary>Complaints the caller submitted.</summary>
    [HttpGet("my")]
    [Authorize(Roles = "Student,Tutor,Parent")]
    public async Task<IActionResult> GetMyComplaints(CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (userId is null)
            return Unauthorized(new { success = false, message = "Invalid user token." });

        return await ListForUserAsync(
            BuildSummaryQuery().Where(c => c.ComplainantUserId == userId.Value),
            userId.Value, cancellationToken);
    }

    /// <summary>Complaints submitted against the caller.</summary>
    [HttpGet("received")]
    [Authorize(Roles = "Student,Tutor,Parent")]
    public async Task<IActionResult> GetReceivedComplaints(CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (userId is null)
            return Unauthorized(new { success = false, message = "Invalid user token." });

        return await ListForUserAsync(
            BuildSummaryQuery().Where(c => c.AccusedUserId == userId.Value),
            userId.Value, cancellationToken);
    }

    /// <summary>Complaints by or against the parent's linked children. Read only.</summary>
    [HttpGet("children")]
    [Authorize(Roles = "Parent")]
    public async Task<IActionResult> GetChildrenComplaints(CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (userId is null)
            return Unauthorized(new { success = false, message = "Invalid user token." });

        var children = await ChildUserIdsAsync(userId.Value, cancellationToken);
        return await ListForUserAsync(
            BuildSummaryQuery().Where(c =>
                (children.Contains(c.ComplainantUserId) || children.Contains(c.AccusedUserId)) &&
                c.ComplainantUserId != userId.Value && c.AccusedUserId != userId.Value),
            userId.Value, cancellationToken);
    }

    [HttpGet("my/{id:int}")]
    [Authorize(Roles = "Student,Tutor,Parent")]
    public async Task<IActionResult> GetMyComplaintDetails(int id, CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (userId is null)
            return Unauthorized(new { success = false, message = "Invalid user token." });

        var complaint = await BuildSummaryQuery()
            .SingleOrDefaultAsync(c => c.ComplaintId == id && c.WithdrawnAt == null, cancellationToken);

        var allowed = complaint is not null &&
                      (complaint.ComplainantUserId == userId.Value || complaint.AccusedUserId == userId.Value);
        if (complaint is not null && !allowed && User.IsInRole("Parent"))
        {
            var children = await ChildUserIdsAsync(userId.Value, cancellationToken);
            allowed = children.Contains(complaint.ComplainantUserId) || children.Contains(complaint.AccusedUserId);
        }
        if (complaint is null || !allowed)
            return NotFound(new { success = false, message = "Complaint not found." });

        SetPermissions(complaint, userId.Value);
        var history = await BuildHistoryQuery()
            .Where(h => h.ComplaintId == id)
            .OrderBy(h => h.CreatedAt)
            .ToListAsync(cancellationToken);
        return Ok(new { success = true, complaint, history });
    }

    /// <summary>Changes the caller's own open complaint. The accused person stays the same.</summary>
    [HttpPut("{id:int}")]
    [Authorize(Roles = "Student,Tutor,Parent")]
    public async Task<IActionResult> UpdateComplaint(
        int id,
        [FromBody] UpdateComplaintRequest request,
        CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized(new { success = false, message = "Invalid user token." });
        var role = NormalizeUserRole(user.Role);
        if (role is not ("Student" or "Tutor" or "Parent"))
            return Forbid();

        // Someone else's complaint looks the same as a missing one.
        var complaint = await _db.Complaints.AsNoTracking().SingleOrDefaultAsync(c =>
            c.ComplaintId == id && c.ComplainantUserId == user.UserId && c.WithdrawnAt == null,
            cancellationToken);
        if (complaint is null)
            return NotFound(new { success = false, message = "Complaint not found." });
        if (!OpenStatuses.Contains(complaint.Status))
            return Conflict(new { success = false, message = "A resolved or rejected complaint can no longer be edited." });

        if (request is null)
            return BadRequest(new { success = false, message = "Complaint data is required." });
        var (content, contentError) = ReadContent(
            request.ComplaintReason, request.OtherReason, request.ComplaintDescription);
        if (content is null)
            return BadRequest(new { success = false, message = contentError });
        var (reason, otherReason, description) = content.Value;

        var relationshipError = await CheckRelationshipAsync(
            user, role, complaint.AccusedUserId, request.RelatedRequestId, cancellationToken);
        if (relationshipError is not null)
            return BadRequest(new { success = false, message = relationshipError });

        var now = DateTime.UtcNow;
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        // The status is checked again in the update, so an Admin decision made meanwhile wins.
        var changed = await OpenComplaint(id, user.UserId).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.ComplaintReason, reason)
            .SetProperty(c => c.OtherReason, otherReason)
            .SetProperty(c => c.ComplaintDescription, description)
            .SetProperty(c => c.RelatedRequestId, request.RelatedRequestId)
            .SetProperty(c => c.UpdatedAt, now), cancellationToken);
        if (changed == 0)
            return Conflict(new { success = false, message = "This complaint can no longer be edited." });

        var status = await _db.Complaints.Where(c => c.ComplaintId == id)
            .Select(c => c.Status)
            .SingleAsync(cancellationToken);
        _db.ComplaintStatusHistories.Add(new ComplaintStatusHistory
        {
            ComplaintId = id,
            PreviousStatus = status,
            NewStatus = status,
            ChangedByUserId = user.UserId,
            ChangedByRole = role,
            CreatedAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return Ok(new { success = true, complaint_id = id, status, message = "Complaint updated." });
    }

    /// <summary>Removes the caller's own open complaint from users' lists. Admin keeps the record.</summary>
    [HttpDelete("{id:int}")]
    [Authorize(Roles = "Student,Tutor,Parent")]
    public async Task<IActionResult> DeleteComplaint(int id, CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (userId is null)
            return Unauthorized(new { success = false, message = "Invalid user token." });

        var exists = await _db.Complaints.AnyAsync(c =>
            c.ComplaintId == id && c.ComplainantUserId == userId.Value && c.WithdrawnAt == null,
            cancellationToken);
        if (!exists)
            return NotFound(new { success = false, message = "Complaint not found." });

        var now = DateTime.UtcNow;
        var changed = await OpenComplaint(id, userId.Value).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.WithdrawnAt, now)
            .SetProperty(c => c.UpdatedAt, now), cancellationToken);
        if (changed == 0)
            return Conflict(new { success = false, message = "A resolved or rejected complaint cannot be deleted." });

        return Ok(new { success = true, message = "Complaint deleted." });
    }
    [HttpGet("admin")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetAllComplaints(
        [FromQuery] string? status,
        CancellationToken cancellationToken)
    {
        var query = BuildSummaryQuery(includePrivateDetails: true);
        if (!string.IsNullOrWhiteSpace(status))
        {
            var canonical = ComplaintStatuses.FirstOrDefault(s =>
                string.Equals(s, status.Trim(), StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
                return BadRequest(new { success = false, message = "Invalid complaint status filter." });
            query = query.Where(c => c.Status == canonical);
        }

        var data = await query.OrderByDescending(c => c.CreatedAt).ToListAsync(cancellationToken);
        return Ok(new { success = true, data });
    }

    [HttpGet("admin/{id:int}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetAdminComplaintDetails(int id, CancellationToken cancellationToken)
    {
        var complaint = await BuildSummaryQuery(includePrivateDetails: true)
            .SingleOrDefaultAsync(c => c.ComplaintId == id, cancellationToken);
        if (complaint is null)
            return NotFound(new { success = false, message = "Complaint not found." });

        var history = await BuildHistoryQuery()
            .Where(h => h.ComplaintId == id)
            .OrderBy(h => h.CreatedAt)
            .ToListAsync(cancellationToken);
        var flags = await _db.Complaints.AsNoTracking().Where(c => c.ComplaintId == id)
            .Select(c => new { is_upheld = c.IsUpheld, is_serious = c.IsSerious }).FirstAsync(cancellationToken);
        return Ok(new { success = true, complaint, history, flags });
    }

    [HttpPut("admin/{id:int}/review")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ReviewComplaint(
        int id,
        [FromBody] ReviewComplaintRequest request,
        CancellationToken cancellationToken)
    {
        var adminId = GetUserId();
        if (adminId is null)
            return Unauthorized(new { success = false, message = "Invalid user token." });

        if (request is null)
            return BadRequest(new { success = false, message = "Review data is required." });

        var nextStatus = ComplaintStatuses.FirstOrDefault(s =>
            string.Equals(s, request.Status?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (nextStatus is null)
            return BadRequest(new { success = false, message = "Select a valid complaint status." });

        var response = request.AdminResponse?.Trim();
        if (string.IsNullOrWhiteSpace(response) || response.Length > 4000)
            return BadRequest(new { success = false, message = "Admin response is required and must be 4,000 characters or fewer." });

        var complaint = await _db.Complaints
            .SingleOrDefaultAsync(c => c.ComplaintId == id, cancellationToken);
        if (complaint is null)
            return NotFound(new { success = false, message = "Complaint not found." });

        var now = DateTime.UtcNow;
        var previousStatus = complaint.Status;
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        complaint.Status = nextStatus;
        complaint.AdminResponse = response;
        complaint.ReviewedByUserId = adminId.Value;
        complaint.UpdatedAt = now;
        complaint.ResolvedAt = nextStatus == "Resolved" ? complaint.ResolvedAt ?? now : null;
        // Upheld only means something for a resolved complaint.
        complaint.IsUpheld = nextStatus == "Resolved" && (request.IsUpheld ?? complaint.IsUpheld);
        var becameSerious = request.IsSerious == true && !complaint.IsSerious;
        complaint.IsSerious = request.IsSerious ?? complaint.IsSerious;

        _db.ComplaintStatusHistories.Add(new ComplaintStatusHistory
        {
            ComplaintId = complaint.ComplaintId,
            PreviousStatus = previousStatus,
            NewStatus = nextStatus,
            AdminResponse = response,
            ChangedByUserId = adminId.Value,
            ChangedByRole = "Admin",
            CreatedAt = now
        });

        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (becameSerious) await TellAdminsIfTutor(complaint, "marked serious");
        // A verified serious complaint opens a monitoring case at once; the review is already saved.
        if (complaint.IsUpheld && complaint.IsSerious)
            try { await _db.SeriousComplaint(complaint); }
            catch (Exception ex)
            {
                HttpContext.RequestServices.GetRequiredService<ILogger<ComplaintController>>()
                    .LogError(ex, "The serious complaint could not be added to monitoring.");
            }

        return Ok(new
        {
            success = true,
            message = "Complaint review saved.",
            complaint_id = complaint.ComplaintId,
            previous_status = previousStatus,
            status = complaint.Status,
            updated_at = complaint.UpdatedAt,
            resolved_at = complaint.ResolvedAt
        });
    }

    /// <summary>A serious complaint against a tutor needs the Admin's review at once.</summary>
    private async Task TellAdminsIfTutor(Complaint complaint, string what)
    {
        var tutor = await _db.Users.Where(u => u.UserId == complaint.AccusedUserId && u.Role == "Tutor")
            .Select(u => u.FullName).FirstOrDefaultAsync();
        if (tutor == null) return;
        await _notifications.ToAdmins(_db, "Urgent: serious complaint",
            $"Complaint #{complaint.ComplaintId} about {tutor} ({complaint.ComplaintReason}) was {what}. Please review it.",
            $"serious-complaint:{complaint.ComplaintId}:{what}");
    }

    private IQueryable<ComplaintSummary> BuildSummaryQuery(bool includePrivateDetails = false)
    {
        var query =
            from c in _db.Complaints.AsNoTracking()
            join complainant in _db.Users.AsNoTracking() on c.ComplainantUserId equals complainant.UserId
            join accused in _db.Users.AsNoTracking() on c.AccusedUserId equals accused.UserId
            join request in _db.Requests.AsNoTracking() on c.RelatedRequestId equals (int?)request.RequestId into requests
            from request in requests.DefaultIfEmpty()
            join course in _db.Courses.AsNoTracking() on request!.CourseId equals (int?)course.CourseId into courses
            from course in courses.DefaultIfEmpty()
            join reviewer in _db.Users.AsNoTracking() on c.ReviewedByUserId equals (int?)reviewer.UserId into reviewers
            from reviewer in reviewers.DefaultIfEmpty()
            join student in _db.Students.AsNoTracking() on request!.StudentId equals (int?)student.StudentId into students
            from student in students.DefaultIfEmpty()
            join studentUser in _db.Users.AsNoTracking() on student!.UserId equals (int?)studentUser.UserId into studentUsers
            from studentUser in studentUsers.DefaultIfEmpty()
            select new ComplaintSummary
            {
                ComplaintId = c.ComplaintId,
                ComplainantUserId = c.ComplainantUserId,
                ComplainantName = complainant.FullName,
                ComplainantEmail = includePrivateDetails ? complainant.Email : null,
                ComplainantRole = complainant.Role,
                AccusedUserId = c.AccusedUserId,
                AccusedName = accused.FullName,
                AccusedEmail = includePrivateDetails ? accused.Email : null,
                AccusedPhone = includePrivateDetails ? accused.Phone : null,
                AccusedRole = accused.Role,
                RelatedRequestId = c.RelatedRequestId,
                CourseName = course != null ? course.CourseTitle : null,
                ClassDate = request != null ? request.ClassDate : null,
                ClassDay = request != null ? request.Day : null,
                ClassTime = request != null ? request.Time : null,
                RequestStatus = request != null ? request.Status : null,
                ComplaintReason = c.ComplaintReason,
                OtherReason = c.OtherReason,
                ComplaintDescription = c.ComplaintDescription,
                Status = c.Status,
                AdminResponse = c.AdminResponse,
                ReviewedByUserId = c.ReviewedByUserId,
                ReviewedByName = reviewer != null ? reviewer.FullName : null,
                CreatedAt = c.CreatedAt,
                UpdatedAt = c.UpdatedAt,
                ResolvedAt = c.ResolvedAt,
                WithdrawnAt = c.WithdrawnAt,
                StudentName = studentUser != null ? studentUser.FullName : null
            };
        return query;
    }

    private IQueryable<ComplaintHistoryItem> BuildHistoryQuery() =>
        from h in _db.ComplaintStatusHistories.AsNoTracking()
        join actor in _db.Users.AsNoTracking() on h.ChangedByUserId equals actor.UserId
        select new ComplaintHistoryItem
        {
            ComplaintStatusHistoryId = h.ComplaintStatusHistoryId,
            ComplaintId = h.ComplaintId,
            PreviousStatus = h.PreviousStatus,
            NewStatus = h.NewStatus,
            AdminResponse = h.AdminResponse,
            ChangedByUserId = h.ChangedByUserId,
            ChangedByName = actor.FullName,
            ChangedByRole = h.ChangedByRole,
            CreatedAt = h.CreatedAt
        };

    private IQueryable<Complaint> OpenComplaint(int id, int userId) =>
        _db.Complaints.Where(c => c.ComplaintId == id && c.ComplainantUserId == userId &&
                                  c.WithdrawnAt == null && OpenStatuses.Contains(c.Status));

    private async Task<IActionResult> ListForUserAsync(
        IQueryable<ComplaintSummary> query, int userId, CancellationToken cancellationToken)
    {
        var data = await query
            .Where(c => c.WithdrawnAt == null)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(cancellationToken);
        data.ForEach(c => SetPermissions(c, userId));
        return Ok(new { success = true, data });
    }

    private static void SetPermissions(ComplaintSummary complaint, int userId) =>
        complaint.CanEdit = complaint.CanDelete =
            complaint.ComplainantUserId == userId && OpenStatuses.Contains(complaint.Status);

    private async Task<List<int>> ChildUserIdsAsync(int parentUserId, CancellationToken cancellationToken)
    {
        var childIds = await _db.ChildIds(parentUserId);
        return await _db.Students
            .Where(s => childIds.Contains(s.StudentId) && s.UserId != null)
            .Select(s => (int)s.UserId!)
            .ToListAsync(cancellationToken);
    }

    private static ((string Reason, string? OtherReason, string Description)? Content, string? Error) ReadContent(
        string? complaintReason, string? other, string? text)
    {
        var reason = ComplaintReasons.FirstOrDefault(r =>
            string.Equals(r, complaintReason?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (reason is null)
            return (null, "Select a valid complaint reason.");

        var description = text?.Trim();
        if (string.IsNullOrWhiteSpace(description) || description.Length > 4000)
            return (null, "Description is required and must be 4,000 characters or fewer.");

        var otherReason = other?.Trim();
        if (reason == "Other" && string.IsNullOrWhiteSpace(otherReason))
            return (null, "Please specify the reason when selecting Other.");
        if (otherReason?.Length > 200)
            return (null, "Other reason must be 200 characters or fewer.");

        return ((reason, reason == "Other" ? otherReason : null, description), null);
    }

    /// <summary>Null when the caller may complain about this person for this class.</summary>
    private async Task<string?> CheckRelationshipAsync(
        User user, string complainantRole, int accusedUserId, int? relatedRequestId,
        CancellationToken cancellationToken)
    {
        if (accusedUserId <= 0 || accusedUserId == user.UserId)
            return "Select another valid user. You cannot complain against yourself.";

        var accused = await _db.Users.AsNoTracking()
            .SingleOrDefaultAsync(u => u.UserId == accusedUserId, cancellationToken);
        var accusedRole = NormalizeUserRole(accused?.Role);
        var roleAllowed = complainantRole == "Tutor"
            ? accusedRole is "Student" or "Parent"
            : accusedRole == "Tutor";
        if (!roleAllowed)
            return complainantRole == "Tutor"
                ? "The accused user must be an existing Student or Parent."
                : "The accused user must be an existing Tutor.";

        // One student, or all children of a parent.
        List<int> studentIds;
        int? tutorId;
        if (complainantRole is "Student" or "Parent")
        {
            studentIds = complainantRole == "Parent"
                ? await _db.ChildIds(user.UserId)
                : await _db.Students.AsNoTracking()
                    .Where(s => s.UserId == user.UserId)
                    .Select(s => s.StudentId)
                    .ToListAsync(cancellationToken);
            tutorId = await _db.Tutors.AsNoTracking()
                .Where(t => t.UserId == accusedUserId)
                .Select(t => (int?)t.TutorId)
                .SingleOrDefaultAsync(cancellationToken);
        }
        else
        {
            tutorId = await _db.Tutors.AsNoTracking()
                .Where(t => t.UserId == user.UserId)
                .Select(t => (int?)t.TutorId)
                .SingleOrDefaultAsync(cancellationToken);
            studentIds = accusedRole == "Parent"
                ? await _db.ChildIds(accusedUserId)
                : await _db.Students.AsNoTracking()
                    .Where(s => s.UserId == accusedUserId)
                    .Select(s => s.StudentId)
                    .ToListAsync(cancellationToken);
        }

        if (studentIds.Count == 0 || tutorId is null)
            return "The Student/Tutor profile could not be found.";

        var relatedRequests = _db.Requests.AsNoTracking()
            .Where(r => r.StudentId != null && studentIds.Contains(r.StudentId.Value) &&
                        r.TutorId == tutorId.Value &&
                        r.Status != null &&
                        EligibleRequestStatuses.Contains(r.Status));

        if (!await relatedRequests.AnyAsync(cancellationToken))
            return "Complaints are allowed only between users with an existing or previous class/course relationship.";

        // A parent account has no student of its own, so the class says which child is meant.
        if (relatedRequestId is null && (complainantRole == "Parent" || accusedRole == "Parent"))
            return "Select the class this complaint is about.";

        if (relatedRequestId.HasValue &&
            !await relatedRequests.AnyAsync(r => r.RequestId == relatedRequestId.Value, cancellationToken))
            return "The selected class does not belong to this Student–Tutor relationship.";

        return null;
    }
    private async Task<User?> GetCurrentUserAsync(CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        return userId.HasValue
            ? await _db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.UserId == userId.Value, cancellationToken)
            : null;
    }

    private int? GetUserId() =>
        int.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : null;

    private static string? NormalizeUserRole(string? role)
    {
        if (string.Equals(role, "Student", StringComparison.OrdinalIgnoreCase)) return "Student";
        if (string.Equals(role, "Tutor", StringComparison.OrdinalIgnoreCase)) return "Tutor";
        if (string.Equals(role, "Parent", StringComparison.OrdinalIgnoreCase)) return "Parent";
        if (string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase)) return "Admin";
        return null;
    }

    private sealed class EligibleRequestRow
    {
        public int OtherUserId { get; set; }
        public int StudentId { get; set; }
        public string OtherName { get; set; } = "";
        public int RequestId { get; set; }
        public string? CourseName { get; set; }
        public DateOnly? ClassDate { get; set; }
        public string? Day { get; set; }
        public string? Time { get; set; }
        public string? Status { get; set; }
    }

    private sealed class ComplaintSummary
    {
        [JsonPropertyName("complaint_id")] public int ComplaintId { get; set; }
        [JsonPropertyName("complainant_user_id")] public int ComplainantUserId { get; set; }
        [JsonPropertyName("complainant_name")] public string? ComplainantName { get; set; }
        [JsonPropertyName("complainant_email")] public string? ComplainantEmail { get; set; }
        [JsonPropertyName("complainant_role")] public string? ComplainantRole { get; set; }
        [JsonPropertyName("accused_user_id")] public int AccusedUserId { get; set; }
        [JsonPropertyName("accused_name")] public string? AccusedName { get; set; }
        [JsonPropertyName("accused_email")] public string? AccusedEmail { get; set; }
        [JsonPropertyName("accused_phone")] public string? AccusedPhone { get; set; }
        [JsonPropertyName("accused_role")] public string? AccusedRole { get; set; }
        [JsonPropertyName("related_request_id")] public int? RelatedRequestId { get; set; }
        [JsonPropertyName("course_name")] public string? CourseName { get; set; }
        [JsonPropertyName("class_date")] public DateOnly? ClassDate { get; set; }
        [JsonPropertyName("class_day")] public string? ClassDay { get; set; }
        [JsonPropertyName("class_time")] public string? ClassTime { get; set; }
        [JsonPropertyName("request_status")] public string? RequestStatus { get; set; }
        [JsonPropertyName("complaint_reason")] public string ComplaintReason { get; set; } = "";
        [JsonPropertyName("other_reason")] public string? OtherReason { get; set; }
        [JsonPropertyName("complaint_description")] public string ComplaintDescription { get; set; } = "";
        [JsonPropertyName("status")] public string Status { get; set; } = "Pending";
        [JsonPropertyName("admin_response")] public string? AdminResponse { get; set; }
        [JsonPropertyName("reviewed_by_user_id")] public int? ReviewedByUserId { get; set; }
        [JsonPropertyName("reviewed_by_name")] public string? ReviewedByName { get; set; }
        [JsonPropertyName("created_at")] public DateTime CreatedAt { get; set; }
        [JsonPropertyName("updated_at")] public DateTime UpdatedAt { get; set; }
        [JsonPropertyName("resolved_at")] public DateTime? ResolvedAt { get; set; }
        [JsonPropertyName("withdrawn_at")] public DateTime? WithdrawnAt { get; set; }
        [JsonPropertyName("student_name")] public string? StudentName { get; set; }
        [JsonPropertyName("can_edit")] public bool CanEdit { get; set; }
        [JsonPropertyName("can_delete")] public bool CanDelete { get; set; }
    }

    private sealed class ComplaintHistoryItem
    {
        [JsonPropertyName("history_id")] public int ComplaintStatusHistoryId { get; set; }
        [JsonPropertyName("complaint_id")] public int ComplaintId { get; set; }
        [JsonPropertyName("previous_status")] public string? PreviousStatus { get; set; }
        [JsonPropertyName("new_status")] public string NewStatus { get; set; } = "";
        [JsonPropertyName("admin_response")] public string? AdminResponse { get; set; }
        [JsonPropertyName("changed_by_user_id")] public int ChangedByUserId { get; set; }
        [JsonPropertyName("changed_by_name")] public string? ChangedByName { get; set; }
        [JsonPropertyName("changed_by_role")] public string ChangedByRole { get; set; } = "";
        [JsonPropertyName("created_at")] public DateTime CreatedAt { get; set; }
    }
}

public sealed class CreateComplaintRequest
{
    [JsonPropertyName("accused_user_id")]
    [Range(1, int.MaxValue)]
    public int AccusedUserId { get; set; }

    [JsonPropertyName("related_request_id")]
    public int? RelatedRequestId { get; set; }

    [JsonPropertyName("complaint_reason")]
    [Required, StringLength(80)]
    public string? ComplaintReason { get; set; }

    [JsonPropertyName("other_reason")]
    [StringLength(200)]
    public string? OtherReason { get; set; }

    [JsonPropertyName("complaint_description")]
    [Required, StringLength(4000, MinimumLength = 10)]
    public string? ComplaintDescription { get; set; }
}

public sealed class UpdateComplaintRequest
{
    [JsonPropertyName("related_request_id")]
    public int? RelatedRequestId { get; set; }

    [JsonPropertyName("complaint_reason")]
    [Required, StringLength(80)]
    public string? ComplaintReason { get; set; }

    [JsonPropertyName("other_reason")]
    [StringLength(200)]
    public string? OtherReason { get; set; }

    [JsonPropertyName("complaint_description")]
    [Required, StringLength(4000, MinimumLength = 10)]
    public string? ComplaintDescription { get; set; }
}
public sealed class ReviewComplaintRequest
{
    [JsonPropertyName("status")]
    [Required, StringLength(20)]
    public string? Status { get; set; }

    [JsonPropertyName("admin_response")]
    [Required, StringLength(4000, MinimumLength = 2)]
    public string? AdminResponse { get; set; }
    [JsonPropertyName("is_upheld")]
    public bool? IsUpheld { get; set; }

    [JsonPropertyName("is_serious")]
    public bool? IsSerious { get; set; }
}