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

Write-Host "Publishing StarSensing.Engine ($Runtime, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $Root "src\StarSensing.Engine\StarSensing.Engine.csproj") `
    -c $Configuration -r $Runtime --self-contained true -o $EngOut --nologo
if ($LASTEXITCODE -ne 0) { throw "Engine publish failed with exit code $LASTEXITCODE" }

Write-Host "Publishing StarSensing.Dashboard ($Runtime, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $Root "src\StarSensing.Dashboard\StarSensing.Dashboard.csproj") `
    -c $Configuration -r $Runtime --self-contained true -o $DashOut --nologo
if ($LASTEXITCODE -ne 0) { throw "Dashboard publish failed with exit code $LASTEXITCODE" }

Write-Host "Publishing StarSensing.Launcher ($Runtime, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $Root "src\StarSensing.Launcher\StarSensing.Launcher.csproj") `
    -c $Configuration -r $Runtime --self-contained true -o $OutRoot --nologo
if ($LASTEXITCODE -ne 0) { throw "Launcher publish failed with exit code $LASTEXITCODE" }

Write-Host "Staging Python sources (excluding venv & __pycache__)..." -ForegroundColor Cyan
$PySrc = Join-Path $Root "src\StarSensing.Python"
Get-ChildItem -Path $PySrc -Force | Where-Object {
    $_.Name -notin @("venv", "__pycache__", ".pytest_cache")
} | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination (Join-Path $PyOut $_.Name) -Recurse -Force
}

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
   - Inside Python\: python -m venv venv && venv\Scripts\pip install -r requirements.txt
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
