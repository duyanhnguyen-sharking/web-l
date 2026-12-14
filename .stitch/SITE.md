# Smart Campus Monitor — Stitch Sitemap & Sync Reference

- **Stitch Project:** `Smart Campus Monitor — NOC & QT.VP.03.04`
- **Project ID:** `16062863827627310287`
- **Design System Asset:** `assets/298c5b9a41c746f2be4447955ac49e3f` (`Smart Campus Monitor NOC`)
- **URL:** https://stitch.withgoogle.com/projects/16062863827627310287

## Sitemap (12/12 màn hình đã đồng bộ lên lưới 3×4 trên Stitch)

### Hàng 1 — Giám sát Vận hành (NOC)
- [x] `01. Đăng nhập (RBAC 3 vai trò)` → `src/SmartCampus.Web/Components/Account/Login.razor`
- [x] `02. Tổng quan Hệ thống (Dashboard)` → `src/SmartCampus.Web/Components/Pages/Home.razor`
- [x] `03. Màn hình Trực NOC Fullscreen` → `src/SmartCampus.Web/Components/Pages/NocView.razor`
- [x] `04. Sơ đồ mạng Tương tác (Topology BFS)` → `src/SmartCampus.Web/Components/Pages/Topology.razor`

### Hàng 2 — Tài sản & Cảnh báo (QT.VP.03.04)
- [x] `05. Danh mục Thiết bị & Cây Vị trí (BM.VP.03.04/01)` → `src/SmartCampus.Web/Components/Pages/Devices.razor`
- [x] `06. Chi tiết Thiết bị 4 Tab (BM.VP.03.04/03)` → `src/SmartCampus.Web/Components/Pages/DeviceDetail.razor`
- [x] `07. Cảnh báo Hệ thống (Real-time & BFS)` → `src/SmartCampus.Web/Components/Pages/Alerts.razor`
- [x] `08. Phiếu Theo dõi & Xử lý Sự cố (BM.VP.03.04/04)` → `src/SmartCampus.Web/Components/Pages/Incidents.razor`

### Hàng 3 — Bảo trì, Báo cáo & Quản trị
- [x] `09. Bảo trì Định kỳ & Nâng cấp (BM.VP.03.04/02)` → `src/SmartCampus.Web/Components/Pages/Maintenance.razor`
- [x] `10. Trung tâm Xuất Biểu mẫu QT.VP.03.04 (Excel/PDF)` → `src/SmartCampus.Web/Components/Pages/Reports.razor`
- [x] `11. Khám phá Thiết bị & Chờ duyệt (Discovery)` → `src/SmartCampus.Web/Components/Pages/Discovery.razor`
- [x] `12. Quản trị Hệ thống, SMTP & Phân quyền RBAC` → `src/SmartCampus.Web/Components/Pages/Settings.razor`

## Quy trình đồng bộ ngược về Blazor sau khi thiết kế lại trên Stitch
Khi bạn chỉnh sửa xong giao diện trên Stitch (sửa màu/font trong Design System, tạo biến thể hoặc chỉnh bố cục từng màn hình), chỉ cần nhắn: **"kéo giao diện mới từ Stitch về Blazor"** — Agent sẽ đọc `.stitch/metadata.json`, gọi `stitch:get_screen` & `stitch:download_file` tải HTML/tokens mới nhất và cập nhật trực tiếp vào `CampusTheme.cs`, `app.css`, và các file `.razor` tương ứng mà giữ nguyên 100% logic C#/.NET 8 phía sau.

