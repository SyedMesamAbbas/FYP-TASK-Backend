using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>Files a tutor shares with their own students of one course.</summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "Student,Tutor")]
public class StudyMaterialController : ControllerBase
{
    private readonly HouseofTutorContext db;
    private readonly SubmissionStorage storage;
    private readonly NotificationService notifications;

    public StudyMaterialController(HouseofTutorContext db, SubmissionStorage storage,
        NotificationService notifications)
    {
        this.db = db;
        this.storage = storage;
        this.notifications = notifications;
    }

    private NotFoundObjectResult NoTutor() => NotFound(new { message = "Tutor not found." });

    // The courses the Admin verified for this tutor.
    private IQueryable<Course> MyCourses(int tutorId) =>
        db.TutorCourses.AsNoTracking()
            .Where(c => c.TutorId == tutorId && c.GradeVerificationStatus == "Verified")
            .Select(c => c.Course);

    private async Task<List<object>> Rows(IQueryable<StudyMaterial> materials) =>
        (await (
            from m in materials
            join c in db.Courses on m.CourseId equals c.CourseId
            join t in db.Tutors on m.TutorId equals t.TutorId
            join x in db.CourseTopics on m.TopicId equals (int?)x.TopicId into topics
            from topic in topics.DefaultIfEmpty()
            orderby m.MaterialId descending
            select new
            {
                m.MaterialId, m.CourseId, c.CourseTitle, m.TutorId, TutorName = t.User!.FullName,
                m.TopicId, TopicName = topic == null ? null : topic.TopicName,
                m.Title, m.Description, FileName = m.OriginalName, m.SizeBytes, m.UploadedAt
            }).ToListAsync()).Cast<object>().ToList();

    [Authorize(Roles = "Tutor")]
    [HttpGet("options")]
    public async Task<IActionResult> Options()
    {
        var tutor = await db.ActiveTutor(User.UserId());
        if (tutor == null) return NoTutor();
        var courses = await MyCourses(tutor.TutorId)
            .OrderBy(c => c.CourseTitle)
            .Select(c => new { c.CourseId, c.CourseTitle }).ToListAsync();
        var ids = courses.Select(c => c.CourseId).ToList();
        var topics = await db.CourseTopics.AsNoTracking()
            .Where(t => ids.Contains(t.CourseId) && t.Status == "Active")
            .OrderBy(t => t.TopicOrder).ThenBy(t => t.TopicId)
            .Select(t => new { t.TopicId, t.CourseId, t.TopicName }).ToListAsync();
        return Ok(new { courses, topics });
    }

    [Authorize(Roles = "Tutor")]
    [HttpGet("tutor")]
    public async Task<IActionResult> ForTutor()
    {
        var tutor = await db.ActiveTutor(User.UserId());
        if (tutor == null) return NoTutor();
        return Ok(await Rows(db.StudyMaterials.AsNoTracking()
            .Where(m => m.TutorId == tutor.TutorId)));
    }

    [Authorize(Roles = "Tutor")]
    [HttpPost]
    public async Task<IActionResult> Upload([FromForm] StudyMaterialForm form)
    {
        var tutor = await db.ActiveTutor(User.UserId());
        if (tutor == null) return NoTutor();
        var title = (form.Title ?? "").Trim();
        var description = (form.Description ?? "").Trim();
        if (title == "") return BadRequest(new { message = "Title is required." });
        if (title.Length > 150 || description.Length > 500)
            return BadRequest(new { message = "The title or description is too long." });
        if (!await MyCourses(tutor.TutorId).AnyAsync(c => c.CourseId == form.CourseId))
            return BadRequest(new { message = "Choose one of your verified courses." });
        if (form.TopicId != null && !await db.CourseTopics.AnyAsync(t =>
                t.TopicId == form.TopicId && t.CourseId == form.CourseId && t.Status == "Active"))
            return BadRequest(new { message = "This topic does not belong to the course." });
        if (form.File == null) return BadRequest(new { message = "Choose a file." });
        if (SubmissionStorage.Validate(new[] { form.File }) is string problem)
            return BadRequest(new { message = problem });

        var (stored, original, contentType) = await storage.Save(form.File);
        var material = new StudyMaterial
        {
            TutorId = tutor.TutorId,
            CourseId = form.CourseId,
            TopicId = form.TopicId,
            Title = title,
            Description = description == "" ? null : description,
            OriginalName = original,
            StoredName = stored,
            ContentType = contentType,
            SizeBytes = (int)form.File.Length,
            UploadedAt = DateTime.UtcNow
        };
        db.StudyMaterials.Add(material);
        try
        {
            await db.SaveChangesAsync();
        }
        catch
        {
            storage.Delete(stored);
            throw;
        }

        var studentIds = (await db.Teaching(tutor.TutorId))
            .Where(x => x.CourseId == form.CourseId).Select(x => x.StudentId).ToList();
        var userIds = await db.Students.AsNoTracking()
            .Where(s => studentIds.Contains(s.StudentId) && s.UserId != null)
            .Select(s => s.UserId!.Value).ToListAsync();
        foreach (var userId in userIds)
            await notifications.TryCreateAsync(userId, "StudyMaterial", "New study material",
                $"Your tutor shared: {title}",
                $"study-material:{material.MaterialId}:{userId}", "StudentMaterials",
                material.MaterialId);
        return Ok(new { message = "Study material shared.", material.MaterialId });
    }

    [Authorize(Roles = "Tutor")]
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var tutor = await db.ActiveTutor(User.UserId());
        if (tutor == null) return NoTutor();
        var material = await db.StudyMaterials
            .FirstOrDefaultAsync(m => m.MaterialId == id && m.TutorId == tutor.TutorId);
        if (material == null) return NotFound(new { message = "Study material not found." });
        db.StudyMaterials.Remove(material);
        await db.SaveChangesAsync();
        storage.Delete(material.StoredName);
        return Ok(new { message = "Study material deleted." });
    }

    // A student sees a file only if this tutor teaches them this course.
    private async Task<List<int>> VisibleIds(int studentId)
    {
        var booked = db.Requests
            .Where(r => r.StudentId == studentId
                        && (r.Status == "Accepted" || r.Status == "Complete"));
        var groups = db.StudyGroupMembers
            .Where(g => g.StudentId == studentId && g.Status == "Active"
                        && g.StudyGroup.Status != "Cancelled");
        return await db.StudyMaterials.AsNoTracking()
            .Where(m => booked.Any(r => r.TutorId == m.TutorId && r.CourseId == m.CourseId)
                        || groups.Any(g => g.StudyGroup.TutorId == m.TutorId
                                           && g.StudyGroup.CourseId == m.CourseId))
            .Select(m => m.MaterialId).ToListAsync();
    }

    [Authorize(Roles = "Student")]
    [HttpGet("student")]
    public async Task<IActionResult> ForStudent()
    {
        if (await db.StudentIdOf(User.UserId()) is not int studentId)
            return NotFound(new { message = "Student not found." });
        var ids = await VisibleIds(studentId);
        return Ok(await Rows(db.StudyMaterials.AsNoTracking()
            .Where(m => ids.Contains(m.MaterialId))));
    }

    [HttpGet("{id:int}/file")]
    public async Task<IActionResult> Download(int id)
    {
        var material = await db.StudyMaterials.AsNoTracking()
            .FirstOrDefaultAsync(m => m.MaterialId == id);
        var allowed = false;
        if (material != null && User.IsInRole("Tutor"))
            allowed = (await db.ActiveTutor(User.UserId()))?.TutorId == material.TutorId;
        else if (material != null && await db.StudentIdOf(User.UserId()) is int studentId)
            allowed = (await VisibleIds(studentId)).Contains(id);

        var path = allowed ? storage.Find(material!.StoredName) : null;
        return path == null
            ? NotFound(new { message = "File not found." })
            : PhysicalFile(path, material!.ContentType, material.OriginalName);
    }
}
