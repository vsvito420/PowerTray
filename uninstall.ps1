# Entfernt PowerTray und das FanControl-Plugin. Einstellungen (PowerTray.ini) bleiben nur mit -KeepSettings erhalten.
param([switch]$KeepSettings)
$ErrorActionPreference = 'SilentlyContinue'
$appDir = if (Test-Path (Join-Path $PSScriptRoot 'PowerTray.exe')) { $PSScriptRoot } else { Join-Path $env:LOCALAPPDATA 'Programs\PowerTray' }

Get-Process PowerTray | Stop-Process -Force
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' PowerTray
schtasks.exe /Delete /TN PowerTray /F 2>$null | Out-Null
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'PowerTray.lnk') -Force
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'PowerTray Dashboard.lnk') -Force
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\PowerTray' -Recurse -Force
Start-Sleep -Milliseconds 500
# Nur eigene Dateien löschen: der Ordner ist frei wählbar und kann auch andere Dinge enthalten.
$own = 'PowerTray.exe', 'PowerTray.exe.alt', 'uninstall.ps1'
if (-not $KeepSettings) { $own += 'PowerTray.ini' }
foreach ($f in $own) { Remove-Item -LiteralPath (Join-Path $appDir $f) -Force }
if (-not (Get-ChildItem $appDir -Force)) { Remove-Item $appDir -Force }

foreach ($d in "${env:ProgramFiles(x86)}\FanControl", "$env:ProgramFiles\FanControl", "$env:LOCALAPPDATA\Programs\FanControl") {
    $dll = Join-Path $d 'Plugins\FanControl.WattSensors.dll'
    if (Test-Path $dll) {
        # FanControl läuft meist als Administrator und sperrt die DLL -> alles in einem Schritt mit Adminrechten
        $d1 = $dll -replace "'", "''"; $d2 = $d -replace "'", "''"
        $start = if (Get-Process FanControl) { "Start-Process '$d2\FanControl.exe' -ArgumentList '-m' -WorkingDirectory '$d2'" } else { '' }
        $steps = "Get-Process FanControl -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 2; Remove-Item -LiteralPath '$d1' -Force; $start"
        $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($steps))
$p = Start-Process powershell.exe -Verb RunAs -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile', '-EncodedCommand', $enc   # kein -Wait: das würde auch auf FanControl warten
        [void]$p.WaitForExit(60000)
        if (Test-Path $dll) { Write-Warning "Plugin konnte nicht entfernt werden: $dll" }
    }
}
Write-Host 'PowerTray wurde entfernt.' -ForegroundColor Green
