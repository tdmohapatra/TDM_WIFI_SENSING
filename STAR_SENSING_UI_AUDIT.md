# STAR_SENSING — UI/UX Audit Report & V3 Option B Implementation Log

**Audit date:** 2026-12-26  
**Status:** **V3 Option B (Futuristic RF Command Center) Implemented & Visually Verified** (see [Section 14](#14-v3-option-b-implementation--verification-log) for exact changes, build/test results, and before/after screenshots).  
**Target build:** `.NET 10` (`net10.0-windows10.0.19041.0`, WPF, `CommunityToolkit.Mvvm 8.4.2`, `ScottPlot.WPF 5.1.58`, `SkiaSharp.Views.WPF 3.119.4`)  
**Historical baseline:** Sections 1–12 preserve the original strictly read-only V2 audit findings as captured on Windows 11 (`10.0.26300`, `1936×1048` maximized window) against the live Engine (`:5050`) and Python ML server (`:5051`).

> **Legend used throughout this report**
> - **[Verified]** — Confirmed directly from source code and/or live rendered screenshots.
> - **[Recommendation]** — Proposed improvement (not currently implemented).
> - **[Assumption]** — Reasonable inference pending confirmation.
> - **[Runtime-Verify]** — Requires interactive manual testing (e.g., drag/orbit/resize/high-DPI/SQL replay).

---

## 1. Executive Summary

STAR_SENSING already has a remarkably rich **functional core** across seven WPF tabs — live Wi-Fi telemetry, a rotating radar sweep, a 3D AP/zone Area Map with bearing calibration, a 3D Spatial Heatmap with long-term memory and disturbance layers, a 3D waveform ribbon viewer with PNG stitching, a Motion gauge/replay console, and a local `netsh` WLAN Operations utility.

However, from a **visual design, readability, and usability standpoint**, the application currently feels like a **developer prototype with severe theming defects** rather than a cohesive desktop instrument:

1. **White-Window Root Cause [Verified]:** `Themes/DarkTheme.xaml` puts `Background="#0a0e27"` inside an implicit `Style TargetType="Window"`. In WPF, implicit styles do **not** apply to subclasses (`StarSensing.Dashboard.Views.MainWindow`), and `MainWindow.xaml` sets no `Background`. As a result, the header bar, tab strip, active tab backgrounds, and `SignalMonitorView`'s transparent `ListView` all render **blinding pure white (`#FFFFFF`)**.
2. **Invisible / Unreadable Text [Verified]:**
   - Every **active `TabItem` header** renders `#FFFFFF` text on a `#FFFFFF` background (completely invisible).
   - `NetworkOpsView`'s `AvailableNetworks` `ListView` renders **dark navy/black foreground text on `#10173a`** (barely readable).
   - `SignalMonitorView` MOTION KPI card collides text: `ML confidenceLSTM 78% · CNN 30%`.
   - `SignalMonitorView` `Direction` column truncates every single row at `Width="90"`.
3. **Unstyled WPF Chrome & Light-Mode Charts [Verified]:** `DarkTheme.xaml` only styles `Window`, `ProgressBar`, and `CheckBox` (10 HEX values total), while **267 hardcoded HEX values** are scattered across individual views/code-behind. `TabControl`, `Button`, `TextBox`, `PasswordBox`, `ListView`, `DataGrid`, `Slider`, `ScrollViewer`, `Expander`, and **both `ScottPlot` charts** (`Heatmap` Channel Waterfall and `Motion` Timeline) fall back to default light Windows chrome / pure white backgrounds.
4. **3D Scale & Clutter Bugs [Verified]:**
   - In **Spatial 3D Heatmap**, `NormToWorld` maps normalized `[0,1]` coordinates (encoded at `MaxViewportMeters = 50 m`) onto `_viewportMeters` (`6 m` default), causing a zone labeled **`10.31 m`** to render near **`~1.2 m`** from `YOU` with overlapping origin labels.
   - In **Area Map**, selecting all **`603` identified APs** by default floods the viewport with a dense ring of overlapping red sticks, pulses, and semi-transparent attenuation walls.
   - In **SolidView**, flat ribbons stretch a few samples across the full `30 s` axis with colliding labels and right-edge clipping.
5. **High-Value Low-Risk Path Forward:** Stay on **WPF + SkiaSharp + ScottPlot** — no rendering-engine replacement is needed. Fixing the centralized `DarkTheme.xaml` resource dictionary, setting `MainWindow` background explicitly, fixing the Spatial 3D coordinate projection bug, throttling/virtualizing large AP sets, and adopting **Option B (Refined Futuristic RF Command Center)** will transform the product dramatically with moderate effort.

---

## 2. Current UI Architecture

### Verified Project & Shell Structure
- **Project:** `src/StarSensing.Dashboard/StarSensing.Dashboard.csproj` (`WinExe`, `net10.0-windows10.0.19041.0`, `UseWPF=true`, `Nullable=enable`).
- **Entry point:** `App.xaml` sets `StartupUri="Views/MainWindow.xaml"` and merges only `Themes/DarkTheme.xaml`.
  - **Orphaned file [Verified]:** `src/StarSensing.Dashboard/MainWindow.xaml` (and `.cs`) exists at the project root as an empty `800×450` template and is unused.
- **Window shell (`Views/MainWindow.xaml`):**
  - `Height="1040" Width="1920" WindowState="Maximized"`, no `MinWidth` / `MinHeight`.
  - Row 0 (`Auto`): Title `"STAR_SENSING Dashboard"` + right-aligned `Sound` `CheckBox`.
  - Row 1 (`*`): Standard WPF `TabControl` hosting 7 `TabItem`s (no icons, no sidebar, no grouping).
  - Row 2 (`30px`): Single horizontal `TextBlock` status bar bound to `MainViewModel.ConnectionStatus`.
  - `Views/MainWindow.xaml.cs` registers a **global routed `Button.ClickEvent` handler** playing a synthesized `45 ms` click WAV on every button click in the app, and disposes `MainViewModel` on `Closed`.
- **ViewModel & shared services (`ViewModels/MainViewModel.cs`):**
  - Instantiates shared singletons directly (no DI container): `GrpcClientService`, `BearingStoreService`, `NetworkFilterManager`, `MeasurementStreamService`, `EnvironmentStreamService`, `SensingDataService`, `CompassService`, `TimeRangeService`, `HistoricalTimelineService`.
  - No `IDialogService`, no navigation abstraction, no centralized toast/error banner service.
  - Note: `DarkTheme.xaml` does **not** have an `app.manifest` specifying custom DPI settings; DPI awareness relies on `.NET 10` WPF defaults **[Runtime-Verify on 125%–200% displays]**.

### Live Captured Screenshots (`.NET 10` Dashboard, 1936×1048)

| Tab | Screenshot |
|---|---|
| **Signal Monitor** | ![Signal Monitor](docs/ui_audit_screenshots/signal_monitor.png) |
| **Heatmap (Channel)** | ![Heatmap Channel](docs/ui_audit_screenshots/heatmap.png) |
| **Heatmap (Spatial 3D)** | ![Heatmap Spatial 3D](docs/ui_audit_screenshots/heatmap_spatial_3d.png) |
| **Radar** | ![Radar](docs/ui_audit_screenshots/radar.png) |
| **Area Map** | ![Area Map](docs/ui_audit_screenshots/area_map.png) |
| **SolidView** | ![SolidView](docs/ui_audit_screenshots/solidview.png) |
| **Motion** | ![Motion](docs/ui_audit_screenshots/motion.png) |
| **Operations** | ![Operations](docs/ui_audit_screenshots/operations.png) |

---

## 3. Seven-Tab UI Inventory & Deep Analysis

### Summary Inventory Table

| Tab Name | View File(s) | ViewModel File | Rendering Tech | Current Layout | Major Controls | Existing Visualizations | Known UI Problems [Verified] | Recommended Improvements |
|---|---|---|---|---|---|---|---|---|
| **Signal Monitor** | `Views/SignalMonitorView.xaml` (`.cs`) | `SignalMonitorViewModel.cs` | WPF `ListView`, `DataGrid`, `UniformGrid` | Header → 9-col KPI strip → Search + Save Location → Nested 2-tab table | Select/Deselect All, `50ms`/`100ms`, Refresh, Reload Page, SearchBox, Location name + Save | None (chart properties in VM are unused in XAML) | White `ListView`; `confidenceLSTM` collision; truncated `Direction` col (90px); 9-col strip overflows narrow screens; unused VM chart props; `603` rows ungrouped | Dark-theme tables + tabs; widen `Direction` & add chips; reduce KPIs to 5–6 grouped cards; wire optional compact RSSI sparkline/chart or remove dead VM props |
| **Heatmap** | `Views/HeatmapView.xaml` (`.cs`) | `HeatmapViewModel.cs` | ScottPlot (`Channel`) + SkiaSharp (`Spatial 3D`) | 2-row toolbar → Canvas + collapsible `250px` right panel (Spatial only) | Channel/Spatial 3D, `50ms`, Refresh Positions, Fullscreen, Live/History, `5m/15m/30m/1h/24h`, Play/Pause/Stop/Reload, Scrub slider, Zoom/Reset, Range slider, 4 layer checkboxes, Confidence & Trail sliders, Ping zone, Clear memory | 2.4 GHz 14-ch RSSI waterfall (Turbo); 128×128 3D floor grid, animated quads, memory layer, trails, hotspots, zone columns, disturbances, ping beam | White ScottPlot chart; `NormToWorld` scale mismatch (`10.31m` plotted near `~1.2m`); overlapping center labels; blocky 20×20 heat quads; unstyled white checkboxes/sliders; `50ms` label contradicts `0.24 Hz` readout | Fix `NormToWorld` to use `MaxViewportMeters`; dark-theme ScottPlot; smooth radial heatmap texture; collision-safe label leader lines; move floating overlay to clean right rail |
| **Radar** | `Views/RadarView.xaml` (`.cs`) | `RadarViewModel.cs` | SkiaSharp `SKElement` | Slim 1-row header → Full canvas | None (display only; global Sound toggle affects WAV chimes) | Rotating cyan sweep gradient, 4 concentric RSSI rings, variance-scaled blips, SSID labels (> `-70 dBm`) | Huge empty margins; `Targets: 8` vs `603` known; overlapping labels (`Airtel_Soubhagya Naik` / `JioFiber-DbpeN_5G`); missing `dBm` units; zero controls | Add compact right info strip (target list + Legend + Sweep/Filter/Audio controls); add `dBm` & cardinal labels; label collision avoidance |
| **Area Map** | `Views/AreaMapView.xaml` (`.cs`) | `AreaMapViewModel.cs` | SkiaSharp `SKElement` (`1559` lines) | Header toolbar → 3D canvas (+ floating zoom stack) + fixed `380px` right rail + footer hint | `50ms`/`100ms`, Live, `3D + APs`/`Motion only`, Selected/All/Connected, `+`/`−`/Fit/Reset/Labels, Calibration expander (mode, layers, threshold, slider, Save, Compass), Zones list | Radial rings, compass, direction rays, AP towers, pulses, attenuation walls, motion discs/columns, purple disturbance rings, hover tooltips | Extreme clutter with `603` selected APs; no Replay controls despite VM support; `NorthOffsetDeg` & `CompassStatus` hidden (no UI); unspaced `ModerateActivity`; wall graphic implies confirmed geometry; dead `_signals` dict | Default to top-N / Online-only APs; expose `NorthOffsetDeg` & `CompassStatus`; add Replay bar; replace wall shapes with translucent RF attenuation bands; fix 3D floor-plane raycast for Ctrl+drag |
| **SolidView** | `Views/SolidView.xaml` (`.cs`) | `SolidViewViewModel.cs` | SkiaSharp `SKElement` | Single-row toolbar → Full 3D canvas → Status line | `100ms`–`10m` window presets, Load History, Copy Data, Save PNG, Stitch Saved, Open Folder | Projected 3D ribbon lanes colored by RSSI, floor grid, crest lines, PNG snapshot & grid stitcher | Tall flat ribbons on sparse buffers; overlapping labels (`ACT-ai…` / `Airtel…`); right-edge clipping; 13-control toolbar overflows narrow screens; silent clipboard/export UX | Wrap/group toolbar; render markers/faded floor ribbons until `>= 3` samples exist; collision-safe label tags; add reset camera button & folder confirmation toast |
| **Motion** | `Views/MotionView.xaml` (`.cs`) | `MotionViewModel.cs` | SkiaSharp arc gauge + ScottPlot timeline | 2-column grid (`1.2*` / `1*`): Left (Gauge `2*`, Chart `1*`), Right (9 rows) | `50ms`/`100ms`, Micro-change slider, **2× Reload SQL**, Live/History, `5m/30m/1h`, Play/Pause/Stop, Replay scrub slider, Events list | Glowing Skia arc gauge (0–100%), ScottPlot time-series chart, classification headline, zones list, event log | White ScottPlot; **duplicate `Reload SQL` buttons**; `Latency: 0ms` dead binding; dark unreadable text on `5m/30m/1h`; white `ScrollBar` & `Slider`; missing `15m`/`24h`; competing `DataStreamer` vs `Clear()+Scatter` | Dark-theme ScottPlot & WPF controls; remove duplicate button; bind real latency; unify `TimeRange` bar (`5m/15m/30m/1h/24h`); use single `DataStreamer`/buffer cleanly |
| **Operations** | `Views/NetworkOpsView.xaml` (`.cs`) | `NetworkOpsViewModel.cs` | WPF `ListView`, `PasswordBox`, `TextBox` | Header card → Nested 3-tab control (`Scan & Connect`, `Saved Profiles & Passwords`, `Network Tools`) | Scan, Refresh Profiles, Disconnect, Connect, Load saved password, Show/Toggle password, Connect from profile, 6 diagnostic buttons, Ping target + Ping | Inline signal-percent progress bars (`0–100px`) | **Unreadable dark text on `#10173a` `ListView`**; invisible white active nested tab header; `PasswordBox` never shows password loaded from profile; `PingTarget` unvalidated shell arg | Dark-theme `ListView`/`TabItem`/`Button`; fix password reveal feedback in Connect form; add IP/hostname validation for Ping; add copy-output button in Network Tools |

### Per-Tab Detailed Notes (Items A–L Coverage)

1. **Signal Monitor**
   - *Layout/Controls/Styling [Verified]:* 4-row `Grid`; 9-column `UniformGrid` KPI strip (`KpiCard`: `#121a40`, border `#243064`, `CornerRadius="10"`); search box (`#10173a`); location save row; nested `TabControl` (`Live Devices` `ListView` + `History` `DataGrid`).
   - *Data bindings [Verified]:* `NetworkCount`, `OnlineCount`, `OfflineCount`, `UptimeText`, `RefreshCount`, `SecondsToRefresh`, `LastRefreshText`, `MotionConfidencePct`, `LstmMotionPct`, `CnnActivityPct`, `StabilityPct`, `AnomalyCount`, `ActiveZoneCount`, `AvgCrossCorrelation`, `SearchText`, `LocationName`, `SaveStatusText`, `LiveNetworks`, `Networks`.
   - *Unused VM state [Verified]:* `ShowChartMapBackground`, `ChartMapOpacity`, `IsChartVisible`, `IsLiveVisible`, `IsHistoryVisible`, `LoadHistoryAsync`, and `OnDataReceived` have **no chart control** in `SignalMonitorView.xaml`. `MatchesSearch` checks `DirectionText`/`ModelText` which are mostly `Unknown model` or `Estimated`.
   - *Animations:* None (2s prune timer + 1s uptime timer).
   - *Performance:* `Networks` holds `603` items in a flat `DataGrid`/`ListView`; sorting `LastSeen` on live updates can cause repeated refresh overhead on large lists. **[Runtime-Verify]**

2. **Heatmap**
   - *Layout/Controls/Styling [Verified]:* 2-row header (`#CC0a0e27`) with mode + replay controls; content grid switching between `ScottPlot:WpfPlot` (`ChannelPlot`) and Skia `SpatialCanvas` + `250px` right panel (`Detection Blocks` + `Learned areas`).
   - *Interactions:* Orbit (left-drag), pan (right/Shift-drag), wheel zoom (`0.1 m–50 m`), double-click reset, fullscreen collapse, zone selection, animated probe ping wave.
   - *Animations:* `33ms` `_spatialTimer` drives scanning pulse rings, quad breathing, 3-ring zone pulses, ping wave, and trail aging.
   - *Bugs [Verified]:*
     - `NormToWorld` uses `_viewportMeters` instead of `MaxViewportMeters`, breaking visual ring-to-meter correspondence whenever `_viewportMeters != 50`.
     - `ChannelPlot.Refresh()` fires inside `ViewModel_OnDataReceived` even while `SpatialMode == true` (`ChannelPlot` collapsed).
     - `OnSpatialMouseDown` checks `e.ChangedButton == Left && e.ClickCount >= 2` *after* `if (e.LeftButton == Pressed)`, making double-click reset **unreachable**!
     - `TextBlock` headers show `50ms` even though fresh RF rate is `0.24 Hz`.

3. **Radar**
   - *Layout/Controls/Styling [Verified]:* 1-row `#CC0a0e27` banner + `SKElement` filling remainder (`#0d1117` — different dark tone from `#0a0e27`).
   - *Interactions:* **Zero** mouse/zoom/click/filter interactions.
   - *Animations:* `33ms` sweep angle (`+2°` per tick = ~6 s/revolution), radial glow near sweep edge.
   - *Data gap [Verified]:* Uses `m.Bssid.GetHashCode()` (non-deterministic across .NET runs due to randomized string hashing!) rather than `SelectableNetwork.EstimateBearingFromBssid` or calibrated `BearingStoreService` bearings! Blip angles scramble every restart.

4. **Area Map**
   - *Layout/Controls/Styling [Verified]:* `#060912` shell around `#0a0e27` canvas, floating zoom stack, fixed `380px` right rail with collapsed `Direction calibration & layers` expander, `24px` bottom hint bar.
   - *Interactions:* Orbit, Shift/right/middle-drag pan, anchor-preserving wheel zoom (`0.1–60 m`), double-click fit, hover tooltips (AP & zone), Ctrl+drag or calibration-mode click.
   - *Animations:* `33ms` `_renderTimer` drives 5 traveling pulse dots per link, expanding motion rings, aura pulse.
   - *Bugs [Verified]:*
     - With `603` APs selected (`area_map.png`), `DrawSignalLinks` draws every AP link, stick, pulse, and attenuation wall simultaneously with no cap or online-only default.
     - `ApplyBearingFromMouse` computes 2D screen angle around `YOU` instead of intersecting the 3D ground plane — inaccurate when tilted (`_elev < 1.57`).
     - `DrawInterferenceStructures` renders vertical solid-filled "walls" labeled `Atten XdB @ Ym`, visually contradicting conservative RF disturbance labeling.
     - `DrawMotionZones` and `DrawZones` duplicate rendering logic.
     - `AreaMapViewModel` exposes `NorthOffsetDeg`, `CompassStatus`, `Timeline`, and `TimeRange`, but **none** are bound in `AreaMapView.xaml`.
     - Footer legend formats `EnvironmentClass` directly without replacing camelCase (`ModerateActivity`).
     - `_signals` dictionary and `ViewModel_OnMeasurementsReceived` update unused cached objects.

5. **SolidView**
   - *Layout/Controls/Styling [Verified]:* Single-row `StackPanel` (`#CC0a0e27`) with 13 controls + inline status text; `#070a1f` Skia canvas; `24px` footer.
   - *Interactions:* Left-drag orbit, wheel zoom (`0.3×–6×`), Load History backfill, Copy CSV, Save PNG, Stitch Saved PNGs, Open Folder.
   - *Animations:* `33ms` unconditional `_renderTimer` redrawing continuously.
   - *Issues [Verified]:* No Reset Camera / Pan; no horizontal overflow wrapping in toolbar (`13` items + long ML summary string); sparse samples stretched edge-to-edge across the entire time window; severe label overlap in `solidview.png`; `Save PNG` / `Stitch Saved` have no file dialog or confirmation preview.

6. **Motion**
   - *Layout/Controls/Styling [Verified]:* `#151a3d` flat background, 2 columns (`1.2*` / `1*`), left Skia arc gauge (`2*`) + white ScottPlot chart (`1*`), right 9-row stack with unstyled buttons/sliders/listbox.
   - *Interactions:* `50ms`/`100ms`, sensitivity slider, Live/History, `5m/30m/1h`, Play/Pause/Stop, Reload SQL (×2), scrub slider.
   - *Issues [Verified]:* `StreamLatencyMs` is never written (`0ms` forever); two competing chart render paths (`DataStreamer` on state tick + `Plot.Clear()` + `Scatter` every 2s); unstyled white `Slider`, `ScrollBar`, and `ScottPlot`; `Reload SQL` duplicated; missing `15m`/`24h` presets; `0 frames · Live` displays an active `▶ Play` button with no empty-state explanation.

7. **Operations**
   - *Layout/Controls/Styling [Verified]:* Top header card + nested `TabControl` (3 sub-tabs). Uses `#10173a` panels, `#070a1c` console output (`Consolas 12px` `#9fe8c8`), inline green signal bars (`#43e3a0`).
   - *Interactions:* Scan, connect/disconnect, list profiles, reveal stored key (`netsh ... key=clear`), load profile key, 6 preset diagnostic commands, ping.
   - *Issues [Verified]:* Unreadable dark text inside `AvailableNetworks` `ListView` (`operations.png`); white active nested tab header; `PasswordBox` does not visually populate when `Load saved password` sets `vm.Password`; no confirmation/copy button for password or console output; no `Enter` key binding on Ping textbox; `PingTarget` is not validated/sanitized before passing to `ping.exe`.

---

## 4. Current Design System (Verified Audit)

### Centralized vs. Hardcoded Styling
- **`Themes/DarkTheme.xaml`:** **10** HEX literals; **3** implicit styles (`Window`, `ProgressBar`, `CheckBox`).
- **Views & code-behind:** **267** hardcoded HEX literals across 12 files:
  - `HeatmapView.xaml` (44), `NetworkOpsView.xaml` (39), `AreaMapView.xaml.cs` (38), `AreaMapView.xaml` (35), `HeatmapView.xaml.cs` (32), `SignalMonitorView.xaml` (24), `MotionView.xaml` (17), `RadarView.xaml.cs` (14), `MotionView.xaml.cs` (13), `SolidView.xaml.cs` (7), `SolidView.xaml` (6), `RadarView.xaml` (2).
- **Missing centralized styles:** `TabControl`, `TabItem`, `Button`, `TextBox`, `PasswordBox`, `ListView`, `GridViewColumnHeader`, `ListBox`, `DataGrid`, `DataGridColumnHeader`, `Slider`, `ScrollViewer`, `ScrollBar`, `Expander`, `ToolTip`, `Separator`, `ScottPlot` theme helper.

### Exact Observed Color Palette (56 Unique HEX Values)
- **Backgrounds (inconsistent near-blacks/navies):** `#050816`, `#050818`, `#060912`, `#070a1c`, `#070a1f`, `#0a0e27` (theme `BgColor`), `#0a1028`, `#0d1117` (Radar), `#10173a`, `#121a40`, `#151a3d` (theme `PanelBgColor`), `#1a1f4e`, `#1a2050`, `#1e2545`, plus translucent `#cc0a0e27`, `#cc0a1028`, `#cc1a2050`, `#e0081028`.
- **Borders:** `#1f5a47`, `#243064`, `#26305f`, `#2a3060`, `#3a4880`, `#5a1f1f`, `#5a451f`.
- **Accents & Status:**
  - Cyan: `#00f5d4` (theme `NeonCyan`), `#22d3ee`
  - Blue: `#4361ee` (theme `ElectricBlue`), `#3b82f6`, `#60a5fa`
  - Green: `#00c853` (theme `SuccessGreen`), `#22c55e`, `#43e3a0`, `#9fe8c8` (3+ competing greens)
  - Amber/Yellow/Orange: `#f59e0b` (theme `WarningAmber`), `#f5a623`, `#eab308`, `#fde047`, `#f97316`
  - Red: `#ef4444` (theme `DangerRed`), `#ef6a6a`
  - Purple: `#a855f7`, `#c084fc`, `#e9d5ff`
  - Neutral / Text: `#ffffff`, `#b8c4e8`, `#94a3b8`, `#8b95c9`, `#7080b0`, `#6a7599`, `#64748b`, `#5b6699`, `#4a5080`.
- **Button surface variants:** `#1a2050` (default), `#143a2e` (green/save), `#3a2a14` (amber/reload), `#3a1414` (red/disconnect), `#10173a` (range pills).

### Typography (`FontFamily="Segoe UI"`, `Consolas` for keys/console)
| FontSize (px) | Count in XAML | Typical Usage |
|---|---|---|
| `9` | 7 | Micro overlay hints, sliders, bar labels *(too small on 1080p/4K)* |
| `10` | 45 | Secondary labels, captions, range buttons |
| `11` | 52 | Primary buttons, telemetry rows, KPI titles |
| `12` | 8 | Section headers, search placeholder, console output |
| `14–16` | 15 | Tab titles, card titles, headers |
| `18` | 3 | App title, Signal Monitor heading, AP count |
| `24–36` | 10 | KPI numerals & Motion classification headline |

- **No consistent spacing scale** (`Margin`/`Padding` mixes `2, 4, 5, 6, 8, 9, 10, 12, 14, 16, 18, 20`).
- **No native WPF `ToolTip`s anywhere** in XAML (only custom Skia hover plates in `AreaMapView.xaml.cs`).
- **No modal/confirmation dialogs** (no `MessageBox`, `OpenFileDialog`, `SaveFileDialog`).

### Reusable Components Worth Extracting [Recommendation]
- `Theme/Controls.xaml` (unified dark control styles + brush tokens + semantic typography styles).
- `Controls/TimeRangeReplayBar.xaml` (shared Live/History, `5m/15m/30m/1h/24h`, Play/Pause/Stop/Reload, Scrub slider used by `Motion`, `Heatmap`, and `Area Map`).
- `Controls/KpiCard.xaml` (consistent icon/title/value/subtext/trend card).
- `Controls/StatusBadge.xaml` (pill badges for `LIVE`, `PYTHON`, `FALLBACK`, `LOCATION UNCERTAIN`, `RF DISTURBANCE`).
- `Controls/CameraOverlayToolbar.xaml` (unified zoom/pan/fit/reset/fullscreen controls for `AreaMap`, `Heatmap`, and `SolidView`).
- `Services/ChartThemeHelper.cs` (single ScottPlot dark-theme configurator).

---

## 5. Existing 3D & Canvas Visualization Review

| Aspect | Spatial 3D Heatmap | Area Map | SolidView | Radar |
|---|---|---|---|---|
| **Rendering approach** | Software 2D SkiaSharp orthographic projection (`Project3DWorld`) | Software 2D SkiaSharp orthographic projection (`Project3DWorld`) | Software 2D SkiaSharp orthographic projection (`Project`) | 2D SkiaSharp polar canvas |
| **Camera controls** | Orbit, pan, wheel zoom (`0.1–50m`), `+`/`−`/Reset, *broken* dbl-click | Orbit, pan, anchor wheel zoom (`0.1–60m`), `+`/`−`/Fit/Reset, dbl-click fit | Orbit, wheel zoom (`0.3–6×`), *no pan/reset* | None |
| **Depth & lighting** | Atmospheric ring fade, blur glow (`MaskFilter`), painter's-order quads | Atmospheric ring fade, blur glow, painter's-order AP depth sort | Painter's-order lane sort, flat uniform alpha fill | Sweep gradient + radial glow |
| **Grid rendering** | Polar concentric rings + 8 spokes + `cm/m` labels | Polar rings + 8 major + 16 minor spokes + compass | Flat rectangular time × lane floor grid | 4 concentric rings (`-20` to `-80`), crosshairs + diagonals |
| **AP / Motion / Zone / Disturbance** | No AP dots (probe icons only); orange columns + twin bars; 20×20 heat quads; purple dashed disturbance rings; 28s trails; blue/slate ghost memory | Sticks + glowing dots + 5 pulses + dashed/green bearing rays + attenuation walls + zone discs/columns + purple disturbance rings | RSSI-colored ribbon quads + crest line (no motion/zone overlay) | Blips scaled by variance, colored by RSSI; deterministic hash bug |
| **Frame rate** | `33ms` (~30 FPS) `DispatcherTimer` | `33ms` (~30 FPS) `DispatcherTimer` | `33ms` (~30 FPS) `DispatcherTimer` | `33ms` (~30 FPS) `DispatcherTimer` |
| **Tooltips & selection** | ListView zone selection; no canvas hover tooltip | Canvas hover tooltips for AP & zone; Ctrl+drag / click calibration | None | None |
| **Fullscreen** | Collapses side rail (`DetailColumn=0`) — true focus mode | None | None | None |
| **Key limitations [Verified]** | **`NormToWorld` scale bug**; center label collisions; jagged 20×20 quads | **603-AP clutter**; solid-looking attenuation walls; 2D bearing drag bug | Flat cards on sparse data; colliding/clipped labels | Non-deterministic `GetHashCode()` angles; zero interactivity |

**Engine verdict [Recommendation]:** Keep **SkiaSharp** on WPF. The visual weaknesses are caused by **coordinate math bugs, unstyled chrome, clutter, discrete 20×20 quads, missing label collision handling, and lack of smooth shading/lighting gradients** — NOT by SkiaSharp itself. Moving to HelixToolkit/SharpDX/WebView2/Three.js would introduce GPU driver risk, interop bugs, and massive complexity without fixing the data or UX problems. Within SkiaSharp, we can achieve a genuinely high-end look using:
- Smooth radial/bilinear `SKBitmap` offscreen heatmaps (cached & updated only on fresh data ticks).
- Proper ground-plane horizon gradients, subtle ambient vignette, and elevated ring ticks.
- Back-to-front translucent cylindrical/tapered zone columns with soft top caps and dashed uncertainty halos.
- Fixed world-space scale (`MaxViewportMeters`) matching data encoding, plus smooth camera damping.
- Cached `SKPaint`/`SKFont`/`SKPathEffect` objects to eliminate per-frame native allocations.

---

## 6. Navigation & User Experience Problems

- **Top-level navigation [Verified]:** Plain unstyled horizontal `TabControl` with zero icons, zero active underline indicator, and **invisible white-on-white active text**. No grouping between **Sensing** (`Signal Monitor`, `Motion`, `Radar`, `Area Map`, `Heatmap`, `SolidView`) and **Utilities** (`Operations`).
- **Missing consistency across tabs [Verified]:**
  - `TimeRange`/`Replay` controls exist on `Heatmap` (`5m/15m/30m/1h/24h`) and `Motion` (`5m/30m/1h`, missing `15m`/`24h`), and are completely missing from `Area Map`.
  - Refresh-rate buttons say `50ms` / `100ms` across 4 tabs without clarifying that **fresh Windows Wi-Fi scans only arrive every ~2s (`~0.2–0.5 Hz`)**.
  - Active mode/selected button state has no visual highlight (e.g., `50ms` vs `100ms`, `Live` vs `History`, `Channel` vs `Spatial 3D`, `Selected` vs `All` vs `Connected`).
- **Selection coupling [Verified]:** Selecting/deselecting APs only lives in `Signal Monitor`; `Area Map` and `SolidView` silently depend on it without a quick inline AP count or filter drawer.
- **Status bar [Verified]:** Now truthfully displays Engine / Python / Fallback / Hz / fresh-vs-cached / ML health / `LOCATION UNCERTAIN` (good!), **but** it is rendered as a single unformatted low-contrast `12px` string (`Engine OK · Python · 0.18 Hz...`) instead of scannable color-coded pill badges.
- **Error, loading & empty states [Verified]:**
  - Most SQL/gRPC errors are swallowed silently (`catch { }`).
  - No spinner or skeleton when loading SQL history (`LoadReplay`, `GetHistory`, `Scan`).
  - Empty states are inconsistent plain strings; `Motion` enables `▶ Play` even with `0 frames`.
- **Global click beep [Verified]:** Playing a `45ms` tone on *every* button click (even tab actions, zoom `+`/`−`, `5m`/`15m` pills) quickly becomes fatiguing; sound should default to subtle alerts only or separate UI-click vs. RF-alert toggles.

---

## 7. Performance Constraints & Risks

1. **8 simultaneous `DispatcherTimer` instances [Verified]:**
   - 4 continuous `33ms` timers (`AreaMapView`, `HeatmapView`, `RadarView`, `SolidView`) tick continuously on the UI thread **even when their tab is inactive**. Pausing render timers on `IsVisibleChanged == false` / `Unloaded` cuts background CPU/UI contention by ~75%.
2. **Heavy per-frame native Skia allocations [Verified]:**
   - `AreaMapView.xaml.cs` and `HeatmapView.xaml.cs` allocate `new SKPaint`, `new SKPath`, `new SKFont`, `SKMaskFilter.CreateBlur`, and `SKPathEffect.CreateDash` **inside `foreach` loops every 33ms** — multiplied by `603` APs in `AreaMapView`, this creates intense GC + Skia native pressure.
   - `SKMaskFilter.CreateBlur` software blur on dozens of simultaneous nodes is the single most expensive Skia CPU call.
3. **Unnecessary ScottPlot redraws [Verified]:**
   - `HeatmapView.xaml.cs` refreshes collapsed `ChannelPlot` on every measurement batch in `SpatialMode`.
   - `MotionView.xaml.cs` rebuilds `TimelinePlot` via `Clear()` + new `Scatter` every 2s *and* refreshes `DataStreamer` on every env-state tick.
4. **Unbounded/large `ObservableCollection` & `AreaMap` draw count [Verified]:**
   - `603` historical APs stay selected by default (`IsSelected = true`) in `NetworkFilterManager`, forcing `AreaMapView` to project, sort, blur, and stroke hundreds of links every frame.
   - `SolidView` stores up to `10 min` per BSSID across all selected networks; `list.RemoveAll(...)` scans linearly on UI thread.
5. **UI-thread marshaling & `NetworkFilterManager` [Verified]:**
   - Live property notifications fire on `SelectableNetwork` for every AP in every batch; in `AreaMapView.xaml.cs`, `Network_PropertyChanged` triggers `MapCanvas.InvalidateVisual()` individually per property change (`LatestRssi`, `Variance`, `Entropy`, etc.) instead of coalescing once per batch.

---

## 8. Three Proposed Design Directions

### Option A — Professional Scientific Dashboard (Instrument / Lab Grade)
- **Concept:** Clean, calm, telemetry-first laboratory instrument inspired by Grafana / Keysight / MATLAB dark mode. Minimal glow, high contrast, dense tabular clarity.
- **Color palette:** Slate graphite `#0F141C` bg, `#161D28` cards, `#253041` hairline borders, `#38BDF8` sky-blue primary, `#10B981` emerald stable, `#F59E0B` amber caution, `#EF4444` crimson strong, `#A78BFA` violet RF disturbance, `#E2E8F0` / `#94A3B8` text.
- **Typography:** `Segoe UI Variable` (fallback `Segoe UI`) for UI, `Cascadia Mono` / `Consolas` for RSSI/BSSID/dBm/Hz aligned tabular numerals. Clear hierarchy (`11/12/14/18/26px`).
- **Navigation:** Slim left rail (`56px` collapsed / `200px` expanded) grouping **Sensing** (Overview, Spatial 3D, Area Map, Radar, SolidView, Motion) and **System** (WLAN Ops).
- **Charts & 3D:** Dark-themed ScottPlot with subtle dashed gridlines; crisp vector rings, clean orthographic labels with leader lines, no heavy blur glow.
- **Status indicators:** Compact bordered pill chips in top bar (`ENGINE`, `PYTHON`, `0.24 Hz`, `LOCATION UNCERTAIN`).
- **Pros:** Best readability, lowest CPU/GPU cost, maximizes scientific honesty & trust, easiest to maintain in pure WPF.
- **Cons:** Less "wow / sci-fi" visual punch for demos.
- **Complexity:** **Low–Medium** (primarily centralized XAML theme + ScottPlot helper + layout cleanup).

### Option B — Futuristic RF Command Center (Recommended)
- **Concept:** Refined tactical aerospace/radar console inspired by Starlink / Palantir / modern SDR tools — deep obsidian-navy backdrop, razor-thin cyan hairlines, selective purposeful glow **only** on active sensing targets, never cluttering tables or forms.
- **Color palette:**
  - Deep obsidian `#070B14` canvas, `#0E1525` elevated panel, `#162038` interactive surface, `#223152` hairline border
  - Primary sensing cyan `#00F0D0` (muted `#0C3D3D` active pill bg)
  - Electric cobalt `#4C7DFF` (structural grid/secondary)
  - Semantic status: `#22C55E` (stable), `#EAB308` (uncertain / `LOCATION UNCERTAIN`), `#F97316` (moderate), `#EF4444` (strong/alert), `#A855F7` (persistent RF disturbance)
  - Text: `#F1F5F9` primary, `#94A3B8` secondary, `#64748B` muted
- **Typography:** `Segoe UI Variable Text` / `Segoe UI` with `Cascadia Mono` / `Consolas` for all telemetry numbers, coordinates, timestamps, and MAC addresses; minimum body size `11px` (eliminating `9px` micro-text).
- **Navigation:** Slim sleek **left icon+label navigation rail** (`210px`, collapsible to `64px`) with cyan left accent bar on active item, plus a clean **top command header** (`48px`) showing live connection/ML/freshness pill badges, global Live/History switcher, and separate `Sound` alerts menu.
- **Dashboard & Tabs:** Rounded `8px` cards with crisp `1px` borders, unified segmented button groups showing clear active states, responsive `WrapPanel`/grid KPIs (never 9 cramped columns).
- **Charts & 3D:** Dark-themed ScottPlot with translucent cyan/amber fills; **high-contrast SkiaSharp 3D** with radial ground fade, smooth offscreen `SKBitmap` heatmap surface, tapered translucent zone columns with uncertainty halos, leader-line collision-free labels, subtle animated scan pulse, and translucent RF disturbance rings (never solid fake walls).
- **Pros:** Delivers the exact "premium, modern, futuristic" desktop look requested while keeping tabular views razor-sharp and scientifically honest; runs comfortably at 30 FPS on SkiaSharp.
- **Cons:** Requires disciplined restraint so glow effects stay sparse and performant.
- **Complexity:** **Medium** (theme dictionary overhaul, shell rail, shared replay bar, ScottPlot theming, Skia cache + 3D polish).

### Option C — Premium Modern Desktop Application (Fluent / Glassmorphic)
- **Concept:** Windows 11 Fluent-inspired soft-elevated workspace (neutral dark charcoal, Mica-like frosted cards, generous whitespace, rounded `12px` containers, smooth transitions).
- **Color palette:** Charcoal `#111318` bg, `#1A1D24` card, `#232732` hover, `#2D3342` border, `#5EEAD4` soft teal accent, `#60A5FA` blue, `#FBBF24` amber, `#F87171` red, `#C084FC` lavender.
- **Typography:** `Segoe UI Variable Display/Text`, lighter weights, generous line height.
- **Navigation:** Top segmented pill navigation bar or Fluent `NavigationView` with smooth slide indicator.
- **Charts & 3D:** Clean anti-aliased minimal charts, matte pastel-neon 3D planes, soft drop shadows.
- **Pros:** Feels most native to Windows 11, super approachable for non-technical users.
- **Cons:** Soft aesthetic slightly dilutes the RF/radar identity; backdrop blur effects add WPF composition overhead and feel less specialized than Option B.
- **Complexity:** **Medium–High** (WPF custom Fluent chrome + custom transitions + third-party or manual Mica composition).

---

## 9. Recommended Design Direction: **Option B — Futuristic RF Command Center**

Option B is the strongest fit for STAR_SENSING because it:
1. Matches the existing brand identity (already built around deep navy `#0a0e27` + neon cyan `#00f5d4` + amber/purple RF semantics) instead of fighting it.
2. Fixes every major readability defect by keeping **forms, tables, and charts crisp & matte** while reserving **glow & animation exclusively for live 3D RF sensing canvases**.
3. Achieves a genuinely high-end aesthetic purely with **WPF + SkiaSharp + ScottPlot** — zero new heavy UI frameworks required.
4. Clearly distinguishes **measured vs. inferred**, **active vs. uncertain**, and **30 FPS visual animation vs. ~0.2–0.5 Hz RF scan rate**.

---

## 10. Prioritized UI Improvements Roadmap

### P0 — Critical Bug & Readability Fixes (Immediate, Low Risk)
1. Set `Background="{StaticResource BgBrush}"` explicitly on `Views/MainWindow.xaml` (and add `MinWidth="1100" MinHeight="680"`).
2. Centralize complete dark WPF styles in `Themes/DarkTheme.xaml` (`TabControl`, `TabItem`, `Button`, `TextBox`, `PasswordBox`, `ListView`, `GridViewColumnHeader`, `ListBox`, `DataGrid`, `Slider`, `ScrollViewer`, `ScrollBar`, `Expander`, `ToolTip`, `Separator`). This single step fixes invisible white tabs, white `SignalMonitor` table, unreadable `Operations` `ListView`, and white sliders/scrollbars.
3. Add `Services/ChartThemeHelper.cs` and apply dark theme to **both ScottPlot charts** (`Heatmap` Channel Waterfall and `Motion` Timeline).
4. Fix `HeatmapView.xaml.cs` `NormToWorld` scale bug (use fixed `MaxViewportMeters = 50 m` reference matching data encoding, or render rings at the actual zone coordinate scale) + fix unreachable double-click reset in `OnSpatialMouseDown`.
5. Fix `SignalMonitorView.xaml` `confidenceLSTM` spacing bug and widen `Direction` column (`90px → 175px`); default `Area Map` to `Online`/`Top-20` APs instead of rendering all `603` historical APs at once.
6. Fix `RadarView.xaml.cs` non-deterministic `GetHashCode()` angle bug (use `SelectableNetwork.EstimateBearingFromBssid` + `BearingStoreService`).
7. Fix `MotionView.xaml` duplicate `"Reload SQL"` button, unreadable range pill foregrounds, `Latency` dead binding, and competing chart refresh modes.

### P1 — UX, Navigation & Honesty Enhancements
8. Move from unstyled top `TabControl` to a **sleek collapsible left navigation rail** (Sensing group vs. System group) + **pill-badge status bar** (`Engine`, `Python`/`Fallback`, `Hz`, `Fresh/Cached`, `Model Health`, `LOCATION UNCERTAIN`).
9. Extract shared **`TimeRangeReplayBar`**, **`KpiCard`**, **`StatusBadge`**, and **`CameraOverlayToolbar`** user controls; wire Replay bar to `Area Map` and add `15m`/`24h` to `Motion`.
10. Expose `NorthOffsetDeg` & `CompassStatus` in `Area Map`'s calibration panel; fix 3D ground-plane raycast for Ctrl+drag bearing calibration; replace misleading solid "wall" rendering in `DrawInterferenceStructures` with translucent purple dashed attenuation zones.
11. Clarify scan cadence everywhere: rename `50ms`/`100ms` buttons to `UI Rate` or show `~0.2–0.5 Hz RF` alongside them.
12. Fix `Operations` `PasswordBox` sync / inline reveal on `Load saved password`, add `Enter` key submit + validation on `PingTarget`, and add Copy buttons for password/console output.
13. Replace constant click beep with opt-in toggle (default off for button clicks, keep optional RF alert chime).

### P2 — Visual Craft & Performance Polish
14. Pause inactive tabs' `33ms` `DispatcherTimer` ticks on `IsVisibleChanged` / `Unloaded`; guard `ChannelPlot.Refresh()` behind `!SpatialMode`.
15. Cache reusable `SKPaint`, `SKFont`, `SKPathEffect`, and offscreen `SKBitmap` heatmap textures (smooth interpolated gradients replacing jagged 20×20 quads).
16. Coalesce `AreaMapView.Network_PropertyChanged` invalidations once per batch; remove dead `_signals` dictionary & `MapSignal` class; remove unused root `MainWindow.xaml`.
17. Upgrade `SolidView` toolbar to wrapped/grouped layout, prevent label overlaps, add Reset Camera & Pan, render clean point markers when sample count `< 3`.
18. Add empty/loading/error banners across tabs (especially SQL offline state) and wire or remove unused `SignalMonitorViewModel` chart properties.
19. Add `app.manifest` verifying `PerMonitorV2` DPI awareness and test on `125%`/`150%`/`200%` scaling.

---

## 11. Exact Files Likely Requiring Changes (When Implementing)

- **Central theme & shell:** `src/StarSensing.Dashboard/Themes/DarkTheme.xaml`, `App.xaml`, `Views/MainWindow.xaml`, `Views/MainWindow.xaml.cs`, `ViewModels/MainViewModel.cs` (delete orphaned root `MainWindow.xaml`/`.cs` after user approval).
- **New reusable UI helpers/controls (proposed):** `Services/ChartThemeHelper.cs`, `Controls/TimeRangeReplayBar.xaml`, `Controls/KpiCard.xaml`, `Controls/StatusBadge.xaml`, `Controls/CameraOverlayToolbar.xaml`.
- **Views & code-behind:** `Views/SignalMonitorView.xaml` (`.cs`), `Views/HeatmapView.xaml` (`.cs`), `Views/RadarView.xaml` (`.cs`), `Views/AreaMapView.xaml` (`.cs`), `Views/SolidView.xaml` (`.cs`), `Views/MotionView.xaml` (`.cs`), `Views/NetworkOpsView.xaml` (`.cs`).
- **ViewModels (light UI-state tweaks only):** `SignalMonitorViewModel.cs`, `MotionViewModel.cs`, `AreaMapViewModel.cs`, `HeatmapViewModel.cs`, `NetworkOpsViewModel.cs`, `SolidViewViewModel.cs`.

---

## 12. Features That Must Remain Untouched

- All **7 Dashboard tabs** (`Signal Monitor`, `Heatmap`, `Radar`, `Area Map`, `SolidView`, `Motion`, `Operations`).
- `StarSensing.Core` models, interfaces, and `star_sensing.proto` contracts.
- `StarSensing.Engine` scanner, freshness tracker, fan-out aggregator, fallback detector, gRPC `:5050`, and SQL Server schema/retention.
- `StarSensing.Python` DSP/ML/evaluation/disturbance logic and gRPC `:5051`.
- Compass convention (`0° = N`, `90° = E`), `NorthOffsetDeg`, live RSSI distance + stored calibrated bearing priority (`RouterBearings` > `Locations` > hash estimate).
- Conservative RF disturbance & `"LOCATION UNCERTAIN"` scientific labeling rules.
- `SolidView` PNG save & grid-stitching functionality, `Signal Monitor` Save Location, `Operations` local `netsh` workflows, and `SpatialMemoryStore` `spatial-memory.json` compatibility.

---

## 13. User Decisions (Resolved for V3)

1. **Design direction confirmation:** **Decided — Option B (Futuristic RF Command Center / Obsidian Command Center).**
2. **Navigation layout:** **Decided — Collapsible left navigation rail** (`210px` expanded / `64px` collapsed) grouping `SENSING` (6 tabs) and `UTILITIES` (`Operations`).
3. **Signal Monitor chart:** **Decided — Restored live dark ScottPlot RSSI trends chart** wired to the existing ViewModel functionality.
4. **Area Map default AP limit:** **Decided — Default to `Top20Online` (20 strongest online APs)** with filters for `Online`, `Selected`, `Connected`, and `All` (plus performance warning banner when `> 60` APs).
5. **UI sound behavior:** **Decided — Button-click sounds disabled by default** (`SoundService.ClicksEnabled = false`), keeping optional RF alert chimes under a separate `RF Alerts` toggle.
6. **Orphaned root `MainWindow.xaml` & `SolidView` PNG location:** **Decided — Deleted unused `src/StarSensing.Dashboard/MainWindow.xaml` (`.cs`)** and preserved `Pictures\StarSensing\SolidView` as the export directory.
7. **Target display sizes:** **Decided — Primary `1920×1080`, compact target `1366×768`** (verified via screenshot resize on `Signal Monitor` and `Heatmap Spatial 3D`).

---

## 14. V3 Option B Implementation & Verification Log

### Shell, Theme & Shared Helpers Implemented
- **`src/StarSensing.Dashboard/Themes/DarkTheme.xaml`**: Complete **Obsidian Command Center** palette (`#070B14`, `#0E1525`, `#162038`, `#223152`, `#00F0D0`, `#0C3D3D`, `#4C7DFF`, `#22C55E`, `#EAB308`, `#F97316`, `#EF4444`, `#A855F7`, `#F1F5F9`, `#94A3B8`, `#64748B`), `UiFont`/`MonoFont`, card/pill/button/`NavRailButton` styles, and dark implicit styles for `Button`, `ToggleButton`, `TextBox`, `PasswordBox`, `CheckBox`, `ProgressBar`, `Slider`, `TabControl`, `TabItem`, `ListView`, `GridViewColumnHeader`, `ListViewItem` (default `GridViewRowPresenter`, switching via `DataTrigger` to `ContentPresenter` when `View == null`), `ListBox`, `ListBoxItem`, `DataGrid`, `DataGridColumnHeader`, `DataGridCell`, `DataGridRow`, `Expander`, `ToolTip`, `Separator`, and slim dark `ScrollBar`.
- **`src/StarSensing.Dashboard/Services/ChartThemeHelper.cs`**: Shared dark ScottPlot styling helper applied to `Signal Monitor`, `Heatmap` Channel Waterfall, and `Motion` Timeline.
- **`src/StarSensing.Dashboard/Controls/TimeRangeReplayBar.xaml` (`.cs`)**: Shared Live/History switcher, `5m`/`15m`/`30m`/`1h`/`24h` presets, Play/Pause/Stop/Reload SQL, scrub slider, and frame/time readout.
- **`src/StarSensing.Dashboard/Views/MainWindow.xaml` (`.cs`) & `ViewModels/MainViewModel.cs`**: Explicit `Background="{StaticResource BgBrush}"`, `MinWidth="1120" MinHeight="680"`, `48px` top command bar with pill badges (`EngineBadge`, `MlBadge`, `RateBadge`, `LocationBadge`, `RF Alerts`, `UI Clicks`), collapsible `210px`/`64px` left rail using `RadioButton` `Checked="OnNavRadioChecked"` (mouse/keyboard/UIA compatible), and bottom status bar distinguishing rendering FPS from actual RF scan cadence.
- **`src/StarSensing.Dashboard/Services/SoundService.cs`**: Separated `ClicksEnabled` (default `false`) from RF alerts (`Enabled`).
- **Deleted orphaned files**: `src/StarSensing.Dashboard/MainWindow.xaml` and `.cs`.
- **Implementation note**: `KpiCard`, `StatusPill`, and compact camera buttons were kept as reusable styles/inline elements rather than separate `KpiCard.xaml`, `StatusBadge.xaml`, or `CameraOverlayToolbar.xaml` user controls.

### Audit Item Resolution Checklist

| Priority | Audit Item | Status | Notes |
|---|---|---|---|
| **P0** | Explicit dark `MainWindow` background & full `DarkTheme.xaml` control styles | **Done** | Fixed white window, invisible white active tabs, white tables/sliders/scrollbars. |
| **P0** | `ListViewItem` template breaking `ItemTemplate`-only lists | **Done** | `GridViewRowPresenter` default + `DataTrigger` (`View == null` → `ContentPresenter`) fixes `Radar` strongest signals, `Heatmap` Detection Blocks & Learned Areas while keeping `Signal Monitor` & `Operations` `GridView` tables intact. |
| **P0** | Dark ScottPlot charts (`ChartThemeHelper`) | **Done** | Applied to `Signal Monitor`, `Heatmap` Channel, and `Motion` Timeline. |
| **P0** | `Heatmap` `NormToWorld` scale bug & unreachable double-click reset | **Done** | Uses fixed `MaxViewportMeters = 50.0` (e.g., `Zone A · 10.50 m · 191°` sits on the `10m` ring); double-click checked before `_orbiting`. |
| **P0** | `Signal Monitor` `confidenceLSTM` collision & `Direction` width | **Done** | 6-card KPI strip, `Direction` widened to `175px` (`Saved location` fits), restored live RSSI trends chart, virtualized dark tables. |
| **P0** | `Area Map` `603`-AP clutter default | **Done** | Defaults to `Top20Online` with `Online`/`Selected`/`Connected`/`All` filters and amber warning banner when `> 60` APs. |
| **P0** | `Radar` non-deterministic `GetHashCode()` bearings & label collisions | **Done** | Uses deterministic calibrated/FNV-1a `net.BearingDegrees`; compass-aligned `N/E/S/W`; `dBm` ring labels placed on 45° NE diagonal (no `N (0°)` overlap); right info panel + `ShowLabels` + `MaxTargets` (`5–50`). |
| **P0** | `Motion` duplicate `Reload SQL`, dead `0ms` latency, competing chart paths | **Done** | Removed duplicate button, bound real `StreamLatencyMs`/`LatencyText`, integrated shared `TimeRangeReplayBar`, unified single dark `Scatter` timeline with empty state & ML source pill. |
| **P1** | Collapsible left nav rail & pill-badge command bar | **Done** | `210px`/`64px` rail grouping `SENSING` & `UTILITIES`; color-coded status pills. |
| **P1** | Shared `TimeRangeReplayBar` across `Heatmap`, `Area Map`, `Motion` | **Done** | Unified `5m`/`15m`/`30m`/`1h`/`24h` presets and replay controls. |
| **P1** | `Area Map` `NorthOffsetDeg`, `CompassStatus`, Ctrl+drag raycast, translucent disturbances | **Done** | Exposed calibration metadata; exact inverse orthographic ground-plane raycast; replaced solid attenuation walls with translucent purple dashed RF disturbance bands. |
| **P1** | `Operations` dark tables, `PasswordBox` sync, `PingTarget` validation, Copy actions | **Done** | `PasswordLoadedToForm` event syncs `PasswordBox`; added `CopyProfilePassword`, `CopyCommandOutput`, `SafeHostRegex` validation, and `Return` key binding. |
| **P1** | Separate click tones from RF alerts | **Done** | `UI Clicks` unchecked by default; `RF Alerts` independent. |
| **P2** | Pause inactive `33ms` timers & skip hidden ScottPlot refreshes | **Done** | Applied across `Heatmap`, `Area Map`, `Radar`, `SolidView`, and `Motion`. |
| **P2** | Smooth `Heatmap` Spatial 3D surface & label collision polish | **Done** | Cached `SKImage` rebuilt on fresh frames + bilinear `SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)` via `DrawImage`; reserved `"YOU"` and opaque `#070B14` (`Alpha 245`) legend strip in `_labelRects` with `#1A2642` top divider. |
| **P2** | `Area Map` invalidation coalescing & dead code cleanup | **Done** | Coalesced `_dirty` invalidations; removed dead `_signals`/`MapSignal`. |
| **P2** | `SolidView` wrapped toolbar, Pan/Reset Camera, sparse-sample markers, label clamp | **Done** | Grouped `TIME`/`VIEW`/`DATA`/`EXPORT`; point markers when `< 3` samples; right-edge-clamped labels; `Pictures\StarSensing\SolidView` & PNG stitching preserved. |
| **P2** | `app.manifest` explicit `PerMonitorV2` DPI manifest | **Deferred** | Relies on `.NET 10` WPF default DPI awareness; physical 125–150% monitor check still pending. |

### After-Implementation Screenshots (`docs/ui_v3_screenshots/`)

| View | After Screenshot | Verified After Final Polish Pass |
|---|---|---|
| **Signal Monitor (`1936×1048`)** | ![Signal Monitor V3](docs/ui_v3_screenshots/signal_monitor.png) | Yes |
| **Signal Monitor (`1366×768`)** | ![Signal Monitor V3 1366](docs/ui_v3_screenshots/signal_monitor_1366.png) | Yes |
| **Heatmap — Channel** | ![Heatmap Channel V3](docs/ui_v3_screenshots/heatmap.png) | Captured earlier in V3 |
| **Heatmap — Spatial 3D (`1936×1048`)** | ![Heatmap Spatial 3D V3](docs/ui_v3_screenshots/heatmap_spatial_3d.png) | Yes (bilinear surface + clean legend) |
| **Heatmap — Spatial 3D (`1366×768`)** | ![Heatmap Spatial 3D V3 1366](docs/ui_v3_screenshots/heatmap_spatial_3d_1366.png) | Yes (no `"YOU"` overlap + smooth glow) |
| **Radar** | ![Radar V3](docs/ui_v3_screenshots/radar.png) | Yes (`ListViewItem` rows + 45° NE `dBm` labels) |
| **Area Map (Top 20 Online)** | ![Area Map V3](docs/ui_v3_screenshots/area_map.png) | Captured earlier in V3 |
| **Area Map (Collapsed Rail)** | ![Area Map Collapsed V3](docs/ui_v3_screenshots/area_map_collapsed_rail.png) | Captured earlier in V3 |
| **SolidView** | ![SolidView V3](docs/ui_v3_screenshots/solidview.png) | Captured earlier in V3 |
| **Motion** | ![Motion V3](docs/ui_v3_screenshots/motion.png) | Captured earlier in V3 |
| **Operations** | ![Operations V3](docs/ui_v3_screenshots/operations.png) | Yes |

### Verification Status Summary

- **Build (`dotnet build StarSensing.slnx --configuration Release --nologo`):** **Succeeded — 0 errors, 10 warnings** (pre-existing `NU1902`/`NU1903` advisories on transitive `System.Security.Cryptography.Pkcs 9.0.13` in `StarSensing.Engine`, plus 3 `CS4014` fire-and-forget warnings in `SolidViewViewModel`, `AreaMapViewModel`, and `SignalMonitorViewModel`).
- **Automated tests:**
  - `.NET` (`dotnet test tests\StarSensing.Tests\StarSensing.Tests.csproj --configuration Release --no-build`): **6/6 passed** (`376 ms`).
  - `Python` (V2 baseline, unchanged in V3): **9/9 `unittest` passed**; gRPC `:5051` verified live serving `lstm=keras;cnn=keras;zone=keras` during screenshot capture.
- **Process cleanup:** Temporary `server.py`, `StarSensing.Engine.exe`, and `StarSensing.Dashboard.exe` processes stopped cleanly (`0 stray processes`).
- **Unverified / remaining runtime items:**
  - Live SQL Server schema migrations, inserts, and historical replay scrubbing (Windows SQL Server services were stopped during testing).
  - Physical `CompassService` hardware sensor capture.
  - Physical 125–150% DPI scaling on a high-DPI monitor (only `1366×768` and `1936×1048` at current display DPI were screenshot-tested).
  - Minor optional polish: `Signal Monitor` X-axis ticks currently render date + time on two lines, with the rightmost timestamp slightly clipped at `1936×1048`; switching to time-only formatting would tidy the edge.
  - Pre-existing transitive dependency advisory (`NU1902`/`NU1903` on `System.Security.Cryptography.Pkcs 9.0.13`).
