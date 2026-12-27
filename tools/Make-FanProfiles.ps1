<#
.SYNOPSIS
  Erzeugt FanControl-Profile (Leise/Ausgewogen/Leistung/Turbo) aus dem Gehäuse-Layout in PowerTray.ini.
  Funktioniert für beliebige Layouts: Front-/Top-/Boden-/Seitenlüfter, AIO-Radiatoren, beliebige Richtungen.

  Jede Lüftergruppe bekommt eine Mix-Kurve (Maximum) aus den Quellen, die für ihre Rolle zählen:
    CPU-Kühler / AIO-Radiator : CPU-Watt + CPU-Notfall
    GPU-Lüfter                : GPU-Watt (nie 0 %) + GPU-Hotspot (langsam)
    Zuluft unten              : GPU-Watt (gedeckelt) + Gehäuseluft + GPU-Dauer + GPU-Notfall   (bläst auf die Grafikkarte)
    Zuluft vorne/seite/oben   : CPU-Watt + GPU-Watt + Gehäuseluft + GPU-Dauer + Notfälle
    Abluft hinten             : CPU-Watt + Gehäuseluft + CPU-Dauer (stark) + CPU-Notfall        (direkt hinter dem CPU-Kühler)
    Abluft oben/sonst         : CPU-Watt + Gesamt-Watt + Gehäuseluft + CPU-Dauer (schwach) + GPU-Dauer + Notfälle
  "Dauer" = Temperaturkurve mit 20 s Reaktionszeit hoch / 45 s runter: reagiert auf anhaltende Wärme, nicht auf Spitzen.
    Optional (wenn in [Sensoren] gesetzt): VRM -> Abluft hinten/oben, Chipsatz -> Zuluft unten/seite.
  Überdruck: Abluftkurven liegen -Pressure Prozentpunkte unter den Zuluftkurven.
  Watt-Achsen werden auf CpuMaxWatt/GpuMaxWatt aus FanControl.WattSensors.ini skaliert (Referenz 250 W / 400 W).

  Eingaben (PowerTray.ini):
    [Gehaeuse]   LuefterN=Position|FanControl-NickName|Anzahl|rein/raus|Radiator
    [Sensoren]   CpuTemp=, GpuHotspot=, Gehaeuseluft=, VRM=, Chipsatz=   (FanControl-Sensor-IDs; fehlende Quellen werden weggelassen)
  Vorher wird Configurations\ nach Backup-<Zeit> gesichert. Kalibrierung/Namen kommen aus -Base (userConfig.json).
.EXAMPLE
  .\Make-FanProfiles.ps1                 # alle Profile neu schreiben
  .\Make-FanProfiles.ps1 -WhatIf         # nur anzeigen, welche Kurven welcher Lüfter bekäme
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Ini = (Join-Path $env:LOCALAPPDATA 'Programs\PowerTray\PowerTray.ini'),
    [string]$FanControlDir,
    [string]$Base = 'userConfig.json',
    [int]$Pressure = 6
)
$ErrorActionPreference = 'Stop'

function Read-Ini($path) {
    $s = @{}; $cur = $null
    foreach ($l in Get-Content $path -Encoding UTF8) {
        $l = $l.Trim()
        if ($l -eq '' -or $l.StartsWith(';')) { continue }
        if ($l -match '^\[(.+)\]$') { $cur = @{}; $s[$Matches[1]] = $cur; continue }
        if ($cur -ne $null -and $l -match '^([^=]+)=(.*)$') { $cur[$Matches[1].Trim()] = ($Matches[2] -replace '\s;.*$', '').Trim() }
    }
    $s
}
function Find-FanControl {
    foreach ($d in $FanControlDir, "${env:ProgramFiles(x86)}\FanControl", "$env:ProgramFiles\FanControl", "$env:LOCALAPPDATA\Programs\FanControl") { if ($d -and (Test-Path "$d\FanControl.exe")) { return $d } }
    throw 'FanControl nicht gefunden (-FanControlDir angeben).'
}

$fc = Find-FanControl
$cfgDir = Join-Path $fc 'Configurations'
$conf = Read-Ini $Ini
$plug = Join-Path $fc 'Plugins\FanControl.WattSensors.ini'
$cpuMax = 250; $gpuMax = 400
if (Test-Path $plug) { $pi = Read-Ini $plug; foreach ($l in Get-Content $plug) { if ($l -match '^\s*CpuMaxWatt\s*=\s*([\d.]+)') { $cpuMax = [double]$Matches[1] }; if ($l -match '^\s*GpuMaxWatt\s*=\s*([\d.]+)') { $gpuMax = [double]$Matches[1] } } }
$kc = $cpuMax / 250; $kg = $gpuMax / 400; $kt = ($cpuMax + $gpuMax) / 650

# ---- Sensoren ----
$sens = if ($conf.ContainsKey('Sensoren')) { $conf['Sensoren'] } else { @{} }
$S = @{
    CpuW    = 'Watt-Sensoren (CPU/GPU)/WattSensors/cpu/package'
    GpuW    = 'Watt-Sensoren (CPU/GPU)/WattSensors/gpu/board'
    TotalW  = 'Watt-Sensoren (CPU/GPU)/WattSensors/total'
    CpuTemp = $sens['CpuTemp']
    GpuHot  = $sens['GpuHotspot']
    CaseAir = $sens['Gehaeuseluft']
    Vrm     = $sens['VRM']        # Board-Sensor am CPU-Sockel / Spannungswandlern (optional)
    Pch     = $sens['Chipsatz']   # Chipsatz-Sensor, sitzt meist unter/neben der Grafikkarte (optional)
}

# ---- Layout ----
$groups = @()
$g = if ($conf.ContainsKey('Gehaeuse')) { $conf['Gehaeuse'] } else { @{} }
$posMap = @{ cpu = 'CPU'; gpu = 'GPU'; unten = 'Unten'; bottom = 'Unten'; seite = 'Seite'; side = 'Seite'; vorne = 'Vorne'; front = 'Vorne'; hinten = 'Hinten'; rear = 'Hinten'; back = 'Hinten'; oben = 'Oben'; top = 'Oben' }
$defaultIn = @{ Unten = $true; Seite = $true; Vorne = $true; Hinten = $false; Oben = $false }
foreach ($k in ($g.Keys | Where-Object { $_ -match '^(Luefter|Fan)\d+$' } | Sort-Object { [int]($_ -replace '\D') })) {
    $p = $g[$k] -split '\|' | ForEach-Object { $_.Trim() }
    $pos = $posMap[$p[0].ToLower()]; if (-not $pos) { Write-Warning "Unbekannte Position in $k=$($g[$k])"; continue }
    $dir = if ($p.Count -gt 3 -and $p[3] -match '^(rein|in)$') { $true } elseif ($p.Count -gt 3 -and $p[3] -match '^(raus|out)$') { $false } else { $defaultIn[$pos] }
    $groups += [pscustomobject]@{ Pos = $pos; Nick = $p[1]; Intake = $dir; Radiator = ($p -contains 'Radiator' -or $p -contains 'AIO') }
}
if (-not $groups) {   # Kurzform: Position=NickName|Anzahl
    foreach ($pos in 'CPU', 'GPU', 'Unten', 'Seite', 'Vorne', 'Hinten', 'Oben') {
        if ($g[$pos]) { $groups += [pscustomobject]@{ Pos = $pos; Nick = ($g[$pos] -split '\|')[0].Trim(); Intake = $defaultIn[$pos]; Radiator = $false } }
    }
}
if (-not $groups) { throw "Kein Layout in [Gehaeuse] von $Ini." }

# ---- Profile (Referenz: CPU 250 W, GPU 400 W; x-Werte werden skaliert) ----
# Leistung = auf dem Referenz-PC unter GTA V (Ultra, ~90 W CPU / ~400 W GPU) gemessenes Optimum (siehe AGENTS.md 6b).
# Zwei Ebenen pro Gruppe, die Mix-Kurve nimmt das Maximum:
#   schnell: Watt-Kurven (Last) - weiche Rampen, Hysterese gegen Pendeln
#   langsam: "Dauer"-Kurven auf CPU-Temp / GPU-Hotspot - greifen erst, wenn es 20 s warm bleibt, fallen erst nach 45 s
# Rear = Abluft hinten (direkt hinter dem CPU-Kühler, übernimmt die CPU-Dauerwärme), GpuBottom = Zuluft unten (oft laut -> gedeckelt)
# GpuFan beginnt nie bei 0 %: Zero-RPM führt bei RDNA3 zu kurzen 100-%-Stößen, sobald die Karte ~50 °C erreicht.
$Profiles = [ordered]@{
    Leise      = @{ CpuFan = '30,20', '50,45', '80,65', '100,78', '130,90', '160,100'; CpuCase = '40,18', '80,24', '110,36', '130,46', '160,58', '200,70'
                    Rear = '40,20', '80,35', '110,48', '140,60', '180,72'
                    GpuCase = '100,18', '200,22', '300,32', '380,42', '450,55'; GpuBottom = '100,18', '300,20', '400,24', '480,32'
                    Total = '150,18', '300,24', '450,36', '650,55'; Air = '33,0', '36,30', '40,55', '45,85', '50,100'
                    CpuHot = '88,0', '93,90', '97,100'; GpuHot = '90,0', '98,70', '105,100'; GpuFan = '0,28', '250,28', '330,34', '400,44', '460,56'; GpuFanHot = '78,28', '88,42', '94,56', '100,76', '105,100'
                    CpuDauerH = '80,0', '84,45', '88,65', '92,85', '95,100'; CpuDauerO = '84,0', '88,40', '92,70', '95,90'; GpuDauer = '82,0', '88,40', '94,60', '100,90'
                    Vrm = '75,0', '85,60', '95,100'; Pch = '58,0', '65,50', '72,100'
                    Up = 2; Down = 8; StepUp = 4; StepDown = 2 }
    Ausgewogen = @{ CpuFan = '40,30', '80,45', '110,60', '130,70', '160,85', '200,100'; CpuCase = '40,20', '80,30', '110,45', '130,58', '160,70', '200,82'
                    Rear = '40,22', '80,42', '110,56', '130,66', '170,80'
                    GpuCase = '100,20', '200,26', '300,38', '380,50', '450,65'; GpuBottom = '100,20', '300,22', '400,28', '480,36'
                    Total = '150,20', '300,30', '450,45', '650,65'; Air = '32,0', '35,30', '38,55', '42,85', '46,100'
                    CpuHot = '86,0', '91,90', '95,100'; GpuHot = '88,0', '96,70', '103,100'; GpuFan = '0,30', '250,30', '330,38', '400,48', '460,60'; GpuFanHot = '76,30', '84,44', '90,56', '96,74', '102,100'
                    CpuDauerH = '78,0', '82,50', '86,66', '90,82', '94,100'; CpuDauerO = '82,0', '86,40', '90,62', '94,85'; GpuDauer = '80,0', '85,38', '91,58', '97,80', '102,100'
                    Vrm = '72,0', '82,60', '92,100'; Pch = '56,0', '63,50', '70,100'
                    Up = 2; Down = 8; StepUp = 4; StepDown = 2 }
    Leistung   = @{ CpuFan = '30,25', '50,60', '70,85', '85,100', '130,100'; CpuCase = '40,20', '80,40', '110,55', '140,65'
                    Rear = '40,25', '80,50', '100,62', '120,72', '160,85'
                    GpuCase = '100,22', '250,35', '350,50', '420,58', '480,68'; GpuBottom = '100,20', '300,22', '400,28', '480,38'
                    Total = '150,22', '300,35', '450,48', '600,60'; Air = '35,20', '38,35', '41,60', '45,90'
                    CpuHot = '88,0', '92,90', '95,100'; GpuHot = '88,0', '95,75', '100,100'; GpuFan = '0,30', '250,32', '330,40', '400,50', '460,62'; GpuFanHot = '75,30', '82,45', '88,55', '94,70', '100,90'
                    CpuDauerH = '76,0', '80,55', '84,70', '88,85', '92,100'; CpuDauerO = '80,0', '84,40', '88,60', '92,85'; GpuDauer = '78,0', '82,35', '88,55', '94,75', '100,95'
                    Vrm = '70,0', '80,65', '90,100'; Pch = '54,0', '61,55', '68,100'
                    Up = 2; Down = 8; StepUp = 4; StepDown = 2 }
    Turbo      = @{ CpuFan = '40,45', '80,70', '110,88', '130,100'; CpuCase = '40,35', '80,55', '110,75', '130,88', '160,100'
                    Rear = '40,35', '80,60', '110,80', '140,100'
                    GpuCase = '100,30', '200,48', '300,70', '380,90', '420,100'; GpuBottom = '100,25', '300,40', '400,60', '450,80'
                    Total = '150,30', '300,50', '450,75', '600,100'; Air = '30,0', '33,45', '36,75', '40,100'
                    CpuHot = '80,0', '86,90', '90,100'; GpuHot = '80,0', '90,80', '96,100'; GpuFan = '0,30', '200,45', '300,62', '380,82', '430,100'; GpuFanHot = '60,30', '70,60', '80,90', '88,100'
                    CpuDauerH = '72,0', '76,60', '82,85', '86,100'; CpuDauerO = '76,0', '80,50', '86,80', '90,100'; GpuDauer = '72,0', '78,50', '86,80', '92,100'
                    Vrm = '65,0', '75,70', '85,100'; Pch = '50,0', '58,60', '65,100'
                    Up = 1; Down = 4; StepUp = 15; StepDown = 4 }
}

function Graph($name, $src, $points, $min, $max, $up, $down, $hu, $hd) {
    [ordered]@{ Name = $name; IsHidden = $false; CommandMode = 0; SelectedTempSource = [ordered]@{ Identifier = $src }; Points = @($points)
        MaximumTemperature = $max; MinimumTemperature = $min; MaximumCommand = 100
        HysteresisConfig = [ordered]@{ ResponseTimeUp = $up; ResponseTimeDown = $down; HysteresisValueUp = $hu; HysteresisValueDown = $hd; IgnoreHysteresisAtLimits = $true } }
}
function Mix($name, $curves) { [ordered]@{ Name = $name; IsHidden = $false; CommandMode = 0; SelectedFanCurves = @($curves | ForEach-Object { [ordered]@{ Name = $_ } }); SelectedMixFunction = 0 } }
function Scale($points, $k) { $points | ForEach-Object { $x, $y = $_ -split ','; "$([Math]::Round([double]$x * $k)),$y" } }
function Lower($points, $by) { $points | ForEach-Object { $x, $y = $_ -split ','; "$x,$([Math]::Max(15, [int]$y - $by))" } }

# Welche Quellen eine Gruppe bekommt
function Sources($grp) {
    $h = @(); if ($S.CpuTemp) { $h += 'CPU Notfall' }; $gh = @(); if ($S.GpuHot) { $gh += 'GPU Notfall' }
    $air = if ($S.CaseAir) { @(if ($grp.Intake) { 'Gehaeuseluft (Zuluft)' } else { 'Gehaeuseluft (Abluft)' }) } else { @() }
    $gd = @(); if ($S.GpuHot) { $gd += 'GPU Dauer' }
    $vrm = if ($S.Vrm) { @('VRM (Abluft)') } else { @() }      # Wärme am Sockel/Spannungswandler: Abluft nahe der CPU
    $pch = if ($S.Pch) { @('Chipsatz (Zuluft)') } else { @() } # Chipsatz unter der Grafikkarte: Zuluft unten/seitlich
    if ($grp.Pos -eq 'CPU' -or $grp.Radiator) { return @('CPU Watt') + $h }
    if ($grp.Pos -eq 'GPU') { return @('GPU-Luefter Watt') + $(if ($S.GpuHot) { 'GPU-Luefter Hotspot' }) }
    if ($grp.Intake) {
        if ($grp.Pos -eq 'Unten') { return @('GPU Watt (Unten)') + $air + $pch + $gd + $gh }
        # Zuluft reagiert nicht auf CPU-Dauerwärme: kostet viel Lärm, bringt der CPU wenig (Messung Referenz-PC)
        return @('CPU Watt (Zuluft)', 'GPU Watt (Zuluft)') + $air + $(if ($grp.Pos -eq 'Seite') { $pch }) + $gd + $h + $gh
    }
    if ($grp.Pos -eq 'Hinten') { return @('CPU Watt (Hinten)') + $air + $vrm + $(if ($S.CpuTemp) { 'CPU Dauer (Hinten)' }) + $h }
    return @('CPU Watt (Abluft)', 'Gesamt Watt (Abluft)') + $air + $vrm + $(if ($S.CpuTemp) { 'CPU Dauer (Oben)' }) + $gd + $h + $gh
}
function MixName($grp) {
    $n = @{ CPU = 'CPU-Kuehler'; GPU = 'GPU-Luefter' }[$grp.Pos]
    if ($n) { return $n }
    "$($grp.Pos)$(if ($grp.Radiator) { ' AIO' }) ($(if ($grp.Intake) { 'rein' } else { 'raus' }))"
}

"Layout ($($groups.Count) Gruppen), Skalierung CPU x$($kc), GPU x$($kg):"
foreach ($grp in $groups) { "  {0,-22} {1,-24} <- {2}" -f (MixName $grp), $grp.Nick, ((Sources $grp) -join ', ') }
if (-not $PSCmdlet.ShouldProcess($cfgDir, 'Profile schreiben')) { return }

$bk = Join-Path $cfgDir ("Backup-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Force $bk | Out-Null
Get-ChildItem $cfgDir -Filter *.json | Copy-Item -Destination $bk
"Backup: $bk"

$baseJson = Get-Content (Join-Path $cfgDir $Base) -Raw -Encoding UTF8
$nicks = ($baseJson | ConvertFrom-Json).FanControl.Controls.NickName
foreach ($grp in $groups) { if ($nicks -notcontains $grp.Nick) { Write-Warning "Lüfter '$($grp.Nick)' nicht in $Base gefunden" } }

foreach ($pn in $Profiles.Keys) {
    $p = $Profiles[$pn]; $u = $p.Up; $d = $p.Down
    $cfg = $baseJson | ConvertFrom-Json
    $curves = @(
        (Graph 'CPU Watt'              $S.CpuW   (Scale $p.CpuFan $kc) 0 400 $u $d 5 15)
        (Graph 'CPU Watt (Zuluft)'     $S.CpuW   (Scale $p.CpuCase $kc) 0 400 $u $d 5 15)
        (Graph 'CPU Watt (Abluft)'     $S.CpuW   (Lower (Scale $p.CpuCase $kc) $Pressure) 0 400 $u $d 5 15)
        (Graph 'CPU Watt (Hinten)'     $S.CpuW   (Scale $p.Rear $kc) 0 400 $u $d 5 15)
        (Graph 'GPU Watt (Zuluft)'     $S.GpuW   (Scale $p.GpuCase $kg) 0 700 $u $d 5 25)
        (Graph 'GPU Watt (Unten)'      $S.GpuW   (Scale $p.GpuBottom $kg) 0 700 $u $d 5 25)
        (Graph 'Gesamt Watt (Abluft)'  $S.TotalW (Lower (Scale $p.Total $kt) $Pressure) 0 1000 $u $d 8 20)
        (Graph 'GPU-Luefter Watt'      $S.GpuW   (Scale $p.GpuFan $kg) 0 700 $u $d 5 30)
    )
    if ($S.CaseAir) { $curves += (Graph 'Gehaeuseluft (Zuluft)' $S.CaseAir $p.Air 20 60 5 20 1 2); $curves += (Graph 'Gehaeuseluft (Abluft)' $S.CaseAir (Lower $p.Air $Pressure) 20 60 5 20 1 2) }
    if ($S.CpuTemp) {
        $curves += (Graph 'CPU Notfall' $S.CpuTemp $p.CpuHot 20 120 1 $d 2 4)
        $curves += (Graph 'CPU Dauer (Hinten)' $S.CpuTemp $p.CpuDauerH 20 120 20 45 2 4)
        $curves += (Graph 'CPU Dauer (Oben)' $S.CpuTemp $p.CpuDauerO 20 120 20 45 2 4)
    }
    if ($S.GpuHot) {
        $curves += (Graph 'GPU Notfall' $S.GpuHot $p.GpuHot 20 120 1 $d 2 4)
        $curves += (Graph 'GPU Dauer' $S.GpuHot $p.GpuDauer 20 120 20 45 2 4)
        $curves += (Graph 'GPU-Luefter Hotspot' $S.GpuHot $p.GpuFanHot 20 120 10 30 2 4)
    }
    if ($S.Vrm) { $curves += (Graph 'VRM (Abluft)' $S.Vrm $p.Vrm 20 120 2 $d 2 4) }
    if ($S.Pch) { $curves += (Graph 'Chipsatz (Zuluft)' $S.Pch $p.Pch 20 100 3 $d 1 3) }
    $mixes = @{}
    foreach ($grp in $groups) { $mixes[(MixName $grp)] = @(Sources $grp | Where-Object { $_ }) }
    foreach ($m in $mixes.Keys) { $curves += (Mix $m $mixes[$m]) }
    $cfg.FanControl.FanCurves = $curves
    foreach ($c in $cfg.FanControl.Controls) {
        $grp = $groups | Where-Object { $_.Nick -eq $c.NickName } | Select-Object -First 1
        if ($grp) {
            $c.Enable = $true; $c.ManualControl = $false
            $c.SelectedFanCurve = [ordered]@{ Name = (MixName $grp) }
            $c.SelectedCommandStepUp = if ($grp.Pos -eq 'CPU' -or $grp.Radiator) { [Math]::Max(8, $p.StepUp) } else { $p.StepUp }   # CPU-Kühler darf schneller hoch
            $c.SelectedCommandStepDown = $p.StepDown
        }
    }
    $out = Join-Path $cfgDir "$pn.json"
    [IO.File]::WriteAllText($out, ($cfg | ConvertTo-Json -Depth 30), (New-Object Text.UTF8Encoding($false)))
    "geschrieben: $out"
}
