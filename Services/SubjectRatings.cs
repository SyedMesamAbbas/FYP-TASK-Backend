using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

public sealed record SubjectRecord(int CourseId, string CourseName, string? VerificationStatus, int? ExperienceYears,
    int ClassesHeld, int StudentsTaught, double? Rating, int RatingCount);

public sealed record TutorRecord(double? Rating, int RatingCount, List<SubjectRecord> Subjects);

/// <summary>
/// A tutor's record per subject. Ratings are the students' course stars, the same rows the
/// tutor search averages; topic stars are shown as detail and never enter an average.
/// </summary>
public static class SubjectRatings
{
    private static double? Average(IReadOnlyCollection<int> stars) =>
        stars.Count == 0 ? null : Math.Round(stars.Average(), 2);

    /// <param name="all">False shows only the subjects the Admin has verified.</param>
    public static async Task<TutorRecord> SubjectRecords(this HouseofTutorContext db, int tutorId, bool all)
    {
        var taught = await db.TutorCourses.AsNoTracking().Where(c => c.TutorId == tutorId)
            .Select(c => new { c.CourseId, c.GradeVerificationStatus, c.ExperienceYears }).ToListAsync();
        var stars = await db.Feedbacks.AsNoTracking()
            .Where(f => f.TutorId == tutorId && f.FeedbackBy == "Student" && f.Rating != null)
            .Select(f => new { f.CourseId, Rating = f.Rating!.Value }).ToListAsync();
        var single = await db.IndividualClassAttendances.AsNoTracking()
            .Where(a => a.TutorId == tutorId && a.TutorStatus == "Present")
            .Select(a => new { a.CourseId, a.StudentId, a.AttendanceStatus }).ToListAsync();
        var groups = await db.GroupClasses.AsNoTracking()
            .Where(c => c.TutorId == tutorId && c.Status == "Completed" && c.TutorStatus == "Present")
            .Select(c => new
            {
                c.CourseId,
                Attended = c.Attendance.Where(a => a.AttendanceStatus == "Present" || a.AttendanceStatus == "Late")
                    .Select(a => a.StudentId).ToList()
            }).ToListAsync();

        var ids = taught.Select(c => c.CourseId).ToHashSet();
        if (all)
            foreach (var id in stars.Where(f => f.CourseId != null).Select(f => f.CourseId!.Value)) ids.Add(id);
        else
            ids = taught.Where(c => c.GradeVerificationStatus == "Verified").Select(c => c.CourseId).ToHashSet();
        var titles = await db.CourseTitles(ids);

        var subjects = ids.Select(id =>
        {
            var course = taught.FirstOrDefault(c => c.CourseId == id);
            var rated = stars.Where(f => f.CourseId == id).Select(f => f.Rating).ToList();
            var held = single.Where(a => a.CourseId == id && a.AttendanceStatus is "Present" or "Late").ToList();
            var inGroups = groups.Where(c => c.CourseId == id && c.Attended.Count > 0).ToList();
            return new SubjectRecord(id, titles.GetValueOrDefault(id, "Subject"), course?.GradeVerificationStatus,
                course?.ExperienceYears, held.Count + inGroups.Count,
                held.Select(a => a.StudentId).Concat(inGroups.SelectMany(c => c.Attended)).Distinct().Count(),
                Average(rated), rated.Count);
        }).OrderBy(s => s.CourseName).ToList();

        var every = stars.Select(f => f.Rating).ToList();
        return new TutorRecord(Average(every), every.Count, subjects);
    }

    /// <summary>What each student thought of this tutor in one subject. Admin only.</summary>
    public static async Task<List<object>> StudentRatings(this HouseofTutorContext db, int tutorId, int courseId)
    {
        var course = await db.Feedbacks.AsNoTracking()
            .Where(f => f.TutorId == tutorId && f.CourseId == courseId && f.FeedbackBy == "Student"
                        && f.StudentId != null)
            .OrderByDescending(f => f.FeedbackDate).ToListAsync();
        var topic = await db.TopicFeedbacks.AsNoTracking()
            .Where(f => f.TutorId == tutorId && f.CourseId == courseId && f.FeedbackBy == "Student")
            .OrderByDescending(f => f.ClassDate).ToListAsync();
        var ids = course.Select(f => f.StudentId!.Value).Concat(topic.Select(f => f.StudentId)).Distinct().ToList();
        var names = await db.StudentNames(ids);
        var topicNames = await db.TopicNames(topic.Select(f => f.TopicId));

        return ids.OrderBy(id => names.GetValueOrDefault(id)).Select(id =>
        {
            var own = course.Where(f => f.StudentId == id).ToList();
            var rated = own.Where(f => f.Rating != null).Select(f => f.Rating!.Value).ToList();
            return (object)new
            {
                studentId = id,
                studentName = names.GetValueOrDefault(id, "Student"),
                rating = Average(rated),
                ratingCount = rated.Count,
                feedback = own.Select(f => new { f.Rating, f.Comment, f.FeedbackDate }),
                topics = topic.Where(f => f.StudentId == id).Select(f => new
                {
                    topicName = topicNames.GetValueOrDefault(f.TopicId, "Topic"),
                    f.Rating,
                    f.Comment,
                    f.ClassDate
                })
            };
        }).ToList();
    }
}
