using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartCampus.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddNetworkAccessControl : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BlockedDevices",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    IpAddress = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MacAddress = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    Hostname = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    PendingDiscoveryId = table.Column<int>(type: "int", nullable: true),
                    SwitchDeviceId = table.Column<int>(type: "int", nullable: true),
                    SwitchPort = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    SwitchIfIndex = table.Column<int>(type: "int", nullable: true),
                    ExternalRuleId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    EnforcementMode = table.Column<int>(type: "int", nullable: false),
                    EnforcementStatus = table.Column<int>(type: "int", nullable: false),
                    EnforcementMessage = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    BlockedBy = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: false),
                    BlockedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ReleasedBy = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: true),
                    ReleasedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    AttemptCount = table.Column<int>(type: "int", nullable: false),
                    LastAttemptUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BlockedDevices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BlockedDevices_Devices_SwitchDeviceId",
                        column: x => x.SwitchDeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_BlockedDevices_PendingDiscoveries_PendingDiscoveryId",
                        column: x => x.PendingDiscoveryId,
                        principalTable: "PendingDiscoveries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BlockedDevices_IpAddress_IsActive",
                table: "BlockedDevices",
                columns: new[] { "IpAddress", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_BlockedDevices_IsActive_BlockedUtc",
                table: "BlockedDevices",
                columns: new[] { "IsActive", "BlockedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_BlockedDevices_MacAddress_IsActive",
                table: "BlockedDevices",
                columns: new[] { "MacAddress", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_BlockedDevices_PendingDiscoveryId",
                table: "BlockedDevices",
                column: "PendingDiscoveryId");

            migrationBuilder.CreateIndex(
                name: "IX_BlockedDevices_SwitchDeviceId",
                table: "BlockedDevices",
                column: "SwitchDeviceId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BlockedDevices");
        }
    }
}
