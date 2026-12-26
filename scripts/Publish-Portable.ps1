<#
.SYNOPSIS
    Publishes a self-contained Windows x64 portable bundle of STAR_SENSING.
.DESCRIPTION
    Builds StarSensing.Engine and StarSensing.Dashboard as self-contained win-x64 executables
    (no .NET 10 SDK/runtime required on the target PC) and stages Python sources (excluding venv)
    under artifacts/portable/.
#>
param(
    [string]$OutputDir = "artifacts\portable",
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [switch]$Zip
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$OutRoot = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $Root $OutputDir }
$EngOut = Join-Path $OutRoot "Engine"
$DashOut = Join-Path $OutRoot "Dashboard"
$PyOut = Join-Path $OutRoot "Python"

if (Test-Path $OutRoot) { Remove-Item -Recurse -Force $OutRoot }
New-Item -ItemType Directory -Force -Path $EngOut, $DashOut, $PyOut | Out-Null

$gitSha = "unknown"
$gitDirty = $false
try {
    $shaOut = (git -C $Root rev-parse --short HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and $shaOut) { $gitSha = $shaOut.Trim() }
    $statusOut = (git -C $Root status --porcelain 2>$null)
    if ($LASTEXITCODE -eq 0 -and $statusOut) { $gitDirty = $true }
} catch { }
$sourceRev = if ($gitDirty) { "$gitSha-dirty" } else { $gitSha }
Write-Host "Build provenance: SourceRevisionId=$sourceRev (dirty=$gitDirty)" -ForegroundColor Cyan

Write-Host "Publishing StarSensing.Engine ($Runtime, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $Root "src\StarSensing.Engine\StarSensing.Engine.csproj") `
    -c $Configuration -r $Runtime --self-contained true -p:DebugType=none -p:DebugSymbols=false -p:SourceRevisionId=$sourceRev -o $EngOut --nologo
if ($LASTEXITCODE -ne 0) { throw "Engine publish failed with exit code $LASTEXITCODE" }

Write-Host "Publishing StarSensing.Dashboard ($Runtime, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $Root "src\StarSensing.Dashboard\StarSensing.Dashboard.csproj") `
    -c $Configuration -r $Runtime --self-contained true -p:DebugType=none -p:DebugSymbols=false -p:SourceRevisionId=$sourceRev -o $DashOut --nologo
if ($LASTEXITCODE -ne 0) { throw "Dashboard publish failed with exit code $LASTEXITCODE" }

Write-Host "Publishing StarSensing.Launcher ($Runtime, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $Root "src\StarSensing.Launcher\StarSensing.Launcher.csproj") `
    -c $Configuration -r $Runtime --self-contained true -p:DebugType=none -p:DebugSymbols=false -p:SourceRevisionId=$sourceRev -o $OutRoot --nologo
if ($LASTEXITCODE -ne 0) { throw "Launcher publish failed with exit code $LASTEXITCODE" }

# Strip any transitive native/managed debug symbols (*.pdb) from the portable release bundle.
Get-ChildItem -Path $OutRoot -Recurse -Filter "*.pdb" -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "Staging Python sources (excluding venv, caches, backups, candidates, .env*)..." -ForegroundColor Cyan
$PySrc = (Resolve-Path (Join-Path $Root "src\StarSensing.Python")).Path
Get-ChildItem -Path $PySrc -Recurse -Force -File | ForEach-Object {
    $rel = $_.FullName.Substring($PySrc.Length).TrimStart('\', '/')
    if ($rel -match '(^|[\\/])(venv|__pycache__|\.pytest_cache|tests)([\\/]|$)') { return }
    if ($rel -match '^models[\\/](backups|candidates)([\\/]|$)') { return }
    if ($rel -eq 'models\last_training_report.json' -or $rel -eq 'models/last_training_report.json') { return }
    if ($_.Name -like '.env*' -or $_.Extension -in @('.pyc', '.pyo')) { return }
    $dest = Join-Path $PyOut $rel
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
    Copy-Item -LiteralPath $_.FullName -Destination $dest -Force
}

$prov = @"
STAR_SENSING Portable Release Provenance
BuiltUtc=$(([DateTimeOffset]::UtcNow).ToString('o'))
Runtime=$Runtime
Configuration=$Configuration
GitBaseCommit=$gitSha
GitWorkingTreeDirty=$gitDirty
SourceRevisionId=$sourceRev
Note=$(if ($gitDirty) { 'UNCOMMITTED WORKING TREE — binary does NOT represent clean commit ' + $gitSha } else { 'Clean tagged/committed build' })
"@
Set-Content -Path (Join-Path $OutRoot "BUILD_PROVENANCE.txt") -Value $prov -Encoding UTF8

$readme = @"
STAR_SENSING Portable Bundle ($Runtime)
========================================
1. Ensure Windows 10/11 (64-bit) with Wi-Fi adapter and Location Services enabled.
2. Optional SQL Server config:
   - Edit Engine\appsettings.json -> ConnectionStrings:StarSensing
   - Edit Dashboard\appsettings.json -> ConnectionStrings:StarSensing & EngineGrpcUrl
   - Or set env vars SQL_CONNECTION_STRING / STAR_SENSING_CS and DASHBOARD_GRPC_URL.
3. Optional Python ML (:5051):
   - Requires Python 3.10+ on the target machine.
   - Inside Python\: python -m venv venv; .\venv\Scripts\pip install -r requirements.txt
   - Run: venv\Scripts\python.exe server.py
   - Without Python, Engine falls back automatically to C# rule-based motion detection.
4. Start (easiest):
   - Double-click StarSensing.Launcher.exe for one-click START ALL / STOP ALL & live logs.
   (Or run Engine\StarSensing.Engine.exe and Dashboard\StarSensing.Dashboard.exe manually.)
"@
Set-Content -Path (Join-Path $OutRoot "PORTABLE_README.txt") -Value $readme -Encoding UTF8

if ($Zip) {
    $zipPath = "$OutRoot.zip"
    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    Compress-Archive -Path "$OutRoot\*" -DestinationPath $zipPath
    Write-Host "Created archive: $zipPath" -ForegroundColor Green
}

Write-Host "Portable bundle ready at: $OutRoot" -ForegroundColor Green
