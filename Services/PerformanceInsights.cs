using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>One recorded class of a student, of any class type.</summary>
public sealed record AttendanceEntry(int StudentId, int CourseId, DateOnly Date, TimeOnly Start, string Status,
    DateTime? MarkedAt, string ClassType, string? Remarks, bool TutorAbsent);

/// <summary>What the rules look at for one student in one subject.</summary>
public sealed record SubjectData(int CourseId, string CourseTitle, List<AcademicResult> Results,
    List<AttendanceEntry> Attendance, List<(int Id, string Name)> Topics, int OverdueAssignments, int LowRatings);

public sealed record RiskLimits(decimal Weak, decimal Strong, decimal TrendMargin);

/// <summary>One reason for a warning. Reason is neutral; Suggestion is for the student, Action for the tutor.</summary>
public sealed record RiskIndicator(string Code, int Points, string Reason, string? Suggestion, string Action);

public sealed record TrendInfo(string Status, decimal? Previous, decimal? Recent, decimal? Change, int ResultsUsed);

public sealed record TopicInsight(int TopicId, string TopicName, string CourseTitle, string Status, decimal? Average,
    decimal? Latest, int Assessments, string Trend, string Recommendation, string? Feedback);

public sealed record SubjectInsight(int CourseId, string CourseTitle, string Risk, int Points, bool SharpDecline,
    int Results, decimal? Average, decimal? LastResultsAverage, TrendInfo Trend, double? AttendancePercentage,
    int AttendanceRecords, List<string> Reasons, string? Note, string? Outlook, List<string> Suggestions,
    List<string> Actions, List<TopicInsight> Topics, DateOnly? LatestDate, int? LatestAssessmentId);

public sealed record StudentInsight(int StudentId, string StudentName, string Risk, TrendInfo Trend, decimal? Average,
    int Results, double? AttendancePercentage, int AttendanceRecords, List<TopicInsight> Strengths,
    List<TopicInsight> ToImprove, List<string> Suggestions, List<SubjectInsight> Subjects, RiskLimits Limits);

/// <summary>
/// Fixed, explainable rules (not a trained model). No database access, so they can be tested
/// directly. A risk level is only a hint for support; nothing in the system is blocked by it.
/// </summary>
public static class PerformanceInsights
{
    public const string Low = "Low Risk", Moderate = "Moderate Risk", High = "High Risk", NoRisk = "Insufficient Data";
    public const string NoTrend = "Insufficient Data";

    public const int MinResults = 3, MinClasses = 4, InactiveDays = 45, RatingDays = 90;
    public const decimal SharpDecline = 15;
    private const double LowAttendance = 75, VeryLowAttendance = 60, AttendanceDrop = 20;

    private static readonly string[] Order = { High, Moderate, Low, NoRisk };
    public static int Rank(string risk) => Array.IndexOf(Order, risk);

    private static string List(IEnumerable<string> names)
    {
        var all = names.ToList();
        var shown = all.Take(3).ToList();
        if (all.Count > 3) return string.Join(", ", shown) + $" and {all.Count - 3} more";
        return shown.Count < 2 ? string.Concat(shown) : string.Join(", ", shown.SkipLast(1)) + " and " + shown[^1];
    }

    private static List<AcademicResult> Marked(IEnumerable<AcademicResult> results) =>
        results.Where(r => r.Percentage != null).OrderBy(r => r.Date).ThenBy(r => r.AssessmentId).ToList();

    /// <summary>The existing trend rule, with the two averages it compares.</summary>
    public static TrendInfo Trend(IEnumerable<AcademicResult> results, decimal margin)
    {
        var marked = Marked(results);
        var (status, change) = AcademicCalculator.Trend(marked, margin);
        if (change == null) return new TrendInfo(NoTrend, null, null, null, marked.Count);
        var size = Math.Min(3, marked.Count / 2);
        var values = marked.Select(r => r.Percentage!.Value).ToList();
        return new TrendInfo(status == "Consistent" ? "Stable" : status,
            AcademicCalculator.Average(values.Skip(values.Count - 2 * size).Take(size)),
            AcademicCalculator.Average(values.TakeLast(size)), change, 2 * size);
    }

    public static TopicInsight Topic(int id, string name, string course, IEnumerable<AcademicResult> results, RiskLimits limits)
    {
        var own = Marked(results.Where(r => r.TopicIds.Contains(id)));
        var trend = Trend(own, limits.TrendMargin).Status;
        var average = AcademicCalculator.Average(own.Select(r => r.Percentage!.Value));
        var latest = own.LastOrDefault();
        var (status, recommendation) =
            latest == null ? ("Not Assessed", "Complete an assessment on this topic")
            : latest.Percentage < limits.Weak ? ("Needs Attention", "Additional revision")
            : trend == "Declining" ? ("Declining", "Revise before the next assessment")
            : trend == "Improving" ? ("Improving", "Continue practice")
            : average >= limits.Strong ? ("Strong", "Maintain practice")
            : ("Stable", "Maintain practice");
        return new TopicInsight(id, name, course, status, average, latest?.Percentage, own.Count, trend, recommendation,
            latest?.Feedback);
    }

    public static bool IsStrong(TopicInsight t, RiskLimits limits) =>
        t.Average >= limits.Strong && t.Latest >= limits.Strong && t.Status != "Declining";

    public static SubjectInsight Subject(SubjectData data, RiskLimits limits, DateOnly today)
    {
        var marked = Marked(data.Results);
        var trend = Trend(marked, limits.TrendMargin);
        var topics = data.Topics.Select(t => Topic(t.Id, t.Name, data.CourseTitle, marked, limits)).ToList();
        var last = marked.TakeLast(MinResults).ToList();
        var lastAverage = AcademicCalculator.Average(last.Select(r => r.Percentage!.Value));
        var lastBelow = last.Count(r => r.Percentage < limits.Weak);
        // One low mark can pull a two-result average down, so both recent results must have dropped.
        var sharp = marked.Count >= 4 && trend.Change <= -SharpDecline
            && marked.TakeLast(trend.ResultsUsed / 2).Count(r => r.Percentage < trend.Previous - limits.TrendMargin) >= 2;

        var found = new List<RiskIndicator>();
        void Add(string code, int points, string reason, string? suggestion, string action) =>
            found.Add(new RiskIndicator(code, points, reason, suggestion, action));

        if (lastAverage < limits.Weak)
            Add("low", 2, last.Count == 1 ? $"The only result so far is {lastAverage:0.##}%."
                    : $"The last {last.Count} results average {lastAverage:0.##}%, below {limits.Weak:0.##}%.",
                $"Review the mistakes in {List(last.Where(r => r.Percentage < limits.Weak).Select(r => r.Title).Reverse().Distinct())}.",
                "Go through the recent assessment mistakes with the student.");
        if (AcademicCalculator.ConsistentlyWeak(marked, limits.Weak))
            Add("consistent", 1, $"Each of the last 3 results is below {limits.Weak:0.##}%.", null,
                "Consider an additional academic support plan.");
        if (trend.Status == "Declining" && marked.Count >= MinResults)
            Add("declining", sharp ? 2 : 1,
                $"Recent results fell from {trend.Previous:0.##}% to {trend.Recent:0.##}% ({-trend.Change:0.##} points).",
                "Revise the recent topics before the next assessment.",
                "Review the student's recent topics; recent results show a decline.");

        var repeated = topics.Where(t => t.Assessments >= 2 && t.Average < limits.Weak && t.Latest < limits.Weak).ToList();
        if (repeated.Count > 0)
            Add("topics", Math.Min(2, repeated.Count),
                $"Repeated low results in {List(repeated.Select(t => t.TopicName))}.", null,
                $"Give extra practice in {List(repeated.Select(t => t.TopicName))}.");

        AttendanceIndicators(data.Attendance, Add);

        if (data.OverdueAssignments >= 2)
            Add("overdue", 1, $"{data.OverdueAssignments} assignments are past their deadline.",
                "Submit the overdue assignments; late work is accepted until the tutor closes them.",
                "Ask the student about the overdue assignments.");
        if (data.LowRatings >= 2)
            Add("ratings", 1, $"{data.LowRatings} tutor ratings of 1 or 2 stars in the last {RatingDays} days.",
                "Discuss the tutor's feedback and any difficult topics with the tutor.",
                "Discuss the recent feedback with the student.");

        var points = found.Sum(f => f.Points);
        var risk = marked.Count < MinResults ? NoRisk
            : points >= 5 && (lastBelow >= 2 || sharp) ? High
            : points >= 2 ? Moderate : Low;

        var actions = found.Select(f => f.Action).ToList();
        var academic = found.Any(f => f.Code is "low" or "consistent" or "declining" or "topics");
        if (academic && found.Any(f => f.Code == "attendance"))
            actions.Insert(0, "Assessment results and attendance both need attention.");

        var suggestions = new List<string>();
        var revise = topics.Where(NeedsWork).OrderBy(t => t.Latest).Select(t => t.TopicName).ToList();
        if (revise.Count > 0) suggestions.Add($"Revise and practise {List(revise)}.");
        suggestions.AddRange(found.Where(f => f.Suggestion != null).Select(f => f.Suggestion!));

        var latest = marked.LastOrDefault();
        var note = latest != null && latest.Date < today.AddDays(-InactiveDays)
            ? $"The latest result is from {latest.Date:dd MMM yyyy}, so this may be out of date." : null;
        var outlook = marked.Count < MinResults ? null
            : trend.Status == "Declining" ? "If this trend continues, results may fall further."
            : lastBelow == 3 ? "Without extra practice, the next assessment may also be difficult."
            : trend.Status == "Improving" ? "If this trend continues, results may keep improving."
            : "Results are likely to stay close to the recent level.";

        return new SubjectInsight(data.CourseId, data.CourseTitle, risk, points, sharp, marked.Count,
            AcademicCalculator.Average(marked.Select(r => r.Percentage!.Value)), lastAverage, trend,
            Rate(data.Attendance), data.Attendance.Count, found.Select(f => f.Reason).ToList(), note, outlook,
            suggestions, actions, topics, latest?.Date, latest?.AssessmentId);
    }

    public static bool NeedsWork(TopicInsight t) => t.Status is "Needs Attention" or "Declining";

    public static double? Rate(ICollection<AttendanceEntry> entries) => entries.Count == 0 ? null
        : AttendanceReports.Percent(entries.Count(e => AttendanceRules.Attended(e.Status)), entries.Count);

    /// <summary>Excused classes are left out here: they are not held against the student.</summary>
    private static void AttendanceIndicators(IEnumerable<AttendanceEntry> attendance,
        Action<string, int, string, string?, string> add)
    {
        var attended = attendance.Where(a => a.Status != "Excused").OrderBy(a => a.Date).ThenBy(a => a.Start)
            .Select(a => AttendanceRules.Attended(a.Status)).ToList();
        if (attended.Count < MinClasses) return;
        double Rate(ICollection<bool> part) => part.Count(x => x) * 100.0 / part.Count;

        var points = 0;
        var reasons = new List<string>();
        var rate = Rate(attended);
        if (rate < LowAttendance)
        {
            points = rate < VeryLowAttendance ? 2 : 1;
            reasons.Add($"Attended {attended.Count(x => x)} of {attended.Count} classes, not counting excused ones.");
        }
        var size = Math.Min(5, attended.Count / 2);
        var recent = attended.TakeLast(size).ToList();
        var before = attended.SkipLast(size).ToList();
        var missed = attended.TakeLast(5).Count(x => !x);
        if (size >= MinClasses && Rate(before) - Rate(recent) >= AttendanceDrop)
        {
            points++;
            reasons.Add($"Attendance decreased from {Rate(before):0.#}% to {Rate(recent):0.#}% in the last {size} classes.");
        }
        else if (missed >= 3)
        {
            points++;
            reasons.Add($"Missed {missed} of the last {Math.Min(5, attended.Count)} classes.");
        }
        if (points > 0)
            add("attendance", Math.Min(2, points), string.Join(" ", reasons),
                "Attend classes regularly, and tell the tutor early if something makes that difficult.",
                "Discuss attendance difficulties with the student.");
    }

    public static StudentInsight Student(int id, string name, IReadOnlyCollection<SubjectData> data,
        ICollection<AttendanceEntry> attendance, RiskLimits limits, DateOnly today)
    {
        var subjects = data.Select(d => Subject(d, limits, today)).OrderBy(s => Rank(s.Risk))
            .ThenByDescending(s => s.Points).ThenBy(s => s.CourseTitle).ToList();
        var marked = data.SelectMany(d => d.Results).Where(r => r.Percentage != null).ToList();
        var compared = subjects.Where(s => s.Trend.Change != null).Select(s => s.Trend).ToList();
        // Each subject is compared with itself, so an easier subject cannot look like progress.
        var overall = AcademicCalculator.OverallTrend(marked, limits.TrendMargin);
        var trend = compared.Count == 0 ? new TrendInfo(NoTrend, null, null, null, marked.Count)
            : new TrendInfo(overall.Status == "Consistent" ? "Stable" : overall.Status,
                AcademicCalculator.Average(compared.Select(t => t.Previous!.Value)),
                AcademicCalculator.Average(compared.Select(t => t.Recent!.Value)), overall.Change,
                compared.Sum(t => t.ResultsUsed));
        var topics = subjects.SelectMany(s => s.Topics).ToList();
        return new StudentInsight(id, name, subjects.Count == 0 ? NoRisk : subjects[0].Risk, trend,
            AcademicCalculator.Average(marked.Select(r => r.Percentage!.Value)), marked.Count, Rate(attendance),
            attendance.Count, topics.Where(t => IsStrong(t, limits)).OrderByDescending(t => t.Average).ToList(),
            topics.Where(NeedsWork).OrderBy(t => t.Latest).ToList(),
            subjects.SelectMany(s => s.Suggestions).Distinct().ToList(), subjects, limits);
    }
}

/// <summary>Reads existing records for the rules above, in a fixed number of queries for any number of students.</summary>
public static class PerformanceInsightData
{
    /// <summary>
    /// Every recorded class: group, make-up and one-to-one. The single source of the attendance
    /// percentage in performance reports. Classes the tutor missed are marked, so they can be left out.
    /// </summary>
    public static async Task<List<AttendanceEntry>> AttendanceEntries(this HouseofTutorContext db,
        ICollection<int> studentIds, int? tutorId = null, CancellationToken ct = default)
    {
        var ids = studentIds.ToList();
        static string Status(string? value) => AttendanceRules.NormalizeStatus(value) ?? value ?? "Unknown";

        var group = await (
            from a in db.GroupClassAttendances.AsNoTracking()
            join c in db.GroupClasses.AsNoTracking() on a.GroupClassId equals c.GroupClassId
            where ids.Contains(a.StudentId) && c.Status == "Completed"
                  && (tutorId == null || a.MarkedByTutorId == tutorId || c.TutorId == tutorId)
            select new { a.StudentId, c.CourseId, c.ClassDate, c.StartTime, a.AttendanceStatus, a.MarkedDate, a.Remarks, c.TutorStatus })
            .ToListAsync(ct);
        var makeups = await (
            from s in db.MakeupClassStudents.AsNoTracking()
            join m in db.MakeupClasses.AsNoTracking() on s.MakeupClassId equals m.MakeupClassId
            where ids.Contains(s.StudentId) && s.InvitationStatus != "Rejected" && m.Status == "Completed"
                  && s.AttendanceStatus != null && (tutorId == null || m.TutorId == tutorId)
            select new { s.StudentId, m.CourseId, m.ClassDate, m.StartTime, s.AttendanceStatus, s.Remarks, m.TutorStatus })
            .ToListAsync(ct);
        var single = await db.IndividualClassAttendances.AsNoTracking()
            .Where(a => ids.Contains(a.StudentId)
                        && (tutorId == null || a.TutorId == tutorId || a.MarkedByTutorId == tutorId))
            .Select(a => new { a.StudentId, a.CourseId, a.ClassDate, a.StartTime, a.AttendanceStatus, a.SubmittedDate, a.Remarks, a.TutorStatus })
            .ToListAsync(ct);

        return group.Select(r => new AttendanceEntry(r.StudentId, r.CourseId, r.ClassDate, r.StartTime,
                Status(r.AttendanceStatus), r.MarkedDate ?? r.ClassDate.ToDateTime(r.StartTime), "Group class",
                r.Remarks, r.TutorStatus == "Absent"))
            .Concat(makeups.Select(r => new AttendanceEntry(r.StudentId, r.CourseId, r.ClassDate, r.StartTime,
                Status(r.AttendanceStatus), r.ClassDate.ToDateTime(r.StartTime), "Make-up class", r.Remarks,
                r.TutorStatus == "Absent")))
            .Concat(single.Select(r => new AttendanceEntry(r.StudentId, r.CourseId, r.ClassDate, r.StartTime,
                Status(r.AttendanceStatus), r.SubmittedDate ?? r.ClassDate.ToDateTime(r.StartTime),
                "One-to-one class", r.Remarks, r.TutorStatus == "Absent")))
            .ToList();
    }

    /// <summary>
    /// With a tutorId: that tutor's students, and only the subjects, results and classes that belong
    /// to that tutor. Without one: the given students with everything recorded about them.
    /// </summary>
    public static async Task<List<StudentInsight>> Insights(this HouseofTutorContext db,
        ICollection<int>? studentIds, int? tutorId = null, CancellationToken ct = default)
    {
        var settings = await db.Settings();
        var limits = new RiskLimits(settings.WeakThreshold, settings.StrongThreshold, settings.TrendMargin);
        List<(int CourseId, int StudentId)> pairs;
        List<int> ids;
        if (tutorId != null)
        {
            pairs = (await db.Teaching(tutorId.Value))
                .Where(p => studentIds == null || studentIds.Contains(p.StudentId)).ToList();
            ids = (studentIds ?? pairs.Select(p => p.StudentId)).Distinct().ToList();
        }
        else
        {
            ids = studentIds!.Distinct().ToList();
            var booked = await db.Requests.AsNoTracking()
                .Where(r => r.StudentId != null && ids.Contains(r.StudentId.Value) && r.CourseId != null
                            && (r.Status == "Accepted" || r.Status == "Complete"))
                .Select(r => new { CourseId = r.CourseId!.Value, StudentId = r.StudentId!.Value })
                .Distinct().ToListAsync(ct);
            var grouped = await (
                from g in db.StudyGroups.AsNoTracking()
                join m in db.StudyGroupMembers.AsNoTracking() on g.StudyGroupId equals m.StudyGroupId
                where ids.Contains(m.StudentId) && m.Status == "Active" && g.TutorId != null && g.Status != "Cancelled"
                select new { g.CourseId, m.StudentId }).ToListAsync(ct);
            pairs = booked.Concat(grouped).Select(p => (p.CourseId, p.StudentId)).ToList();
        }

        var results = AcademicCalculator.Effective(await db.Results(ids, tutorId), settings.RetakePolicy)
            .Where(r => r.Percentage != null).ToList();
        var attendance = (await db.AttendanceEntries(ids, tutorId, ct)).Where(a => !a.TutorAbsent).ToList();
        if (tutorId == null)
            pairs.AddRange(results.Select(r => (r.CourseId, r.StudentId))
                .Concat(attendance.Select(a => (a.CourseId, a.StudentId))));
        pairs = pairs.Distinct().ToList();

        var courseIds = pairs.Select(p => p.CourseId).Distinct().ToList();
        var assessed = results.SelectMany(r => r.TopicIds).Distinct().ToList();
        var topics = await db.CourseTopics.AsNoTracking()
            .Where(t => courseIds.Contains(t.CourseId) && (t.Status == "Active" || assessed.Contains(t.TopicId)))
            .OrderBy(t => t.TopicOrder ?? int.MaxValue).ThenBy(t => t.TopicId)
            .Select(t => new { t.CourseId, t.TopicId, t.TopicName, t.StudentId }).ToListAsync(ct);
        var now = PakistanTime.Now();
        var overdue = await db.AssessmentStudents.AsNoTracking()
            .Where(s => ids.Contains(s.StudentId) && s.SubmittedAt == null && s.ResultPublishedAt == null && !s.IsAbsent
                        && s.Assessment.Status == "Published" && s.Assessment.AssessmentType == "Assignment"
                        && s.Assessment.SubmissionDeadline < now
                        && (tutorId == null || s.Assessment.TutorId == tutorId))
            .Select(s => new { s.StudentId, s.Assessment.CourseId }).ToListAsync(ct);
        var since = now.AddDays(-PerformanceInsights.RatingDays);
        var ratings = await db.Feedbacks.AsNoTracking()
            .Where(f => f.StudentId != null && ids.Contains(f.StudentId.Value) && f.CourseId != null
                        && f.FeedbackBy == "Tutor" && f.Rating <= 2 && f.FeedbackDate >= since
                        && (tutorId == null || f.TutorId == tutorId))
            .Select(f => new { f.StudentId, f.CourseId }).ToListAsync(ct);
        var names = await db.StudentNames(ids);
        var titles = await db.CourseTitles(courseIds);

        var topicsOf = topics.ToLookup(t => t.CourseId);
        var resultsOf = results.ToLookup(r => (r.CourseId, r.StudentId));
        var classesOf = attendance.ToLookup(a => (a.CourseId, a.StudentId));
        var allClasses = attendance.ToLookup(a => a.StudentId);
        var coursesOf = pairs.ToLookup(p => p.StudentId, p => p.CourseId);
        var today = PakistanTime.Today();

        return ids.Where(names.ContainsKey).Select(id => PerformanceInsights.Student(id, names[id],
            coursesOf[id].Select(c => new SubjectData(c, titles.GetValueOrDefault(c, "Untitled course"),
                resultsOf[(c, id)].ToList(), classesOf[(c, id)].ToList(), 
                // A special topic belongs to one student's report only.
                topicsOf[c].Where(t => t.StudentId == null || t.StudentId == id).Select(t => (t.TopicId, t.TopicName)).ToList(),
                overdue.Count(o => o.StudentId == id && o.CourseId == c),
                ratings.Count(r => r.StudentId == id && r.CourseId == c))).ToList(),
            allClasses[id].ToList(), limits, today)).ToList();
    }
}
