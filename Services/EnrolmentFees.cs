using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// Fee and completion rules per enrolment. One enrolment is one Request_Group, so a
/// student who takes a course again with the same tutor gets a second fee.
/// </summary>
public static class EnrolmentFees
{
    /// <summary>
    /// The fee of one enrolment. Fees created before Student_Course_Fee.request_group_id
    /// existed may have no group; such a fee belongs to this enrolment only if it was
    /// created after the enrolment started.
    /// </summary>
    public static async Task<StudentCourseFee?> FindEnrolmentFee(this HouseofTutorContext db,
        int studentId, int tutorId, int courseId, int? requestGroupId, CancellationToken ct = default)
    {
        var fees = db.StudentCourseFees.Where(f =>
            f.StudentId == studentId && f.TutorId == tutorId && f.CourseId == courseId
            && f.StudyGroupId == null); // a study group fee is not the fee of an enrolment

        if (requestGroupId == null)
            return await fees.Where(f => f.RequestGroupId == null)
                .OrderByDescending(f => f.FeeId).FirstOrDefaultAsync(ct);

        var fee = await fees.FirstOrDefaultAsync(f => f.RequestGroupId == requestGroupId, ct);
        if (fee != null) return fee;
        if (await db.IsTopicStudyGroup(requestGroupId)) return null;

        var started = await db.RequestGroups.Where(g => g.RequestGroupId == requestGroupId)
            .Select(g => g.CreatedDate).FirstOrDefaultAsync(ct);
        return await fees
            .Where(f => f.RequestGroupId == null
                        && (f.CreatedDate == null || started == null || f.CreatedDate >= started))
            .OrderByDescending(f => f.FeeId).FirstOrDefaultAsync(ct);
    }

    /// <summary>Late fees of approved cancellations for the given classes.</summary>
    public static async Task<decimal> LateCancellationFees(this HouseofTutorContext db,
        IEnumerable<int> classRequestIds, CancellationToken ct = default)
    {
        var ids = classRequestIds.Distinct().ToList();
        return await db.Set<ClassCancellationRequest>()
            .Where(c => ids.Contains(c.RequestId) && c.Status == "Approved" && c.IsLate)
            .SumAsync(c => (decimal?)c.CancellationFee, ct) ?? 0m;
    }

    /// <summary>
    /// Ids of classes that were replaced by another class. A rejected, cancelled or expired
    /// reschedule does not replace anything: the original class is held and billed.
    /// </summary>
    public static HashSet<int> ReplacedClassIds(IEnumerable<Request> classes)
    {
        var all = classes as IReadOnlyCollection<Request> ?? classes.ToList();
        var open = OpenMoveIds(all);
        return all.Where(c => c.ParentRequestId != null && !open.Contains(c.RequestId)
                              && c.Status is not ("Rejected" or "Cancelled" or "Expired"))
            .Select(c => c.ParentRequestId!.Value).ToHashSet();
    }

    /// <summary>Unanswered leave moves: the original class still counts, the proposed one does not yet.</summary>
    public static HashSet<int> OpenMoveIds(IReadOnlyCollection<Request> classes)
    {
        var byId = classes.GroupBy(c => c.RequestId).ToDictionary(g => g.Key, g => g.First());
        return classes.Where(c => c.ParentRequestId is int parent && byId.TryGetValue(parent, out var original)
                                  && TutorLeaves.IsOpenMove(c, original))
            .Select(c => c.RequestId).ToHashSet();
    }

    /// <summary>
    /// Student + tutor + course combinations whose latest enrolment has been finalized, with
    /// the completion date. Tutor_Course.is_completed cannot be used for this: it is one row
    /// shared by every student of the tutor.
    /// </summary>
    public static async Task<Dictionary<(int StudentId, int TutorId, int CourseId), DateTime?>>
        CompletedEnrolments(this HouseofTutorContext db, int? tutorId = null, int? studentId = null)
    {
        var enrolments = await db.CourseClasses().AsNoTracking()
            .Where(r => r.StudentId != null && r.TutorId != null && r.CourseId != null
                        && (r.Status == "Accepted" || r.Status == "Complete")
                        && (tutorId == null || r.TutorId == tutorId)
                        && (studentId == null || r.StudentId == studentId))
            .GroupBy(r => new { r.StudentId, r.TutorId, r.CourseId })
            .Select(g => new { g.Key, GroupId = g.Max(r => r.RequestGroupId) })
            .ToListAsync();

        var fees = await db.StudentCourseFees.AsNoTracking()
            .Where(f => f.FinalizedAt != null && f.StudyGroupId == null
                        && (tutorId == null || f.TutorId == tutorId)
                        && (studentId == null || f.StudentId == studentId))
            .ToListAsync();

        var groupIds = enrolments.Where(e => e.GroupId != null).Select(e => e.GroupId!.Value).Distinct().ToList();
        var groups = await db.RequestGroups.AsNoTracking()
            .Where(g => groupIds.Contains(g.RequestGroupId))
            .ToDictionaryAsync(g => g.RequestGroupId);

        var result = new Dictionary<(int, int, int), DateTime?>();
        foreach (var e in enrolments)
        {
            var group = e.GroupId is int id ? groups.GetValueOrDefault(id) : null;
            if (group?.Status == "Left") continue;

            var key = (e.Key.StudentId!.Value, e.Key.TutorId!.Value, e.Key.CourseId!.Value);
            var fee = fees.FirstOrDefault(f =>
                (f.StudentId, f.TutorId, f.CourseId) == key
                && (f.RequestGroupId == e.GroupId
                    || (f.RequestGroupId == null
                        && (f.CreatedDate == null || group?.CreatedDate == null
                            || f.CreatedDate >= group.CreatedDate))));
            if (fee != null) result[key] = fee.FinalizedAt;
        }
        return result;
    }
}
