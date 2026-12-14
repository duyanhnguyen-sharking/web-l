# Tài liệu Thiết kế Hệ thống: Smart Campus Network Monitoring & IT Asset Management

> Tài liệu này là kết quả đã được thống nhất qua quá trình Brainstorming thiết kế cho hệ thống **Giám sát hạ tầng mạng thông minh & Quản lý thiết bị CNTT nhà trường**, lấy cảm hứng giao diện từ **ManageEngine OpManager**, tham khảo mô hình dữ liệu giám sát của **Zabbix**, và tích hợp quy trình quản lý tài sản/bảo trì theo chuẩn **`QT.VP.03.04`**.

---

## 1. Tóm tắt yêu cầu (Understanding Summary)

- **Sản phẩm xây dựng:** Ứng dụng web giám sát hạ tầng mạng nội bộ và quản lý hồ sơ thiết bị CNTT dành cho nhà trường, hướng đến vận hành thực tế.
- **Mục tiêu cốt lõi:**
  - Theo dõi tập trung sức khỏe thiết bị phát mạng (Router, Firewall, Switch, Access Point) và hệ thống máy chủ/máy phòng máy.
  - Trực quan hóa hạ tầng bằng **Sơ đồ mạng tương tác (Network Topology)**, hỗ trợ phát hiện nhanh nguyên nhân gốc (Root Cause) và khoanh vùng thiết bị/phòng bị ảnh hưởng.
  - Chuẩn hóa hồ sơ quản lý tài sản, lý lịch thiết bị, nhật ký bảo trì và phiếu xử lý sự cố theo khung biểu mẫu **`QT.VP.03.04`**.
- **Đối tượng sử dụng (3 vai trò RBAC):**
  - **Admin hệ thống:** Quản lý tài khoản, phân quyền, tham số hệ thống, dải IP quét mạng, cấu hình SMTP Email và Template giám sát.
  - **Quản trị mạng (QTM):** Vận hành giám sát, chỉnh sửa sơ đồ mạng, duyệt thiết bị mới phát hiện, xử lý cảnh báo, cập nhật danh mục/lý lịch thiết bị, ghi nhật ký bảo trì và lập phiếu xử lý sự cố.
  - **Lãnh đạo:** Quyền chỉ đọc — xem Dashboard tổng quan, tình trạng vận hành, báo cáo thống kê và tải các biểu mẫu xuất file.
- **Hai phân hệ chức năng:**
  1. **Giám sát mạng & Sơ đồ Topology (Chính):** Engine thu thập độc lập tích hợp ngay trong backend (**ICMP Ping, SNMP v2c/v3, Agent** — không cài Zabbix Server); mô hình hóa theo chuẩn *Host / Template / Item / Trigger / Problem*; sơ đồ mạng kéo-thả kết hợp quét gợi ý (Ping/ARP/SNMP LLDP-CDP), hiển thị trạng thái thời gian thực, băng thông liên kết và phân tích ảnh hưởng; cảnh báo trực tiếp trên web (SignalR) và qua **Email (SMTP)**.
  2. **Quản lý thiết bị & Bảo trì (Phụ — theo `QT.VP.03.04`):** Cây vị trí (`Trường → Tòa nhà → Tầng → Phòng`), đánh mã thiết bị (`PL.VP.03.04/01`), Danh mục quản lý thiết bị (`BM.VP.03.04/01`), Bảng theo dõi sử dụng/sửa chữa/thay thế/nâng cấp (`BM.VP.03.04/02`), Lý lịch thiết bị (`BM.VP.03.04/03`), Phiếu xử lý sự cố thiết bị (`BM.VP.03.04/04`), nhắc lịch kiểm tra định kỳ và xuất biểu mẫu Excel/PDF.
- **Nền tảng công nghệ & Quy mô triển khai:** Full-stack **C# / .NET 8** (Blazor Interactive Server + JS Interop cho Cytoscape.js & Apache ECharts) + **Microsoft SQL Server**; triển khai gọn trên **1 máy chủ nội bộ** cho quy mô thí điểm **10 – 50 thiết bị trong 1 tòa nhà**.
- **Phạm vi loại trừ rõ ràng (Explicit Non-Goals):**
  - Không cài đặt hay phụ thuộc Zabbix Server ngoài.
  - Không xây dựng luồng trình ký phê duyệt hành chính đa cấp cho toàn bộ giáo viên/khoa phòng ở phiên bản 1.
  - Không tự động đẩy lệnh cấu hình từ xa lên thiết bị mạng (SSH/Telnet config push) và không thu thập dữ liệu cá nhân hay nội dung gói tin người dùng.
  - Không triển khai kiến trúc collector phân tán đa cơ sở (multi-site proxy) ở giai đoạn thí điểm.

---

## 2. Yêu cầu phi chức năng & Các giả định (NFRs & Assumptions)

| Hạng mục | Yêu cầu / Giả định đã chốt | Trạng thái |
|---|---|---|
| **Quy mô (Scale)** | 10 – 50 thiết bị (Router/Firewall, Switch, AP, Server, PC phòng lab) trong 1 tòa nhà; 2 – 5 người dùng truy cập đồng thời. | Đã xác nhận |
| **Môi trường thiết bị** | Hạ tầng pha trộn giữa thiết bị mạng có hỗ trợ SNMP (Managed Switch/Router/AP) và thiết bị phổ thông chưa bật SNMP → **ICMP Ping + Agent** là lớp bắt buộc luôn chạy; **SNMP** bật linh hoạt theo thiết bị. | Giả định đã thống nhất |
| **Hiệu năng (Performance)** | Chu kỳ đo mặc định 15–30 giây/lượt (tùy chỉnh theo Template); cập nhật UI real-time qua SignalR (< 2 giây); trang tải < 2 giây. Lưu dữ liệu metric chi tiết 30 ngày + dữ liệu tổng hợp theo giờ 1 năm. | Giả định đã thống nhất |
| **Bảo mật & Quyền riêng tư** | Vận hành trong mạng LAN/VPN nội bộ; ASP.NET Core Identity + RBAC 3 vai trò; Agent xác thực bằng API Key (băm SHA-256) qua HTTPS; mã hóa mật khẩu SMTP & SNMP Community bằng Data Protection API; chỉ quét dải Subnet được Admin cấp phép. | Giả định đã thống nhất |
| **Độ tin cậy (Reliability)** | Chạy nền dạng Windows Service (hoặc Docker/systemd) tự khởi động lại khi lỗi; lọc nhiễu bằng ngưỡng lỗi liên tiếp (3 lần Ping trượt); nén cảnh báo thứ cấp theo Topology; sao lưu SQL Server định kỳ. | Giả định đã thống nhất |
| **Bảo trì & Kiểm thử** | Đồng bộ 1 ngôn ngữ C#/.NET 8; ghi `AuditLog` khi thay đổi danh mục/lý lịch/cấu hình; tích hợp công tắc **Lab/Simulation Mode** để kiểm thử sự cố an toàn không cần rút cáp thật. | Giả định đã thống nhất |

---

## 3. Nhật ký quyết định (Decision Log)

| ID | Hạng mục | Quyết định đã chọn | Phương án đã cân nhắc | Lý do lựa chọn |
|---|---|---|---|---|
| **D1** | Định hướng sản phẩm | Sản phẩm / Đồ án triển khai vận hành thực tế cho nhà trường | Bài tập lớn học thuật tự cài lại 6 CTDL; Kết hợp | Ưu tiên độ ổn định vận hành, trải nghiệm quản trị thực tế và quy trình hồ sơ chuẩn |
| **D2** | Nguồn dữ liệu giám sát | Self-contained Collector (ICMP, SNMP, Agent) tham khảo mô hình dữ liệu Zabbix | Tích hợp Zabbix JSON-RPC API; Hybrid | Không phụ thuộc cài đặt/bảo trì thêm Zabbix Server, làm chủ hoàn toàn luồng thu thập |
| **D3** | Quản lý tài sản & Quyền | Bộ hồ sơ `QT.VP.03.04` (`PL/01`, `BM/01–04`) gọn nhẹ cho đội IT + RBAC 3 vai trò (`Admin`, `QTM`, `LanhDao`) | Chỉ danh mục cơ bản; Luồng duyệt điện tử đa cấp toàn trường | Đáp ứng đầy đủ hồ sơ quản lý, bảo trì và xuất biểu mẫu mà không phình quy trình |
| **D4** | Sơ đồ mạng (Topology) | Kéo-thả trực quan + Quét gợi ý (Ping/ARP/LLDP-CDP qua hàng đợi duyệt) + Khoanh vùng ảnh hưởng | Thủ công hoàn toàn; Auto Layer 2 hoàn toàn | Xử lý linh hoạt thực tế có cả thiết bị bật SNMP lẫn thiết bị phổ thông không có SNMP |
| **D5** | Công nghệ & CSDL | Full-stack **C# / .NET 8** + **Microsoft SQL Server** (Express/Standard) | .NET + React; Python/Node/Go; PostgreSQL | Đồng bộ 1 ngôn ngữ C# từ Web, Collector đến Agent; SQL Server Express (10 GB) miễn phí, tối ưu trên Windows Server nhà trường |
| **D6** | Quy mô & Cảnh báo | 10–50 thiết bị / 1 tòa nhà / 1 máy chủ nội bộ; Cảnh báo Web (SignalR) + **Email (SMTP)** | Kiến trúc phân tán đa cơ sở; Chỉ cảnh báo trên Web | Triển khai tối giản cho giai đoạn thí điểm nhưng vẫn đảm bảo QTM nhận thông báo sự cố kịp thời |
| **D7** | Kiến trúc ứng dụng | **Phương án A — Modular Monolith**: Blazor Interactive Server + Background Collector + JS Interop (Cytoscape.js & ECharts) | Razor Pages + JS độc lập; Tách 2 Windows Service riêng | Cài đặt gọn nhất (1 tiến trình), real-time mượt tự nhiên qua SignalR, 100% C# cho CRUD biểu mẫu; vẫn giữ ranh giới module sạch để tách service khi cần |
| **D8** | Hợp nhất mô hình dữ liệu | **Single Source of Truth**: 1 thực thể `Device` vừa là Host giám sát, vừa là Node sơ đồ, vừa là Tài sản `QT.VP.03.04` | Tách bảng Host giám sát và bảng Tài sản riêng | Tránh nhập liệu trùng lặp và loại bỏ rủi ro lệch dữ liệu giữa trạng thái mạng và lý lịch thiết bị |
| **D9** | Chống bão cảnh báo & Spam mail | BFS khoanh vùng nhánh bị cô lập (`Suppressed`), chỉ gửi 1 Email Root Cause + Cooldown 30 phút + Email `[RESOLVED]` | Gửi email cho từng thiết bị lỗi độc lập | Khi Switch lõi mất kết nối, QTM biết ngay nguyên nhân gốc thay vì nhận hàng chục email trùng lặp |
| **D10** | Quản lý dung lượng SQL Express | Job `RetentionJob` chạy 02:00 sáng: giữ raw 30 ngày, nén theo giờ 1 năm, xóa theo lô `TOP (5000)` | Lưu dữ liệu thô vô hạn; Cài TimescaleDB riêng | Đảm bảo dung lượng DB luôn nằm xa ngưỡng 10 GB của SQL Server Express và không khóa bảng |
| **D11** | Bảo mật thông tin nhạy cảm | Mã hóa SMTP/SNMP bằng ASP.NET Core Data Protection API; băm SHA-256 cho Agent API Key + Rate Limiting | Lưu chuỗi kết nối dạng plain-text trong DB/appsettings | Bảo vệ thông tin cấu hình mạng nội bộ và ngăn lạm dụng endpoint nhận metric của Agent |

---

## 4. Thiết kế chi tiết (Final Design)

### 4.1 Kiến trúc tổng thể & Cấu trúc Solution

Hệ thống chạy theo mô hình **Modular Monolith** trên 1 máy chủ nội bộ (Windows Service / IIS / Docker), kết nối **Microsoft SQL Server**, kèm gói cài đặt **`SmartCampus.Agent`** cho các máy chủ và máy phòng máy mục tiêu.

```mermaid
flowchart LR
    subgraph Targets["Hạ tầng mạng tòa nhà (10-50 thiết bị)"]
        NET["Router / Firewall / Switch / AP\n(ICMP + SNMP Read-Only)"]
        SRV["Máy chủ / Máy phòng Lab\n(SmartCampus.Agent)"]
    end

    subgraph Server["Máy chủ nội bộ (1 tiến trình .NET 8)"]
        COL["Collector Services\n(Ping, SNMP, Discovery, Retention)"]
        API["Agent Intake API\n(HTTPS + X-Api-Key)"]
        ENG["Alert & Topology Engine\n(Trigger, BFS Suppression)"]
        UI["Blazor Interactive Server\n(MudBlazor, Cytoscape.js, ECharts)"]
        MAIL["Email Notifier\n(MailKit SMTP + Queue)"]
    end

    DB[("Microsoft SQL Server\n(Express / Standard)")]

    NET <--> COL
    SRV -- "POST /api/agent/metrics" --> API
    COL --> ENG
    API --> ENG
    ENG <--> DB
    ENG -- "Internal EventBus / SignalR" --> UI
    ENG --> MAIL
    UI <--> DB
```

**Cấu trúc Solution (`SmartCampusMonitor.sln`):**

| Project | Trách nhiệm chính | Thư viện / Công nghệ trọng tâm |
|---|---|---|
| `SmartCampus.Core` | Entities, Domain Interfaces, RBAC policies, thuật toán đồ thị (BFS khoanh vùng ảnh hưởng, phát hiện cô lập). | .NET 8 Class Library |
| `SmartCampus.Infrastructure` | EF Core 8 DbContext & Migrations (SQL Server), Repository, Data Protection mã hóa cấu hình, dịch vụ Email & xuất biểu mẫu `QT.VP.03.04`. | `Microsoft.EntityFrameworkCore.SqlServer`, `MailKit`, `ClosedXML`, `QuestPDF` |
| `SmartCampus.Collector` | Các `BackgroundService`: `PingCollector`, `SnmpCollector`, `DiscoveryService`, `AlertEvaluationService`, `EmailDispatcherService`, `RetentionJob`, `SimulationCollector`. | `System.Net.NetworkInformation`, `Lextm.SharpSnmpLib`, `System.Threading.Channels` |
| `SmartCampus.Web` | Giao diện Blazor Interactive Server, Minimal API nhận dữ liệu Agent (`/api/agent/*`), EventBus real-time đẩy lên UI, module JS Interop cho Topology & Charts. | `ASP.NET Core 8`, `MudBlazor`, `Cytoscape.js`, `Apache ECharts` |
| `SmartCampus.Agent` | Dịch vụ gọn nhẹ cài trên Server/PC Windows & Linux thu thập CPU, RAM, Disk, lưu lượng NIC, trạng thái dịch vụ và gửi heartbeat định kỳ. | `.NET 8 Worker Service`, `WindowsServices` / `Systemd` |
| `SmartCampus.Tests` | Bộ kiểm thử đơn vị và tích hợp tự động. | `xUnit`, `FluentAssertions`, `Moq` |

---

### 4.2 Mô hình dữ liệu hợp nhất (Microsoft SQL Server)

```mermaid
erDiagram
    Locations ||--o{ Locations : "parent"
    Locations ||--o{ Devices : "contains"
    Devices ||--|| DeviceProfiles : "has_BM03"
    Devices ||--o{ TopologyLinks : "connects"
    MonitoringTemplates ||--o{ Devices : "applies_to"
    MonitoringTemplates ||--o{ TriggerRules : "defines"
    Devices ||--o{ MetricSamples : "records"
    Devices ||--o{ MetricHourlyRollups : "aggregates"
    Devices ||--o{ Alerts : "raises"
    Alerts ||--o| IncidentTickets : "escalates_to_BM04"
    Devices ||--o{ MaintenanceLogs : "tracks_BM02"
    Devices ||--o{ PendingDiscoveries : "suggests"
```

**Chi tiết 4 nhóm bảng chính:**

1. **Vị trí & Tài sản cốt lõi:**
   - `Locations`: `Id`, `ParentId`, `Code`, `Name`, `Type` (`School`/`Building`/`Floor`/`Room`).
   - `Devices` *(Danh mục `BM.VP.03.04/01` + Host giám sát)*: `Id`, `AssetCode` (chuẩn `PL.VP.03.04/01`, VD `SW-A1-01`, unique), `Name`, `DeviceType` (`Router`/`Firewall`/`Switch`/`AccessPoint`/`Server`/`Workstation`/`UPS`/`Printer`), `LocationId`, `IpAddress`, `MacAddress`, `MonitoringMode` (`PingOnly`/`PingAndSnmp`/`PingAndAgent`/`Passive`), `TemplateId`, `SnmpConfigEncrypted`, `AgentKeyHash`, `OperationalStatus` (`Online`/`Warning`/`Critical`/`Maintenance`/`Unknown`), `AssetStatus` (`InUse`/`Repairing`/`Spare`/`Decommissioned`), `PosX`, `PosY`, `IsRootGateway`, `LastSeenUtc`, `LastAgentHeartbeatUtc`.
   - `DeviceProfiles` *(Lý lịch `BM.VP.03.04/03`, 1-1 với `Devices`)*: `DeviceId`, `Manufacturer`, `Model`, `SerialNumber`, `HardwareSpec` (CPU/RAM/Ổ cứng/Số cổng), `OsOrFirmware`, `PurchaseDate`, `HandoverDate`, `WarrantyExpiryDate`, `AssignedDepartment`, `AssignedPerson`, `TechnicalNotes`.
2. **Sơ đồ mạng & Khám phá:**
   - `TopologyLinks`: `Id`, `SourceDeviceId`, `TargetDeviceId`, `SourcePort`, `TargetPort`, `LinkType` (`Fiber`/`Ethernet`/`Wireless`/`Uplink`), `BandwidthMbps`, `DiscoverySource` (`Manual`/`LLDP`/`CDP`/`ARP`), `CurrentInMbps`, `CurrentOutMbps`, `Status`.
   - `PendingDiscoveries`: Lưu IP/MAC/Hostname/Liên kết LLDP-CDP mới phát hiện chờ QTM phê duyệt đưa vào danh mục chính thức hoặc bỏ qua.
3. **Giám sát & Cảnh báo kiểu Zabbix:**
   - `MonitoringTemplates` & `TriggerRules`: Định nghĩa tập chỉ số, chu kỳ đo (giây), điều kiện ngưỡng (`WarningThreshold`, `CriticalThreshold`, `ConsecutiveBreaches`, `RecoveryCount`) theo nhóm thiết bị.
   - `MetricSamples` & `MetricHourlyRollups`: Lưu mẫu đo chi tiết (`DeviceId`, `MetricKey`, `Value`, `Unit`, `TimestampUtc`) với composite index `(DeviceId, MetricKey, TimestampUtc DESC)` và bảng tổng hợp theo giờ (`Min`, `Avg`, `Max`) phục vụ xem lịch sử dài hạn.
   - `Alerts`: `Id`, `DeviceId`, `TriggerRuleId`, `Severity` (`Info`/`Warning`/`Critical`), `State` (`Open`/`Acknowledged`/`Suppressed`/`Resolved`), `RootCauseAlertId` (nullable FK tự tham chiếu), `AffectedCount`, `Message`, `FirstSeenUtc`, `LastSeenUtc`, `AcknowledgedBy`, `ResolvedUtc`, `LastEmailSentUtc`.
4. **Bảo trì, Sự cố & Quản trị hệ thống:**
   - `MaintenanceLogs` *(Bảng `BM.VP.03.04/02`)*: `Id`, `DeviceId`, `ActionType` (`PeriodicInspection`/`Maintenance`/`Repair`/`Upgrade`/`Replacement`), `PerformedDate`, `NextDueDate`, `Summary`, `ReplacedParts`, `Cost`, `PerformedBy`, `VerifiedBy`, `Status`.
   - `IncidentTickets` *(Phiếu `BM.VP.03.04/04`)*: `Id`, `TicketCode`, `DeviceId`, `AlertId` (nullable), `ReportedDate`, `Reporter`, `SymptomDescription`, `RootCauseAnalysis`, `ResolutionAction`, `HandledBy`, `ResolvedDate`, `Status` (`Open`/`InProgress`/`Closed`).
   - `AuditLogs`, `SystemSettings` (cấu hình SMTP mã hóa, dải Subnet quét, chu kỳ retention, chế độ Lab Simulator) và các bảng ASP.NET Core Identity (`Users`, `Roles`).

---

### 4.3 Luồng thu thập dữ liệu, Sơ đồ mạng & Phân tích ảnh hưởng

#### Thu thập dữ liệu 3 lớp
1. **ICMP Ping Collector (Mọi thiết bị):** Chạy bất đồng bộ chu kỳ 15–30s (dùng `SemaphoreSlim` giới hạn số kết nối đồng thời). Đo `RTT (ms)` và tỷ lệ mất gói; yêu cầu `3 lần lỗi liên tiếp` mới kích hoạt trạng thái `Unreachable`.
2. **SNMP Collector (Router/Switch/AP hỗ trợ SNMP):** Đọc `sysUpTime`, trạng thái cổng (`ifOperStatus`) và bộ đếm 64-bit `ifHCInOctets`/`ifHCOutOctets` (fallback 32-bit `ifInOctets`/`ifOutOctets`) để tính lưu lượng đường truyền `Mbps`.
3. **SmartCampus.Agent (Máy chủ & PC phòng máy):** Thu thập CPU (%), RAM (%), Dung lượng từng ổ đĩa (%), lưu lượng card mạng và trạng thái các Windows/Linux services quan trọng; gửi `POST /api/agent/metrics` kèm `X-Api-Key` theo chu kỳ 15–30s. Mất heartbeat quá `3 × chu kỳ` sẽ gắn nhãn **Stale** (không tự điền `0`).
4. **Lab/Simulation Mode:** Cho phép bật công tắc mô phỏng trên môi trường kiểm thử để sinh lưu lượng và giả lập sự cố nút/link mà không ảnh hưởng mạng thật.

#### Sơ đồ mạng kết hợp (Hybrid Discovery + Cytoscape.js)
- **Phát hiện gợi ý:** Quét trong các dải Subnet được Admin khai báo (ICMP Sweep + đọc ARP + truy vấn SNMP LLDP/CDP trên Switch). Kết quả mới nằm trong **Hàng đợi chờ duyệt (`PendingDiscoveries`)** để QTM quyết định thêm vào sơ đồ và gán vị trí/mã tài sản `PL/01`, không bao giờ tự ghi đè sơ đồ đang dùng.
- **Tương tác Canvas:** **Cytoscape.js** được tách trong JS module riêng (`topology-interop.js`), nhận lệnh cập nhật màu/nhãn từ Blazor theo delta thay vì render lại DOM; hỗ trợ kéo-thả lưu tọa độ `(PosX, PosY)`, nối liên kết thủ công, lọc theo Tầng/Phòng và nhấp vào thiết bị để mở ngăn kéo chi tiết.

#### Phân tích ảnh hưởng & Nén cảnh báo (BFS Root-Cause Analysis)
```mermaid
flowchart LR
    GW["Gateway / Máy chủ giám sát\n🟢 Nguồn duyệt BFS"] --> CORE["Core Switch Tầng 1\n🔴 Mất kết nối (Root Cause)"]
    CORE --> SW2["Switch Phòng Máy 201\n🟠 Bị cô lập (Suppressed)"]
    CORE --> AP1["Access Point Tầng 2\n🟠 Bị cô lập (Suppressed)"]
    SW2 --> PC1["20 Máy Lab 201\n🟠 Bị cô lập (Suppressed)"]
```
Khi một nút hoặc nhiều nút chuyển sang `Unreachable`, `TopologyEngine` chạy **BFS** từ nút gốc (`IsRootGateway = true`) trên tập các nút/cạnh đang hoạt động:
- Các nút không đến được nữa nhưng **có nút cha trực tiếp đang `Unreachable`** → gán trạng thái `Suppressed` và trỏ `RootCauseAlertId` về nút gốc gây đứt gãy.
- Nếu tồn tại **đường dự phòng (Redundant Link)** đang hoạt động tới nút đó → không đánh dấu cô lập.
- Trên sơ đồ: nút gốc nhấp nháy **Đỏ**, nhánh ảnh hưởng tô **Cam nhạt**, giúp QTM định vị ngay điểm hỏng và chỉ nhận **1 Email tổng hợp**.

---

### 4.4 Hệ thống Cảnh báo (Web + Email) & Giao diện phong cách OpManager

#### Luồng Cảnh báo & Email SMTP
- **Vòng đời cảnh báo:** `Open` → `Acknowledged` → `Resolved`. Các thiết bị đang bật cờ **Bảo trì (`Maintenance`)** tạm dừng kích hoạt Alert và Email.
- **Gửi Email qua MailKit:**
  - Chỉ gửi cho cảnh báo mức `Warning`/`Critical` là **Root Cause** (không gửi cho cảnh báo `Suppressed`).
  - **Chống spam (Cooldown):** Mỗi cặp `(DeviceId, TriggerRuleId)` tối đa 1 email trong khung thời gian cấu hình (mặc định 30 phút), kèm gửi **Email `[RESOLVED]`** khi sự cố phục hồi.
  - **Mẫu Email HTML chuẩn hóa:** Gồm mã thiết bị (`PL/01`), tên & IP, vị trí (`Tòa/Tầng/Phòng`), chỉ số vi phạm, số lượng/danh sách thiết bị bị ảnh hưởng theo sơ đồ và link mở trực tiếp trang chi tiết thiết bị.

#### 6 Khu vực giao diện cốt lõi (phong cách ManageEngine OpManager)
1. **Dashboard Tổng quan & NOC View:** Thẻ KPI trạng thái (Online/Warning/Critical/Maintenance, % Sức khỏe hạ tầng), biểu đồ **Apache ECharts** (Top CPU/RAM/Băng thông, lịch sử độ trễ Ping), bảng cảnh báo nóng có màu phân cấp và chế độ **NOC Fullscreen** treo màn hình phòng trực.
2. **Sơ đồ mạng (Network Topology):** Canvas Cytoscape.js kéo-thả, nhấp nháy cảnh báo trực tiếp, hiển thị lưu lượng Mbps trên liên kết, ngăn kéo xem nhanh thông số hoặc nhảy sang Lý lịch `BM/03`.
3. **Danh mục & Cây vị trí (`BM/01` & `BM/03`):** Bố cục 2 cột (Cây `Trường → Tòa → Tầng → Phòng` bên trái; bảng thiết bị có bộ lọc thông minh bên phải). Trang chi tiết thiết bị gồm 4 tab: *Hiệu năng*, *Lý lịch (`BM/03`)*, *Lịch sử sửa chữa/nâng cấp (`BM/02`)*, *Cảnh báo & Phiếu sự cố (`BM/04`)*.
4. **Cảnh báo & Phiếu xử lý sự cố (`BM/04`):** Bảng cảnh báo cập nhật tức thì qua SignalR, thao tác *Xác nhận (Acknowledge)* và nút **“Lập phiếu sự cố” (1-click)** tự đổ dữ liệu vào mẫu `BM/04`.
5. **Bảo trì định kỳ & Xuất biểu mẫu:** Nhắc lịch kiểm tra định kỳ/sắp hết bảo hành; xuất trực tiếp 4 biểu mẫu chuẩn **`BM.VP.03.04/01–04`** ra **Excel (`ClosedXML`)** và **PDF (`QuestPDF`)**.
6. **Phát hiện & Cài đặt (Admin/QTM):** Hàng đợi duyệt thiết bị mới, quản lý Template/Ngưỡng cảnh báo, cấu hình SMTP Email (+ nút *Gửi thử*), quản lý tài khoản 3 vai trò và `AuditLog`.

---

### 4.5 Xử lý lỗi, Trường hợp biên & Quản trị rủi ro

| Trường hợp biên / Rủi ro | Biện pháp xử lý trong thiết kế |
|---|---|
| **Mạng chập chờn (Flapping)** | Yêu cầu `3 lần lỗi liên tiếp` để mở cảnh báo và `2 lần đạt liên tiếp` để đóng (`Resolved`). |
| **Firewall chặn ICMP nhưng máy vẫn sống** | Nếu Ping thất bại nhưng Agent vẫn gửi heartbeat bình thường → trạng thái *“ICMP bị chặn (Agent Online)”*, không báo sập máy. |
| **Reset hoặc tràn bộ đếm SNMP (Counter Wrap)** | Nếu `byte2 < byte1` (Switch khởi động lại/tràn counter 32-bit) hoặc `Δt ≤ 0` → bỏ qua mẫu lỗi, không vẽ băng thông âm hoặc đỉnh giả. |
| **Đồ thị có vòng lặp / Đường dự phòng** | BFS luôn sử dụng tập `Visited` chống lặp vô hạn; chỉ nén cảnh báo khi không còn bất kỳ đường hoạt động nào từ nút gốc. |
| **Lỗi máy chủ SMTP / Mất Internet ra ngoài** | Đẩy email vào `Channel<EmailMessage>` nền với retry tối đa 3 lần (backoff); khi thất bại chỉ ghi log và hiện cảnh báo phụ trên Web, không làm gián đoạn Collector. |
| **Giới hạn 10 GB của SQL Server Express** | `RetentionJob` chạy 02:00 sáng: giữ raw 30 ngày, tổng hợp theo giờ 1 năm, xóa từng lô `DELETE TOP (5000)` để tránh khóa bảng và phình transaction log. |
| **Xung đột DOM giữa Blazor & Cytoscape.js** | Cô lập thẻ `<div id="topology-canvas">` không để Blazor re-render nội dung bên trong; truyền dữ liệu cập nhật trạng thái thuần JSON qua JS Interop. |

---

### 4.6 Bảo mật, Phân quyền & Chiến lược kiểm thử

#### Ma trận phân quyền RBAC

| Chức năng | Admin | Quản trị mạng (QTM) | Lãnh đạo |
|---|:---:|:---:|:---:|
| Xem Dashboard, NOC View, Topology, Hiệu năng | ✅ | ✅ | ✅ |
| Xem & Tải báo cáo / Xuất biểu mẫu `BM/01–04` | ✅ | ✅ | ✅ |
| Chỉnh sửa Topology, Duyệt thiết bị mới, Ack Cảnh báo | ✅ | ✅ | ❌ |
| Thêm/Sửa Danh mục (`BM/01`), Lý lịch (`BM/03`), Bảo trì (`BM/02`), Phiếu sự cố (`BM/04`) | ✅ | ✅ | ❌ |
| Quản lý Tài khoản, Phân quyền, Cấu hình SMTP, dải IP quét, Template/Ngưỡng | ✅ | ❌ | ❌ |

#### Kế hoạch kiểm thử (Testing Strategy)
1. **Unit Tests (`SmartCampus.Tests` — xUnit):**
   - Thuật toán BFS khoanh vùng trên đồ thị có chu trình, có link dự phòng và khi rút nút lõi.
   - Bộ tính băng thông SNMP khi counter reset/tràn và khi `Δt = 0`.
   - Bộ đánh giá Trigger chống flapping, nén cảnh báo thứ cấp và quy tắc cooldown Email.
2. **Integration Tests:**
   - Truy vấn EF Core + SQL Server, dọn dẹp dữ liệu `RetentionJob`.
   - Endpoint `/api/agent/metrics` (API Key hợp lệ/không hợp lệ, payload thiếu trường, vượt rate limit, timeout heartbeat).
   - Xuất file Excel (`ClosedXML`) và PDF (`QuestPDF`) kiểm tra đủ cột và định dạng tiếng Việt UTF-8 của `BM/01–04`.
3. **Lab & Acceptance Tests (Kiểm thử phòng máy thực tế):**
   - Chạy thực tế trên 1 máy chủ nội bộ + tối thiểu 1 máy Windows/Linux cài `SmartCampus.Agent` + 1 thiết bị mạng thật (hoặc VM/SNMP simulator).
   - Kịch bản ngắt kết nối nút cha: xác minh giao diện Topology đổi màu real-time trong < 30 giây, nhánh con chuyển `Suppressed`, hộp thư nhận đúng **1 Email Root Cause** và **1 Email `[RESOLVED]`** sau khi kết nối lại.

