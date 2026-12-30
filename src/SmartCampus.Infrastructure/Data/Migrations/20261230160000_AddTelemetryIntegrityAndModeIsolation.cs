using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartCampus.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTelemetryIntegrityAndModeIsolation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MetricHourlyRollups_DeviceId_MetricKey_HourBucketUtc",
                table: "MetricHourlyRollups");

            migrationBuilder.AddColumn<int>(
                name: "EnvironmentKind",
                table: "MetricSamples",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Quality",
                table: "MetricSamples",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<Guid>(
                name: "SessionId",
                table: "MetricSamples",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SourceKind",
                table: "MetricSamples",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "EnvironmentKind",
                table: "MetricHourlyRollups",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveCollectorErrors",
                table: "Devices",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastAttemptUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastCollectorErrorUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastPingAttemptUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastPingSuccessUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastPingValidUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastSnmpAttemptUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastSnmpSuccessUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastSnmpValidUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastSuccessUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastValidMeasurementUtc",
                table: "Devices",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "EnvironmentKind",
                table: "Alerts",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "SessionId",
                table: "Alerts",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_MetricSamples_DeviceId_EnvironmentKind_MetricKey_TimestampUtc",
                table: "MetricSamples",
                columns: new[] { "DeviceId", "EnvironmentKind", "MetricKey", "TimestampUtc" },
                descending: new[] { false, false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_MetricSamples_EnvironmentKind_MetricKey_TimestampUtc",
                table: "MetricSamples",
                columns: new[] { "EnvironmentKind", "MetricKey", "TimestampUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_MetricHourlyRollups_DeviceId_EnvironmentKind_MetricKey_HourBucketUtc",
                table: "MetricHourlyRollups",
                columns: new[] { "DeviceId", "EnvironmentKind", "MetricKey", "HourBucketUtc" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Alerts_EnvironmentKind_State",
                table: "Alerts",
                columns: new[] { "EnvironmentKind", "State" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MetricSamples_DeviceId_EnvironmentKind_MetricKey_TimestampUtc",
                table: "MetricSamples");

            migrationBuilder.DropIndex(
                name: "IX_MetricSamples_EnvironmentKind_MetricKey_TimestampUtc",
                table: "MetricSamples");

            migrationBuilder.DropIndex(
                name: "IX_MetricHourlyRollups_DeviceId_EnvironmentKind_MetricKey_HourBucketUtc",
                table: "MetricHourlyRollups");

            migrationBuilder.DropIndex(
                name: "IX_Alerts_EnvironmentKind_State",
                table: "Alerts");

            migrationBuilder.DropColumn(name: "EnvironmentKind", table: "MetricSamples");
            migrationBuilder.DropColumn(name: "Quality", table: "MetricSamples");
            migrationBuilder.DropColumn(name: "SessionId", table: "MetricSamples");
            migrationBuilder.DropColumn(name: "SourceKind", table: "MetricSamples");
            migrationBuilder.DropColumn(name: "EnvironmentKind", table: "MetricHourlyRollups");
            migrationBuilder.DropColumn(name: "ConsecutiveCollectorErrors", table: "Devices");
            migrationBuilder.DropColumn(name: "LastAttemptUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "LastCollectorErrorUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "LastPingAttemptUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "LastPingSuccessUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "LastPingValidUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "LastSnmpAttemptUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "LastSnmpSuccessUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "LastSnmpValidUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "LastSuccessUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "LastValidMeasurementUtc", table: "Devices");
            migrationBuilder.DropColumn(name: "EnvironmentKind", table: "Alerts");
            migrationBuilder.DropColumn(name: "SessionId", table: "Alerts");

            migrationBuilder.CreateIndex(
                name: "IX_MetricHourlyRollups_DeviceId_MetricKey_HourBucketUtc",
                table: "MetricHourlyRollups",
                columns: new[] { "DeviceId", "MetricKey", "HourBucketUtc" },
                unique: true);
        }
    }
}
