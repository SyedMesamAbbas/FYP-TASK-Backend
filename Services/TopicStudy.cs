using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>One requested hour.</summary>
public sealed record TopicSlot(DateOnly Date, string? Time);

public sealed record TopicQuote(decimal HourlyRate, decimal Multiplier)
{
    public decimal Fee(int sessions) => EarningsCalculator.Money(sessions * HourlyRate * Multiplier);
}

/// <summary>
/// Study requests for one topic. Nothing is booked until the tutor accepts (or the student
/// accepts suggested times); the classes are then ordinary dated classes, so attendance,
/// rescheduling, cancellation, make-ups and billing work as for any class.
/// </summary>
public static class TopicStudy
{
    public const string NotificationType = "TopicStudy";
    public const int MaxSessions = 8;
    public static readonly string[] OpenStatuses = { "Pending", "Suggested" };

    /// <summary>The 14 standard one-hour slots.</summary>
    public static readonly string[] Slots = Enumerable.Range(8, 14)
        .Select(h => SlotFormat.Time($"{new TimeOnly(h, 0):HH\\:mm}-{new TimeOnly(h + 1, 0):HH\\:mm}")!)
        .ToArray();

    /// <summary>Is the tutor able to take this student for this course at this level?</summary>
    public static async Task<(TopicQuote? Quote, Tutor? Tutor, string? Problem)> TopicQuote(
        this HouseofTutorContext db, int studentId, int tutorId, int courseId, string level)
    {
        if (!await db.StudentCourses.AnyAsync(sc => sc.StudentId == studentId && sc.CourseId == courseId))
            return (null, null, "You are not enrolled in this course.");
        if (await db.TutorProblem(tutorId, courseId) is string problem) return (null, null, problem);
        var tutor = await db.Tutors.AsNoTracking().FirstAsync(t => t.TutorId == tutorId);
        if (tutor.TeachingMode is not ("Visiting" or "Non-Visiting"))
            return (null, null, "This tutor has no teaching mode yet.");
        if (!(await db.TutorLevels(tutorId, courseId)).TryGetValue(level, out var rate))
            return (null, null, $"This tutor does not teach the {level} level of this course.");
        return (new TopicQuote(rate, await db.RadiusMultiplier(tutorId, studentId)), tutor, null);
    }

    /// <summary>
    /// Why this hour cannot be booked, or null. Uses the same rules as other bookings: a slot
    /// of both weekly schedules, no class of either person, no leave and, for a Non-Visiting
    /// tutor, a free LT room.
    /// </summary>
    public static async Task<string?> SlotProblem(this HouseofTutorContext db, int studentId, Tutor tutor,
        DateOnly date, string? time)
    {
        if (!SlotFormat.IsStandard(time)) return SlotFormat.NotASlot;
        ClassRules.TryClassTime(time, out var start, out var end);
        var when = $"{date:ddd, dd MMM yyyy} {SlotFormat.Time(time)}";
        if (date.ToDateTime(start) <= PakistanTime.Now()) return $"{when} has already passed.";
        if (date > PakistanTime.Today().AddDays(90)) return "Choose a date within the next 90 days.";

        bool Same(string? day, string? slot) => Scheduling.SameDayName(day, date.DayOfWeek.ToString())
            && ClassRules.TryClassTime(slot, out var from, out var to) && from == start && to == end;
        var teaching = await db.Schedules.AsNoTracking().Where(s => s.TutorId == tutor.TutorId)
            .Select(s => new { s.Day, s.Time }).ToListAsync();
        if (!teaching.Any(s => Same(s.Day, s.Time))) return $"{when} is not in the tutor's schedule.";
        var free = await db.StudentSchedules.AsNoTracking().Where(s => s.StudentId == studentId)
            .Select(s => new { s.Day, s.Time }).ToListAsync();
        if (!free.Any(s => Same(s.Day, s.Time))) return $"{when} is not in the student's schedule.";

        var clash = await db.FindClassClash(tutor.TutorId, new[] { studentId },
            new[] { new ClassSession(date, start, end) });
        if (clash != null) return clash;
        // A member's upcoming group classes are saved under the group creator, so read the group timetables too.
        var groups = await db.StudyGroups.AsNoTracking()
            .Where(g => g.TutorId != null && g.Status != "Cancelled" && g.Status != "Completed"
                        && db.StudyGroupMembers.Any(m => m.StudyGroupId == g.StudyGroupId
                            && m.StudentId == studentId && m.Status == "Active"))
            .ToListAsync();
        foreach (var group in groups)
            if ((await db.ScheduledClasses(group)).Any(c => c.Status == "Accepted" && c.ClassDate == date
                    && c.StartTime < end && start < c.EndTime))
                return $"The student already has a group class on {when}.";
        if (tutor.TeachingMode == "Non-Visiting"
            && (await db.LoadRoomBoard(date)).RoomFor(tutor.TutorId, date, start, end) == null)
            return $"No LT room is free on {when}.";
        return null;
    }

    /// <summary>Checks a whole set of hours: the right number, each one once, each one free.</summary>
    public static async Task<string?> SessionsProblem(this HouseofTutorContext db, int studentId, Tutor tutor,
        IReadOnlyCollection<TopicSlot> slots, int sessions)
    {
        if (slots.Count != sessions) return $"Choose a date and time for each of the {sessions} session(s).";
        if (slots.Select(s => (s.Date, SlotFormat.Time(s.Time))).Distinct().Count() != slots.Count)
            return "The same date and time is chosen twice.";
        foreach (var slot in slots.OrderBy(s => s.Date))
            if (await db.SlotProblem(studentId, tutor, slot.Date, slot.Time) is string problem) return problem;
        return null;
    }

    /// <summary>The times that count now: the tutor's suggestion if there is one.</summary>
    public static List<TopicSlot> CurrentSlots(this TopicStudyRequest request) => request.Sessions
        .Where(s => s.IsSuggestion == (request.Status == "Suggested"
            || (request.Status != "Pending" && request.Sessions.Any(x => x.IsSuggestion))))
        .OrderBy(s => s.ClassDate).ThenBy(s => ClassRules.TryClassTime(s.Time, out var from, out _) ? from : default)
        .Select(s => new TopicSlot(s.ClassDate, s.Time)).ToList();

    /// <summary>An unanswered request ends when its first hour arrives.</summary>
    public static async Task ExpireTopicRequests(this HouseofTutorContext db, NotificationService notifications,
        CancellationToken ct = default)
    {
        var today = PakistanTime.Today();
        var due = await db.TopicStudyRequests.Include(r => r.Sessions)
            .Where(r => (r.Status == "Pending" || r.Status == "Suggested")
                        && r.Sessions.Any(s => s.ClassDate <= today))
            .ToListAsync(ct);
        var now = PakistanTime.Now();
        var expired = due.Where(r => r.CurrentSlots().Any(s =>
            ClassRules.TryClassTime(s.Time, out var start, out _) && s.Date.ToDateTime(start) <= now)).ToList();
        if (expired.Count == 0) return;
        foreach (var r in expired) (r.Status, r.RespondedAt) = ("Expired", DateTime.UtcNow);
        await db.SaveChangesAsync(ct);
        foreach (var r in expired)
            await db.TellStudent(notifications, r, "Topic request expired",
                "A requested time passed before the request was settled. Send a new one if you still need help.");
    }

    /// <summary>
    /// Books the current times as classes. The caller holds a serializable transaction; an error
    /// text means nothing may be committed.
    /// </summary>
    public static async Task<string?> BookTopicClasses(this HouseofTutorContext db, TopicStudyRequest request)
    {
        var (_, tutor, problem) = await db.TopicQuote(request.StudentId, request.TutorId, request.CourseId, request.Level);
        if (problem != null) return problem;
        var slots = request.CurrentSlots();
        if (await db.SessionsProblem(request.StudentId, tutor!, slots, request.SessionCount) is string busy) return busy;

        var group = new RequestGroup
        {
            StudentId = request.StudentId,
            CourseId = request.CourseId,
            CreatedDate = DateTime.Now,
            Status = "Accepted",
            Level = request.Level
        };
        db.RequestGroups.Add(group);
        await db.SaveChangesAsync();
        db.AgreedRates.Add(new AgreedRate
        {
            RequestGroupId = group.RequestGroupId,
            TutorId = request.TutorId,
            HourlyRate = request.HourlyRate,
            FeeMultiplier = request.FeeMultiplier,
            AgreedDate = DateTime.Now
        });
        // Linked before the classes exist, so nothing ever sees them as a course booking.
        request.RequestGroupId = group.RequestGroupId;
        request.Status = "Accepted";
        request.RespondedAt = DateTime.UtcNow;

        var classes = slots.Select(s => new Request
        {
            StudentId = request.StudentId,
            TutorId = request.TutorId,
            CourseId = request.CourseId,
            RequestDate = DateTime.Now,
            Status = "Accepted",
            RequestType = "Normal",
            ClassDate = s.Date,
            Day = s.Date.DayOfWeek.ToString(),
            Time = SlotFormat.Time(s.Time),
            LearningMode = "FullTime",
            RequestGroupId = group.RequestGroupId,
            TutorSequence = 1
        }).ToList();
        db.Requests.AddRange(classes);
        await db.SaveChangesAsync();
        group.CurrentRequestId = classes[0].RequestId;

        if (tutor!.TeachingMode == "Non-Visiting")
            foreach (var s in slots)
            {
                ClassRules.TryClassTime(s.Time, out var start, out var end);
                var room = (await db.LoadRoomBoard(s.Date)).RoomFor(tutor.TutorId, s.Date, start, end);
                if (room == null) return $"No LT room is free on {s.Date:ddd, dd MMM yyyy} {s.Time}.";
                var booking = Scheduling.NewRecurringLtRoomBooking(new LtRoomOption { LtRoomId = room.LtRoomId },
                    tutor.TutorId, request.CourseId, request.StudentId, null, s.Date.DayOfWeek.ToString(), start, end);
                booking.ClassDate = s.Date;
                db.LtRoomBookings.Add(booking);
                await db.SaveChangesAsync();
            }
        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>Request details for the screens. Rooms are shown for Non-Visiting tutors only.</summary>
    public static async Task<List<object>> DescribeTopicRequests(this HouseofTutorContext db,
        List<TopicStudyRequest> rows, bool forTutor)
    {
        var courses = await db.CourseTitles(rows.Select(r => r.CourseId));
        var topics = await db.TopicNames(rows.Select(r => r.TopicId));
        var topicIds = rows.Select(r => r.TopicId).Distinct().ToList();
        var special = (await db.CourseTopics.Where(t => topicIds.Contains(t.TopicId) && t.StudentId != null)
            .Select(t => t.TopicId).ToListAsync()).ToHashSet();
        var tutors = await db.TutorNames(rows.Select(r => r.TutorId));
        var tutorIds = rows.Select(r => r.TutorId).Distinct().ToList();
        var studentIds = rows.Select(r => r.StudentId).Distinct().ToList();
        var places = await db.Tutors.AsNoTracking().Where(t => tutorIds.Contains(t.TutorId))
            .ToDictionaryAsync(t => t.TutorId);
        var students = await db.Students.AsNoTracking().Where(s => studentIds.Contains(s.StudentId))
            .Select(s => new { s.StudentId, s.Latitude, s.Longitude, s.User!.FullName, s.User.Email, s.User.Phone })
            .ToDictionaryAsync(s => s.StudentId);
        var groupIds = rows.Where(r => r.RequestGroupId != null).Select(r => r.RequestGroupId!.Value).ToList();
        var classes = await db.Requests.AsNoTracking()
            .Where(c => c.RequestGroupId != null && groupIds.Contains(c.RequestGroupId.Value)
                        && (c.Status == "Accepted" || c.Status == "Complete"))
            .ToListAsync();
        var classPlaces = await db.ClassPlaces(classes.Select(c => c.RequestId));

        var result = new List<object>();
        foreach (var r in rows)
        {
            var tutor = places[r.TutorId];
            var student = students[r.StudentId];
            bool room = tutor.TeachingMode == "Non-Visiting";
            var sessions = new List<object>();
            var booked = classes.Where(c => c.RequestGroupId == r.RequestGroupId)
                .OrderBy(c => c.ClassDate).ThenBy(c => c.RequestId).ToList();
            if (r.Status == "Accepted")
                sessions.AddRange(booked.Select(c => (object)new
                {
                    date = c.ClassDate, c.Time,
                    room = room ? classPlaces.GetValueOrDefault(c.RequestId)?.RoomName : null,
                    status = c.Status
                }));
            else
                foreach (var s in r.CurrentSlots())
                {
                    string? name = null, problem = null;
                    if (OpenStatuses.Contains(r.Status))
                    {
                        problem = await db.SlotProblem(r.StudentId, tutor, s.Date, s.Time);
                        if (room && problem == null && ClassRules.TryClassTime(s.Time, out var start, out var end))
                        {
                            var found = (await db.LoadRoomBoard(s.Date)).RoomFor(tutor.TutorId, s.Date, start, end);
                            name = found == null ? null : $"{found.RoomName} (capacity {found.Capacity})";
                        }
                    }
                    sessions.Add(new { date = s.Date, time = s.Time, room = name, problem });
                }

            double? distance = null;
            if (!room && student.Latitude != null && student.Longitude != null
                && tutor.Latitude != null && tutor.Longitude != null)
                distance = Math.Round(ExtendedRadiusPolicy.CalculateDistanceKm((double)student.Latitude.Value,
                    (double)student.Longitude.Value, (double)tutor.Latitude.Value, (double)tutor.Longitude.Value), 1);

            result.Add(new
            {
                r.TopicRequestId,
                r.TutorId,
                tutorName = tutors.GetValueOrDefault(r.TutorId),
                courseName = courses.GetValueOrDefault(r.CourseId),
                topicName = topics.GetValueOrDefault(r.TopicId, "Topic"),
                isSpecial = special.Contains(r.TopicId),
                r.Level,
                r.Problem,
                sessionCount = r.SessionCount,
                totalHours = r.SessionCount,
                hourlyFee = EarningsCalculator.Money(r.HourlyRate * r.FeeMultiplier),
                r.FeeMultiplier,
                r.EstimatedFee,
                r.Status,
                r.Reason,
                teachingMode = tutor.TeachingMode,
                createdAt = DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc),
                sessions,
                // Contact details as on the tutor's other request screen.
                studentName = forTutor ? student.FullName : null,
                studentEmail = forTutor ? student.Email : null,
                studentPhone = forTutor ? student.Phone : null,
                distanceKm = forTutor ? distance : null
            });
        }
        return result;
    }

    public static async Task TellStudent(this HouseofTutorContext db, NotificationService notifications,
        TopicStudyRequest r, string title, string message)
    {
        var userId = await db.Students.Where(s => s.StudentId == r.StudentId).Select(s => s.UserId).FirstOrDefaultAsync();
        if (userId is int user)
            await notifications.TryCreateAsync(user, NotificationType, title, message,
                $"topic:{r.TopicRequestId}:{r.Status}:{user}", "TopicStudy", r.TopicRequestId);
    }

    public static async Task TellTutor(this HouseofTutorContext db, NotificationService notifications,
        TopicStudyRequest r, string title, string message)
    {
        var userId = await db.Tutors.Where(t => t.TutorId == r.TutorId).Select(t => t.UserId).FirstOrDefaultAsync();
        if (userId is int user)
            await notifications.TryCreateAsync(user, NotificationType, title, message,
                $"topic:{r.TopicRequestId}:{r.Status}:{user}", "TutorTopicRequests", r.TopicRequestId);
    }
}
