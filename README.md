# Smart Campus Network Monitoring & IT Asset Management

Hệ thống web **Giám sát hạ tầng mạng nội bộ & Quản lý hồ sơ thiết bị CNTT nhà trường**, lấy cảm hứng giao diện từ **ManageEngine OpManager**, tham khảo mô hình *Host / Template / Item / Trigger / Problem* của **Zabbix**, và tích hợp đầy đủ quy trình tài sản/bảo trì theo chuẩn **`QT.VP.03.04`** (`PL.VP.03.04/01`, `BM.VP.03.04/01–04`).

---

## 1. Kiến trúc & Cấu trúc Solution

Xây dựng theo mô hình **Modular Monolith** bằng **C# / .NET 8** + **Microsoft SQL Server** (Express/Standard/Developer):

| Project | Vai trò | Công nghệ trọng tâm |
|---|---|---|
| `src/SmartCampus.Core` | Entities hợp nhất (Single Source of Truth), Enums, Policies RBAC, Engine thuần domain (`TopologyAnalyzer` BFS, `SnmpBandwidthCalculator`, `TriggerEvaluator`, `AssetCodeGenerator`). | .NET 8 Class Library |
| `src/SmartCampus.Infrastructure` | EF Core 8 `AppDbContext` + Migrations (SQL Server), Data Protection API mã hóa SMTP/SNMP, SHA-256 Agent API Key, dịch vụ CRUD `QT.VP.03.04`, MailKit SMTP & xuất Excel/PDF. | `EF Core 8`, `MailKit`, `ClosedXML`, `QuestPDF` |
| `src/SmartCampus.Collector` | Các dịch vụ nền: `PingCollectorService`, `SnmpCollectorService`, `SimulationCollectorService`, `AlertEvaluationService`, `EmailDispatcherService`, `DiscoveryService`, `RetentionJob`. | `Lextm.SharpSnmpLib`, `Channels`, `BackgroundService` |
| `src/SmartCampus.Web` | Giao diện Blazor Interactive Server (6 phân hệ OpManager), Minimal API `/api/agent/*` (Rate Limited) & `/api/exports/*`, JS Interop chạy 100% offline LAN (`wwwroot/lib/`). | `ASP.NET Core 8`, `MudBlazor 7`, `Cytoscape.js`, `Apache ECharts` |
| `src/SmartCampus.Agent` | Worker Service gọn nhẹ cài trên Server/PC Windows & Linux thu thập CPU, RAM, từng ổ đĩa, lưu lượng NIC & trạng thái OS services. | `.NET 8 Worker`, `WindowsServices`, `Systemd` |
| `tests/SmartCampus.Tests` | Bộ kiểm thử đơn vị & tích hợp tự động (BFS, SNMP counter wrap, anti-flapping, Agent API, RetentionJob, Excel/PDF `BM/01–04`, E2E & RBAC). | `xUnit`, `FluentAssertions`, `WebApplicationFactory` |

---

## 2. Khởi chạy nhanh (Quick Start)

### Yêu cầu môi trường
- **.NET 8 Runtime / .NET 8+ SDK**
- **Microsoft SQL Server** (Express, Developer hoặc LocalDB)

### Bước 1: Cấu hình chuỗi kết nối (nếu cần)
Mặc định trong `src/SmartCampus.Web/appsettings.json` kết nối tới SQL Server instance cục bộ `.` bằng Windows Authentication:
```json
"ConnectionStrings": {
  "DefaultConnection": "Server=.;Database=SmartCampusMonitor;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True"
}
```
*(Nếu dùng SQL Express, đổi `Server=.` thành `Server=.\SQLEXPRESS` hoặc `Server=(localdb)\MSSQLLocalDB`.)*

### Bước 2: Chạy ứng dụng Web & Collector
```powershell
dotnet run --project src/SmartCampus.Web --urls http://localhost:5080
```
Khi khởi chạy lần đầu, hệ thống tự động chạy EF Core Migration và khởi tạo dữ liệu mẫu cho **Tòa nhà A** (12 thiết bị chuẩn mã `PL.VP.03.04/01`, 11 liên kết sơ đồ mạng, 3 Template giám sát, nhật ký bảo trì & phiếu sự cố mẫu).

Mở trình duyệt tại: **`http://localhost:5080`**

### Bước 3: Chạy `SmartCampus.Agent` thu thập metric máy thật (tùy chọn)
```powershell
dotnet run --project src/SmartCampus.Agent
```
`appsettings.json` của Agent đã trỏ sẵn tới `http://localhost:5080` bằng dev API Key của máy chủ `SRV-A1-01`. Chỉ sau ~5 giây, CPU/RAM/Ổ đĩa/NIC thực của máy sẽ cập nhật trực tiếp vào thiết bị `SRV-A1-01`.

---

## 3. Tài khoản mặc định (3 vai trò RBAC)

| Vai trò | Email | Mật khẩu | Quyền hạn chính |
|---|---|---|---|
| **Admin hệ thống** | `admin@campus.local` | `Admin@123` | Toàn quyền + Cài đặt SMTP, dải Subnet, Lab Mode, Template/Ngưỡng, Tài khoản & AuditLog |
| **Quản trị mạng (QTM)** | `qtm@campus.local` | `Qtm@123` | Vận hành giám sát, sửa Topology, duyệt Discovery, Ack cảnh báo, quản lý BM/01–04 |
| **Lãnh đạo** | `lanhdao@campus.local` | `LanhDao@123` | Chỉ đọc: xem Dashboard, NOC View, Topology, Lý lịch & xuất Excel/PDF BM/01–04 |

---

## 4. Kiểm thử & Trình diễn Lab/Simulation Mode

### Chạy toàn bộ bộ test tự động
```powershell
dotnet test SmartCampusMonitor.sln
```

### Kịch bản kiểm thử BFS khoanh vùng sự cố không cần rút cáp thật
1. Đăng nhập tài khoản **Admin** hoặc **QTM** (mặc định đang bật **Lab Mode**).
2. Vào **Sơ đồ mạng (`/topology`)**, nhấp vào nút **`SW-A1-01` (Core Switch Tầng 1)** → chọn **“Mô phỏng mất kết nối (Lab)”**.
3. Sau ~2 giây:
   - Nút `SW-A1-01` chuyển **Đỏ nhấp nháy** (Root Cause).
   - Toàn bộ nhánh phụ thuộc phía sau (`SW-A2-01`, `SW-A201-01`, `AP-A2-01`, `PC-A201-01..03`, ...) tự động chuyển **Cam nét đứt (`Suppressed`)**.
   - Trang **Cảnh báo (`/alerts`)** gom đúng **1 cảnh báo Root Cause** (và xếp đúng 1 Email tổng hợp nếu SMTP đang bật), cho phép **1-click “Lập phiếu BM/04”**.
4. Nhấn **“Khôi phục Lab”** để xác nhận toàn bộ sơ đồ chuyển xanh (`Online`) và tự đóng cảnh báo (`Resolved`).
5. Để chuyển sang giám sát mạng LAN thật (ICMP Ping + SNMP v2c/v3 AuthPriv + LLDP/CDP Discovery + Agent), vào **Cài đặt (`/settings`)** → tắt công tắc **Lab/Simulation Mode**.

---

## 5. Triển khai Windows Service thực tế

- **Cài đặt máy chủ Web + Collector:**
  ```powershell
  .\scripts\install-web.ps1 -ListenUrl "http://0.0.0.0:5080" -ConnectionString "Server=.\SQLEXPRESS;Database=SmartCampusMonitor;Trusted_Connection=True;TrustServerCertificate=True;"
  ```
- **Triển khai `SmartCampus.Agent` bằng đúng 1 file `.exe` duy nhất (1-Click Self-Install + Auto-Enrollment + Self-Update SHA-256):**
  1. **Trên máy quản trị (tạo gói mẫu 1 lần — tự động đưa vào máy chủ Web):**
     ```powershell
     .\scripts\build-agent-package.ps1 -Runtime win-x64
     ```
     Lệnh này tự tạo file đơn độc lập tại `src\SmartCampus.Web\App_Data\agent-templates\SmartCampus.Agent.win-x64.exe` (và bản sao kèm script tại `publish\agent-win-x64\`).
  2. **Cách A — Cài hàng loạt cho nhiều máy bằng 1 file `.exe` Tự đăng ký (Khuyến nghị):**
     - Trên trang Web NOC → **Thiết bị (`/devices`)** → nhấn **“Tải Agent tự đăng ký (.exe)”** (chọn Vị trí mặc định, Loại thiết bị, URL máy chủ NOC).
     - Copy đúng **1 file `SmartCampus-Agent-AutoEnroll-*.exe`** sang các máy đích và **nhấp đúp** (hoặc chạy `SmartCampus-Agent-AutoEnroll-A201.exe /silent` qua Active Directory GPO).
     - Agent tự xin quyền UAC → tự gọi `/api/agent/enroll` đăng ký thiết bị & lấy `X-Api-Key` riêng → tự cài vào `C:\Program Files\SmartCampusAgent` → tự khởi chạy Windows Service `SmartCampusMonitorAgent`.
  3. **Cách B — Tải 1 file `.exe` gắn sẵn khóa cho 1 máy cụ thể:**
     - Mở chi tiết thiết bị ở `/devices/{id}` (chế độ `PingAndAgent`) → nhấn **“Tải Agent (.exe)”** → copy sang máy đích và nhấp đúp.
  4. **Tự động cập nhật (Self-Update) & Gỡ bỏ:**
     - Khi có phiên bản `SmartCampus.Agent` mới (`<Version>` cao hơn), chỉ cần chạy lại `.\scripts\build-agent-package.ps1` trên máy chủ Web — toàn bộ Agent đang chạy sẽ tự kiểm tra `/api/agent/version`, tải binary, xác thực khớp **SHA-256** và tự nâng cấp dịch vụ.
     - Gỡ cài đặt trên máy đích: chạy `"C:\Program Files\SmartCampusAgent\SmartCampus.Agent.exe" --uninstall` hoặc `.\uninstall-agent.ps1`.

