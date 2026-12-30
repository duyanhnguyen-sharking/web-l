using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartCampus.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEnterpriseMonitoringPhases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RecoveryCodesHashJson",
                table: "AspNetUsers",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TotpSecretEncrypted",
                table: "AspNetUsers",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VlanSegmentId",
                table: "Devices",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AssignedShiftId",
                table: "IncidentTickets",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AssignedStaffEmail",
                table: "IncidentTickets",
                type: "nvarchar(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AssignedUtc",
                table: "IncidentTickets",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OnCallShifts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    StaffName = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: false),
                    StaffEmail = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: false),
                    PhoneOrTelegram = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    RoleTitle = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    ShiftType = table.Column<int>(type: "int", nullable: false),
                    DaysOfWeek = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    StartTime = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    EndTime = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    AssignedArea = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    Notes = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OnCallShifts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ServiceCheckTargets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    CheckType = table.Column<int>(type: "int", nullable: false),
                    TargetHostOrUrl = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Category = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ExpectedStatusCode = table.Column<int>(type: "int", nullable: false),
                    ExpectedKeyword = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    ExpectedDnsIp = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    TimeoutMs = table.Column<int>(type: "int", nullable: false),
                    IntervalSeconds = table.Column<int>(type: "int", nullable: false),
                    IsEnabled = table.Column<bool>(type: "bit", nullable: false),
                    LastStatus = table.Column<int>(type: "int", nullable: false),
                    LastLatencyMs = table.Column<double>(type: "float", nullable: true),
                    LastStatusCode = table.Column<int>(type: "int", nullable: true),
                    LastResolvedIp = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    LastErrorMessage = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    LastCheckedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastSuccessUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ConsecutiveFailures = table.Column<int>(type: "int", nullable: false),
                    Uptime24hPercent = table.Column<double>(type: "float", nullable: true),
                    SslDaysRemaining = table.Column<int>(type: "int", nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServiceCheckTargets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "VlanSegments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    VlanId = table.Column<int>(type: "int", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: false),
                    SubnetCidr = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    GatewayIp = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Department = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    LocationId = table.Column<int>(type: "int", nullable: true),
                    BandwidthCapMbps = table.Column<int>(type: "int", nullable: true),
                    IsIsolated = table.Column<bool>(type: "bit", nullable: false),
                    Purpose = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Notes = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VlanSegments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VlanSegments_Locations_LocationId",
                        column: x => x.LocationId,
                        principalTable: "Locations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "ServiceCheckResults",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TargetId = table.Column<int>(type: "int", nullable: false),
                    EnvironmentKind = table.Column<int>(type: "int", nullable: false),
                    TimestampUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Success = table.Column<bool>(type: "bit", nullable: false),
                    LatencyMs = table.Column<double>(type: "float", nullable: false),
                    StatusCode = table.Column<int>(type: "int", nullable: true),
                    ResolvedIp = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ErrorMessage = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServiceCheckResults", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ServiceCheckResults_ServiceCheckTargets_TargetId",
                        column: x => x.TargetId,
                        principalTable: "ServiceCheckTargets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Devices_VlanSegmentId",
                table: "Devices",
                column: "VlanSegmentId");

            migrationBuilder.CreateIndex(
                name: "IX_IncidentTickets_AssignedShiftId",
                table: "IncidentTickets",
                column: "AssignedShiftId");

            migrationBuilder.CreateIndex(
                name: "IX_OnCallShifts_IsActive_ShiftType",
                table: "OnCallShifts",
                columns: new[] { "IsActive", "ShiftType" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceCheckResults_TargetId_EnvironmentKind_TimestampUtc",
                table: "ServiceCheckResults",
                columns: new[] { "TargetId", "EnvironmentKind", "TimestampUtc" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceCheckTargets_IsEnabled_CheckType",
                table: "ServiceCheckTargets",
                columns: new[] { "IsEnabled", "CheckType" });

            migrationBuilder.CreateIndex(
                name: "IX_VlanSegments_LocationId",
                table: "VlanSegments",
                column: "LocationId");

            migrationBuilder.CreateIndex(
                name: "IX_VlanSegments_VlanId",
                table: "VlanSegments",
                column: "VlanId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Devices_VlanSegments_VlanSegmentId",
                table: "Devices",
                column: "VlanSegmentId",
                principalTable: "VlanSegments",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_IncidentTickets_OnCallShifts_AssignedShiftId",
                table: "IncidentTickets",
                column: "AssignedShiftId",
                principalTable: "OnCallShifts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(name: "FK_Devices_VlanSegments_VlanSegmentId", table: "Devices");
            migrationBuilder.DropForeignKey(name: "FK_IncidentTickets_OnCallShifts_AssignedShiftId", table: "IncidentTickets");
            migrationBuilder.DropTable(name: "OnCallShifts");
            migrationBuilder.DropTable(name: "ServiceCheckResults");
            migrationBuilder.DropTable(name: "VlanSegments");
            migrationBuilder.DropTable(name: "ServiceCheckTargets");
            migrationBuilder.DropIndex(name: "IX_Devices_VlanSegmentId", table: "Devices");
            migrationBuilder.DropIndex(name: "IX_IncidentTickets_AssignedShiftId", table: "IncidentTickets");
            migrationBuilder.DropColumn(name: "RecoveryCodesHashJson", table: "AspNetUsers");
            migrationBuilder.DropColumn(name: "TotpSecretEncrypted", table: "AspNetUsers");
            migrationBuilder.DropColumn(name: "VlanSegmentId", table: "Devices");
            migrationBuilder.DropColumn(name: "AssignedShiftId", table: "IncidentTickets");
            migrationBuilder.DropColumn(name: "AssignedStaffEmail", table: "IncidentTickets");
            migrationBuilder.DropColumn(name: "AssignedUtc", table: "IncidentTickets");
        }
    }
}
