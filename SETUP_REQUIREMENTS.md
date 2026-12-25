# STAR_SENSING — Setup Requirements

This document lists everything required to run the **full stack** (Engine + Python ML + Dashboard + SQL Server).

Configuration lives in **`.env`** at the repo root.  
Setup is automated by **`scripts/Setup-StarSensing.ps1`**, which runs automatically when you start the project via **`Start-StarSensing.ps1`**.

---

## Quick start

```powershell
# From repo root (recommended — checks requirements first, then starts everything)
.\Start-StarSensing.ps1

# Check only (no install)
.\scripts\Setup-StarSensing.ps1 -CheckOnly

# Setup only (install missing deps — password required)
.\scripts\Setup-StarSensing.ps1
```

When anything is missing, setup prompts for the **install password** (default: **`7787`**, set in `.env` as `SETUP_INSTALL_PASSWORD`).  
Wrong password → setup aborts; nothing is installed.

---

## System requirements

| Requirement | Version | Purpose |
|-------------|---------|---------|
| **OS** | Windows 10/11 (64-bit) | WPF Dashboard, Wi-Fi APIs, netsh |
| **RAM** | 8 GB min, **16 GB recommended** | Python + TensorFlow + SQL + WPF |
| **Disk** | 20 GB free min, **50 GB+** with SQL + ML | SQL data, Python venv, models |
| **Wi-Fi adapter** | Any supported Windows WLAN | Passive sensing (scan) |
| **Location services** | Enabled (recommended) | Windows Wi-Fi scan API |

---

## Software requirements

| Component | Version | Checked by setup | Auto-install (password `7787`) |
|-----------|---------|------------------|--------------------------------|
| **.NET SDK** | **10.x** | Yes | `winget install Microsoft.DotNet.SDK.10` |
| **Python** | **3.10+** (3.11/3.12 recommended) | Yes | `winget install Python.Python.3.12` |
| **SQL Server** | Express or full, local | Yes (connection test) | Manual — start service / install Express |
| **ODBC Driver 17** | For SQL Server | Yes | `winget install Microsoft.msodbcsql.17` |
| **Python venv** | `src/StarSensing.Python/venv` | Yes | `python -m venv venv` |
| **Python packages** | `requirements.txt` | Yes | `pip install -r requirements.txt` |
| **ML models** | `models/lstm_motion.*` | Yes | `train_models.py` |
| **winget** | Windows Package Manager | Used for installs | Pre-installed on Windows 11 |

---

## Python packages (`requirements.txt`)

```
numpy, scipy, scikit-learn, grpcio, grpcio-tools, pandas, pyyaml, joblib, pyodbc, tensorflow-cpu
```

Install time: **5–15 minutes** (TensorFlow is large).

---

## Ports (configurable in `.env`)

| Service | Default port | Variable |
|---------|--------------|----------|
| Engine gRPC | 5050 | `ENGINE_GRPC_PORT` |
| Python ML gRPC | 5051 | `PYTHON_PORT` |
| SQL Server | 1433 | `SQL_SERVER` |

---

## `.env` configuration reference

| Variable | Default | Description |
|----------|---------|-------------|
| `SETUP_INSTALL_PASSWORD` | `7787` | Password to authorize auto-install |
| `SQL_CONNECTION_STRING` | `Server=localhost;Database=StarSensing;...` | Engine + Dashboard SQL |
| `SQL_SERVER` | `localhost` | SQL host |
| `SQL_DATABASE` | `StarSensing` | Database name |
| `ENGINE_GRPC_PORT` | `5050` | Engine listen port |
| `ENGINE_GRPC_URL` | `http://localhost:5050` | Engine URL (synced to appsettings) |
| `PYTHON_PORT` | `5051` | Python gRPC port |
| `PYTHON_PROCESSOR_ADDRESS` | `http://localhost:5051` | Engine → Python URL |
| `SCAN_INTERVAL_MS` | `50` | Wi-Fi scan interval |
| `DATA_RETENTION_HOURS` | `24` | DB purge window (Engine config) |
| `PYTHON_TRAIN_EPOCHS` | `8` | Initial model training epochs |
| `PYTHON_MODELS_DIR` | `models` | Keras/sklearn model folder |
| `DASHBOARD_GRPC_URL` | `http://localhost:5050` | Dashboard client URL |
| `DOTNET_CONFIGURATION` | `Release` | Build configuration |

Setup **syncs** `.env` → `src/StarSensing.Engine/appsettings.json` and `src/StarSensing.Python/config.yaml` on success.

Copy `.env.example` to `.env` if starting fresh.

---

## What setup checks (in order)

1. Windows OS  
2. .NET 10 SDK (Core, Engine, Dashboard)  
3. Python 3.10+  
4. SQL Server connectivity  
5. ODBC Driver 17  
6. Python virtual environment  
7. Python pip packages  
8. Trained LSTM/CNN models  
9. Wi-Fi adapter (warning only)  
10. `StarSensing.slnx` present  

---

## Centralized SQL & gRPC Configuration (Cross-Machine Portability)

Dashboard and Python no longer require editing source code for non-`localhost` SQL instances (e.g., `localhost\SQLEXPRESS` or a remote host):

- **Dashboard** (`Services/DashboardConfig.cs`):
  - SQL connection string priority: `STAR_SENSING_CS` → `SQL_CONNECTION_STRING` → `appsettings.json` (`ConnectionStrings:StarSensing`) → `Server=localhost;...`
  - Engine gRPC URL priority: `DASHBOARD_GRPC_URL` → `ENGINE_GRPC_URL` → `appsettings.json` (`EngineGrpcUrl`) → `http://localhost:5050`
  - Default `src/StarSensing.Dashboard/appsettings.json` is copied beside the executable on build/publish.
- **Engine** (`src/StarSensing.Engine/appsettings.json`): uses standard ASP.NET Core `ConnectionStrings:StarSensing` and `Kestrel:Endpoints:gRPC:Url`.
- **Python** (`bearing_store.py` / `train_models.py`): `STAR_SENSING_CS` → `SQL_CONNECTION_STRING` → `DEFAULT_CS` (automatically normalizes `.NET` `True`/`False` booleans to ODBC `yes`/`no`).

---

## Portable Windows Bundle & CI Pipeline

- **Self-contained bundle:** Run `.\scripts\Publish-Portable.ps1` (or `-Zip`) to publish `Engine` and `Dashboard` as self-contained `win-x64` executables under `artifacts/portable/` along with staged Python sources (excluding `venv`/`__pycache__`). Target PCs do not need `.NET 10 SDK` installed for Engine/Dashboard.
- **GitHub Actions CI:** Defined in `.github/workflows/ci.yml` (`windows-latest`):
  - `.NET 10` restore, Release build, and `StarSensing.Tests`.
  - Python `3.11` `compileall` syntax check and `unittest` suite.
  - On manual `workflow_dispatch` or `v*` tags, builds and uploads `star-sensing-win-x64` (`artifacts/portable.zip`).

---

## UI Setup Wizard (v3.7.0 — `StarSensing.Launcher`)

You can configure SQL Server, Python ML, and run secret-redacted diagnostics directly from **`StarSensing.Launcher.exe`**:
- **SQL Server Setup:** Detects local `MSSQLSERVER` / `MSSQL$*` instances, tests connectivity & permissions, initializes missing tables non-destructively after confirmation, and stores optional SQL Auth passwords **only via Windows DPAPI** (`%LOCALAPPDATA%\StarSensing\sql_pwd.dpapi` — never plaintext in `.env` or `appsettings.json`).
- **Python ML Setup:** Inspects Python/venv/dependencies/port `5051`/`.keras` models; provides async `Create Venv`, `Install Dependencies`, `Verify Models`, and backed-up `Train Models...` (with synthetic-label warning).
- **Diagnostics:** Generates and copies/exports redacted reports covering `.NET 10`, Windows, Wi-Fi, Location Services, SQL, Python, and ports `5050`/`5051`.
- See `docs/CONTROL_CENTER_SETUP_WIZARD.md`.

---

## SQL Server notes

- The **Engine creates** database tables on first run if SQL is reachable.
- If you use **SQL Express**, update `.env`:
  ```
  SQL_CONNECTION_STRING=Server=localhost\SQLEXPRESS;Database=StarSensing;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False;
  ```
- Ensure the Windows service **SQL Server (SQLEXPRESS)** or **MSSQLSERVER** is **Running**.

---

## Manual setup (if auto-install fails)

```powershell
# 1. Install SDKs
winget install Microsoft.DotNet.SDK.8
winget install Microsoft.DotNet.SDK.9
winget install Python.Python.3.12
winget install Microsoft.msodbcsql.17

# 2. Python environment
cd src\StarSensing.Python
python -m venv venv
.\venv\Scripts\pip install -r requirements.txt
.\venv\Scripts\python train_models.py --epochs 8

# 3. Build
dotnet build StarSensing.slnx -c Release

# 4. Start
cd ..\..
.\Start-StarSensing.ps1 -SkipSetup
```

---

## Startup flow

```
Start-StarSensing.ps1
  ├─ Load .env
  ├─ scripts/Setup-StarSensing.ps1  (preflight + optional install)
  ├─ dotnet build
  ├─ Start Python :5051
  ├─ Start Engine :5050
  └─ Start Dashboard (WPF)
```

Skip setup (not recommended): `.\Start-StarSensing.ps1 -SkipSetup`  
Skip Python ML: `.\Start-StarSensing.ps1 -NoPython`  
Skip build: `.\Start-StarSensing.ps1 -SkipBuild`

---

## Troubleshooting

| Problem | Fix |
|---------|-----|
| Setup asks for password | Enter **`7787`** (or value in `.env`) |
| winget install fails | Run PowerShell **as Administrator** |
| SQL connection fails | Start SQL service; fix `SQL_CONNECTION_STRING` |
| Python pip slow/fails | Retry setup; ensure stable internet |
| Dashboard won't build | Install .NET **9** SDK |
| Engine won't build | Install .NET **8** SDK |
| No Wi-Fi data | Enable Wi-Fi + Location services in Windows |

---

## Security note

Change `SETUP_INSTALL_PASSWORD` in `.env` if others can access your machine.  
Do not commit production secrets — use `.env.example` as a template for sharing the repo.

See also: [`PROJECT_GUIDE.md`](PROJECT_GUIDE.md) for architecture and file map.
