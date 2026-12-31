using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

/// <summary>
/// Everything about one student's subject, grouped by topic. Read only. A student sees their
/// own; a tutor sees a student they teach, and only their own assignments, files and classes.
/// </summary>
public sealed record SpecialTopicDto(string? TopicName, string? Description);

[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "Student,Tutor")]
public sealed class SubjectTopicsController : ControllerBase
{
    private readonly HouseofTutorContext db;
    public SubjectTopicsController(HouseofTutorContext db) => this.db = db;

    [HttpGet("courses")]
    public async Task<IActionResult> Courses()
    {
        if (User.IsInRole("Student"))
        {
            if (await db.StudentIdOf(User.UserId()) is not int studentId)
                return NotFound(new { message = "Student not found." });
            var own = await db.StudentCourses.Where(c => c.StudentId == studentId).Select(c => c.CourseId).ToListAsync();
            var ownTitles = await db.CourseTitles(own);
            return Ok(own.Distinct().Select(id => new { courseId = id, courseName = ownTitles.GetValueOrDefault(id, "Subject") })
                .OrderBy(c => c.courseName));
        }
        var tutor = await db.ActiveTutor(User.UserId());
        if (tutor == null) return NotFound(new { message = "Tutor not found." });
        var teaching = await db.Teaching(tutor.TutorId);
        var titles = await db.CourseTitles(teaching.Select(x => x.CourseId));
        var names = await db.StudentNames(teaching.Select(x => x.StudentId).Distinct().ToList());
        return Ok(teaching.GroupBy(x => x.CourseId).Select(g => new
        {
            courseId = g.Key,
            courseName = titles.GetValueOrDefault(g.Key, "Subject"),
            students = g.Select(x => new { studentId = x.StudentId, name = names.GetValueOrDefault(x.StudentId, "Student") })
                .OrderBy(s => s.name)
        }).OrderBy(c => c.courseName));
    }

    [HttpGet("{courseId:int}")]
    public async Task<IActionResult> Subject(int courseId, int? studentId)
    {
        int? tutorId = null;
        if (User.IsInRole("Student"))
        {
            studentId = await db.StudentIdOf(User.UserId());
            if (studentId == null || !await db.StudentCourses.AnyAsync(c => c.StudentId == studentId && c.CourseId == courseId))
                return NotFound(new { message = "Subject not found." });
        }
        else
        {
            var tutor = await db.ActiveTutor(User.UserId());
            if (tutor == null || studentId == null
                || !(await db.Teaching(tutor.TutorId)).Contains((courseId, studentId.Value)))
                return NotFound(new { message = "You do not teach this student in this subject." });
            tutorId = tutor.TutorId;
        }
        int student = studentId.Value;

        var assessments = await db.AssessmentStudents.AsNoTracking()
            .Include(s => s.Assessment).ThenInclude(a => a.Topics)
            .Where(s => s.StudentId == student && s.Assessment.CourseId == courseId && s.Assessment.Status != "Draft"
                        && (tutorId == null || s.Assessment.TutorId == tutorId))
            .OrderByDescending(s => s.Assessment.AssessmentDate).ToListAsync();

        var tasks = await db.StudyTasks.AsNoTracking()
            .Where(t => t.StudentId == student && t.CourseId == courseId
                        && (t.Status == "Pending" || t.Status == "Completed"))
            .OrderBy(t => t.TaskDate).ToListAsync();

        // A student gets the files of the tutors they have this subject with, as under Study Material.
        var materials = await db.StudyMaterials.AsNoTracking()
            .Where(m => m.CourseId == courseId && (tutorId != null
                ? m.TutorId == tutorId
                : db.Requests.Any(r => r.StudentId == student && r.TutorId == m.TutorId && r.CourseId == courseId
                                       && (r.Status == "Accepted" || r.Status == "Complete"))
                  || db.StudyGroupMembers.Any(g => g.StudentId == student && g.Status == "Active"
                                                   && g.StudyGroup.Status != "Cancelled"
                                                   && g.StudyGroup.TutorId == m.TutorId && g.StudyGroup.CourseId == courseId)))
            .OrderByDescending(m => m.MaterialId).ToListAsync();

        var single = await db.IndividualClassAttendances.AsNoTracking().Include(a => a.Topics)
            .Where(a => a.StudentId == student && a.CourseId == courseId && a.TutorStatus == "Present"
                        && (a.AttendanceStatus == "Present" || a.AttendanceStatus == "Late")
                        && (tutorId == null || a.TutorId == tutorId))
            .ToListAsync();
        var grouped = await db.GroupClasses.AsNoTracking().Include(c => c.Topics)
            .Where(c => c.CourseId == courseId && c.Status == "Completed" && c.TutorStatus == "Present"
                        && (tutorId == null || c.TutorId == tutorId)
                        && c.Attendance.Any(a => a.StudentId == student
                            && (a.AttendanceStatus == "Present" || a.AttendanceStatus == "Late")))
            .ToListAsync();
        var classes = single.Select(a => new { Date = a.ClassDate, Topics = a.Topics.Select(t => t.TopicId).ToList() })
            .Concat(grouped.Select(c => new { Date = c.ClassDate, Topics = c.Topics.Select(t => t.TopicId).ToList() }))
            .OrderByDescending(c => c.Date).ToList();

        var used = assessments.SelectMany(a => a.Assessment.Topics.Select(t => t.TopicId))
            .Concat(tasks.Select(t => t.TopicId))
            .Concat(materials.Where(m => m.TopicId != null).Select(m => m.TopicId!.Value))
            .Concat(classes.SelectMany(c => c.Topics)).ToHashSet();
        var topics = await db.CourseTopics.AsNoTracking()
            .Where(t => t.CourseId == courseId && (t.StudentId == null || t.StudentId == student)
                        && (t.Status != "Inactive" || used.Contains(t.TopicId)))
            .OrderBy(t => t.StudentId == null ? 0 : 1).ThenBy(t => t.TopicOrder).ThenBy(t => t.TopicId)
            .ToListAsync();

        // A student may remove their own topic until something uses it.
        var removable = new HashSet<int>();
        if (tutorId == null)
            foreach (var own in topics.Where(t => t.StudentId == student && !used.Contains(t.TopicId)))
                if (!await TopicWriter.InUse(db, own.TopicId)) removable.Add(own.TopicId);

        object Assessment(AssessmentStudent s) => new
        {
            s.Assessment.AssessmentId,
            s.Assessment.Title,
            type = s.Assessment.AssessmentType,
            date = s.Assessment.AssessmentDate,
            s.Assessment.TotalMarks,
            published = s.ResultPublishedAt != null,
            marks = s.ResultPublishedAt != null ? s.ObtainedMarks : null,
            isAbsent = s.ResultPublishedAt != null && s.IsAbsent
        };
        object Material(StudyMaterial m) => new { m.MaterialId, m.Title, fileName = m.OriginalName };

        return Ok(new
        {
            topics = topics.Select(t => new
            {
                t.TopicId,
                t.TopicName,
                t.Description,
                isSpecial = t.StudentId != null,
                canAddTasks = tutorId != null && t.Status != "Inactive",
                canDelete = removable.Contains(t.TopicId),
                assessments = assessments.Where(a => a.Assessment.Topics.Any(x => x.TopicId == t.TopicId)).Select(Assessment),
                tasks = tasks.Where(x => x.TopicId == t.TopicId)
                    .Select(x => new { x.StudyTaskId, x.Activity, date = x.TaskDate, x.Minutes, x.Status }),
                materials = materials.Where(m => m.TopicId == t.TopicId).Select(Material),
                classDates = classes.Where(c => c.Topics.Contains(t.TopicId)).Select(c => c.Date)
            }),
            // Not tied to one topic.
            general = new
            {
                assessments = assessments.Where(a => a.Assessment.Topics.Count == 0).Select(Assessment),
                materials = materials.Where(m => m.TopicId == null).Select(Material)
            }
        });
    }

    /// <summary>A student's own (special) topic. Only they and their tutors of this subject see it.</summary>
    [Authorize(Roles = "Student"), HttpPost("{courseId:int}")]
    public async Task<IActionResult> AddSpecial(int courseId, SpecialTopicDto dto)
    {
        if (await db.StudentIdOf(User.UserId()) is not int studentId
            || !await db.StudentCourses.AnyAsync(c => c.StudentId == studentId && c.CourseId == courseId))
            return NotFound(new { message = "Subject not found." });

        var name = dto.TopicName?.Trim() ?? "";
        var description = dto.Description?.Trim() ?? "";
        if (name == "") return BadRequest(new { message = "Enter the name of your topic." });
        if (name.Length > 200) return BadRequest(new { message = "Keep the topic name within 200 characters." });
        if (description.Length > 500) return BadRequest(new { message = "Keep the description within 500 characters." });

        const string taken = "This subject already has a topic with that name.";
        if (await db.CourseTopics.AnyAsync(t => t.CourseId == courseId && t.TopicName == name
                && ((t.StudentId == null && t.Status == "Active") || t.StudentId == studentId)))
            return Conflict(new { message = taken });

        var topic = new CourseTopic
        {
            CourseId = courseId,
            StudentId = studentId,
            TopicName = name,
            Description = description == "" ? null : description,
            Status = "Special",
            CreatedDate = DateTime.Now
        };
        db.CourseTopics.Add(topic);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
        {
            return Conflict(new { message = taken });
        }
        return Ok(new { message = "Topic added. Your tutors of this subject can see it.", topic.TopicId });
    }

    [Authorize(Roles = "Student"), HttpDelete("special/{topicId:int}")]
    public async Task<IActionResult> DeleteSpecial(int topicId)
    {
        var studentId = await db.StudentIdOf(User.UserId());
        var topic = studentId == null ? null
            : await db.CourseTopics.FirstOrDefaultAsync(t => t.TopicId == topicId && t.StudentId == studentId);
        if (topic == null) return NotFound(new { message = "Topic not found." });

        const string used = "This topic is already used in a class, request, task or file, so it cannot be deleted.";
        if (await TopicWriter.InUse(db, topicId)) return Conflict(new { message = used });
        db.CourseTopics.Remove(topic);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return Conflict(new { message = used }); }
        return Ok(new { message = "Topic deleted." });
    }
}
