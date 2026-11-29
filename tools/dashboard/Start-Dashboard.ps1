<#
.SYNOPSIS
  Startet das PowerTray-Live-Dashboard: lokalen Node-Server (falls nicht schon läuft) und ein Edge-App-Fenster
  ohne Browserleiste auf dem gewünschten Monitor.
.EXAMPLE
  .\Start-Dashboard.ps1                      # auf dem Monitor mit "ASUS" im Namen, sonst dem ersten Nicht-Hauptmonitor
  .\Start-Dashboard.ps1 -Monitor 2 -NoWindow # nur Server
#>
param(
    [string]$Monitor = '',               # Nummer (1-basiert, Windows-Reihenfolge); leer = Zweitmonitor automatisch
    [int]$Port = 8777,
    [switch]$NoWindow
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

# ---- Server ----
$listening = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
if (-not $listening) {
    $node = (Get-Command node -ErrorAction SilentlyContinue).Source
    if (-not $node) { throw 'Node.js nicht gefunden (https://nodejs.org).' }
    $env:PT_DASH_PORT = $Port
    Start-Process $node -ArgumentList "`"$here\server.js`"" -WindowStyle Hidden -WorkingDirectory $here
    for ($i = 0; $i -lt 20 -and -not (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
}
if ($NoWindow) { return }

# ---- Monitor finden ----
# Nummer = Windows-Reihenfolge (1-basiert). Sonst: erster Nicht-Hauptmonitor mit 1080p (Zweitmonitor), dann irgendein Nicht-Hauptmonitor.
Add-Type -AssemblyName System.Windows.Forms
$screens = [System.Windows.Forms.Screen]::AllScreens
$target = $null
if ($Monitor -match '^\d+$') { $target = $screens[[int]$Monitor - 1] }
if (-not $target) { $target = $screens | Where-Object { -not $_.Primary -and $_.Bounds.Height -eq 1080 } | Select-Object -First 1 }
if (-not $target) { $target = $screens | Where-Object { -not $_.Primary } | Select-Object -First 1 }
if (-not $target) { $target = [System.Windows.Forms.Screen]::PrimaryScreen }
$wa = $target.WorkingArea

# ---- Edge-App-Fenster (eigenes Profil, damit Position/Größe gelten und dein Browser unberührt bleibt) ----
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { Start-Process "http://127.0.0.1:$Port"; return }
$profileDir = Join-Path $env:LOCALAPPDATA 'PowerTray\DashboardEdge'
New-Item -ItemType Directory -Force $profileDir | Out-Null
Start-Process $edge -ArgumentList @("--app=http://127.0.0.1:$Port", "--user-data-dir=`"$profileDir`"", "--window-position=$($wa.X),$($wa.Y)", "--window-size=$($wa.Width),$($wa.Height)", '--no-first-run', '--disable-features=Translate')
