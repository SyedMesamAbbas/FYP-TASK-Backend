using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers;

public sealed record WeakAreaInput(int TopicId, string? Note);

/// <summary>The class and student are only read when the feedback is created.</summary>
public sealed record ClassFeedbackInput(int RequestId, int? StudyGroupId, int StudentId, int? TopicId,
    string? Understanding, string? Homework, string? Participation, string? HomeworkComment,
    string? ParticipationComment, string? Suggestions, List<WeakAreaInput>? WeakAreas);

/// <summary>
/// Structured feedback after a class. The tutor of the class writes it; that tutor, the student and
/// the student's parents read it. Attendance, marks, ratings and performance are never changed here.
/// </summary>
[ApiController]
[Route("api/class-feedback")]
[Authorize]
[ClassFeedbackErrors]
public sealed class ClassFeedbackController : ControllerBase
{
    private const int ClassesShown = 60;
    private static int EditDays => Limits.Current.FeedbackEditDays;

    // Best first, so a lower position is a better level.
    private static readonly string[] Understandings = { "Excellent", "Good", "Average", "Needs Improvement" };
    private static readonly string[] Homeworks = { "Excellent", "Good", "Average", "Poor", "Not Submitted" };
    private static readonly string[] Participations = { "Highly Active", "Active", "Average", "Less Active" };

    private readonly HouseofTutorContext db;
    private readonly LessonPlanService lessons;
    private readonly NotificationService notifications;

    public ClassFeedbackController(HouseofTutorContext db, LessonPlanService lessons, NotificationService notifications)
    {
        this.db = db;
        this.lessons = lessons;
        this.notifications = notifications;
    }

    private async Task<IActionResult> ForTutor(Func<int, Task<IActionResult>> action) =>
        await db.ActiveTutor(User.UserId()) is { } tutor ? await action(tutor.TutorId)
            : StatusCode(403, new { message = "Only an approved tutor can give class feedback." });

    private ObjectResult Problem(int code, string message) => StatusCode(code, new { message });

    // ------------------------------------------------------------------ Which classes

    /// <summary>One student in one class that has ended. Blocked says why no feedback can be given.</summary>
    private sealed record Seat(LessonClass Class, int StudentId, string? Blocked);

    private async Task<List<Seat>> Seats(int tutorId, int? studentId)
    {
        var book = await lessons.Load(tutorId);
        var classes = book.Classes.Where(c => c.TutorId == tutorId && c.End <= book.Now).ToList();
        var groupIds = classes.Where(c => c.GroupId != null).Select(c => c.GroupId!.Value).Distinct().ToList();
        var members = await db.StudyGroupMembers.AsNoTracking().Where(m => groupIds.Contains(m.StudyGroupId)).ToListAsync();
        var held = await db.GroupClasses.AsNoTracking().Where(g => groupIds.Contains(g.StudyGroupId)).ToListAsync();
        var students = classes.Where(c => c.GroupId == null).Select(c => c.StudentId)
            .Concat(members.Select(m => m.StudentId)).Distinct()
            .Where(id => studentId == null || id == studentId).ToList();
        var attendance = (await db.AttendanceEntries(students, tutorId))
            .ToLookup(a => (a.StudentId, a.CourseId, a.Date, a.Start));

        var seats = new List<Seat>();
        foreach (var c in classes.OrderByDescending(c => c.Start))
        {
            var date = DateOnly.FromDateTime(c.Start);
            var start = TimeOnly.FromDateTime(c.Start);
            var group = c.GroupId == null ? null : held.FirstOrDefault(g =>
                g.StudyGroupId == c.GroupId && g.ClassDate == date && g.StartTime == start);
            var inClass = c.GroupId == null
                ? new[] { c.StudentId }.AsEnumerable()
                // Members who had joined by that day, and anyone marked in the class who has since left.
                : members.Where(m => m.StudyGroupId == c.GroupId
                        && (attendance[(m.StudentId, c.CourseId, date, start)].Any()
                            || (m.Status == "Active" && (m.JoinedDate == null || DateOnly.FromDateTime(m.JoinedDate.Value) <= date))))
                    .Select(m => m.StudentId).Distinct();

            foreach (var id in inClass.Where(id => studentId == null || id == studentId))
            {
                var marks = attendance[(id, c.CourseId, date, start)].ToList();
                var blocked = group?.Status == "Cancelled" ? "This class was cancelled."
                    : group?.TutorStatus == "Absent" || marks.Any(m => m.TutorAbsent) ? "You were marked absent from this class."
                    : marks.Any(m => m.Status is "Absent" or "Excused") ? "The student was absent from this class."
                    : null;
                seats.Add(new Seat(c, id, blocked));
            }
        }
        return seats;
    }

    private Task<ClassFeedback?> Saved(int tutorId, Seat seat) => db.ClassFeedbacks.AsNoTracking()
        .Include(f => f.WeakAreas).FirstOrDefaultAsync(f => f.TutorId == tutorId && f.StudentId == seat.StudentId
            && f.CourseId == seat.Class.CourseId && f.ClassDate == DateOnly.FromDateTime(seat.Class.Start)
            && f.StartTime == TimeOnly.FromDateTime(seat.Class.Start));

    private static bool Editable(ClassFeedback f) => f.CreatedAt.AddDays(EditDays) > PakistanTime.Now();

    [Authorize(Roles = "Tutor"), HttpGet("tutor/classes")]
    public Task<IActionResult> Classes(int? studentId = null) => ForTutor(async tutorId =>
    {
        var seats = (await Seats(tutorId, studentId)).Take(ClassesShown).ToList();
        var ids = seats.Select(s => s.StudentId).Distinct().ToList();
        var saved = (await db.ClassFeedbacks.AsNoTracking().Where(f => f.TutorId == tutorId && ids.Contains(f.StudentId))
                .Select(f => new { f.ClassFeedbackId, f.StudentId, f.CourseId, f.ClassDate, f.StartTime }).ToListAsync())
            .ToDictionary(f => (f.StudentId, f.CourseId, f.ClassDate, f.StartTime), f => f.ClassFeedbackId);
        var students = await db.StudentNames(ids);
        var courses = await db.CourseTitles(seats.Select(s => s.Class.CourseId));
        var groupIds = seats.Where(s => s.Class.GroupId != null).Select(s => s.Class.GroupId!.Value).Distinct().ToList();
        var groups = await db.StudyGroups.AsNoTracking().Where(g => groupIds.Contains(g.StudyGroupId))
            .ToDictionaryAsync(g => g.StudyGroupId, g => g.GroupName);

        return Ok(seats.Select(s =>
        {
            var date = DateOnly.FromDateTime(s.Class.Start);
            var start = TimeOnly.FromDateTime(s.Class.Start);
            var feedbackId = saved.TryGetValue((s.StudentId, s.Class.CourseId, date, start), out var id) ? id : (int?)null;
            return new
            {
                s.Class.RequestId,
                studyGroupId = s.Class.GroupId,
                groupName = s.Class.GroupId is int g ? groups.GetValueOrDefault(g) : null,
                s.StudentId,
                studentName = students.GetValueOrDefault(s.StudentId),
                courseTitle = courses.GetValueOrDefault(s.Class.CourseId),
                classDate = date,
                startTime = start,
                endTime = TimeOnly.FromDateTime(s.Class.End),
                feedbackId,
                blockedReason = feedbackId == null ? s.Blocked : null
            };
        }));
    });

    // ------------------------------------------------------------------ Form

    /// <summary>For a new feedback give the class and student; to edit one give its id.</summary>
    [Authorize(Roles = "Tutor"), HttpGet("tutor/form")]
    public Task<IActionResult> Form(int? feedbackId = null, int requestId = 0, int? studyGroupId = null, int studentId = 0) =>
        ForTutor(async tutorId =>
        {
            ClassFeedback? saved = null;
            Seat? seat = null;
            if (feedbackId != null)
            {
                saved = await db.ClassFeedbacks.AsNoTracking().Include(f => f.WeakAreas)
                    .FirstOrDefaultAsync(f => f.ClassFeedbackId == feedbackId && f.TutorId == tutorId);
                if (saved == null) return Problem(404, "Feedback not found.");
            }
            else
            {
                seat = (await Seats(tutorId, studentId)).FirstOrDefault(s =>
                    s.Class.RequestId == requestId && s.Class.GroupId == studyGroupId);
                if (seat == null) return Problem(404, "This is not one of your ended classes for this student.");
                saved = await Saved(tutorId, seat);
                if (saved == null && seat.Blocked != null) return Problem(409, seat.Blocked);
            }

            var student = saved?.StudentId ?? seat!.StudentId;
            var course = saved?.CourseId ?? seat!.Class.CourseId;
            var date = saved?.ClassDate ?? DateOnly.FromDateTime(seat!.Class.Start);
            var start = saved?.StartTime ?? TimeOnly.FromDateTime(seat!.Class.Start);
            var group = saved != null ? saved.StudyGroupId : seat!.Class.GroupId;
            var used = saved == null ? new List<int>()
                : saved.WeakAreas.Select(w => w.TopicId).Append(saved.TopicId ?? 0).ToList();

            var now = PakistanTime.Now();
            var assignments = await db.AssessmentStudents.AsNoTracking()
                .Where(a => a.StudentId == student && a.Assessment.TutorId == tutorId && a.Assessment.CourseId == course
                            && a.Assessment.AssessmentType == "Assignment" && a.Assessment.Status != "Draft")
                .OrderByDescending(a => a.Assessment.SubmissionDeadline).Take(5)
                .Select(a => new
                {
                    a.Assessment.Title, a.Assessment.SubmissionDeadline, a.Assessment.TotalMarks,
                    a.SubmittedAt, a.IsLate, a.ObtainedMarks
                }).ToListAsync();

            // What the attendance or lesson plan of this class already says was taught.
            var taught = group == null
                ? await db.IndividualClassTopics.AsNoTracking()
                    .Where(t => t.Attendance.TutorId == tutorId && t.Attendance.StudentId == student
                                && t.Attendance.ClassDate == date && t.Attendance.StartTime == start)
                    .Select(t => t.TopicId).ToListAsync()
                : await db.GroupClassTopics.AsNoTracking()
                    .Where(t => db.GroupClasses.Any(g => g.GroupClassId == t.GroupClassId && g.StudyGroupId == group
                                                         && g.ClassDate == date && g.StartTime == start))
                    .Select(t => t.TopicId).ToListAsync();
            if (taught.Count == 0 && seat != null)
                taught = await db.LessonPlans.AsNoTracking()
                    .Where(p => p.RequestId == seat.Class.RequestId && p.StudyGroupId == group)
                    .Select(p => p.TopicId).ToListAsync();

            return Ok(new
            {
                studentName = (await db.StudentNames(new[] { student })).GetValueOrDefault(student),
                courseTitle = (await db.CourseTitles(new[] { course })).GetValueOrDefault(course),
                studentId = student,
                requestId = saved?.RequestId ?? seat!.Class.RequestId,
                studyGroupId = group,
                classDate = date,
                startTime = start,
                topics = await db.CourseTopics.AsNoTracking()
                    .Where(t => t.CourseId == course && (t.Status == "Active" || used.Contains(t.TopicId)))
                    .OrderBy(t => t.TopicOrder).ThenBy(t => t.TopicId).Select(t => new { t.TopicId, t.TopicName })
                    .ToListAsync(),
                suggestedTopicId = taught.Count > 0 ? taught[0] : (int?)null,
                assignments = assignments.Select(a => new
                {
                    a.Title,
                    status = a.SubmittedAt != null ? (a.IsLate ? "Submitted late" : "Submitted")
                        : a.SubmissionDeadline < now ? "Not submitted" : "Not due yet",
                    a.ObtainedMarks,
                    a.TotalMarks
                }),
                levels = new { understanding = Understandings, homework = Homeworks, participation = Participations },
                canEdit = saved == null || Editable(saved),
                editDays = EditDays,
                feedback = saved == null ? null : new
                {
                    feedbackId = saved.ClassFeedbackId, saved.TopicId, saved.Understanding, saved.Homework,
                    saved.Participation, saved.HomeworkComment, saved.ParticipationComment, saved.Suggestions,
                    weakAreas = saved.WeakAreas.Select(w => new { w.TopicId, w.Note })
                }
            });
        });

    // ------------------------------------------------------------------ Saving

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<string?> Check(ClassFeedbackInput input, int courseId, ICollection<int> alreadyUsed)
    {
        if (!Understandings.Contains(input.Understanding)) return "Choose the understanding level.";
        if (!Participations.Contains(input.Participation)) return "Choose the participation level.";
        if (Text(input.Homework) != null && !Homeworks.Contains(input.Homework)) return "Choose a valid homework level.";
        if ((Text(input.HomeworkComment)?.Length ?? 0) > 500) return "The homework comment can be at most 500 characters.";
        if ((Text(input.ParticipationComment)?.Length ?? 0) > 500) return "The participation note can be at most 500 characters.";
        if ((Text(input.Suggestions)?.Length ?? 0) > 1000) return "The suggestions can be at most 1000 characters.";

        var weak = input.WeakAreas ?? new();
        if (weak.Any(w => w == null || Text(w.Note) == null)) return "Explain every weak area.";
        if (weak.Any(w => w.Note!.Trim().Length > 500)) return "A weak area note can be at most 500 characters.";
        if (weak.Select(w => w.TopicId).Distinct().Count() != weak.Count) return "A topic is listed twice in the weak areas.";

        var topics = weak.Select(w => w.TopicId).ToList();
        if (input.TopicId != null) topics.Add(input.TopicId.Value);
        topics = topics.Distinct().ToList();
        var valid = await db.CourseTopics.CountAsync(t => topics.Contains(t.TopicId) && t.CourseId == courseId
            && (t.Status == "Active" || alreadyUsed.Contains(t.TopicId)));
        return valid == topics.Count ? null : "Select topics of this subject only.";
    }

    private static void Fill(ClassFeedback f, ClassFeedbackInput input)
    {
        f.TopicId = input.TopicId;
        f.Understanding = input.Understanding!;
        f.Homework = Text(input.Homework);
        f.Participation = input.Participation!;
        f.HomeworkComment = Text(input.HomeworkComment);
        f.ParticipationComment = Text(input.ParticipationComment);
        f.Suggestions = Text(input.Suggestions);
        f.UpdatedAt = PakistanTime.Now();
    }

    [Authorize(Roles = "Tutor"), HttpPost("tutor")]
    public Task<IActionResult> Create(ClassFeedbackInput input) => ForTutor(async tutorId =>
    {
        var seat = (await Seats(tutorId, input.StudentId)).FirstOrDefault(s =>
            s.Class.RequestId == input.RequestId && s.Class.GroupId == input.StudyGroupId);
        if (seat == null) return Problem(404, "This is not one of your ended classes for this student.");
        if (seat.Blocked != null) return Problem(409, seat.Blocked);
        if (await Saved(tutorId, seat) != null) return Problem(409, "Feedback for this class is already saved.");
        if (await Check(input, seat.Class.CourseId, Array.Empty<int>()) is { } error) return Problem(400, error);

        var feedback = new ClassFeedback
        {
            StudentId = seat.StudentId, TutorId = tutorId, CourseId = seat.Class.CourseId,
            RequestId = seat.Class.RequestId, StudyGroupId = seat.Class.GroupId,
            ClassDate = DateOnly.FromDateTime(seat.Class.Start), StartTime = TimeOnly.FromDateTime(seat.Class.Start),
            CreatedAt = PakistanTime.Now(),
            WeakAreas = (input.WeakAreas ?? new())
                .Select(w => new ClassFeedbackWeakArea { TopicId = w.TopicId, Note = w.Note!.Trim() }).ToList()
        };
        Fill(feedback, input);
        db.ClassFeedbacks.Add(feedback);
        try
        {
            await db.SaveChangesAsync();
        }
        // The unique index caught a second save that arrived at the same time.
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return Problem(409, "Feedback for this class is already saved.");
        }

        await Tell(feedback);
        return Ok(new { message = "Feedback saved.", feedbackId = feedback.ClassFeedbackId });
    });

    [Authorize(Roles = "Tutor"), HttpPut("tutor/{feedbackId:int}")]
    public Task<IActionResult> Update(int feedbackId, ClassFeedbackInput input) => ForTutor(async tutorId =>
    {
        var feedback = await db.ClassFeedbacks.Include(f => f.WeakAreas)
            .FirstOrDefaultAsync(f => f.ClassFeedbackId == feedbackId && f.TutorId == tutorId);
        if (feedback == null) return Problem(404, "Feedback not found.");
        if (!Editable(feedback)) return Problem(409, $"Feedback can only be changed for {EditDays} days.");
        var used = feedback.WeakAreas.Select(w => w.TopicId).Append(feedback.TopicId ?? 0).ToList();
        if (await Check(input, feedback.CourseId, used) is { } error) return Problem(400, error);

        Fill(feedback, input);
        var weak = input.WeakAreas ?? new();
        feedback.WeakAreas.RemoveAll(w => weak.All(x => x.TopicId != w.TopicId));
        foreach (var item in weak)
            if (feedback.WeakAreas.FirstOrDefault(w => w.TopicId == item.TopicId) is { } existing)
                existing.Note = item.Note!.Trim();
            else
                feedback.WeakAreas.Add(new ClassFeedbackWeakArea { TopicId = item.TopicId, Note = item.Note!.Trim() });
        await db.SaveChangesAsync();
        return Ok(new { message = "Feedback updated.", feedbackId });
    });

    private async Task Tell(ClassFeedback f)
    {
        var student = await db.Students.AsNoTracking().Where(s => s.StudentId == f.StudentId)
            .Select(s => new { s.UserId, s.User!.FullName }).FirstOrDefaultAsync();
        var course = (await db.CourseTitles(new[] { f.CourseId })).GetValueOrDefault(f.CourseId);
        var about = $"your {course} class on {f.ClassDate:dd MMM yyyy}";
        if (student?.UserId is int user)
            await notifications.TryCreateAsync(user, "ClassFeedback", "New class feedback",
                $"Your tutor gave feedback on {about}.", $"classfeedback:{f.ClassFeedbackId}:{user}",
                "ClassFeedbackDetail", f.ClassFeedbackId);
        foreach (var parent in await db.ParentUserIds(f.StudentId))
            await notifications.TryCreateAsync(parent, "ClassFeedback", "New class feedback",
                $"{student?.FullName} received tutor feedback for a {course} class on {f.ClassDate:dd MMM yyyy}.",
                $"classfeedback:{f.ClassFeedbackId}:{parent}", "ParentClassFeedback", f.StudentId);
    }

    // ------------------------------------------------------------------ Reading

    [Authorize(Roles = "Tutor"), HttpGet("tutor/students/{studentId:int}")]
    public Task<IActionResult> ForStudent(int studentId) => ForTutor(async tutorId =>
        Ok(await History(db.ClassFeedbacks.Where(f => f.TutorId == tutorId && f.StudentId == studentId))));

    [Authorize(Roles = "Student"), HttpGet("mine")]
    public async Task<IActionResult> Mine() => await db.StudentIdOf(User.UserId()) is int id
        ? Ok(await History(db.ClassFeedbacks.Where(f => f.StudentId == id)))
        : Problem(404, "Student not found.");

    [Authorize(Roles = "Parent"), HttpGet("children/{studentId:int}")]
    public async Task<IActionResult> Child(int studentId) =>
        (await db.ChildIds(User.UserId() ?? 0)).Contains(studentId)
            ? Ok(await History(db.ClassFeedbacks.Where(f => f.StudentId == studentId)))
            : Problem(403, "This student does not belong to you.");

    [Authorize(Roles = "Tutor,Student,Parent"), HttpGet("{feedbackId:int}")]
    public async Task<IActionResult> Details(int feedbackId)
    {
        var query = db.ClassFeedbacks.Where(f => f.ClassFeedbackId == feedbackId);
        var tutorId = 0;
        if (User.IsInRole("Tutor"))
        {
            tutorId = (await db.ActiveTutor(User.UserId()))?.TutorId ?? 0;
            query = query.Where(f => f.TutorId == tutorId);
        }
        else if (User.IsInRole("Student"))
        {
            var studentId = await db.StudentIdOf(User.UserId()) ?? 0;
            query = query.Where(f => f.StudentId == studentId);
        }
        else
        {
            var children = await db.ChildIds(User.UserId() ?? 0);
            query = query.Where(f => children.Contains(f.StudentId));
        }

        var rows = await query.AsNoTracking().Include(f => f.WeakAreas).ToListAsync();
        if (rows.Count == 0) return Problem(404, "Feedback not found.");
        return Ok(new
        {
            feedback = (await Items(rows)).First(),
            canEdit = rows[0].TutorId == tutorId && Editable(rows[0])
        });
    }

    private sealed record WeakArea(int TopicId, string? TopicName, string Note);

    private sealed record Item(int FeedbackId, int StudentId, string? StudentName, string? TutorName, int CourseId,
        string? CourseTitle, DateOnly ClassDate, TimeOnly StartTime, string? TopicName, string Understanding,
        string? Homework, string? HomeworkComment, string Participation, string? ParticipationComment,
        string? Suggestions, List<WeakArea> WeakAreas, DateTime CreatedAt, DateTime UpdatedAt);

    private async Task<List<Item>> Items(List<ClassFeedback> rows)
    {
        var students = await db.StudentNames(rows.Select(f => f.StudentId));
        var tutors = await db.TutorNames(rows.Select(f => f.TutorId));
        var courses = await db.CourseTitles(rows.Select(f => f.CourseId));
        var topics = await db.TopicNames(rows.SelectMany(f => f.WeakAreas.Select(w => w.TopicId))
            .Concat(rows.Where(f => f.TopicId != null).Select(f => f.TopicId!.Value)));

        return rows.Select(f => new Item(f.ClassFeedbackId, f.StudentId, students.GetValueOrDefault(f.StudentId),
            tutors.GetValueOrDefault(f.TutorId), f.CourseId, courses.GetValueOrDefault(f.CourseId), f.ClassDate,
            f.StartTime, f.TopicId is int t ? topics.GetValueOrDefault(t) : null, f.Understanding, f.Homework,
            f.HomeworkComment, f.Participation, f.ParticipationComment, f.Suggestions,
            f.WeakAreas.Select(w => new WeakArea(w.TopicId, topics.GetValueOrDefault(w.TopicId), w.Note)).ToList(),
            f.CreatedAt, f.UpdatedAt)).ToList();
    }

    /// <summary>"Improved", "Declined" or "Same" for the last two records; null when there are not two.</summary>
    private static string? Change(IEnumerable<string?> oldestFirst, string[] levels)
    {
        var last = oldestFirst.Where(l => l != null).TakeLast(2).Select(l => Array.IndexOf(levels, l)).ToList();
        return last.Count < 2 ? null : last[1] < last[0] ? "Improved" : last[1] > last[0] ? "Declined" : "Same";
    }

    /// <summary>The records, newest first, and what changed per subject. No scores or averages.</summary>
    private async Task<object> History(IQueryable<ClassFeedback> query)
    {
        var items = await Items(await query.AsNoTracking().Include(f => f.WeakAreas)
            .OrderByDescending(f => f.ClassDate).ThenByDescending(f => f.StartTime).ToListAsync());

        var subjects = items.GroupBy(i => (i.StudentId, i.CourseId)).Select(g =>
        {
            var oldest = g.Reverse().ToList();
            return new
            {
                g.Key.CourseId,
                g.First().CourseTitle,
                count = oldest.Count,
                understanding = new
                {
                    levels = oldest.TakeLast(5).Select(i => i.Understanding),
                    change = Change(oldest.Select(i => i.Understanding), Understandings)
                },
                homework = new
                {
                    levels = oldest.Where(i => i.Homework != null).TakeLast(5).Select(i => i.Homework),
                    change = Change(oldest.Select(i => i.Homework), Homeworks)
                },
                participation = new
                {
                    levels = oldest.TakeLast(5).Select(i => i.Participation),
                    change = Change(oldest.Select(i => i.Participation), Participations)
                },
                recurringWeakAreas = oldest.SelectMany(i => i.WeakAreas).GroupBy(w => w.TopicId)
                    .Where(w => w.Count() > 1).OrderByDescending(w => w.Count())
                    .Select(w => new { topicId = w.Key, w.First().TopicName, times = w.Count() })
            };
        }).ToList();

        return new { items, subjects };
    }
}

public sealed class ClassFeedbackErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not SqlException { Number: 208 }) return;
        context.Result = new ObjectResult(new { message = "Class feedback is not set up yet. Run ClassFeedback.sql on the database." })
        { StatusCode = 503 };
    }
}

public static class ClassFeedbackData
{
    /// <summary>False while ClassFeedback.sql has not been run.</summary>
    public static async Task<bool> InClassFeedback(this HouseofTutorContext db, int topicId)
    {
        try
        {
            return await db.ClassFeedbacks.AnyAsync(f => f.TopicId == topicId)
                   || await db.ClassFeedbackWeakAreas.AnyAsync(w => w.TopicId == topicId);
        }
        catch (SqlException ex) when (ex.Number == 208) { return false; }
    }
}
