<#
.SYNOPSIS
  Tauscht FanControl.WattSensors.dll gegen die neu gebaute Version aus bin\ (schreibt zusätzlich GPU-Werte in live.json).
  Braucht Adminrechte (Plugins-Ordner unter Program Files). Sichert die alte DLL und stellt sie automatisch wieder her,
  falls das neue Plugin nach dem Neustart von FanControl nicht meldet.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
$new = Join-Path $root 'bin\FanControl.WattSensors.dll'
$fc = 'C:\Program Files (x86)\FanControl'
$dst = Join-Path $fc 'Plugins\FanControl.WattSensors.dll'
$bak = "$dst.bak-" + (Get-Date -Format 'yyyyMMdd-HHmmss')
$log = Join-Path $fc 'log.txt'
$profileName = try { (Get-Content (Join-Path $fc 'Configurations\CACHE') -Raw | ConvertFrom-Json).CurrentConfigFileName } catch { 'Leistung.json' }

if (-not (Test-Path $new)) { throw "Neue DLL fehlt: $new (erst bauen)" }
function Restart-FC { Get-Process FanControl -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 2; Start-Process (Join-Path $fc 'FanControl.exe') -ArgumentList "-c `"$profileName`"" -WorkingDirectory $fc }
function Wait-Plugin($since) {
    for ($i = 0; $i -lt 60; $i++) { # LiveBridge öffnet erst ~10 s nach dem Start
        Start-Sleep 1
        $j = try { Get-Content 'C:\ProgramData\PowerTray\live.json' -Raw | ConvertFrom-Json } catch { $null }
        if ($j -and $j.pt -and (Get-Item 'C:\ProgramData\PowerTray\live.json').LastWriteTime -gt $since) { return $true }
    }
    $false
}

Copy-Item $dst $bak
Write-Host "Backup: $bak"
$t0 = Get-Date
Get-Process FanControl -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 2
Copy-Item $new $dst -Force
Restart-FC
if (Wait-Plugin $t0) { Write-Host 'OK: neues Plugin läuft, GPU-Werte kommen in live.json an.' -ForegroundColor Green }
else {
    Write-Warning 'Neues Plugin meldet sich nicht - stelle die alte Version wieder her.'
    Get-Process FanControl -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 2
    Copy-Item $bak $dst -Force
    Restart-FC
    Write-Host 'Alte Version wiederhergestellt.'
}
Start-Sleep 3
