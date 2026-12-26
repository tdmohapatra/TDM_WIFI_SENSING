# STAR_SENSING v3.7.0 — Control Center Setup & Configuration Wizard

**Extended project:** `src/StarSensing.Launcher/` (`StarSensing.Launcher.exe`, `.NET 10` WPF).  
No second launcher was created — the existing v3.6 Control Center was expanded with tabbed setup, security, diagnostics, and startup preflight pages.

---

## 1. Five Control Center Tabs

1. **Control Center** *(preserved from v3.6)* — `▶ START ALL`, `■ STOP ALL`, `Include Python ML`, 2×2 service cards (`SQL Server`, `Python ML Server`, `Sensing Engine`, `Dashboard UI`) with independent `Start`/`Stop`/`Restart`, and bounded live logs with source filters.
2. **SQL Server Setup** (`SqlSetupService.cs` + `SecretStore.cs`) — Detects local `MSSQLSERVER` and named instances (`MSSQL$*`, e.g., `MSSQL$MSSQCDEV2022`, `SQLEXPRESS`), starts stopped services (UAC prompt only if `sc.exe` returns exit code `5`), supports **Windows Authentication** (default) and **SQL Authentication** (DPAPI-protected), tests connection & permissions, inspects all 11 required tables, initializes missing database/tables non-destructively after explicit confirmation, and updates `appsettings.json` + `.env`.
3. **Python ML Setup** (`PythonSetupService.cs`) — Detects system Python version/architecture, virtual environment, required packages (`numpy`, `scipy`, `sklearn`, `grpc`, `yaml`, `joblib`, `pyodbc`, `tensorflow`), port `5051` availability, and `.keras` model status (`lstm_motion.keras`, `cnn_heatmap.keras`, `zone_model.keras`). Supports async `Create Venv`, `Install Dependencies` (from `requirements.txt`), `Verify Models`, `Test ML (:5051)`, cancellation, and `Train Models...` (with explicit honesty warning and automatic `.keras` backup to `models\backups\`).
4. **Diagnostics** (`DiagnosticsService.cs`) — Probes `.NET 10` runtime, Windows OS, Wi-Fi adapter, Windows Location Services consent, SQL instances/connection/schema, Python/venv/deps/models, ports `5050`/`5051`, and Dashboard EXE. Provides `RUN DIAGNOSTICS`, `Copy Report (Redacted)`, and `Export Report...`.
5. **Requirements** — Live non-secret configuration summary (paths, ports, SQL auth mode, DPAPI status) plus concise system requirements.

---

## 2. Security Design

- **Windows Authentication is default.**
- **Zero plaintext SQL passwords:** For SQL Authentication, `SecretStore.cs` encrypts the password via Windows **DPAPI** (`crypt32.dll` `CryptProtectData` / `CurrentUser` scope) into `%LOCALAPPDATA%\StarSensing\sql_pwd.dpapi` with file ACLs restricted to the current Windows user.
- `appsettings.json` and `.env` only receive server/database/username (never passwords). At launch, `ServiceManager` decrypts the password **in memory only** and injects it into child process environment variables (`SQL_CONNECTION_STRING`, `STAR_SENSING_CS`, `ConnectionStrings__StarSensing`).
- **Redaction:** `DiagnosticsService.Redact(...)` masks `password`/`pwd`/`token`/`secret`/`api_key`/`setup_install_password` values in both live logs and exported/copied diagnostic reports.
- **No silent installs or elevation:** Missing SQL Server prints manual official install guidance (`winget install Microsoft.SQLServer.2022.Express`); UAC is invoked only when a user-requested service control requires admin rights.

---

## 3. Startup Integration (`ServiceManager.StartAllAsync`)

1. Checks SQL Server service status and warns clearly if offline (live sensing continues without claiming persistence/replay works).
2. Starts Python ML (`:5051`) if `Include Python ML` is checked and venv exists; otherwise logs C# rule-based fallback.
3. Starts Engine (`:5050`) and waits up to 20 s for TCP readiness.
4. Starts Dashboard.
5. `STOP ALL` stops Dashboard → Engine → Python and **never stops SQL Server**.

---

## 4. Verification & Known Limitations

- **Verified:** Compiled with `0 errors` (`StarSensing.Launcher.dll` v`3.7.0.0`); live screenshot check confirmed all 5 tabs render cleanly, `MSSQLSERVER (Running) → localhost` displays cleanly after `ToString()` fix, and `Detected 2 local SQL Server instance(s)` (`MSSQLSERVER` + `MSSQL$MSSQCDEV2022`) works live.
- **Not tested interactively end-to-end:** SQL Auth login flow with a live SQL login, `Create Venv` / `Install Dependencies` / `Train Models` full runs on a clean machine without Python/packages, and missing-SQL-Server install flow.
- **Screenshots:** `docs/ui_v37_screenshots/launcher_control_v37.png`, `launcher_sql_setup_v37.png`, `launcher_python_setup_v37.png`, `launcher_diagnostics_v37.png`.

---

## 5. v3.8.0 / v3.8.1 Updates

- **6th Tab — Performance & Accuracy** (`PerformanceMonitorService.cs`, `LabeledSessionService.cs`):
  - Bounded `240`-sample per-process CPU%, Working Set RAM, threads, and handles monitor (`2 s` poll only while tab is visible; `START`/`STOP BENCHMARK`, secret-redacted `EXPORT REPORT`). Selects the largest working-set instance so Python venv redirector shims (`~4 MB`) never mask the TensorFlow worker (`~386 MB`).
  - **Ground-Truth Session Recorder** writing directly to existing `dbo.Labeled_Sessions` (`empty_room`, `person_walking`, `person_stationary`, `multiple_people_moving`, `door_open_close`, `furniture_movement`, `wifi_interference`).
- **Real Ground-Truth Training Integration (`PythonSetupService.cs`):**
  - `Train Models...` now invokes `train_models.py --mode real`, passes SQL connection settings via the `STAR_SENSING_CS` process environment variable (never CLI args), splits train/test by whole session, and only promotes candidate models that match/beat the rule baseline on holdout F1.
  - Added `Labeled_Sessions` to `SqlSetupService.RequiredTables` and fixed `VerifyModelsAsync` (`s.health_status()`).
