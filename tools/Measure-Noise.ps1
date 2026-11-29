<#
.SYNOPSIS
  Lärm-Messung: setzt jede Lüftergruppe nacheinander auf feste Stufen (temporäre FanControl-Konfigurationen)
  und misst den A-bewerteten Pegel übers Mikrofon (tools\Record-Mic.ps1, Median -> robust gegen kurze Geräusche).
  Ergebnis: %ProgramData%\PowerTray\laerm.csv  (Schritt, Gruppe, %, RPM je Anschluss, dBA)
  Am Ende wird immer -Restore aktiviert und PowerTray wieder gestartet.
.EXAMPLE
  .\Measure-Noise.ps1 -Mic Brio
#>
param(
    [string]$Mic = 'Brio',
    [string]$Base = 'Ausgewogen.json',
    [string]$Restore = 'Ausgewogen.json',
    [int]$SettleSec = 6,
    [double]$MeasureSec = 6,
    [int[]]$Levels = @(40, 60, 80, 100),
    [string]$Out = (Join-Path $env:ProgramData 'PowerTray\laerm.csv')
)
$ErrorActionPreference = 'Stop'
$fcDir = 'C:\Program Files (x86)\FanControl'
$fcExe = Join-Path $fcDir 'FanControl.exe'
$cfgDir = Join-Path $fcDir 'Configurations'
$live = Join-Path $env:ProgramData 'PowerTray\live.json'
$rec = Join-Path $PSScriptRoot 'Record-Mic.ps1'

# Gruppe -> FanControl-Control-Identifier (aus userConfig.json) - Werte vom Referenz-PC, für andere PCs anpassen
$Groups = [ordered]@{
    CPU    = @('/lpc/nct6797d/control/1')
    BACK   = @('/lpc/nct6797d/control/2')
    BOTTOM = @('/lpc/nct6797d/control/3')
    SIDE   = @('/lpc/nct6797d/control/5')
    TOP    = @('/lpc/nct6797d/control/6')
    GPU    = @('ADLX/AMD Radeon RX 7900 XTX/768/control')
    PUMP   = @('/lpc/nct6797d/control/0')
}
# Achtung: PowerShell-Variablen sind nicht case-sensitiv - Schleifenvariablen nie wie Tabellen nennen ($g/$G)
$baseline = @{ CPU = 30; BACK = 20; BOTTOM = 20; SIDE = 20; TOP = 20; GPU = 0; PUMP = 100 }

$steps = New-Object System.Collections.ArrayList
[void]$steps.Add(@{ Name = 'baseline'; Grp = '-'; Pct = 0; Set = @{} })
foreach ($g in $Groups.Keys) {
    foreach ($p in $Levels) { [void]$steps.Add(@{ Name = "$g-$p"; Grp = $g; Pct = $p; Set = @{ $g = $p } }) }
    [void]$steps.Add(@{ Name = "baseline"; Grp = '-'; Pct = 0; Set = @{} })
}
foreach ($p in 30, 40, 50, 60, 70) { [void]$steps.Add(@{ Name = "CASEALL-$p"; Grp = 'CASEALL'; Pct = $p; Set = @{ BACK = $p; BOTTOM = $p; SIDE = $p; TOP = $p } }) }
[void]$steps.Add(@{ Name = 'baseline'; Grp = '-'; Pct = 0; Set = @{} })

$baseJson = Get-Content (Join-Path $cfgDir $Base) -Raw -Encoding UTF8
$bk = Join-Path $cfgDir ("Backup-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Force $bk | Out-Null
Get-ChildItem $cfgDir -Filter *.json | Copy-Item -Destination $bk
Write-Host "Backup: $bk"

function Read-Rpm {
    try {
        $j = Get-Content $live -Raw -ErrorAction Stop | ConvertFrom-Json
        $h = @{}; foreach ($hw in $j.hw) { foreach ($s in $hw.s) { $h[$s.id] = [double]$s.v } }
        0..6 | ForEach-Object { $h["/lpc/nct6797d/0/fan/$_"] }
    } catch { 0..6 | ForEach-Object { $null } }
}

function Apply($vals, $n) {
    $cfg = $baseJson | ConvertFrom-Json
    $curves = @($cfg.FanControl.FanCurves)
    foreach ($g in $Groups.Keys) { $curves += [pscustomobject][ordered]@{ Name = "NOISE $g"; IsHidden = $false; CommandMode = 0; Percent = [int]$vals[$g] } }
    $cfg.FanControl.FanCurves = $curves
    foreach ($c in $cfg.FanControl.Controls) {
        foreach ($g in $Groups.Keys) {
            if ($Groups[$g] -contains $c.Identifier) {
                $c.Enable = $true; $c.ManualControl = $false
                $c.SelectedFanCurve = [pscustomobject]@{ Name = "NOISE $g" }
                $c.SelectedCommandStepUp = 100; $c.SelectedCommandStepDown = 100; $c.MinimumPercent = 0
            }
        }
    }
    $file = "PT-Noise-$n.json"
    [IO.File]::WriteAllText((Join-Path $cfgDir $file), ($cfg | ConvertTo-Json -Depth 30), (New-Object Text.UTF8Encoding $false))
    Start-Process $fcExe -ArgumentList "-c `"$file`"" -WorkingDirectory $fcDir
}

$ptWasRunning = [bool](Get-Process PowerTray -ErrorAction SilentlyContinue)
Get-Process PowerTray -ErrorAction SilentlyContinue | Stop-Process -Force   # Automatik/Wächter während der Messung aus
"step,time,name,group,pct,rpm0,rpm1,rpm2,rpm3,rpm4,rpm5,rpm6,dBA_median,dBA_p20,dBA_energy,dBA_max" | Set-Content $Out -Encoding UTF8
try {
    $n = 0
    foreach ($st in $steps) {
        $n++
        $vals = @{}; foreach ($k in $baseline.Keys) { $vals[$k] = $baseline[$k] }
        foreach ($k in $st.Set.Keys) { $vals[$k] = $st.Set[$k] }
        Apply $vals $n
        Start-Sleep $SettleSec
        $m = & $rec -Mic $Mic -Seconds $MeasureSec
        $rpm = Read-Rpm
        $line = @($n, (Get-Date).ToString('HH:mm:ss'), $st.Name, $st.Grp, $st.Pct) + $rpm + @($m.dBA_median, $m.dBA_p20, $m.dBA_energy, $m.dBA_max)
        ($line | ForEach-Object { if ($_ -is [double]) { $_.ToString([Globalization.CultureInfo]::InvariantCulture) } else { "$_" } }) -join ',' | Add-Content $Out -Encoding UTF8
        Write-Host ("{0,2}/{1} {2,-14} {3,6} dBA (median)" -f $n, $steps.Count, $st.Name, $m.dBA_median)
        Get-ChildItem $cfgDir -Filter 'PT-Noise-*.json' | Where-Object { $_.Name -ne "PT-Noise-$n.json" } | Remove-Item -Force -ErrorAction SilentlyContinue
    }
} finally {
    Start-Process $fcExe -ArgumentList "-c `"$Restore`"" -WorkingDirectory $fcDir
    Start-Sleep 3
    Get-ChildItem $cfgDir -Filter 'PT-Noise-*.json' | Remove-Item -Force -ErrorAction SilentlyContinue
    if ($ptWasRunning) {
        $pt = @('C:\Tools\PowerTray\PowerTray.exe', (Join-Path $env:LOCALAPPDATA 'Programs\PowerTray\PowerTray.exe')) | Where-Object { Test-Path $_ } | Select-Object -First 1
        if ($pt) { Start-Process $pt }
    }
    Write-Host "Profil $Restore wiederhergestellt. Ergebnis: $Out"
}
