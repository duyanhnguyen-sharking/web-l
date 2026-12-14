# Design System: Smart Campus Monitor — NOC & QT.VP.03.04

## 1. Visual Theme & Atmosphere
An authoritative, mission-critical **Dark NOC (Network Operations Center)** aesthetic inspired by **ManageEngine OpManager** and modern observability platforms. The atmosphere is **high-contrast, dense yet scannable, disciplined, and utilitarian-refined** — engineered for university IT operators monitoring live routers, switches, access points, servers, and campus lab workstations across 24/7 operations screens while also maintaining institutional clarity for Vietnamese `QT.VP.03.04` asset & maintenance governance forms.

All interfaces use deep slate-navy surfaces to eliminate screen glare in dim control rooms, crisp hairline borders for visual separation without clutter, luminous sky-cyan accents for interactive controls, and unmistakable semantic traffic-light hues for network health and BFS root-cause isolation.

## 2. Color Palette & Roles
* **Abyssal Slate Canvas (`#0B1120`):** Primary viewport background across all pages, providing deep, low-fatigue visual grounding.
* **Command Surface Slate (`#111827`):** Elevated panel and card surface for KPI tiles, data tables, chart containers, and side drawers.
* **Midnight Navigation Chrome (`#0F172A`):** Persistent left navigation drawer, top operational status bar, and table header surfaces.
* **Subtle Steel Hairline (`#1E293B`):** Crisp 1px borders separating cards, sidebar sections, table rows, and subtle input containers.
* **Muted Slate Border (`#334155`):** Stronger interactive strokes for form inputs, outlined buttons, and chart gridlines.
* **Pure Frost Ink (`#F1F5F9`):** Primary body typography, table cell primary values, and page titles.
* **Cool Pewter Slate (`#94A3B8`):** Secondary metadata, subtitles, timestamps, and chart axis labels.
* **Electric Sky Cyan (`#38BDF8`):** Primary interactive accent for active navigation states, primary focus rings, links, Ethernet topology edges, and primary chart lines.
* **Deep Cerulean Action (`#0284C7`):** High-contrast filled primary CTA buttons and brand identity gradients.
* **Operational Emerald (`#10B981`):** Healthy `Online` device status, fiber-optic topology links, live SignalR heartbeat indicator dot, and Excel export badges.
* **Caution Amber (`#F59E0B`):** `Warning` status, elevated latency/resource thresholds, Lab/Simulation Mode indicator chips, and periodic maintenance reminders.
* **Alert Crimson (`#EF4444`):** `Critical` Root-Cause network outages (paired with pulsing aura halos on topology maps), downed links, and PDF export badges.
* **Suppressed Tangerine (`#FB923C`):** Distinct dashed-border semantic cue exclusively for BFS-isolated downstream devices (`Suppressed`) so operators immediately distinguish root causes from secondary cascade impact.
* **Maintenance Cobalt (`#3B82F6`):** `Maintenance` mode status badges (paused alerting) and informational tags.
* **Telemetry Indigo (`#818CF8`):** Secondary telemetry series (RAM utilization charts) and Incident Ticket KPI accents.

## 3. Typography Rules
* **Primary UI Font (`Inter` / `Segoe UI`):** Clean geometric sans-serif for crisp Vietnamese diacritic rendering across headings, navigation labels, tables, and form controls.
  * Page Titles: Bold (`700`–`800`), `22px`–`24px`, tight tracking (`-0.01em`).
  * Section / Card Headers: Semi-Bold (`700`), `15px`–`16px`.
  * Navigation Group Overlines: Uppercase, Extra-Bold (`700`), `11px`, wide tracking (`0.08em`), muted at 60% opacity.
  * Body & Dense Table Cells: Regular/Medium (`400`–`600`), `13px`–`14px`.
* **Technical & Metric Font (`JetBrains Mono` / Tabular Numerals):** Applied strictly to IP addresses, MAC addresses, `PL.VP.03.04/01` asset codes (`SW-A1-01`, `SRV-A1-01`), KPI counters, latency (`ms`), bandwidth (`Mbps`), and timestamps with `tabular-nums` alignment so live SignalR updates never jitter.

## 4. Component Stylings
* **Navigation Shell:** Fixed left sidebar (`260px` wide) grouped into 3 clear uppercase sections (*GIÁM SÁT VẬN HÀNH (NOC)*, *TÀI SẢN & QT.VP.03.04*, *PHÁT HIỆN & CẤU HÌNH*) with active pill highlights and live badge counters on Alerts and Discovery; compact top app bar (`48px`–`56px`) with pulsing Emerald SignalR live dot, amber `Lab Mode` badge, NOC fullscreen shortcut, notification bell badge, Dark/Light theme switcher, and user role chip (`Admin`, `QTM`, `Lãnh đạo`).
* **KPI Cards:** Generously rounded cards (`12px` radius) on `#111827` surface with a distinctive `4px` left semantic accent stripe (`#10B981`, `#F59E0B`, `#EF4444`, `#3B82F6`, `#818CF8`), uppercase micro-label, bold `32px` tabular KPI metric, and concise contextual sub-caption.
* **Data Tables:** High-density enterprise tables with subtle horizontal row dividers (`#1E293B`), hover elevation highlights, clickable cyan asset code links, pill-shaped status chips, and compact right-aligned action icon buttons.
* **Topology Canvas:** Dotted engineering grid background (`24px` dot matrix) hosting rounded-square device nodes (`64px` with custom crisp SVG hardware icons, `3px` status-colored borders, pulsing crimson outer halo for Critical Root Cause, dashed tangerine border for BFS Suppressed downstream nodes) connected by curved bezier fiber/ethernet edges with inline monospace `↓In / ↑Out Mbps` pill labels.
* **Buttons & Pills:** Subtly rounded rectangular buttons (`8px`–`10px` radius) in filled primary, subtle outlined semantic variants, and compact pill-shaped status tags (`rounded-full`) with translucent tinted backgrounds (`16%` opacity) and crisp borders.
* **Inputs & Filters:** Compact outlined dark inputs (`#0F172A` interior, `#334155` stroke, `8px` radius) with clear labels, search adornments, and instant dropdown filters.

## 5. Layout Principles
* **Persistent App Chrome:** Consistent sidebar + top status bar across all 11 authenticated screens (only Login and Access Denied use a centered focused card over a subtle radial midnight gradient).
* **12-Column Responsive Grid:** Generous `16px`–`24px` gutters; KPI summaries sit in a crisp top 6-column horizontal strip, followed by asymmetric analytical splits (`7:5` or `8:4` for charts + tables, `3:9` for Location Tree + Device Catalog, `9:3` for Topology Canvas + Inspector Drawer).
* **Vietnamese Enterprise Clarity:** All labels, breadcrumbs, status badges, and `QT.VP.03.04` form headers (`BM.VP.03.04/01`, `BM/02`, `BM/03`, `BM/04`, `PL.VP.03.04/01`) are written in authentic, natural Vietnamese technical terminology.

