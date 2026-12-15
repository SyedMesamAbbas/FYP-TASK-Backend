using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HouseofTutorAPI.Migrations
{
    [DbContext(typeof(HouseofTutorContext))]
    [Migration("20261214000100_AddCourseLeaveSettlement")]
    public partial class AddCourseLeaveSettlement : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Course_Leave_Settlement",
                columns: table => new
                {
                    settlement_id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    request_group_id = table.Column<int>(type: "int", nullable: false),
                    fee_id = table.Column<int>(type: "int", nullable: false),
                    student_id = table.Column<int>(type: "int", nullable: false),
                    tutor_id = table.Column<int>(type: "int", nullable: false),
                    course_id = table.Column<int>(type: "int", nullable: false),
                    initiated_by_user_id = table.Column<int>(type: "int", nullable: false),
                    initiated_by_role = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false),
                    completed_class_count = table.Column<int>(type: "int", nullable: false),
                    completed_hours = table.Column<decimal>(type: "decimal(10,2)", precision: 10, scale: 2, nullable: false),
                    hourly_rate = table.Column<decimal>(type: "decimal(10,2)", precision: 10, scale: 2, nullable: false),
                    payable_amount = table.Column<decimal>(type: "decimal(10,2)", precision: 10, scale: 2, nullable: false),
                    created_date = table.Column<DateTime>(type: "datetime2(0)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Course_Leave_Settlement", x => x.settlement_id);
                    table.ForeignKey(
                        name: "FK_CourseLeave_Fee",
                        column: x => x.fee_id,
                        principalTable: "Student_Course_Fee",
                        principalColumn: "fee_id");
                    table.ForeignKey(
                        name: "FK_CourseLeave_RequestGroup",
                        column: x => x.request_group_id,
                        principalTable: "Request_Group",
                        principalColumn: "request_group_id");
                    table.ForeignKey(
                        name: "FK_CourseLeave_Course",
                        column: x => x.course_id,
                        principalTable: "Course",
                        principalColumn: "course_id");
                    table.ForeignKey(
                        name: "FK_CourseLeave_Student",
                        column: x => x.student_id,
                        principalTable: "Student",
                        principalColumn: "student_id");
                    table.ForeignKey(
                        name: "FK_CourseLeave_Tutor",
                        column: x => x.tutor_id,
                        principalTable: "Tutor",
                        principalColumn: "tutor_id");
                    table.ForeignKey(
                        name: "FK_CourseLeave_User",
                        column: x => x.initiated_by_user_id,
                        principalTable: "Users",
                        principalColumn: "user_id");
                });

            migrationBuilder.CreateIndex(
                name: "UX_CourseLeave_RequestGroup",
                table: "Course_Leave_Settlement",
                column: "request_group_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Course_Leave_Settlement_course_id",
                table: "Course_Leave_Settlement",
                column: "course_id");

            migrationBuilder.CreateIndex(
                name: "IX_Course_Leave_Settlement_fee_id",
                table: "Course_Leave_Settlement",
                column: "fee_id");

            migrationBuilder.CreateIndex(
                name: "IX_Course_Leave_Settlement_initiated_by_user_id",
                table: "Course_Leave_Settlement",
                column: "initiated_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_Course_Leave_Settlement_student_id",
                table: "Course_Leave_Settlement",
                column: "student_id");

            migrationBuilder.CreateIndex(
                name: "IX_Course_Leave_Settlement_tutor_id",
                table: "Course_Leave_Settlement",
                column: "tutor_id");

            migrationBuilder.Sql("""
                ALTER TABLE dbo.Course_Leave_Settlement
                    ADD CONSTRAINT CK_CourseLeave_Role
                    CHECK (initiated_by_role IN ('Student', 'Tutor'));
                ALTER TABLE dbo.Course_Leave_Settlement
                    ADD CONSTRAINT CK_CourseLeave_NonNegative
                    CHECK (completed_class_count >= 0 AND completed_hours >= 0
                        AND hourly_rate >= 0 AND payable_amount >= 0);

                DECLARE @dropStatusChecks NVARCHAR(MAX) = N'';
                SELECT @dropStatusChecks = @dropStatusChecks
                    + N'ALTER TABLE dbo.Request_Course_Plan DROP CONSTRAINT '
                    + QUOTENAME(cc.name) + N';'
                FROM sys.check_constraints AS cc
                WHERE cc.parent_object_id = OBJECT_ID(N'dbo.Request_Course_Plan')
                  AND cc.definition LIKE N'%Pending%'
                  AND cc.definition LIKE N'%Completed%';
                IF LEN(@dropStatusChecks) > 0
                    EXEC sys.sp_executesql @dropStatusChecks;

                ALTER TABLE dbo.Request_Course_Plan
                    ADD CONSTRAINT CK_Request_Course_Plan_Status
                    CHECK ([status] IN ('Pending', 'Approved', 'Rejected', 'Active', 'Completed', 'Left'));
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Retain the expanded status check: existing rows may already have
            // Status='Left', and silently rewriting their lifecycle state would
            // corrupt the audit trail. The settlement table itself is removed.
            migrationBuilder.DropTable(name: "Course_Leave_Settlement");
        }
    }
}
