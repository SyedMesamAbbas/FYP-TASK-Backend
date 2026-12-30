using HouseofTutorAPI.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

public sealed record LessonObjectiveInput(int? ObjectiveId, string? Text);
/// <summary>StudyGroupId is given for a group class. The class cannot be changed later.</summary>
public sealed record LessonPlanInput(int RequestId, int? StudyGroupId, int TopicId, string? Title, string? Description,
    int PlannedMinutes, List<LessonObjectiveInput>? Objectives);
public sealed record LessonStatusInput(int ObjectiveId, string? Status);
public sealed record LessonProgressInput(int? ActualMinutes, bool FullyCovered, string? Remarks,
    List<LessonStatusInput>? Objectives);

/// <summary>A class that can have a lesson plan: one-to-one (GroupId empty) or of a study group.</summary>
public sealed record LessonClass(int RequestId, int? GroupId, int StudentId, int TutorId, int CourseId,
    string Series, DateTime Start, DateTime End);

public sealed record LessonResult(int Code, string Message, int? LessonId = null);

/// <summary>
/// The lesson rules, worked out in memory from the classes and plans of one tutor (or of everyone).
/// A series is one enrolment or one study group: unfinished objectives move forward inside it.
/// An objective is waiting when it is completed nowhere and no coming lesson contains it.
/// </summary>
public sealed class LessonBook
{
    public const string Pending = "Pending", Partial = "Partially Completed", Completed = "Completed";
    public static readonly string[] Statuses = { Completed, Partial, Pending };

    public required DateTime Now { get; init; }
    public required List<LessonClass> Classes { get; init; }
    public required List<LessonPlan> Plans { get; init; }

    public static bool Live(Request r) => r.Status is "Accepted" or "Complete";

    public static string SeriesOf(Request r, int? groupId) =>
        groupId != null ? $"g{groupId}"
        : r.RequestGroupId != null ? $"e{r.RequestGroupId}"
        : $"s{r.StudentId}-{r.CourseId}-{r.TutorId}";

    public static string SeriesOf(LessonPlan p) => SeriesOf(p.Request, p.StudyGroupId);

    public static (DateTime Start, DateTime End) Times(Request r)
    {
        var date = r.ClassDate ?? DateOnly.MinValue;
        return Scheduling.TryRange(r.Time, out var from, out var to)
            ? (date.ToDateTime(from), date.ToDateTime(to))
            : (date.ToDateTime(TimeOnly.MinValue), date.ToDateTime(TimeOnly.MaxValue));
    }

    /// <summary>The student left the course, or the group ended: nothing is carried forward any more.</summary>
    public static bool Closed(LessonPlan p) =>
        p.StudyGroup != null ? p.StudyGroup.Ended() : p.Request.RequestGroup?.Status == "Left";

    /// <summary>A lesson still to be taught or still without progress.</summary>
    public static bool Open(LessonPlan p) => p.ProgressUpdatedAt == null && Live(p.Request);

    public string StatusOf(LessonPlan p) =>
        p.ProgressUpdatedAt != null ? (p.Objectives.All(o => o.Status == Completed) ? "Completed" : "Partially completed")
        : !Live(p.Request) ? "Cancelled"
        : Times(p.Request).End <= Now ? "Waiting for progress"
        : Times(p.Request).Start <= Now ? "In progress"
        : "Planned";

    public LessonPlan? PlanOf(LessonClass c) => Plans.FirstOrDefault(p => p.StudyGroupId == c.GroupId
        && (p.RequestId == c.RequestId
            || (c.GroupId != null && Live(p.Request) && Times(p.Request).Start == c.Start)));

    public LessonClass? NextClass(string series) =>
        Classes.Where(c => c.Series == series && c.Start > Now).MinBy(c => c.Start);

    public IEnumerable<LessonPlanObjective> LinksOf(int objectiveId) =>
        Plans.SelectMany(p => p.Objectives).Where(o => o.ObjectiveId == objectiveId);

    /// <summary>Objectives of a series that no coming lesson contains yet, oldest first.</summary>
    public List<LessonObjective> Waiting(string series) =>
        Plans.Where(p => SeriesOf(p) == series && !Closed(p)).SelectMany(p => p.Objectives.Select(o => (Lesson: p, Link: o)))
            .GroupBy(x => x.Link.Objective)
            .Where(g => g.All(x => x.Link.Status != Completed && !Open(x.Lesson)))
            .OrderBy(g => g.Min(x => Times(x.Lesson.Request).Start)).ThenBy(g => g.Min(x => x.Link.Order))
            .Select(g => g.Key).ToList();

    /// <summary>Puts waiting objectives into the plan of the next class, if that class has a plan.</summary>
    public List<(LessonPlan Lesson, int Count)> CarryForward()
    {
        var moved = new List<(LessonPlan, int)>();
        foreach (var series in Plans.Select(SeriesOf).Distinct().ToList())
        {
            if (NextClass(series) is not { } next || PlanOf(next) is not { } plan || !Open(plan)) continue;
            var waiting = Waiting(series);
            if (waiting.Count == 0) continue;
            var order = plan.Objectives.Select(o => o.Order).DefaultIfEmpty(0).Max();
            foreach (var objective in waiting)
            {
                // It can already be here if this class was cancelled and then restored.
                if (plan.Objectives.Any(o => o.Objective == objective)) continue;
                plan.Objectives.Add(new LessonPlanObjective { Lesson = plan, Objective = objective, Order = ++order });
            }
            plan.UpdatedAt = Now;
            moved.Add((plan, waiting.Count));
        }
        return moved;
    }
}

public sealed class LessonPlanService
{
    private readonly HouseofTutorContext db;
    private readonly NotificationService notifications;

    public LessonPlanService(HouseofTutorContext db, NotificationService notifications)
    {
        this.db = db;
        this.notifications = notifications;
    }

    // ------------------------------------------------------------------ Loading

    /// <summary>The classes and plans of one tutor, or of every tutor. Includes the earlier lessons of
    /// a course that was moved to this tutor. Only reads; class feedback uses it too.</summary>
    public async Task<LessonBook> Load(int? tutorId)
    {
        var live = db.Requests.AsNoTracking().Where(r => r.StudentId != null && r.TutorId != null && r.CourseId != null
            && r.ClassDate != null && (r.Status == "Accepted" || r.Status == "Complete"));
        var enrolments = tutorId == null ? new List<int?>()
            : await live.Where(r => r.TutorId == tutorId && r.RequestGroupId != null)
                .Select(r => r.RequestGroupId).Distinct().ToListAsync();

        var plans = await db.LessonPlans.AsSplitQuery()
            .Include(p => p.Request).ThenInclude(r => r.RequestGroup).Include(p => p.StudyGroup)
            .Include(p => p.Objectives).ThenInclude(o => o.Objective)
            .Where(p => tutorId == null || p.Request.TutorId == tutorId || p.StudyGroup!.TutorId == tutorId
                        || (p.StudyGroupId == null && enrolments.Contains(p.Request.RequestGroupId)))
            .ToListAsync();
        var plannedGroups = plans.Where(p => p.StudyGroupId != null).Select(p => p.StudyGroupId!.Value).Distinct().ToList();
        var groups = await db.StudyGroups.AsNoTracking()
            .Where(g => g.TutorId != null && g.Status != "Completed" && g.Status != "Cancelled"
                        && (tutorId == null || g.TutorId == tutorId || plannedGroups.Contains(g.StudyGroupId)))
            .ToListAsync();

        var classes = new List<LessonClass>();
        foreach (var g in groups)
            classes.AddRange((await db.ScheduledClasses(g)).Select(c => new LessonClass(c.RequestId, g.StudyGroupId,
                g.CreatedByStudentId, g.TutorId!.Value, g.CourseId, $"g{g.StudyGroupId}",
                c.ClassDate.ToDateTime(c.StartTime), c.ClassDate.ToDateTime(c.EndTime))));

        // The classes of a group are booked by the student who created it, so they are not one-to-one classes.
        var booked = groups.Select(g => (g.CreatedByStudentId, g.TutorId!.Value, g.CourseId)).ToHashSet();
        foreach (var r in await live.Where(r => r.StudyGroupId == null
                     && (tutorId == null || r.TutorId == tutorId || enrolments.Contains(r.RequestGroupId))).ToListAsync())
            if (!booked.Contains((r.StudentId!.Value, r.TutorId!.Value, r.CourseId!.Value)) && Scheduling.TryRange(r.Time, out _, out _))
            {
                var (start, end) = LessonBook.Times(r);
                classes.Add(new LessonClass(r.RequestId, null, r.StudentId.Value, r.TutorId.Value, r.CourseId.Value,
                    LessonBook.SeriesOf(r, null), start, end));
            }
        return new LessonBook { Now = PakistanTime.Now(), Classes = classes.OrderBy(c => c.Start).ToList(), Plans = plans };
    }

    /// <summary>A plan follows its class when the class is moved to another date.</summary>
    private async Task FollowMovedClasses(LessonBook book)
    {
        foreach (var plan in book.Plans.Where(p => p.ProgressUpdatedAt == null && !LessonBook.Live(p.Request)))
        {
            Request? target = null;
            for (int? id = plan.RequestId, hops = 0; id != null && hops < 50; hops++)
            {
                var child = await db.Requests.Include(r => r.RequestGroup)
                    .Where(r => r.ParentRequestId == id && r.TutorId != null
                                && (r.Status == "Accepted" || r.Status == "Complete" || r.Status == "Rescheduled"))
                    .OrderByDescending(r => r.RequestId).FirstOrDefaultAsync();
                if (child != null && LessonBook.Live(child)) { target = child; break; }
                id = child?.RequestId;
            }
            // The student who booked a group class can leave while the class stays booked for the others.
            if (target == null && plan.StudyGroupId != null
                && book.Classes.FirstOrDefault(c => c.GroupId == plan.StudyGroupId
                    && c.Start == LessonBook.Times(plan.Request).Start) is { } same)
                target = await db.Requests.Include(r => r.RequestGroup).FirstAsync(r => r.RequestId == same.RequestId);

            if (target == null || book.Plans.Any(p => p.RequestId == target.RequestId && p.StudyGroupId == plan.StudyGroupId))
                continue;
            plan.Request = target;
            plan.RequestId = target.RequestId;
        }

        // A cancelled class that was restored: its objectives may meanwhile be in another coming lesson.
        foreach (var links in book.Plans.Where(LessonBook.Open).SelectMany(p => p.Objectives)
                     .GroupBy(o => o.ObjectiveId).Where(g => g.Count() > 1).ToList())
            foreach (var extra in links.OrderBy(o => LessonBook.Times(o.Lesson.Request).Start).Skip(1))
                extra.Lesson.Objectives.Remove(extra);
    }

    /// <summary>Runs one change at a time, so two saves at the same moment cannot carry an objective twice.</summary>
    private async Task<LessonResult> Change(int? tutorId, Func<LessonBook, Task<LessonResult>>? action = null)
    {
        LessonResult result = new(200, "");
        List<(LessonPlan Lesson, int Count)> carried;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlRawAsync(@"
                DECLARE @r int;
                EXEC @r = sp_getapplock @Resource = 'LessonPlans', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
                IF @r < 0 THROW 51000, 'Lesson plans are busy. Please try again.', 1;");
            db.ChangeTracker.Clear();
            var book = await Load(tutorId);
            await FollowMovedClasses(book);
            carried = book.CarryForward();
            if (action != null)
            {
                result = await action(book);
                if (result.Code != 200)
                {
                    db.ChangeTracker.Clear();
                    return result; // nothing was saved
                }
                carried.AddRange(book.CarryForward());
            }
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        foreach (var (lesson, count) in carried.Where(c => c.Lesson != created))
            await Tell(lesson, "Objectives carried forward",
                $"{count} unfinished learning objective(s) will continue in \"{lesson.Title}\" on {When(lesson)}.",
                $"lesson:carried:{lesson.LessonPlanId}:{lesson.UpdatedAt:yyyyMMddHHmmss}");
        return result;
    }

    // The student hears about these objectives in the "new lesson plan" notice instead.
    private LessonPlan? created;

    /// <summary>Brings plans up to date with moved, cancelled and passed classes, then returns them.</summary>
    public async Task<LessonBook> Current(int? tutorId)
    {
        var book = await Load(tutorId);
        await FollowMovedClasses(book);
        book.CarryForward();
        if (!db.ChangeTracker.HasChanges()) return book;
        await Change(tutorId);
        db.ChangeTracker.Clear();
        return await Load(tutorId);
    }

    // ------------------------------------------------------------------ Tutor changes

    private static string? ReadPlan(LessonPlanInput input, out List<LessonObjectiveInput> objectives)
    {
        objectives = (input.Objectives ?? new()).Where(o => o != null)
            .Select(o => o with { Text = o.Text?.Trim() }).ToList();
        return string.IsNullOrWhiteSpace(input.Title) ? "Enter the lesson title."
            : input.Title.Trim().Length > 200 ? "The title can be at most 200 characters."
            : (input.Description?.Trim().Length ?? 0) > 1000 ? "The description can be at most 1000 characters."
            : input.PlannedMinutes is < 1 or > 600 ? "The planned duration must be between 1 and 600 minutes."
            : objectives.Count > 30 ? "A lesson can have at most 30 new objectives."
            : objectives.Any(o => string.IsNullOrEmpty(o.Text)) ? "Write every learning objective, or remove the empty one."
            : objectives.Any(o => o.Text!.Length > 300) ? "A learning objective can be at most 300 characters."
            : null;
    }

    private static string? Repeated(IEnumerable<string> texts) =>
        texts.GroupBy(t => t, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1)?.Key;

    private Task<bool> TopicFits(int topicId, int courseId, int? currentTopicId = null) =>
        db.CourseTopics.AnyAsync(t => t.TopicId == topicId && t.CourseId == courseId
                                      && (t.Status == "Active" || t.TopicId == currentTopicId));

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<LessonResult> Create(int tutorId, LessonPlanInput input)
    {
        if (ReadPlan(input, out var objectives) is { } error) return new(400, error);
        created = null;
        var result = await Change(tutorId, async book =>
        {
            var cls = book.Classes.FirstOrDefault(c => c.TutorId == tutorId && c.GroupId == input.StudyGroupId
                                                       && c.RequestId == input.RequestId);
            if (cls == null) return new(404, "This is not one of your scheduled classes.");
            if (cls.Start <= book.Now) return new(409, "The class has already started, so a plan can no longer be added.");
            if (book.PlanOf(cls) != null) return new(409, "This class already has a lesson plan.");
            if (!await TopicFits(input.TopicId, cls.CourseId)) return new(400, "Select a topic of this subject.");

            var waiting = book.NextClass(cls.Series) == cls ? book.Waiting(cls.Series) : new();
            if (objectives.Count + waiting.Count == 0) return new(400, "Add at least one learning objective.");
            if (Repeated(objectives.Select(o => o.Text!).Concat(waiting.Select(w => w.Text))) is { } twice)
                return new(400, $"\"{twice}\" is already in this lesson.");

            created = new LessonPlan
            {
                RequestId = cls.RequestId,
                Request = await db.Requests.Include(r => r.RequestGroup).FirstAsync(r => r.RequestId == cls.RequestId),
                StudyGroupId = cls.GroupId,
                StudyGroup = cls.GroupId == null ? null : await db.StudyGroups.FirstAsync(g => g.StudyGroupId == cls.GroupId),
                TopicId = input.TopicId, Title = input.Title!.Trim(), Description = Text(input.Description),
                PlannedMinutes = input.PlannedMinutes, CreatedAt = book.Now, UpdatedAt = book.Now
            };
            db.LessonPlans.Add(created);
            await db.SaveChangesAsync(); // the objectives point to the lesson and the lesson lists them
            foreach (var (o, i) in objectives.Select((o, i) => (o, i + 1))) AddObjective(created, o.Text!, i);
            book.Plans.Add(created);
            return new(200, "Lesson plan saved.");
        });
        if (result.Code != 200) return result;

        var old = created!.Objectives.Count(o => o.Objective.OriginalLessonId != created.LessonPlanId);
        await Tell(created, "New lesson plan", $"\"{created.Title}\" is planned for {When(created)}."
            + (old > 0 ? $" It continues {old} unfinished objective(s) from earlier classes." : ""),
            $"lesson:created:{created.LessonPlanId}");
        return result with { LessonId = created.LessonPlanId };
    }

    private static void AddObjective(LessonPlan plan, string text, int order) =>
        plan.Objectives.Add(new LessonPlanObjective
        {
            Lesson = plan, Order = order,
            Objective = new LessonObjective { OriginalLesson = plan, OriginalLessonId = plan.LessonPlanId, Text = text }
        });

    private static LessonPlan? Own(LessonBook book, int tutorId, int lessonId) =>
        book.Plans.FirstOrDefault(p => p.LessonPlanId == lessonId && p.Request.TutorId == tutorId);

    public async Task<LessonResult> Update(int tutorId, int lessonId, LessonPlanInput input)
    {
        if (ReadPlan(input, out var objectives) is { } error) return new(400, error);
        LessonPlan? changed = null;
        var result = await Change(tutorId, async book =>
        {
            var plan = Own(book, tutorId, lessonId);
            if (plan == null) return new(404, "Lesson plan not found.");
            if (!LessonBook.Live(plan.Request)) return new(409, "This class was cancelled, so its plan can no longer be changed.");
            if (plan.ProgressUpdatedAt != null || LessonBook.Times(plan.Request).Start <= book.Now)
                return new(409, "The class has already started, so the plan can no longer be changed.");
            if (!await TopicFits(input.TopicId, plan.Request.CourseId!.Value, plan.TopicId))
                return new(400, "Select a topic of this subject.");

            // Carried-forward objectives belong to an earlier lesson, so they are not edited here.
            var own = plan.Objectives.Where(o => o.Objective.OriginalLessonId == lessonId).ToList();
            var others = plan.Objectives.Except(own).ToList();
            if (objectives.Any(o => o.ObjectiveId != null && own.All(x => x.ObjectiveId != o.ObjectiveId))
                || objectives.Where(o => o.ObjectiveId != null).GroupBy(o => o.ObjectiveId).Any(g => g.Count() > 1))
                return new(400, "Only objectives added in this lesson can be changed.");
            if (objectives.Count + others.Count == 0) return new(400, "Add at least one learning objective.");
            if (Repeated(objectives.Select(o => o.Text!).Concat(others.Select(o => o.Objective.Text))) is { } twice)
                return new(400, $"\"{twice}\" is already in this lesson.");

            var before = (plan.Title, plan.Description, plan.TopicId, plan.PlannedMinutes,
                string.Join('\n', own.OrderBy(o => o.Order).Select(o => o.Objective.Text)));
            plan.Title = input.Title!.Trim();
            plan.Description = Text(input.Description);
            plan.TopicId = input.TopicId;
            plan.PlannedMinutes = input.PlannedMinutes;
            foreach (var gone in own.Where(x => objectives.All(o => o.ObjectiveId != x.ObjectiveId)))
            {
                plan.Objectives.Remove(gone);
                db.LessonObjectives.Remove(gone.Objective);
            }
            foreach (var (o, i) in objectives.Select((o, i) => (o, i + 1)))
                if (own.FirstOrDefault(x => x.ObjectiveId == o.ObjectiveId) is { } existing)
                {
                    existing.Objective.Text = o.Text!;
                    existing.Order = i;
                }
                else AddObjective(plan, o.Text!, i);
            foreach (var (o, i) in others.OrderBy(o => o.Order).Select((o, i) => (o, objectives.Count + i + 1))) o.Order = i;

            if (before == (plan.Title, plan.Description, plan.TopicId, plan.PlannedMinutes,
                    string.Join('\n', objectives.Select(o => o.Text)))) return new(200, "Nothing was changed.", lessonId);
            plan.UpdatedAt = book.Now;
            changed = plan;
            return new(200, "Lesson plan updated.", lessonId);
        });
        if (result.Code == 200 && changed != null)
            await Tell(changed, "Lesson plan updated", $"The plan of \"{changed.Title}\" on {When(changed)} was changed.",
                $"lesson:updated:{lessonId}:{changed.UpdatedAt:yyyyMMddHHmmss}", unlessUnread: true);
        return result;
    }

    public async Task<LessonResult> SaveProgress(int tutorId, int lessonId, LessonProgressInput input)
    {
        var entries = input.Objectives?.Where(o => o != null).ToList() ?? new();
        if (input.ActualMinutes is not (>= 0 and <= 600)) return new(400, "The actual duration must be between 0 and 600 minutes.");
        if ((input.Remarks?.Trim().Length ?? 0) > 1000) return new(400, "The remarks can be at most 1000 characters.");
        if (entries.Any(e => !LessonBook.Statuses.Contains(e.Status)))
            return new(400, "Choose Completed, Partially Completed or Pending for every objective.");

        return await Change(tutorId, book =>
        {
            LessonResult Save()
            {
                var plan = Own(book, tutorId, lessonId);
                if (plan == null) return new(404, "Lesson plan not found.");
                if (!LessonBook.Live(plan.Request)) return new(409, "This class was cancelled, so it has no progress.");
                if (LessonBook.Times(plan.Request).End > book.Now)
                    return new(409, "Progress can be saved when the class has ended.");
                if (entries.Count != plan.Objectives.Count
                    || !entries.Select(e => e.ObjectiveId).ToHashSet().SetEquals(plan.Objectives.Select(o => o.ObjectiveId)))
                    return new(400, "Choose a status for every objective of this lesson.");
                if (input.FullyCovered && entries.Any(e => e.Status != LessonBook.Completed))
                    return new(400, "The lesson is fully covered only when every objective is completed.");

                var first = plan.ProgressUpdatedAt == null;
                var logs = new List<LessonProgressLog>();
                foreach (var entry in entries)
                {
                    var link = plan.Objectives.First(o => o.ObjectiveId == entry.ObjectiveId);
                    if (!first && link.Status == entry.Status) continue;
                    var elsewhere = book.LinksOf(entry.ObjectiveId).Where(o => o.Lesson != plan).ToList();
                    if (!first && elsewhere.Any(o => o.Lesson.ProgressUpdatedAt != null
                            && LessonBook.Times(o.Lesson.Request).Start > LessonBook.Times(plan.Request).Start))
                        return new(409, $"\"{link.Objective.Text}\" was continued in a later lesson. Change its status there.");
                    if (entry.Status == LessonBook.Completed)
                        foreach (var next in elsewhere.Where(o => LessonBook.Open(o.Lesson)))
                            next.Lesson.Objectives.Remove(next); // it no longer has to be continued
                    logs.Add(new LessonProgressLog
                    {
                        LessonPlanId = lessonId, ObjectiveId = entry.ObjectiveId, TutorId = tutorId,
                        OldStatus = first ? null : link.Status, NewStatus = entry.Status, ChangedAt = book.Now
                    });
                    link.Status = entry.Status!;
                    link.StatusUpdatedAt = book.Now;
                }

                var remarks = Text(input.Remarks);
                if (first || plan.ActualMinutes != input.ActualMinutes || plan.FullyCovered != input.FullyCovered
                    || plan.Remarks != remarks)
                    logs.Add(new LessonProgressLog
                    {
                        LessonPlanId = lessonId, TutorId = tutorId, ChangedAt = book.Now,
                        Note = $"Actual duration {input.ActualMinutes} min. Fully covered: {(input.FullyCovered ? "Yes" : "No")}."
                               + (plan.Remarks != remarks ? " Remarks changed." : "")
                    });
                if (logs.Count == 0) return new(200, "Nothing was changed.", lessonId);

                plan.ActualMinutes = input.ActualMinutes;
                plan.FullyCovered = input.FullyCovered;
                plan.Remarks = remarks;
                plan.ProgressUpdatedAt = book.Now;
                db.LessonProgressLogs.AddRange(logs);

                var left = entries.Count(e => e.Status != LessonBook.Completed);
                return new(200, left == 0 ? "Progress saved. The lesson is completed."
                    : $"Progress saved. {left} unfinished objective(s) will continue in the next class.", lessonId);
            }
            return Task.FromResult(Save());
        });
    }

    // ------------------------------------------------------------------ Notices

    private static string When(LessonPlan p) => $"{LessonBook.Times(p.Request).Start:ddd, dd MMM yyyy 'at' h:mm tt}";

    /// <summary>Tells the student, or every active member of the group.</summary>
    private async Task Tell(LessonPlan lesson, string title, string message, string key, bool unlessUnread = false)
    {
        var students = lesson.StudyGroupId == null
            ? new List<int> { lesson.Request.StudentId ?? 0 }
            : await db.StudyGroupMembers.AsNoTracking()
                .Where(m => m.StudyGroupId == lesson.StudyGroupId && m.Status == "Active").Select(m => m.StudentId).ToListAsync();
        var users = await db.Students.AsNoTracking().Where(s => students.Contains(s.StudentId) && s.UserId != null)
            .Select(s => s.UserId!.Value).ToListAsync();
        foreach (var user in users)
        {
            // One unread notice of this lesson is enough: opening it shows the newest plan.
            if (unlessUnread && await db.Notifications.AnyAsync(n => n.UserId == user && !n.IsRead
                    && n.NotificationType == "LessonPlan" && n.ActionId == lesson.LessonPlanId)) continue;
            await notifications.TryCreateAsync(user, "LessonPlan", title, message, $"{key}:{user}",
                "LessonDetail", lesson.LessonPlanId);
        }
    }

    // ------------------------------------------------------------------ Reading

    private sealed record Names(Dictionary<int, string> Students, Dictionary<int, string> Tutors,
        Dictionary<int, string> Courses, Dictionary<int, string> Topics, Dictionary<int, string> Groups);

    private async Task<Names> NamesOf(LessonBook book, IEnumerable<LessonClass> classes)
    {
        var list = classes.ToList();
        var requests = book.Plans.Select(p => p.Request).ToList();
        var groups = book.Plans.Select(p => p.StudyGroupId).Concat(list.Select(c => c.GroupId))
            .Where(g => g != null).Select(g => g!.Value).Distinct().ToList();
        return new Names(
            await db.StudentNames(requests.Select(r => r.StudentId!.Value).Concat(list.Select(c => c.StudentId))),
            await db.TutorNames(requests.Select(r => r.TutorId!.Value).Concat(list.Select(c => c.TutorId))),
            await db.CourseTitles(requests.Select(r => r.CourseId!.Value).Concat(list.Select(c => c.CourseId))),
            await db.TopicNames(book.Plans.Select(p => p.TopicId)),
            await db.StudyGroups.AsNoTracking().Where(g => groups.Contains(g.StudyGroupId))
                .ToDictionaryAsync(g => g.StudyGroupId, g => g.GroupName));
    }

    private static DateOnly DateOf(LessonPlan p) => p.Request.ClassDate ?? default;

    private static object ObjectiveDto(LessonBook book, LessonPlanObjective link, Names names)
    {
        var plan = link.Lesson;
        var links = book.LinksOf(link.ObjectiveId).ToList();
        var original = book.Plans.FirstOrDefault(p => p.LessonPlanId == link.Objective.OriginalLessonId);
        var done = links.FirstOrDefault(o => o.Status == LessonBook.Completed)?.Lesson;
        var next = links.Select(o => o.Lesson)
            .Where(p => p != plan && LessonBook.Times(p.Request).Start > LessonBook.Times(plan.Request).Start
                        && (p.ProgressUpdatedAt != null || LessonBook.Live(p.Request)))
            .MinBy(p => LessonBook.Times(p.Request).Start);
        return new
        {
            link.ObjectiveId,
            link.Objective.Text,
            link.Status,
            link.StatusUpdatedAt,
            carriedForward = link.Objective.OriginalLessonId != plan.LessonPlanId,
            originalLessonId = link.Objective.OriginalLessonId,
            originalDate = original == null ? (DateOnly?)null : DateOf(original),
            originalTitle = original?.Title,
            topicName = names.Topics.GetValueOrDefault((original ?? plan).TopicId, "Topic"),
            continuedIn = link.Status == LessonBook.Completed || next == null ? (DateOnly?)null : DateOf(next),
            completedIn = done == null ? (DateOnly?)null : DateOf(done)
        };
    }

    private static object LessonDto(LessonBook book, LessonPlan p, Names names, int? tutorId)
    {
        var (start, end) = LessonBook.Times(p.Request);
        var mine = tutorId != null && p.Request.TutorId == tutorId && LessonBook.Live(p.Request);
        return new
        {
            lessonId = p.LessonPlanId,
            p.RequestId,
            p.StudyGroupId,
            groupName = p.StudyGroupId is int g ? names.Groups.GetValueOrDefault(g) : null,
            studentName = p.StudyGroupId == null ? names.Students.GetValueOrDefault(p.Request.StudentId!.Value) : null,
            tutorName = names.Tutors.GetValueOrDefault(p.Request.TutorId!.Value),
            courseId = p.Request.CourseId!.Value,
            courseTitle = names.Courses.GetValueOrDefault(p.Request.CourseId!.Value),
            p.TopicId,
            topicName = names.Topics.GetValueOrDefault(p.TopicId, "Topic"),
            p.Title,
            p.Description,
            p.PlannedMinutes,
            p.ActualMinutes,
            p.FullyCovered,
            p.Remarks,
            classDate = DateOnly.FromDateTime(start),
            startTime = TimeOnly.FromDateTime(start),
            endTime = TimeOnly.FromDateTime(end),
            status = book.StatusOf(p),
            canEdit = mine && p.ProgressUpdatedAt == null && start > book.Now,
            canSaveProgress = mine && end <= book.Now,
            p.CreatedAt,
            p.UpdatedAt,
            p.ProgressUpdatedAt,
            objectives = p.Objectives.OrderBy(o => o.Objective.OriginalLessonId == p.LessonPlanId).ThenBy(o => o.Order)
                .Select(o => ObjectiveDto(book, o, names))
        };
    }

    private static object WaitingDto(LessonBook book, LessonObjective objective, Names names)
    {
        var last = book.LinksOf(objective.ObjectiveId).MaxBy(o => LessonBook.Times(o.Lesson.Request).Start)!;
        var next = book.NextClass(LessonBook.SeriesOf(last.Lesson));
        return new
        {
            objective = ObjectiveDto(book, last, names),
            courseTitle = names.Courses.GetValueOrDefault(last.Lesson.Request.CourseId!.Value),
            groupName = last.Lesson.StudyGroupId is int g ? names.Groups.GetValueOrDefault(g) : null,
            studentName = last.Lesson.StudyGroupId == null
                ? names.Students.GetValueOrDefault(last.Lesson.Request.StudentId!.Value) : null,
            nextClassDate = next == null ? (DateOnly?)null : DateOnly.FromDateTime(next.Start)
        };
    }

    /// <summary>Covered: the topic has a lesson plan and every objective planned for it is completed.</summary>
    private async Task<List<object>> SubjectProgress(LessonBook book, List<LessonPlan> plans, Names names)
    {
        var courses = plans.Select(p => p.Request.CourseId!.Value).Distinct().ToList();
        var planned = plans.Select(p => p.TopicId).Distinct().ToList();
        var topics = await db.CourseTopics.AsNoTracking()
            .Where(t => courses.Contains(t.CourseId) && (t.Status == "Active" || planned.Contains(t.TopicId)))
            .OrderBy(t => t.TopicOrder).ThenBy(t => t.TopicId)
            .Select(t => new { t.TopicId, t.CourseId, t.TopicName }).ToListAsync();

        return plans.GroupBy(LessonBook.SeriesOf).Select(series =>
        {
            var latest = series.MaxBy(p => LessonBook.Times(p.Request).Start)!;
            var topicOf = series.ToDictionary(p => p.LessonPlanId, p => p.TopicId);
            var links = series.SelectMany(p => p.Objectives).ToList();
            var done = links.Where(o => o.Status == LessonBook.Completed).Select(o => o.ObjectiveId).ToHashSet();
            var rows = topics.Where(t => t.CourseId == latest.Request.CourseId).Select(t =>
            {
                var ids = links.Where(o => o.Lesson.TopicId == t.TopicId
                        || topicOf.GetValueOrDefault(o.Objective.OriginalLessonId) == t.TopicId)
                    .Select(o => o.ObjectiveId).Distinct().ToList();
                return new
                {
                    t.TopicId,
                    t.TopicName,
                    objectives = ids.Count,
                    completed = ids.Count(done.Contains),
                    status = ids.Count == 0 ? "Not started" : ids.All(done.Contains) ? "Covered" : "In progress"
                };
            }).ToList();
            var covered = rows.Count(r => r.status == "Covered");
            return (object)new
            {
                key = series.Key,
                courseTitle = names.Courses.GetValueOrDefault(latest.Request.CourseId!.Value),
                groupName = latest.StudyGroupId is int g ? names.Groups.GetValueOrDefault(g) : null,
                studentName = latest.StudyGroupId == null
                    ? names.Students.GetValueOrDefault(latest.Request.StudentId!.Value) : null,
                tutorName = names.Tutors.GetValueOrDefault(latest.Request.TutorId!.Value),
                totalTopics = rows.Count,
                coveredTopics = covered,
                percentage = AcademicCalculator.Percentage(covered, rows.Count),
                topics = rows
            };
        }).ToList();
    }

    public async Task<object> TutorDashboard(int tutorId)
    {
        var book = await Current(tutorId);
        var today = DateOnly.FromDateTime(book.Now);
        var horizon = today.AddDays(14);
        var classes = book.Classes.Where(c => c.TutorId == tutorId && c.Start >= today.ToDateTime(TimeOnly.MinValue))
            .Select(c => (Class: c, Plan: book.PlanOf(c)))
            .Where(x => x.Plan != null || DateOnly.FromDateTime(x.Class.Start) <= horizon).ToList();
        // A one-to-one plan made before the student turned these classes into a group class.
        classes.AddRange(book.Plans.Where(p => p.Request.TutorId == tutorId && LessonBook.Open(p)
                && LessonBook.Times(p.Request).Start.Date >= book.Now.Date && classes.All(x => x.Plan != p))
            .Select(p => (new LessonClass(p.RequestId, p.StudyGroupId, p.Request.StudentId!.Value, tutorId,
                p.Request.CourseId!.Value, LessonBook.SeriesOf(p), LessonBook.Times(p.Request).Start,
                LessonBook.Times(p.Request).End), (LessonPlan?)p)).ToList());
        classes = classes.OrderBy(x => x.Class.Start).ToList();
        var names = await NamesOf(book, classes.Select(x => x.Class));
        var mine = book.Plans.Where(p => p.Request.TutorId == tutorId).ToList();
        var newest = mine.OrderByDescending(p => LessonBook.Times(p.Request).Start).ToList();

        object ClassDto((LessonClass Class, LessonPlan? Plan) x) => new
        {
            x.Class.RequestId,
            studyGroupId = x.Class.GroupId,
            groupName = x.Class.GroupId is int g ? names.Groups.GetValueOrDefault(g) : null,
            studentName = x.Class.GroupId == null ? names.Students.GetValueOrDefault(x.Class.StudentId) : null,
            courseTitle = names.Courses.GetValueOrDefault(x.Class.CourseId),
            classDate = DateOnly.FromDateTime(x.Class.Start),
            startTime = TimeOnly.FromDateTime(x.Class.Start),
            endTime = TimeOnly.FromDateTime(x.Class.End),
            canPlan = x.Plan == null && x.Class.Start > book.Now,
            waitingObjectives = x.Plan == null && book.NextClass(x.Class.Series) == x.Class ? book.Waiting(x.Class.Series).Count : 0,
            lesson = x.Plan == null ? null : LessonDto(book, x.Plan, names, tutorId)
        };
        IEnumerable<object> Lessons(string status, int most) =>
            newest.Where(p => book.StatusOf(p) == status).Take(most).Select(p => LessonDto(book, p, names, tutorId));

        // A course that was moved to another tutor is continued by that tutor.
        var series = book.Plans.Select(LessonBook.SeriesOf).Distinct().Where(s =>
            (book.Classes.LastOrDefault(c => c.Series == s)?.TutorId
             ?? book.Plans.Where(p => LessonBook.SeriesOf(p) == s)
                 .MaxBy(p => LessonBook.Times(p.Request).Start)!.Request.TutorId) == tutorId).ToHashSet();
        return new
        {
            today = classes.Where(x => DateOnly.FromDateTime(x.Class.Start) == today).Select(ClassDto),
            upcoming = classes.Where(x => DateOnly.FromDateTime(x.Class.Start) > today).Select(ClassDto),
            waitingForProgress = Lessons("Waiting for progress", int.MaxValue),
            completed = Lessons("Completed", 20),
            partiallyCompleted = Lessons("Partially completed", 20),
            pending = series.SelectMany(book.Waiting).Select(o => WaitingDto(book, o, names)),
            carriedForward = mine.Where(LessonBook.Open).OrderBy(p => LessonBook.Times(p.Request).Start)
                .SelectMany(p => p.Objectives.Where(o => o.Objective.OriginalLessonId != p.LessonPlanId)
                    .Select(o => new
                    {
                        lessonId = p.LessonPlanId, lessonTitle = p.Title, classDate = DateOf(p),
                        groupName = p.StudyGroupId is int g ? names.Groups.GetValueOrDefault(g) : null,
                        studentName = p.StudyGroupId == null ? names.Students.GetValueOrDefault(p.Request.StudentId!.Value) : null,
                        objective = ObjectiveDto(book, o, names)
                    })),
            subjects = await SubjectProgress(book, book.Plans.Where(p => series.Contains(LessonBook.SeriesOf(p))).ToList(), names)
        };
    }

    public async Task<object?> Form(int tutorId, int requestId, int? groupId)
    {
        var book = await Current(tutorId);
        var cls = book.Classes.FirstOrDefault(c => c.TutorId == tutorId && c.RequestId == requestId && c.GroupId == groupId);
        if (cls == null) return null;
        var names = await NamesOf(book, new[] { cls });
        var plan = book.PlanOf(cls);
        return new
        {
            cls.RequestId,
            studyGroupId = cls.GroupId,
            groupName = cls.GroupId is int g ? names.Groups.GetValueOrDefault(g) : null,
            studentName = cls.GroupId == null ? names.Students.GetValueOrDefault(cls.StudentId) : null,
            courseTitle = names.Courses.GetValueOrDefault(cls.CourseId),
            classDate = DateOnly.FromDateTime(cls.Start),
            startTime = TimeOnly.FromDateTime(cls.Start),
            endTime = TimeOnly.FromDateTime(cls.End),
            classMinutes = (int)(cls.End - cls.Start).TotalMinutes,
            canPlan = cls.Start > book.Now,
            topics = await db.CourseTopics.AsNoTracking()
                .Where(t => t.CourseId == cls.CourseId && (t.Status == "Active" || (plan != null && t.TopicId == plan.TopicId)))
                .OrderBy(t => t.TopicOrder).ThenBy(t => t.TopicId).Select(t => new { t.TopicId, t.TopicName }).ToListAsync(),
            carried = plan != null || book.NextClass(cls.Series) != cls ? new List<object>()
                : book.Waiting(cls.Series).Select(o => WaitingDto(book, o, names)).ToList(),
            lesson = plan == null ? null : LessonDto(book, plan, names, tutorId)
        };
    }

    public async Task<object> TutorHistory(int tutorId, int? studentId, int? groupId, int? courseId)
    {
        var book = await Current(tutorId);
        var names = await NamesOf(book, Array.Empty<LessonClass>());
        var mine = book.Plans.Where(p => p.Request.TutorId == tutorId
            && (LessonBook.Times(p.Request).End <= book.Now || !LessonBook.Open(p))).ToList();
        return new
        {
            students = mine.Where(p => p.StudyGroupId == null).Select(p => p.Request.StudentId!.Value).Distinct()
                .Select(id => new { id, name = names.Students.GetValueOrDefault(id) }).OrderBy(x => x.name),
            groups = mine.Where(p => p.StudyGroupId != null).Select(p => p.StudyGroupId!.Value).Distinct()
                .Select(id => new { id, name = names.Groups.GetValueOrDefault(id) }).OrderBy(x => x.name),
            courses = mine.Select(p => p.Request.CourseId!.Value).Distinct()
                .Select(id => new { id, name = names.Courses.GetValueOrDefault(id) }).OrderBy(x => x.name),
            lessons = mine.Where(p => (studentId == null || (p.StudyGroupId == null && p.Request.StudentId == studentId))
                                      && (groupId == null || p.StudyGroupId == groupId)
                                      && (courseId == null || p.Request.CourseId == courseId))
                .OrderByDescending(p => LessonBook.Times(p.Request).Start).Select(p => LessonDto(book, p, names, tutorId))
        };
    }

    /// <summary>The lessons a student may see: their own, and those of their groups since they joined.</summary>
    private async Task<(LessonBook Book, List<LessonPlan> Visible)> StudentBook(int studentId)
    {
        var members = await db.StudyGroupMembers.AsNoTracking().Where(m => m.StudentId == studentId).ToListAsync();
        var groupIds = members.Select(m => m.StudyGroupId).ToList();
        var tutors = await db.LessonPlans.AsNoTracking()
            .Where(p => p.Request.TutorId != null && (p.StudyGroupId == null
                ? p.Request.StudentId == studentId : groupIds.Contains(p.StudyGroupId.Value)))
            .Select(p => p.Request.TutorId!.Value).Distinct().ToListAsync();

        var plans = new Dictionary<int, LessonPlan>();
        var classes = new Dictionary<(int, int?), LessonClass>();
        foreach (var tutor in tutors)
        {
            var part = await Current(tutor);
            foreach (var p in part.Plans) plans[p.LessonPlanId] = p;
            foreach (var c in part.Classes) classes[(c.RequestId, c.GroupId)] = c;
        }
        var attended = (await db.GroupClassAttendances.AsNoTracking()
                .Where(a => a.StudentId == studentId && groupIds.Contains(a.GroupClass.StudyGroupId))
                .Select(a => new { a.GroupClass.StudyGroupId, a.GroupClass.ClassDate, a.GroupClass.StartTime }).ToListAsync())
            .Select(a => (a.StudyGroupId, a.ClassDate.ToDateTime(a.StartTime))).ToHashSet();

        bool Mine(LessonPlan p) => p.StudyGroupId is not int group
            ? p.Request.StudentId == studentId
            : attended.Contains((group, LessonBook.Times(p.Request).Start))
              || members.Any(m => m.StudyGroupId == group && m.Status == "Active"
                                  && (m.JoinedDate == null || DateOf(p) >= DateOnly.FromDateTime(m.JoinedDate.Value)));
        // The book keeps every lesson of the student's enrolments and groups, so objectives keep their full story.
        var own = plans.Values.Where(p => p.StudyGroupId is int g ? groupIds.Contains(g) : p.Request.StudentId == studentId).ToList();
        var series = own.Select(LessonBook.SeriesOf).ToHashSet();
        var book = new LessonBook
        {
            Now = PakistanTime.Now(), Plans = own,
            Classes = classes.Values.Where(c => series.Contains(c.Series)).OrderBy(c => c.Start).ToList()
        };
        return (book, own.Where(Mine).ToList());
    }

    public async Task<object> StudentDashboard(int studentId)
    {
        var (book, visible) = await StudentBook(studentId);
        var names = await NamesOf(book, Array.Empty<LessonClass>());
        var coming = visible.Where(p => LessonBook.Open(p) && LessonBook.Times(p.Request).End > book.Now)
            .OrderBy(p => LessonBook.Times(p.Request).Start).ToList();
        var series = visible.Select(LessonBook.SeriesOf).ToHashSet();
        return new
        {
            upcoming = coming.Select(p => LessonDto(book, p, names, null)),
            history = visible.Except(coming).OrderByDescending(p => LessonBook.Times(p.Request).Start)
                .Select(p => LessonDto(book, p, names, null)),
            pending = series.SelectMany(book.Waiting).Select(o => WaitingDto(book, o, names)),
            completed = visible.SelectMany(p => p.Objectives).Where(o => o.Status == LessonBook.Completed)
                .OrderByDescending(o => LessonBook.Times(o.Lesson.Request).Start)
                .Select(o => new
                {
                    courseTitle = names.Courses.GetValueOrDefault(o.Lesson.Request.CourseId!.Value),
                    objective = ObjectiveDto(book, o, names)
                }),
            subjects = await SubjectProgress(book, visible, names)
        };
    }

    /// <summary>One lesson with its progress history, for its tutor or its student. Null if it is not theirs.</summary>
    public async Task<object?> Details(int lessonId, int? tutorId, int? studentId)
    {
        LessonBook book;
        LessonPlan? plan;
        if (tutorId != null)
        {
            book = await Current(tutorId);
            // After a replacement the new tutor may read the earlier lessons of the same course.
            plan = book.Plans.FirstOrDefault(p => p.LessonPlanId == lessonId && (p.Request.TutorId == tutorId
                || book.Classes.Any(c => c.TutorId == tutorId && c.Series == LessonBook.SeriesOf(p))));
        }
        else
        {
            (book, var visible) = await StudentBook(studentId ?? 0);
            plan = visible.FirstOrDefault(p => p.LessonPlanId == lessonId);
        }
        if (plan == null) return null;

        var names = await NamesOf(book, Array.Empty<LessonClass>());
        var texts = book.Plans.SelectMany(p => p.Objectives).DistinctBy(o => o.ObjectiveId)
            .ToDictionary(o => o.ObjectiveId, o => o.Objective.Text);
        var log = await db.LessonProgressLogs.AsNoTracking().Where(l => l.LessonPlanId == lessonId)
            .OrderByDescending(l => l.ChangedAt).ThenBy(l => l.LogId).ToListAsync();
        return new
        {
            lesson = LessonDto(book, plan, names, tutorId),
            progressHistory = log.Select(l => new
            {
                l.LogId,
                objective = l.ObjectiveId is int id ? texts.GetValueOrDefault(id) : null,
                l.OldStatus,
                l.NewStatus,
                l.Note,
                l.ChangedAt
            })
        };
    }
}

public static class LessonPlanData
{
    /// <summary>False while LessonPlans.sql has not been run.</summary>
    public static async Task<bool> InLessonPlan(this HouseofTutorContext db, int topicId)
    {
        try { return await db.LessonPlans.AnyAsync(p => p.TopicId == topicId); }
        catch (SqlException ex) when (ex.Number == 208) { return false; }
    }
}
