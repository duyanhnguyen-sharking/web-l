using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Core.Security;

namespace SmartCampus.Infrastructure.Data;

public static class DbSeeder
{
    public const string DevAgentKeyForAppServer = "scm_dev_server_01_local_testing_key";

    public static async Task SeedAsync(
        AppDbContext db,
        UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole> roleManager,
        IApiKeyHasher apiKeyHasher,
        ISecretProtector secretProtector,
        CancellationToken ct = default)
    {
        // 1. Roles
        foreach (var roleName in AppRoles.All)
        {
            if (!await roleManager.RoleExistsAsync(roleName))
            {
                await roleManager.CreateAsync(new IdentityRole(roleName));
            }
        }

        // 2. Default users (3 RBAC roles)
        await EnsureUserAsync(userManager, "admin@campus.local", "Admin@123", "Nguyễn Văn Quản Trị", "Trung tâm CNTT", AppRoles.Admin);
        await EnsureUserAsync(userManager, "qtm@campus.local", "Qtm@123", "Trần Minh Mạng", "Tổ Hạ tầng mạng", AppRoles.QTM);
        await EnsureUserAsync(userManager, "lanhdao@campus.local", "LanhDao@123", "PGS.TS Lê Hoàng Lãnh Đạo", "Ban Giám hiệu", AppRoles.LanhDao);

        // 3. System settings
        await EnsureSettingAsync(db, SettingKeys.LabSimulationMode, "true", false, "Bật chế độ mô phỏng Lab/Simulation Mode để kiểm thử không cần rút cáp thật", ct);
        await EnsureSettingAsync(db, SettingKeys.AllowedSubnets, "10.10.1.0/24,10.10.2.0/24", false, "Danh sách dải Subnet được phép quét khám phá thiết bị", ct);
        await EnsureSettingAsync(db, SettingKeys.RawRetentionDays, "30", false, "Số ngày giữ dữ liệu metric chi tiết (raw)", ct);
        await EnsureSettingAsync(db, SettingKeys.HourlyRetentionDays, "365", false, "Số ngày giữ dữ liệu metric tổng hợp theo giờ", ct);
        await EnsureSettingAsync(db, SettingKeys.OrganizationName, "HỌC VIỆN KỸ THUẬT VÀ CÔNG NGHỆ AN NINH", false, "Tên cơ quan/nhà trường in trên báo cáo", ct);
        await EnsureSettingAsync(db, SettingKeys.DepartmentName, "TRUNG TÂM HẠ TẦNG MẠNG & CNTT", false, "Đơn vị quản lý in trên báo cáo", ct);

        if (!await db.SystemSettings.AnyAsync(x => x.Key == SettingKeys.SmtpConfig, ct))
        {
            var defaultSmtp = new SmtpConfig
            {
                IsEnabled = false,
                Host = "smtp.gmail.com",
                Port = 587,
                UseStartTls = true,
                Username = "noc-alert@campus.local",
                Password = string.Empty,
                FromAddress = "noc-alert@campus.local",
                FromName = "Smart Campus NOC",
                AlertRecipients = "qtm@campus.local",
                WebBaseUrl = "http://localhost:5080",
                CooldownMinutes = 30
            };
            var json = JsonSerializer.Serialize(defaultSmtp);
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.SmtpConfig,
                Value = secretProtector.Protect(json),
                IsEncrypted = true,
                Description = "Cấu hình máy chủ SMTP gửi email cảnh báo (đã mã hóa)",
                UpdatedBy = "system",
                UpdatedUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }

        // 4. Locations tree (Idempotent)
        if (!await db.Locations.AnyAsync(ct))
        {
            var school = new Location { Code = "TRG-01", Name = "Cơ sở chính Nhà trường", Type = LocationType.School, SortOrder = 1 };
            db.Locations.Add(school);
            await db.SaveChangesAsync(ct);

            var bldgA = new Location { ParentId = school.Id, Code = "TOA-A", Name = "Tòa nhà A (Khu thực hành & CNTT)", Type = LocationType.Building, SortOrder = 1 };
            db.Locations.Add(bldgA);
            await db.SaveChangesAsync(ct);

            var floor1 = new Location { ParentId = bldgA.Id, Code = "A-T1", Name = "Tầng 1 - Tòa A", Type = LocationType.Floor, SortOrder = 1 };
            var floor2 = new Location { ParentId = bldgA.Id, Code = "A-T2", Name = "Tầng 2 - Tòa A", Type = LocationType.Floor, SortOrder = 2 };
            db.Locations.AddRange(floor1, floor2);
            await db.SaveChangesAsync(ct);

            var roomServer = new Location { ParentId = floor1.Id, Code = "A101-SRV", Name = "Phòng Server A101", Type = LocationType.Room, SortOrder = 1 };
            var hall1 = new Location { ParentId = floor1.Id, Code = "A1-HL", Name = "Sảnh & Hành lang Tầng 1", Type = LocationType.Room, SortOrder = 2 };
            var roomLab201 = new Location { ParentId = floor2.Id, Code = "A201-LAB", Name = "Phòng Máy thực hành A201", Type = LocationType.Room, SortOrder = 1 };
            var hall2 = new Location { ParentId = floor2.Id, Code = "A2-HL", Name = "Hành lang Tầng 2", Type = LocationType.Room, SortOrder = 2 };
            db.Locations.AddRange(roomServer, hall1, roomLab201, hall2);
            await db.SaveChangesAsync(ct);

            // 5. Monitoring Templates & Trigger Rules
            var tplNetwork = new MonitoringTemplate
            {
                Name = "Thiết bị mạng lõi (Router/Firewall/Switch)",
                Description = "Giám sát ICMP Ping + SNMP v2c/v3 cho thiết bị phát mạng chính",
                TargetDeviceType = DeviceType.Switch,
                PollingIntervalSeconds = 20,
                IsDefault = true,
                TriggerRules =
                [
                    new TriggerRule { Name = "Mất kết nối ICMP (Unreachable)", MetricKey = MetricKeys.PingLossPercent, Operator = ComparisonOperator.GreaterThanOrEqual, WarningThreshold = 50, CriticalThreshold = 100, ConsecutiveBreaches = 3, RecoveryCount = 2, CooldownMinutes = 30, Unit = "%" },
                    new TriggerRule { Name = "Độ trễ Ping cao", MetricKey = MetricKeys.PingRttMs, Operator = ComparisonOperator.GreaterThanOrEqual, WarningThreshold = 50, CriticalThreshold = 150, ConsecutiveBreaches = 3, RecoveryCount = 2, CooldownMinutes = 30, Unit = "ms" },
                    new TriggerRule { Name = "Băng thông đường truyền cao", MetricKey = MetricKeys.LinkInMbps, Operator = ComparisonOperator.GreaterThanOrEqual, WarningThreshold = 750, CriticalThreshold = 900, ConsecutiveBreaches = 3, RecoveryCount = 2, CooldownMinutes = 30, Unit = "Mbps" }
                ]
            };

            var tplAp = new MonitoringTemplate
            {
                Name = "Điểm phát Wi-Fi (Access Point)",
                Description = "Giám sát kết nối và độ trễ các điểm phát Wi-Fi nội bộ",
                TargetDeviceType = DeviceType.AccessPoint,
                PollingIntervalSeconds = 20,
                IsDefault = false,
                TriggerRules =
                [
                    new TriggerRule { Name = "Mất kết nối Access Point", MetricKey = MetricKeys.PingLossPercent, Operator = ComparisonOperator.GreaterThanOrEqual, WarningThreshold = 50, CriticalThreshold = 100, ConsecutiveBreaches = 3, RecoveryCount = 2, CooldownMinutes = 30, Unit = "%" },
                    new TriggerRule { Name = "Độ trễ Wi-Fi AP cao", MetricKey = MetricKeys.PingRttMs, Operator = ComparisonOperator.GreaterThanOrEqual, WarningThreshold = 60, CriticalThreshold = 180, ConsecutiveBreaches = 3, RecoveryCount = 2, CooldownMinutes = 30, Unit = "ms" }
                ]
            };

            var tplServer = new MonitoringTemplate
            {
                Name = "Máy chủ & Máy trạm (Agent + ICMP)",
                Description = "Giám sát Ping kết hợp SmartCampus.Agent (CPU, RAM, Ổ đĩa, NIC, Service)",
                TargetDeviceType = DeviceType.Server,
                PollingIntervalSeconds = 20,
                IsDefault = false,
                TriggerRules =
                [
                    new TriggerRule { Name = "Mất kết nối máy chủ/PC", MetricKey = MetricKeys.PingLossPercent, Operator = ComparisonOperator.GreaterThanOrEqual, WarningThreshold = 50, CriticalThreshold = 100, ConsecutiveBreaches = 3, RecoveryCount = 2, CooldownMinutes = 30, Unit = "%" },
                    new TriggerRule { Name = "CPU quá tải", MetricKey = MetricKeys.CpuPercent, Operator = ComparisonOperator.GreaterThanOrEqual, WarningThreshold = 80, CriticalThreshold = 95, ConsecutiveBreaches = 3, RecoveryCount = 2, CooldownMinutes = 30, Unit = "%" },
                    new TriggerRule { Name = "RAM sử dụng cao", MetricKey = MetricKeys.RamPercent, Operator = ComparisonOperator.GreaterThanOrEqual, WarningThreshold = 85, CriticalThreshold = 95, ConsecutiveBreaches = 3, RecoveryCount = 2, CooldownMinutes = 30, Unit = "%" },
                    new TriggerRule { Name = "Ổ đĩa sắp đầy", MetricKey = MetricKeys.DiskMaxPercent, Operator = ComparisonOperator.GreaterThanOrEqual, WarningThreshold = 85, CriticalThreshold = 95, ConsecutiveBreaches = 2, RecoveryCount = 2, CooldownMinutes = 60, Unit = "%" }
                ]
            };

            db.MonitoringTemplates.AddRange(tplNetwork, tplAp, tplServer);
            await db.SaveChangesAsync(ct);

            // 6. Seed 12 campus devices and technical profiles
            var defaultSnmpEnc = secretProtector.Protect(JsonSerializer.Serialize(new SnmpCredentials { Version = "2c", Community = "campus_ro", Port = 161 }));
            var now = DateTime.UtcNow;

            var gw = CreateDevice("FW-A1-01", "Firewall Gateway Trường", DeviceType.Firewall, roomServer.Id, "10.10.1.1", "00:1A:2B:3C:01:01", MonitoringMode.PingAndSnmp, tplNetwork.Id, defaultSnmpEnc, null, 480, 60, isRoot: true,
                "Fortinet", "FortiGate 100F", "FG100F-VN-2024001", "22x GE RJ45, 4x 10G SFP+, RAM 4GB", "FortiOS 7.4.3", new DateTime(2024, 3, 15), new DateTime(2027, 3, 15), "Trung tâm CNTT", "Trần Minh Mạng", 98000000m);

            var coreSw = CreateDevice("SW-A1-01", "Core Switch Tầng 1", DeviceType.Switch, roomServer.Id, "10.10.1.2", "00:1A:2B:3C:01:02", MonitoringMode.PingAndSnmp, tplNetwork.Id, defaultSnmpEnc, null, 480, 210, false,
                "Cisco", "Catalyst 9300-24T", "FCW2415A012", "24x 1G RJ45, 4x 10G SFP+, StackWise", "IOS-XE 17.9.4", new DateTime(2024, 3, 20), new DateTime(2027, 3, 20), "Trung tâm CNTT", "Trần Minh Mạng", 74000000m);

            var srvApp = CreateDevice("SRV-A1-01", "Máy chủ Giám sát & Web", DeviceType.Server, roomServer.Id, "127.0.0.1", "00:1A:2B:3C:01:10", MonitoringMode.PingAndAgent, tplServer.Id, null, apiKeyHasher.ComputeSha256(DevAgentKeyForAppServer), 160, 210, false,
                "Dell", "PowerEdge R650xs", "DL-R650-88210", "2x Xeon Silver 4314, 64GB RAM, 2x 1.92TB NVMe RAID1", "Windows Server 2022 Std", new DateTime(2024, 5, 10), new DateTime(2027, 5, 10), "Trung tâm CNTT", "Nguyễn Văn Quản Trị", 112000000m);

            var srvDb = CreateDevice("SRV-A1-02", "Máy chủ CSDL SQL Server", DeviceType.Server, roomServer.Id, "10.10.1.11", "00:1A:2B:3C:01:11", MonitoringMode.PingAndAgent, tplServer.Id, null, apiKeyHasher.ComputeSha256("scm_dev_db_02_key"), 160, 360, false,
                "HPE", "ProLiant DL380 Gen11", "HPE-DL380-44109", "Xeon Gold 5416S, 128GB RAM, 4x 2TB SSD RAID10", "Windows Server 2022 + SQL 2022", new DateTime(2024, 6, 1), new DateTime(2027, 6, 1), "Trung tâm CNTT", "Nguyễn Văn Quản Trị", 145000000m);

            var ups = CreateDevice("UPS-A1-01", "UPS Smart Phòng Server", DeviceType.UPS, roomServer.Id, "10.10.1.15", "00:1A:2B:3C:01:15", MonitoringMode.PingOnly, tplNetwork.Id, null, null, 160, 510, false,
                "APC", "Smart-UPS SRT 5000VA", "APC-SRT5K-9011", "5000VA / 4500W Online Double Conversion + NMC", "UPS Firmware 14.2", new DateTime(2023, 9, 10), new DateTime(2026, 12, 31), "Trung tâm CNTT", "Trần Minh Mạng", 62000000m);

            var swFloor2 = CreateDevice("SW-A2-01", "Switch Phân phối Tầng 2", DeviceType.Switch, hall2.Id, "10.10.2.1", "00:1A:2B:3C:02:01", MonitoringMode.PingAndSnmp, tplNetwork.Id, defaultSnmpEnc, null, 480, 360, false,
                "Aruba", "CX 6200F 24G PoE+", "CN24K90018", "24x 1G PoE+ (370W), 4x 10G SFP+", "ArubaOS-CX 10.13", new DateTime(2024, 4, 5), new DateTime(2027, 4, 5), "Tổ Hạ tầng mạng", "Trần Minh Mạng", 36000000m);

            var swLab201 = CreateDevice("SW-A201-01", "Switch Phòng Máy A201", DeviceType.Switch, roomLab201.Id, "10.10.2.10", "00:1A:2B:3C:02:10", MonitoringMode.PingAndSnmp, tplNetwork.Id, defaultSnmpEnc, null, 480, 510, false,
                "TP-Link", "JetStream TL-SG3428X", "TPL-3428X-7712", "24x 1G RJ45, 4x 10G SFP+", "Omada FW 1.20.3", new DateTime(2024, 8, 12), new DateTime(2027, 8, 12), "Phòng Thực hành A201", "Lê Văn Kỹ Thuật", 9800000m);

            var apFloor1 = CreateDevice("AP-A1-01", "Access Point Sảnh Tầng 1", DeviceType.AccessPoint, hall1.Id, "10.10.1.21", "00:1A:2B:3C:01:21", MonitoringMode.PingAndSnmp, tplAp.Id, defaultSnmpEnc, null, 810, 210, false,
                "UniFi", "U6 Pro Wi-Fi 6", "UI-U6P-33102", "Dual-band AX5400, PoE+, 300+ clients", "UniFi 6.6.77", new DateTime(2024, 4, 15), new DateTime(2026, 12, 28), "Tổ Hạ tầng mạng", "Trần Minh Mạng", 4600000m);

            var apFloor2 = CreateDevice("AP-A2-01", "Access Point Hành lang Tầng 2", DeviceType.AccessPoint, hall2.Id, "10.10.2.21", "00:1A:2B:3C:02:21", MonitoringMode.PingAndSnmp, tplAp.Id, defaultSnmpEnc, null, 810, 360, false,
                "UniFi", "U6 Pro Wi-Fi 6", "UI-U6P-33109", "Dual-band AX5400, PoE+, 300+ clients", "UniFi 6.6.77", new DateTime(2024, 4, 15), new DateTime(2026, 12, 28), "Tổ Hạ tầng mạng", "Trần Minh Mạng", 4600000m);

            var pc1 = CreateDevice("PC-A201-01", "Máy Giảng viên Lab A201", DeviceType.Workstation, roomLab201.Id, "10.10.2.101", "00:1A:2B:3C:20:01", MonitoringMode.PingAndAgent, tplServer.Id, null, apiKeyHasher.ComputeSha256("scm_dev_pc01_key"), 310, 660, false,
                "Dell", "OptiPlex 7010 SFF", "DL-OPT-20101", "Core i7-13700, 16GB RAM, 512GB NVMe", "Windows 11 Pro", new DateTime(2024, 8, 20), new DateTime(2027, 8, 20), "Khoa CNTT", "Lê Văn Kỹ Thuật", 18500000m);

            var pc2 = CreateDevice("PC-A201-02", "Máy Thực hành Lab A201-02", DeviceType.Workstation, roomLab201.Id, "10.10.2.102", "00:1A:2B:3C:20:02", MonitoringMode.PingAndAgent, tplServer.Id, null, apiKeyHasher.ComputeSha256("scm_dev_pc02_key"), 510, 660, false,
                "Dell", "OptiPlex 7010 SFF", "DL-OPT-20102", "Core i5-13500, 16GB RAM, 512GB NVMe", "Windows 11 Pro", new DateTime(2024, 8, 20), new DateTime(2027, 8, 20), "Khoa CNTT", "Lê Văn Kỹ Thuật", 14500000m);

            var pc3 = CreateDevice("PC-A201-03", "Máy Thực hành Lab A201-03", DeviceType.Workstation, roomLab201.Id, "10.10.2.103", "00:1A:2B:3C:20:03", MonitoringMode.PingOnly, tplServer.Id, null, null, 710, 660, false,
                "Dell", "OptiPlex 7010 SFF", "DL-OPT-20103", "Core i5-13500, 16GB RAM, 512GB NVMe", "Ubuntu 24.04 LTS", new DateTime(2024, 8, 20), new DateTime(2027, 8, 20), "Khoa CNTT", "Lê Văn Kỹ Thuật", 14500000m);

            var allDevices = new[] { gw, coreSw, srvApp, srvDb, ups, swFloor2, swLab201, apFloor1, apFloor2, pc1, pc2, pc3 };
            foreach (var d in allDevices)
            {
                d.OperationalStatus = OperationalStatus.Online;
                d.LastSeenUtc = now;
                if (d.MonitoringMode == MonitoringMode.PingAndAgent)
                    d.LastAgentHeartbeatUtc = now;
            }
            db.Devices.AddRange(allDevices);
            await db.SaveChangesAsync(ct);

            // 7. Topology Links
            db.TopologyLinks.AddRange(
                new TopologyLink { SourceDeviceId = gw.Id, TargetDeviceId = coreSw.Id, SourcePort = "sfp1", TargetPort = "Te1/1/1", LinkType = LinkType.Fiber, BandwidthMbps = 10000, DiscoverySource = DiscoverySource.LLDP, CurrentInMbps = 245.5, CurrentOutMbps = 182.3, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = coreSw.Id, TargetDeviceId = srvApp.Id, SourcePort = "Gi1/0/1", TargetPort = "eth0", LinkType = LinkType.Ethernet, BandwidthMbps = 1000, DiscoverySource = DiscoverySource.Manual, CurrentInMbps = 42.1, CurrentOutMbps = 38.6, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = coreSw.Id, TargetDeviceId = srvDb.Id, SourcePort = "Gi1/0/2", TargetPort = "eth0", LinkType = LinkType.Ethernet, BandwidthMbps = 1000, DiscoverySource = DiscoverySource.Manual, CurrentInMbps = 68.4, CurrentOutMbps = 54.2, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = coreSw.Id, TargetDeviceId = ups.Id, SourcePort = "Gi1/0/5", TargetPort = "mgmt0", LinkType = LinkType.Ethernet, BandwidthMbps = 100, DiscoverySource = DiscoverySource.Manual, CurrentInMbps = 0.2, CurrentOutMbps = 0.1, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = coreSw.Id, TargetDeviceId = apFloor1.Id, SourcePort = "Gi1/0/10", TargetPort = "PoE-In", LinkType = LinkType.Ethernet, BandwidthMbps = 1000, DiscoverySource = DiscoverySource.LLDP, CurrentInMbps = 86.0, CurrentOutMbps = 44.5, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = coreSw.Id, TargetDeviceId = swFloor2.Id, SourcePort = "Te1/1/2", TargetPort = "1/1/25", LinkType = LinkType.Fiber, BandwidthMbps = 10000, DiscoverySource = DiscoverySource.LLDP, CurrentInMbps = 195.8, CurrentOutMbps = 128.4, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = swFloor2.Id, TargetDeviceId = swLab201.Id, SourcePort = "1/1/26", TargetPort = "SFP1", LinkType = LinkType.Fiber, BandwidthMbps = 1000, DiscoverySource = DiscoverySource.LLDP, CurrentInMbps = 112.4, CurrentOutMbps = 76.2, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = swFloor2.Id, TargetDeviceId = apFloor2.Id, SourcePort = "1/1/8", TargetPort = "PoE-In", LinkType = LinkType.Ethernet, BandwidthMbps = 1000, DiscoverySource = DiscoverySource.LLDP, CurrentInMbps = 64.2, CurrentOutMbps = 31.8, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = swLab201.Id, TargetDeviceId = pc1.Id, SourcePort = "Gi0/1", TargetPort = "LAN", LinkType = LinkType.Ethernet, BandwidthMbps = 1000, DiscoverySource = DiscoverySource.ARP, CurrentInMbps = 18.5, CurrentOutMbps = 9.2, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = swLab201.Id, TargetDeviceId = pc2.Id, SourcePort = "Gi0/2", TargetPort = "LAN", LinkType = LinkType.Ethernet, BandwidthMbps = 1000, DiscoverySource = DiscoverySource.ARP, CurrentInMbps = 12.1, CurrentOutMbps = 6.4, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = swLab201.Id, TargetDeviceId = pc3.Id, SourcePort = "Gi0/3", TargetPort = "LAN", LinkType = LinkType.Ethernet, BandwidthMbps = 1000, DiscoverySource = DiscoverySource.ARP, CurrentInMbps = 9.8, CurrentOutMbps = 4.1, Status = LinkStatus.Up }
            );

            // 8. Sample Maintenance Logs
            db.MaintenanceLogs.AddRange(
                new MaintenanceLog
                {
                    DeviceId = coreSw.Id,
                    ActionType = MaintenanceActionType.PeriodicInspection,
                    PerformedDate = DateTime.Today.AddDays(-25),
                    NextDueDate = DateTime.Today.AddDays(5),
                    Summary = "Kiểm tra định kỳ nhiệt độ, nguồn dự phòng, làm sạch quạt và sao lưu cấu hình running-config.",
                    PerformedBy = "Trần Minh Mạng",
                    VerifiedBy = "Nguyễn Văn Quản Trị",
                    Status = MaintenanceStatus.Completed
                },
                new MaintenanceLog
                {
                    DeviceId = srvDb.Id,
                    ActionType = MaintenanceActionType.Upgrade,
                    PerformedDate = DateTime.Today.AddDays(-40),
                    NextDueDate = DateTime.Today.AddDays(50),
                    Summary = "Nâng cấp RAM từ 64GB lên 128GB và tối ưu index SQL Server.",
                    ReplacedParts = "2x 32GB DDR5 ECC RDIMM",
                    Cost = 14500000m,
                    PerformedBy = "Nguyễn Văn Quản Trị",
                    VerifiedBy = "PGS.TS Lê Hoàng Lãnh Đạo",
                    Status = MaintenanceStatus.Completed
                },
                new MaintenanceLog
                {
                    DeviceId = ups.Id,
                    ActionType = MaintenanceActionType.PeriodicInspection,
                    PerformedDate = DateTime.Today.AddDays(-85),
                    NextDueDate = DateTime.Today.AddDays(-2), // Overdue to demo reminder!
                    Summary = "Kiểm tra dung lượng ắc-quy định kỳ và test chuyển mạch tải giả.",
                    PerformedBy = "Trần Minh Mạng",
                    Status = MaintenanceStatus.Completed
                }
            );

            // 9. Sample Incident Ticket
            db.IncidentTickets.Add(new IncidentTicket
            {
                TicketCode = $"SC-{DateTime.Today:yyyyMMdd}-001",
                DeviceId = apFloor2.Id,
                ReportedDate = DateTime.Now.AddDays(-3),
                Reporter = "Giảng viên Khoa CNTT",
                SymptomDescription = "Sóng Wi-Fi hành lang Tầng 2 chập chờn giờ cao điểm, độ trễ Ping > 180ms.",
                RootCauseAnalysis = "Nhiễu kênh 2.4GHz và dây nhảy PoE lỏng đầu bấm RJ45 tại cổng 1/1/8 Switch Tầng 2.",
                ResolutionAction = "Bấm lại đầu dây Cat6 mới, cấu hình tối ưu kênh 5GHz tự động trên UniFi Controller.",
                HandledBy = "Trần Minh Mạng",
                ResolvedDate = DateTime.Now.AddDays(-3).AddHours(1.5),
                Status = TicketStatus.Closed
            });

            // 10. Sample Pending Discovery items waiting QTM approval
            db.PendingDiscoveries.AddRange(
                new PendingDiscovery
                {
                    IpAddress = "10.10.2.104",
                    MacAddress = "00:1A:2B:3C:20:04",
                    Hostname = "LAB201-PC04.campus.local",
                    DetectedDeviceType = DeviceType.Workstation,
                    DiscoverySource = DiscoverySource.ARP,
                    ParentDeviceId = swLab201.Id,
                    ParentPort = "Gi0/4",
                    Details = "Phát hiện qua quét Subnet 10.10.2.0/24 (ARP + ICMP RTT 1.4ms)",
                    ReviewStatus = DiscoveryReviewStatus.Pending
                },
                new PendingDiscovery
                {
                    IpAddress = "10.10.1.30",
                    MacAddress = "D8:5E:D3:11:9A:02",
                    Hostname = "PRN-VP-A102",
                    DetectedDeviceType = DeviceType.Printer,
                    DiscoverySource = DiscoverySource.ICMP,
                    ParentDeviceId = coreSw.Id,
                    ParentPort = "Gi1/0/14",
                    Details = "Phát hiện qua ICMP Sweep (Máy in mạng HP LaserJet)",
                    ReviewStatus = DiscoveryReviewStatus.Pending
                }
            );

            // 11. Seed initial 12 historical metric points per device so charts look rich immediately
            var rng = new Random(42);
            var samples = new List<MetricSample>();
            foreach (var d in allDevices)
            {
                d.LastAttemptUtc = now;
                d.LastValidMeasurementUtc = now;
                d.LastSuccessUtc = now;
                d.LastPingAttemptUtc = now;
                d.LastPingValidUtc = now;
                d.LastPingSuccessUtc = now;
                d.LastSeenUtc = now;
                if (d.MonitoringMode == MonitoringMode.PingAndAgent)
                    d.LastAgentHeartbeatUtc = now;

                for (int i = 12; i >= 1; i--)
                {
                    var ts = now.AddMinutes(-i * 5);
                    samples.Add(new MetricSample { DeviceId = d.Id, MetricKey = MetricKeys.PingRttMs, Value = Math.Round(1.2 + rng.NextDouble() * 8.5, 2), Unit = "ms", TimestampUtc = ts, EnvironmentKind = MonitoringEnvironment.Lab, SourceKind = MetricSource.Seed, Quality = MetricQuality.Good });
                    samples.Add(new MetricSample { DeviceId = d.Id, MetricKey = MetricKeys.PingLossPercent, Value = 0, Unit = "%", TimestampUtc = ts, EnvironmentKind = MonitoringEnvironment.Lab, SourceKind = MetricSource.Seed, Quality = MetricQuality.Good });
                    if (d.MonitoringMode == MonitoringMode.PingAndAgent)
                    {
                        samples.Add(new MetricSample { DeviceId = d.Id, MetricKey = MetricKeys.CpuPercent, Value = Math.Round(18 + rng.NextDouble() * 38, 1), Unit = "%", TimestampUtc = ts, EnvironmentKind = MonitoringEnvironment.Lab, SourceKind = MetricSource.Seed, Quality = MetricQuality.Good });
                        samples.Add(new MetricSample { DeviceId = d.Id, MetricKey = MetricKeys.RamPercent, Value = Math.Round(35 + rng.NextDouble() * 32, 1), Unit = "%", TimestampUtc = ts, EnvironmentKind = MonitoringEnvironment.Lab, SourceKind = MetricSource.Seed, Quality = MetricQuality.Good });
                        samples.Add(new MetricSample { DeviceId = d.Id, MetricKey = MetricKeys.DiskMaxPercent, Value = Math.Round(42 + rng.NextDouble() * 20, 1), Unit = "%", TimestampUtc = ts, EnvironmentKind = MonitoringEnvironment.Lab, SourceKind = MetricSource.Seed, Quality = MetricQuality.Good });
                    }
                    if (d.DeviceType == DeviceType.AccessPoint)
                    {
                        samples.Add(new MetricSample { DeviceId = d.Id, MetricKey = MetricKeys.ApConnectedClients, Value = 14 + rng.Next(0, 26), Unit = "clients", TimestampUtc = ts, EnvironmentKind = MonitoringEnvironment.Lab, SourceKind = MetricSource.Seed, Quality = MetricQuality.Good });
                        samples.Add(new MetricSample { DeviceId = d.Id, MetricKey = MetricKeys.ApSignalDbm, Value = -54 - rng.Next(0, 16), Unit = "dBm", TimestampUtc = ts, EnvironmentKind = MonitoringEnvironment.Lab, SourceKind = MetricSource.Seed, Quality = MetricQuality.Good });
                        samples.Add(new MetricSample { DeviceId = d.Id, MetricKey = MetricKeys.ApChannelUtilPercent, Value = Math.Round(24 + rng.NextDouble() * 44, 1), Unit = "%", TimestampUtc = ts, EnvironmentKind = MonitoringEnvironment.Lab, SourceKind = MetricSource.Seed, Quality = MetricQuality.Good });
                    }
                }
            }
            db.MetricSamples.AddRange(samples);

            db.AuditLogs.Add(new AuditLog
            {
                TimestampUtc = now,
                UserName = "system",
                UserRole = AppRoles.Admin,
                Action = "SystemSeed",
                EntityType = "Database",
                Details = "Khởi tạo dữ liệu mẫu Tòa nhà A (12 thiết bị mạng/CNTT và 3 Template giám sát)."
            });

            await db.SaveChangesAsync(ct);
        }

        // 7. Seed Phase 1-3 enterprise tables idempotently (works on both fresh and upgraded DBs!)
        await SeedEnterpriseExtensionsAsync(db, ct);
    }

    private static async Task SeedEnterpriseExtensionsAsync(AppDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        if (!await db.ServiceCheckTargets.AnyAsync(ct))
        {
            var targets = new List<ServiceCheckTarget>
            {
                new()
                {
                    Name = "Cổng Đào tạo Tín chỉ",
                    CheckType = ServiceCheckType.Https,
                    TargetHostOrUrl = "https://daotao.campus.local",
                    Category = "Website Đào tạo",
                    ExpectedStatusCode = 200,
                    ExpectedKeyword = "Đào tạo",
                    IntervalSeconds = 60,
                    LastStatus = OperationalStatus.Online,
                    LastLatencyMs = 42.5,
                    LastStatusCode = 200,
                    LastCheckedUtc = now,
                    LastSuccessUtc = now,
                    Uptime24hPercent = 99.8,
                    SslDaysRemaining = 145
                },
                new()
                {
                    Name = "Hệ thống Học trực tuyến (LMS)",
                    CheckType = ServiceCheckType.Https,
                    TargetHostOrUrl = "https://lms.campus.local",
                    Category = "Website Đào tạo",
                    ExpectedStatusCode = 200,
                    ExpectedKeyword = "LMS",
                    IntervalSeconds = 60,
                    LastStatus = OperationalStatus.Online,
                    LastLatencyMs = 68.2,
                    LastStatusCode = 200,
                    LastCheckedUtc = now,
                    LastSuccessUtc = now,
                    Uptime24hPercent = 99.5,
                    SslDaysRemaining = 92
                },
                new()
                {
                    Name = "Cổng Thông tin Điện tử Học viện",
                    CheckType = ServiceCheckType.Https,
                    TargetHostOrUrl = "https://portal.campus.local",
                    Category = "Cổng Thông tin",
                    ExpectedStatusCode = 200,
                    IntervalSeconds = 60,
                    LastStatus = OperationalStatus.Online,
                    LastLatencyMs = 54.0,
                    LastStatusCode = 200,
                    LastCheckedUtc = now,
                    LastSuccessUtc = now,
                    Uptime24hPercent = 100.0,
                    SslDaysRemaining = 210
                },
                new()
                {
                    Name = "DNS Nội bộ (Primary Resolver)",
                    CheckType = ServiceCheckType.Dns,
                    TargetHostOrUrl = "daotao.campus.local",
                    Category = "DNS Nội bộ",
                    ExpectedDnsIp = "10.10.1.10",
                    IntervalSeconds = 30,
                    LastStatus = OperationalStatus.Online,
                    LastLatencyMs = 4.8,
                    LastResolvedIp = "10.10.1.10",
                    LastCheckedUtc = now,
                    LastSuccessUtc = now,
                    Uptime24hPercent = 100.0
                }
            };
            db.ServiceCheckTargets.AddRange(targets);
            await db.SaveChangesAsync(ct);

            var rng = new Random(101);
            foreach (var t in targets)
            {
                for (int i = 10; i >= 1; i--)
                {
                    var baseLat = t.CheckType == ServiceCheckType.Dns ? 3.5 : 40.0;
                    db.ServiceCheckResults.Add(new ServiceCheckResult
                    {
                        TargetId = t.Id,
                        EnvironmentKind = MonitoringEnvironment.Lab,
                        TimestampUtc = now.AddMinutes(-i * 6),
                        Success = true,
                        LatencyMs = Math.Round(baseLat + rng.NextDouble() * (t.CheckType == ServiceCheckType.Dns ? 6.0 : 45.0), 1),
                        StatusCode = t.CheckType == ServiceCheckType.Dns ? null : 200,
                        ResolvedIp = t.CheckType == ServiceCheckType.Dns ? "10.10.1.10" : null
                    });
                }
            }
            await db.SaveChangesAsync(ct);
        }

        if (!await db.VlanSegments.AnyAsync(ct))
        {
            var locServer = await db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.Code == "A101-SRV", ct);
            var locLab = await db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.Code == "A201-LAB", ct);
            var locBldg = await db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.Code == "TOA-A", ct);
            var locSchool = await db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.Code == "TRG-01", ct);

            var vlanMgmt = new VlanSegment { VlanId = 10, Name = "VLAN-MGMT-CORE", SubnetCidr = "10.10.1.0/24", GatewayIp = "10.10.1.1", Department = "Trung tâm CNTT & Hạ tầng", LocationId = locServer?.Id, BandwidthCapMbps = 10000, IsIsolated = false, Purpose = "Quản trị thiết bị mạng lõi & máy chủ" };
            var vlanLab = new VlanSegment { VlanId = 20, Name = "VLAN-LAB-CNTT", SubnetCidr = "10.10.2.0/24", GatewayIp = "10.10.2.1", Department = "Khoa Công nghệ Thông tin", LocationId = locLab?.Id, BandwidthCapMbps = 1000, IsIsolated = false, Purpose = "Phòng máy thực hành A201" };
            var vlanStaff = new VlanSegment { VlanId = 30, Name = "VLAN-WIFI-GV", SubnetCidr = "10.10.3.0/24", GatewayIp = "10.10.3.1", Department = "Khối Giảng viên & Phòng ban", LocationId = locBldg?.Id, BandwidthCapMbps = 1000, IsIsolated = false, Purpose = "Wi-Fi nội bộ giảng viên & cán bộ" };
            var vlanStudent = new VlanSegment { VlanId = 40, Name = "VLAN-WIFI-SV", SubnetCidr = "10.10.4.0/23", GatewayIp = "10.10.4.1", Department = "Học viên & Sinh viên", LocationId = locSchool?.Id, BandwidthCapMbps = 500, IsIsolated = true, Purpose = "Wi-Fi học viên (cô lập truy cập VLAN quản trị)" };
            db.VlanSegments.AddRange(vlanMgmt, vlanLab, vlanStaff, vlanStudent);
            await db.SaveChangesAsync(ct);

            var devicesWithoutVlan = await db.Devices.Where(d => d.VlanSegmentId == null).ToListAsync(ct);
            foreach (var d in devicesWithoutVlan)
            {
                if (d.DeviceType == DeviceType.AccessPoint) d.VlanSegmentId = vlanStaff.Id;
                else if (d.IpAddress?.StartsWith("10.10.2.", StringComparison.Ordinal) == true) d.VlanSegmentId = vlanLab.Id;
                else d.VlanSegmentId = vlanMgmt.Id;
            }
            if (devicesWithoutVlan.Count > 0) await db.SaveChangesAsync(ct);
        }

        if (!await db.OnCallShifts.AnyAsync(ct))
        {
            db.OnCallShifts.AddRange(
                new OnCallShift
                {
                    StaffName = "Trần Minh Mạng",
                    StaffEmail = "qtm@campus.local",
                    PhoneOrTelegram = "@minhmang_noc · 0912.345.678",
                    RoleTitle = "Kỹ sư Quản trị mạng chính",
                    ShiftType = ShiftType.Morning,
                    DaysOfWeek = "T2,T3,T4,T5,T6",
                    StartTime = "07:00",
                    EndTime = "12:00",
                    AssignedArea = "Tòa nhà A & Phòng Server A101",
                    IsActive = true,
                    Notes = "Phụ trách trực ca sáng — Core Switch, Firewall và máy chủ"
                },
                new OnCallShift
                {
                    StaffName = "Nguyễn Văn Quản Trị",
                    StaffEmail = "admin@campus.local",
                    PhoneOrTelegram = "@admin_noc · 0988.111.222",
                    RoleTitle = "Trưởng ca Trực NOC",
                    ShiftType = ShiftType.Afternoon,
                    DaysOfWeek = "T2,T3,T4,T5,T6,T7",
                    StartTime = "12:00",
                    EndTime = "18:00",
                    AssignedArea = "Toàn trường",
                    IsActive = true,
                    Notes = "Phụ trách trực ca chiều — Lab thực hành, Wi-Fi và sự cố khẩn"
                },
                new OnCallShift
                {
                    StaffName = "Lê Hoàng Kỹ Thuật",
                    StaffEmail = "qtm@campus.local",
                    PhoneOrTelegram = "@hoangkt_noc · 0909.888.999",
                    RoleTitle = "Kỹ thuật viên trực đêm",
                    ShiftType = ShiftType.Night,
                    DaysOfWeek = "Hàng ngày",
                    StartTime = "18:00",
                    EndTime = "07:00",
                    AssignedArea = "Phòng Server & Cổng Đào tạo",
                    IsActive = true,
                    Notes = "Trực cảnh báo ngoài giờ, sao lưu CSDL & hỗ trợ Telegram"
                });
            await db.SaveChangesAsync(ct);
        }
    }

    private static Device CreateDevice(
        string assetCode, string name, DeviceType type, int locationId,
        string ip, string mac, MonitoringMode mode, int templateId,
        string? snmpEnc, string? agentKeyHash, double posX, double posY, bool isRoot,
        string manufacturer, string model, string serial, string spec, string os,
        DateTime purchaseDate, DateTime warrantyExpiry, string dept, string person, decimal value)
    {
        return new Device
        {
            AssetCode = assetCode,
            Name = name,
            DeviceType = type,
            LocationId = locationId,
            IpAddress = ip,
            MacAddress = mac,
            MonitoringMode = mode,
            TemplateId = templateId,
            SnmpConfigEncrypted = snmpEnc,
            AgentKeyHash = agentKeyHash,
            PosX = posX,
            PosY = posY,
            IsRootGateway = isRoot,
            AssetStatus = AssetStatus.InUse,
            OperationalStatus = OperationalStatus.Online,
            Profile = new DeviceProfile
            {
                Manufacturer = manufacturer,
                Model = model,
                SerialNumber = serial,
                HardwareSpec = spec,
                OsOrFirmware = os,
                PurchaseDate = purchaseDate,
                HandoverDate = purchaseDate.AddDays(5),
                WarrantyExpiryDate = warrantyExpiry,
                AssignedDepartment = dept,
                AssignedPerson = person,
                OriginCountry = "Nhập khẩu chính hãng",
                OriginalValue = value
            }
        };
    }

    private static async Task EnsureUserAsync(
        UserManager<ApplicationUser> userManager,
        string email,
        string password,
        string fullName,
        string department,
        string role)
    {
        var user = await userManager.FindByEmailAsync(email);
        if (user is null)
        {
            user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FullName = fullName,
                Department = department,
                IsActive = true
            };
            var result = await userManager.CreateAsync(user, password);
            if (result.Succeeded)
            {
                await userManager.AddToRoleAsync(user, role);
            }
        }
        else if (!await userManager.IsInRoleAsync(user, role))
        {
            await userManager.AddToRoleAsync(user, role);
        }
    }

    private static async Task EnsureSettingAsync(AppDbContext db, string key, string value, bool isEncrypted, string desc, CancellationToken ct)
    {
        if (!await db.SystemSettings.AnyAsync(x => x.Key == key, ct))
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = key,
                Value = value,
                IsEncrypted = isEncrypted,
                Description = desc,
                UpdatedBy = "system",
                UpdatedUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }
    }
}

