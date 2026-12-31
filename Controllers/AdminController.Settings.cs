using System.Data;
using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Controllers
{
    public partial class AdminController
    {
        [HttpGet("settings")]
        public async Task<IActionResult> Settings(CancellationToken ct) =>
            Ok(await db.AppSettings.AsNoTracking().SingleAsync(ct));

        /// <summary>
        /// Saves the settings. Every LT room takes the tutors-per-room number, and every study group
        /// that is not over takes the group size. Nobody is removed from a group or a room.
        /// </summary>
        [HttpPut("settings")]
        public async Task<IActionResult> SaveSettings([FromBody] AppSetting dto, CancellationToken ct)
        {
            if (SettingsError(dto) is string error) return BadRequest(new { message = error });

            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var row = await db.AppSettings.SingleAsync(ct);
            dto.SettingId = row.SettingId;
            db.Entry(row).CurrentValues.SetValues(dto);

            foreach (var room in await db.LtRooms.ToListAsync(ct)) room.Capacity = dto.TutorsPerLtRoom;

            var groups = await db.StudyGroups.Where(g => g.Status != "Completed" && g.Status != "Cancelled").ToListAsync(ct);
            var ids = groups.Select(g => g.StudyGroupId).ToList();
            var members = await db.StudyGroupMembers
                .Where(m => ids.Contains(m.StudyGroupId) && m.Status == "Active")
                .GroupBy(m => m.StudyGroupId)
                .ToDictionaryAsync(g => g.Key, g => g.Count(), ct);
            foreach (var group in groups)
            {
                group.MaxStudents = dto.StudentsPerGroup;
                if (group.Status is "Open" or "Full")
                    group.Status = members.GetValueOrDefault(group.StudyGroupId) >= dto.StudentsPerGroup ? "Full" : "Open";
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            Limits.Use(dto);
            return Ok(new { message = "Settings saved.", settings = dto });
        }

        private static string? SettingsError(AppSetting s)
        {
            if (s.TutorsPerLtRoom is < 1 or > 50) return "Tutors per LT room must be from 1 to 50.";
            if (s.StudentsPerGroup is < 2 or > 100) return "Students per group must be from 2 to 100.";
            if (s.AttendanceAutoAcceptDays is < 1 or > 30) return "Attendance auto-accept days must be from 1 to 30.";
            if (s.MaxRadiusKm is < 1 or > 500) return "Maximum radius must be from 1 to 500 KM.";
            if (s.ExtendedFeeMultiplier is < 1 or > 10) return "Extended radius fee multiplier must be from 1 to 10.";
            if (s.QuizPassPercentage is < 1 or > 100) return "Quiz pass percentage must be from 1 to 100.";
            if (s.ReminderLeadMinutes is < 5 or > 120) return "Class reminder time must be from 5 to 120 minutes.";
            if (s.TutorReplyMinutes is < 1 or > 1440) return "Tutor reply time must be from 1 to 1440 minutes.";
            if (s.FeedbackEditDays is < 1 or > 60) return "Class feedback edit days must be from 1 to 60.";
            if (s.ResetRequestsPerDay is < 1 or > 20) return "Password reset requests per day must be from 1 to 20.";
            if (s.ResetApprovedHours is < 1 or > 168) return "Hours to use an approved reset must be from 1 to 168.";
            return null;
        }
    }
}
