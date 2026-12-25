# STAR_SENSING v3.7.0 — Environment Digital Twin

**Added:** 2026-12-26  
**Workspace index:** `8` (`Digital Twin` in the collapsible left navigation rail; `Live Sensing` remains the default opening workspace at index `0`).

---

## 1. Purpose & Scientific Integrity

The **Environment Digital Twin** lets users model their room or building manually (walls, rooms, doors, windows, furniture, obstacles) and overlay live or replayed RF observations on top of that layout.

Every visual layer is explicitly tagged to avoid misleading claims:
- **`USER-DEFINED GEOMETRY`**: All walls, rooms, doors, windows, furniture, and manual obstacles are drawn/entered by the user — never claimed to be detected from Wi-Fi RSSI.
- **`ESTIMATED COVERAGE`**: Computed via log-distance path loss with simple line-of-sight wall attenuation hints (`AttenuationDbHint`). A single laptop cannot directly measure RSSI at every room position; measured coverage requires location-tagged scans.
- **`MEASURED` / `ESTIMATED` / `CALIBRATED`**: AP RSSI values are measured; distances are estimated; bearings follow `RouterBearings` → saved location → deterministic FNV-1a estimate (`0° = North`, `90° = East` with `NorthOffsetDeg`).
- **`LOCATION UNCERTAIN` & Conservative RF Disturbances**: Motion zones remain probabilistic (no fake human silhouettes), and RF disturbances keep `RF DISTURBANCE`, `POSSIBLE OBSTACLE CHANGE`, `PERSISTENT ATTENUATION`, and `INSUFFICIENT EVIDENCE`. Manual linking of a disturbance to a wall/object stores `AssociatedDisturbanceId` while keeping observation separate from interpretation.

---

## 2. Files Added

- **Models** (multi-floor-ready JSON schema v1):
  - `src/StarSensing.Dashboard/Models/EnvironmentMap.cs`
  - `src/StarSensing.Dashboard/Models/EnvironmentFloor.cs`
  - `src/StarSensing.Dashboard/Models/EnvironmentWall.cs`
  - `src/StarSensing.Dashboard/Models/EnvironmentObject.cs`
- **Service:**
  - `src/StarSensing.Dashboard/Services/EnvironmentMapService.cs` — atomic writes (`.tmp` → `File.Replace`/`File.Move`), sanitized environment IDs, path-traversal guard, automatic backup before schema migration (`backups\`), clamping validation (`2–200 m`), CRUD + Duplicate + Import (fresh ID, no overwrite) + Export.
  - Default storage: `%LOCALAPPDATA%\StarSensing\environments\<id>.json`.
- **ViewModel & View:**
  - `src/StarSensing.Dashboard/ViewModels/EnvironmentDigitalTwinViewModel.cs` — reuses shared streams exclusively (zero duplicate gRPC connections), bounded 30-step JSON Undo/Redo, Top-20 online AP cap, 7 layer toggles, manual disturbance association, and `TimeRangeReplayBar` synchronization.
  - `src/StarSensing.Dashboard/Views/EnvironmentDigitalTwinView.xaml` & `.xaml.cs` — SkiaSharp 2D Floor Plan & 3D Environment renderer (`~30 FPS` when visible, paused when hidden, cached native Skia objects, explicit `Cleanup()` on window close).

---

## 3. Controls & Workflow

- **Top bar:** Environment selector, name edit, `New`, `Save`, `Dup`, `Import`, `Export`, `2D` / `3D`, `Edit Mode` toggle, `Undo` / `Redo`, Zoom `−`/`+`, `Fit`, `Reset`, `Fullscreen`, `Inspector`.
- **View Mode:**
  - Left-drag: Orbit (3D) or pan (2D).
  - Right/Shift-drag: Pan.
  - Wheel: Zoom.
  - Double-click: Fit environment.
  - Click AP / wall / object: Inspect details in the right panel.
- **Edit Mode:**
  - `Draw Wall`: Click-drag on floor plane (optional `0.25 m` snap).
  - `Add Room` / `Door` / `Window` / `Furniture` / `Obstacle`: Click floor to place.
  - `Select / Move`: Click & drag existing objects.
  - Inspector: Edit name, width/depth/thickness, height, rotation (`°`), material hint, delete, or link an active RF disturbance.
- **Seven visual layers:** Grid, `1. Walls`, `2. Objects`, `3. Wi-Fi APs`, `4. Est. Coverage` (combined or selected AP only), `5. Motion Zones`, `6. Disturbances`, `7. History Memory`.
- **Bottom bar:** Shared `Controls/TimeRangeReplayBar.xaml` (`Live` / `History`, `5m`–`24h`, Play/Pause/Stop/Reload SQL, scrub).

---

## 4. Verification & Known Limitations

- **Tests passed:** `EnvironmentMapService_AtomicSaveLoadDuplicateImport_AndValidation` and `EnvironmentDigitalTwinViewModel_UndoRedo_AndHonestDefaults` (part of `10/10` `.NET` xUnit tests).
- **Screenshots:** `docs/ui_v37_screenshots/digital_twin_3d_1920.png`, `digital_twin_2d_1920.png`, `digital_twin_3d_1366.png`.
- **Current scope limits:** Single active floor rendered initially (`Floors` list supports future multi-floor switching); 2D/3D wall drawing uses click-drag line segments without automatic room-polygon snapping; SQL replay requires a reachable SQL Server with recorded frames.
