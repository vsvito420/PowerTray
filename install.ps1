<#
.SYNOPSIS
  Installiert PowerTray (Tray-App) und optional das FanControl-Plugin "WattSensors".
.EXAMPLE
  .\install.ps1                      # alles, mit Rückfragen
  .\install.ps1 -Yes                 # alles, ohne Rückfragen (für Skripte / KI-Agenten)
  .\install.ps1 -Component App       # nur PowerTray
  .\install.ps1 -Component Plugin    # nur das FanControl-Plugin
#>
param(
    [ValidateSet('All', 'App', 'Plugin')] [string]$Component = 'All',
    [switch]$Yes,                 # keine Rückfragen
    [switch]$NoFanControl,        # FanControl nicht per winget installieren
    [switch]$NoAutostart,
    [switch]$NoStart,
    [string]$ImportIni,           # vorhandene PowerTray.ini übernehmen
    [string]$InstallDir           # leer = vorhandene Installation aktualisieren, sonst %LOCALAPPDATA%\Programs\PowerTray
)
$ErrorActionPreference = 'Stop'
$here   = Split-Path -Parent $MyInvocation.MyCommand.Path
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

function Say($t, $c = 'Gray') { Write-Host $t -ForegroundColor $c }
function Ask($q) { if ($Yes) { return $true }; (Read-Host "$q [J/n]") -notmatch '^(n|no|nein)$' }

function Find-FanControl {
    $p = Get-Process FanControl -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($p -and $p.Path) { return Split-Path $p.Path }
    foreach ($d in "${env:ProgramFiles(x86)}\FanControl", "$env:ProgramFiles\FanControl", "$env:LOCALAPPDATA\Programs\FanControl") {
        if (Test-Path "$d\FanControl.exe") { return $d }
    }
    $null
}

# Wo läuft PowerTray schon? Autostart-Aufgabe und laufender Prozess gelten, private Ordner paketierter Apps nicht.
function Find-PowerTray {
    $c = @()
    try { $c += [string]([xml]((schtasks.exe /Query /TN PowerTray /XML 2>$null) -join "`n")).Task.Actions.Exec.Command } catch { }
    $c += @(Get-Process PowerTray -ErrorAction SilentlyContinue | ForEach-Object { $_.Path })
    foreach ($e in $c) { if ($e -and $e -notmatch '\\Packages\\.*\\LocalCache\\' -and (Test-Path -LiteralPath $e)) { return Split-Path $e } }
    $null
}

# Startet über die Autostart-Aufgabe, wenn es sie gibt: dann läuft PowerTray immer als normaler Benutzer, auch wenn der
# Installer als Administrator oder aus einer paketierten App heraus gestartet wurde.
function Start-PowerTray {
    schtasks.exe /Query /TN PowerTray 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) { schtasks.exe /Run /TN PowerTray | Out-Null; if ($LASTEXITCODE -eq 0) { return } }
    Start-Process "$appDir\PowerTray.exe" -WorkingDirectory $appDir
}

function Get-Bin($name) {
    foreach ($p in "$here\bin\$name", "$here\$name") { if (Test-Path $p) { return $p } }
    if (Test-Path "$here\build.ps1") { & "$here\build.ps1" | Out-Host; if (Test-Path "$here\bin\$name") { return "$here\bin\$name" } }
    throw "$name nicht gefunden (weder vorgebaut noch baubar)."
}

Say "== PowerTray Installer ==" Cyan
$appDir = $InstallDir
if (-not $appDir) { $appDir = Find-PowerTray; if ($appDir) { Say "Vorhandene Installation wird aktualisiert: $appDir" } }
if (-not $appDir) { $appDir = Join-Path $env:LOCALAPPDATA 'Programs\PowerTray' }

# ---------------- App ----------------
if ($Component -in 'All', 'App') {
    $exe = Get-Bin 'PowerTray.exe'
    Get-Process PowerTray -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500
    New-Item -ItemType Directory -Force $appDir | Out-Null
    if (Test-Path "$appDir\PowerTray.exe") { Copy-Item "$appDir\PowerTray.exe" "$appDir\PowerTray.exe.alt" -Force }
    Copy-Item $exe "$appDir\PowerTray.exe" -Force
    if ($ImportIni -and (Test-Path $ImportIni)) { Copy-Item $ImportIni "$appDir\PowerTray.ini" -Force; Say "Einstellungen übernommen: $ImportIni" }

    # Standard-Energiepläne wiederherstellen, falls sie fehlen (gleiche GUID, damit die Profile passen)
    $plans = (powercfg /list) -join "`n"
    foreach ($g in 'a1841308-3541-4fab-bc81-f71556f20b4a', '8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c') {
        if ($plans -notmatch $g) { powercfg -duplicatescheme $g $g 2>$null | Out-Null; if ($LASTEXITCODE -eq 0) { Say "Energieplan $g wiederhergestellt" } }
    }

    # Startmenü-Verknüpfung
    $lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'PowerTray.lnk'
    $s = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
    $s.TargetPath = "$appDir\PowerTray.exe"; $s.WorkingDirectory = $appDir; $s.Description = 'Energieplan + Lüfterkurve umschalten'; $s.Save()
    $s = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path ([Environment]::GetFolderPath('Programs')) 'PowerTray Dashboard.lnk'))
    $s.TargetPath = "$appDir\PowerTray.exe"; $s.Arguments = '--dashboard'; $s.WorkingDirectory = $appDir; $s.Description = 'PowerTray Dashboard'; $s.Save()

    # Autostart über die Aufgabenplanung (Anmelde-Aufgabe "PowerTray"). Der frühere Run-Eintrag war unsichtbar, wenn der
    # Installer aus einer paketierten App heraus lief (z. B. Claude Desktop): dort landen HKCU-Schreibzugriffe in einem privaten Hive.
    Remove-ItemProperty $runKey PowerTray -ErrorAction SilentlyContinue
    if (-not $NoAutostart) {
        $p = Start-Process "$appDir\PowerTray.exe" -ArgumentList '--autostart=on' -Wait -PassThru
        if ($p.ExitCode -eq 0) { Say 'Autostart eingerichtet (Aufgabenplanung: PowerTray)' } else { Write-Warning 'Autostart konnte nicht eingerichtet werden - in PowerTray unter Einstellungen → Allgemein nachholen.' }
    }
    # Uninstall-Eintrag (Apps & Features)
    $u = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\PowerTray'
    New-Item $u -Force | Out-Null
    Copy-Item "$here\uninstall.ps1" "$appDir\uninstall.ps1" -Force -ErrorAction SilentlyContinue
    Set-ItemProperty $u DisplayName 'PowerTray'
    Set-ItemProperty $u DisplayVersion ((Get-Item "$appDir\PowerTray.exe").VersionInfo.FileVersion -replace '\.0$', '')
    Set-ItemProperty $u Publisher 'PowerTray'
    Set-ItemProperty $u DisplayIcon "$appDir\PowerTray.exe"
    Set-ItemProperty $u InstallLocation $appDir
    Set-ItemProperty $u UninstallString "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$appDir\uninstall.ps1`""
    Set-ItemProperty $u NoModify 1; Set-ItemProperty $u NoRepair 1
    Say "PowerTray installiert: $appDir" Green
}

# ---------------- FanControl + Plugin ----------------
if ($Component -in 'All', 'Plugin') {
    $fc = Find-FanControl
    if (-not $fc -and -not $NoFanControl -and (Get-Command winget -ErrorAction SilentlyContinue)) {
        if (Ask 'FanControl (Lüftersteuerung, kostenlos) ist nicht installiert. Jetzt per winget installieren?') {
            winget install --id Rem0o.FanControl -e --accept-source-agreements --accept-package-agreements | Out-Host
            $fc = Find-FanControl
        }
    }
    if (-not $fc) {
        Say 'FanControl nicht gefunden - Plugin übersprungen. PowerTray schaltet dann nur Energiepläne.' Yellow
    } else {
        $dll = Get-Bin 'FanControl.WattSensors.dll'
        $plug = Join-Path $fc 'Plugins'
        $fcExe = Join-Path $fc 'FanControl.exe'
        # Beenden, Kopieren und Starten gehören zusammen: FanControl läuft meist als Administrator und sperrt die DLL.
        $q = { param($p) "'" + ($p -replace "'", "''") + "'" }
        $start = if ($NoStart) { '' } else { "Start-Process -FilePath $(& $q $fcExe) -ArgumentList '-m' -WorkingDirectory $(& $q $fc)" }
        $steps = @"
`$ErrorActionPreference = 'Stop'
try {
    Get-Process FanControl -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
    New-Item -ItemType Directory -Force $(& $q $plug) | Out-Null
    Copy-Item -LiteralPath $(& $q $dll) -Destination $(& $q $plug) -Force
} finally { $start }
"@
        # Geht es ohne Adminrechte? Nur wenn der Ordner beschreibbar ist und FanControl nicht als Administrator läuft
        # (dessen Pfad ist für normale Benutzer nicht lesbar).
        $direct = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        if (-not $direct) {
            $probe = Join-Path $fc 'PowerTray-Schreibtest.tmp'
            try { Set-Content $probe '' -ErrorAction Stop; Remove-Item $probe; $direct = -not (Get-Process FanControl -ErrorAction SilentlyContinue | Where-Object { -not $_.Path }) } catch { }
        }
        try {
            if ($direct) { & ([scriptblock]::Create($steps)) }
            else {
                Say 'Für den FanControl-Plugin-Ordner sind Adminrechte nötig - bitte die Windows-Abfrage bestätigen.' Yellow
                $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($steps))
                # kein -Wait: das würde auch auf das daraus gestartete FanControl warten
                $p = Start-Process powershell.exe -Verb RunAs -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile', '-EncodedCommand', $enc
                [void]$p.WaitForExit(60000)
            }
        } catch { Say $_.Exception.Message Red }
        $target = Join-Path $plug 'FanControl.WattSensors.dll'
        if ((Test-Path $target) -and (Get-FileHash $target).Hash -eq (Get-FileHash $dll).Hash) { Say "Plugin installiert: $plug" Green }
        else { Say 'Das Plugin wurde NICHT aktualisiert. PowerTray läuft trotzdem; Installer später mit "-Component Plugin" wiederholen.' Red }
    }
}

if ($Component -in 'All', 'App' -and -not $NoStart) { Start-PowerTray }

Say ''
Say 'Fertig. Nächste Schritte:' Cyan
Say ' 1. Tray-Icon (3-4 Balken) suchen, ggf. über ^ in der Taskleiste anheften.'
Say ' 2. In FanControl Lüfterkurven anlegen und speichern, z. B. als Leise / Ausgewogen / Leistung.'
Say ' 3. Tray-Menü → Einstellungen: Profile zuordnen. Reiter "Status" zeigt, ob alles zusammenspielt.'
Say '    Tipp: Claude oder ChatGPT können das mit AGENTS.md aus dem Repo für dich einrichten.'
