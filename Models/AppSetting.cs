using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    /// <summary>The one row of numbers the Admin can change. Script: AdminSettings.sql.</summary>
    [Table("App_Setting")]
    public class AppSetting
    {
        [System.ComponentModel.DataAnnotations.Key, Column("setting_id"), DatabaseGenerated(DatabaseGeneratedOption.None)]
        public int SettingId { get; set; } = 1;

        [Column("tutors_per_lt_room")] public int TutorsPerLtRoom { get; set; } = 3;
        [Column("students_per_group")] public int StudentsPerGroup { get; set; } = 10;
        [Column("attendance_auto_accept_days")] public int AttendanceAutoAcceptDays { get; set; } = 3;
        [Column("max_radius_km", TypeName = "decimal(6,2)")] public decimal MaxRadiusKm { get; set; } = 50;
        [Column("extended_fee_multiplier", TypeName = "decimal(4,2)")] public decimal ExtendedFeeMultiplier { get; set; } = 2;
        [Column("quiz_pass_percentage", TypeName = "decimal(5,2)")] public decimal QuizPassPercentage { get; set; } = 50;
        [Column("reminder_lead_minutes")] public int ReminderLeadMinutes { get; set; } = 15;

        // Script: AdminSettingsMore.sql.
        [Column("tutor_reply_minutes")] public int TutorReplyMinutes { get; set; } = 2;
        [Column("feedback_edit_days")] public int FeedbackEditDays { get; set; } = 7;
        [Column("reset_requests_per_day")] public int ResetRequestsPerDay { get; set; } = 3;
        [Column("reset_approved_hours")] public int ResetApprovedHours { get; set; } = 24;

        // Script: AppDateSwitch.sql. Lets users change the date inside the app, on their own phone.
        [Column("date_change_allowed")] public bool DateChangeAllowed { get; set; }
    }

    public partial class HouseofTutorContext
    {
        public DbSet<AppSetting> AppSettings { get; set; } = null!;
    }
}
