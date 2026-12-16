using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HouseofTutorAPI.Migrations
{
    [DbContext(typeof(HouseofTutorContext))]
    [Migration("20261214000200_AddComplaintManagement")]
    public partial class AddComplaintManagement : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Complaint",
                columns: table => new
                {
                    complaint_id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    complainant_user_id = table.Column<int>(type: "int", nullable: false),
                    accused_user_id = table.Column<int>(type: "int", nullable: false),
                    related_request_id = table.Column<int>(type: "int", nullable: true),
                    complaint_reason = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false),
                    other_reason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    complaint_description = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    status = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false, defaultValue: "Pending"),
                    admin_response = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    reviewed_by_user_id = table.Column<int>(type: "int", nullable: true),
                    created_at = table.Column<DateTime>(type: "datetime2(0)", nullable: false, defaultValueSql: "(sysutcdatetime())"),
                    updated_at = table.Column<DateTime>(type: "datetime2(0)", nullable: false, defaultValueSql: "(sysutcdatetime())"),
                    resolved_at = table.Column<DateTime>(type: "datetime2(0)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Complaint", x => x.complaint_id);
                    table.CheckConstraint("CK_Complaint_Status", "[status] IN ('Pending','UnderReview','Resolved','Rejected')");
                    table.CheckConstraint("CK_Complaint_NoSelfComplaint", "[complainant_user_id] <> [accused_user_id]");
                    table.CheckConstraint("CK_Complaint_Reason", "[complaint_reason] IN ('Misbehavior / Misconduct','Unprofessional Behavior','Payment Issues','Attendance Issues','Harassment / Inappropriate Behavior','Violation of Terms and Conditions','Communication Issues','Other')");
                    table.CheckConstraint("CK_Complaint_OtherReason", "([complaint_reason] <> 'Other' AND [other_reason] IS NULL) OR ([complaint_reason] = 'Other' AND [other_reason] IS NOT NULL AND LEN(LTRIM(RTRIM([other_reason]))) > 0)");
                    table.ForeignKey("FK_Complaint_Complainant", x => x.complainant_user_id, "Users", "user_id", onDelete: ReferentialAction.NoAction);
                    table.ForeignKey("FK_Complaint_Accused", x => x.accused_user_id, "Users", "user_id", onDelete: ReferentialAction.NoAction);
                    table.ForeignKey("FK_Complaint_Reviewer", x => x.reviewed_by_user_id, "Users", "user_id", onDelete: ReferentialAction.NoAction);
                    table.ForeignKey("FK_Complaint_Request", x => x.related_request_id, "Request", "request_id", onDelete: ReferentialAction.NoAction);
                });

            migrationBuilder.CreateTable(
                name: "Complaint_Status_History",
                columns: table => new
                {
                    complaint_status_history_id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    complaint_id = table.Column<int>(type: "int", nullable: false),
                    previous_status = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: true),
                    new_status = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false),
                    admin_response = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    changed_by_user_id = table.Column<int>(type: "int", nullable: false),
                    changed_by_role = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false),
                    created_at = table.Column<DateTime>(type: "datetime2(0)", nullable: false, defaultValueSql: "(sysutcdatetime())")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Complaint_Status_History", x => x.complaint_status_history_id);
                    table.CheckConstraint("CK_ComplaintHistory_NewStatus", "[new_status] IN ('Pending','UnderReview','Resolved','Rejected')");
                    table.CheckConstraint("CK_ComplaintHistory_PreviousStatus", "[previous_status] IS NULL OR [previous_status] IN ('Pending','UnderReview','Resolved','Rejected')");
                    table.CheckConstraint("CK_ComplaintHistory_ActorRole", "[changed_by_role] IN ('Student','Tutor','Admin')");
                    table.ForeignKey("FK_ComplaintHistory_Complaint", x => x.complaint_id, "Complaint", "complaint_id", onDelete: ReferentialAction.NoAction);
                    table.ForeignKey("FK_ComplaintHistory_User", x => x.changed_by_user_id, "Users", "user_id", onDelete: ReferentialAction.NoAction);
                });

            migrationBuilder.CreateIndex("IX_Complaint_Complainant_CreatedAt", "Complaint", new[] { "complainant_user_id", "created_at" });
            migrationBuilder.CreateIndex("IX_Complaint_Status_CreatedAt", "Complaint", new[] { "status", "created_at" });
            migrationBuilder.CreateIndex("IX_Complaint_Accused_CreatedAt", "Complaint", new[] { "accused_user_id", "created_at" });
            migrationBuilder.CreateIndex("IX_Complaint_RelatedRequestId", "Complaint", "related_request_id");
            migrationBuilder.CreateIndex("IX_Complaint_DuplicateCheck", "Complaint", new[] { "complainant_user_id", "accused_user_id", "related_request_id", "created_at" });
            migrationBuilder.CreateIndex("IX_Complaint_Status_History_Complaint_CreatedAt", "Complaint_Status_History", new[] { "complaint_id", "created_at" });
            migrationBuilder.CreateIndex("IX_Complaint_Status_History_changed_by_user_id", "Complaint_Status_History", "changed_by_user_id");
            migrationBuilder.CreateIndex("IX_Complaint_reviewed_by_user_id", "Complaint", "reviewed_by_user_id");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "Complaint_Status_History");
            migrationBuilder.DropTable(name: "Complaint");
        }
    }
}
