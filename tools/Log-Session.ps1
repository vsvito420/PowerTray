<#
.SYNOPSIS
  Protokolliert eine Spiele-Session: CPU-/Board-Sensoren und Lüfter aus %ProgramData%\PowerTray\live.json
  plus GPU-Werte aus dem AMD-Adrenalin-Leistungsprotokoll (Strg+Umschalt+L), aktives FanControl-Profil.
  Nur PowerShell-Bordmittel. Ausgabe: CSV (Standard %ProgramData%\PowerTray\session.csv).
.EXAMPLE
  .\Log-Session.ps1 -IntervalSec 2
#>
param(
    [int]$IntervalSec = 2,
    [string]$Out = (Join-Path $env:ProgramData 'PowerTray\session.csv'),
    [string]$AmdLogDir = (Get-ItemProperty 'HKCU:\Software\AMD\CN\Performance' -ErrorAction SilentlyContinue).PerfLogOutputPath
)
$ErrorActionPreference = 'Continue'
$live = Join-Path $env:ProgramData 'PowerTray\live.json'
$cache = 'C:\Program Files (x86)\FanControl\Configurations\CACHE'
$IC = [Globalization.CultureInfo]::InvariantCulture

function Read-Live {
    try {
        $j = [IO.File]::ReadAllText($live) | ConvertFrom-Json
        $h = @{}; foreach ($hw in $j.hw) { foreach ($s in $hw.s) { $h[$s.id] = [double]$s.v } }; $h
    } catch { @{} }
}

# AMD-CSV: letzte Zeile lesen, Spalten per Name finden (Namen variieren je Treiber leicht)
$amdFile = $null; $amdCols = $null
function Read-Amd {
    if (-not $AmdLogDir -or -not (Test-Path $AmdLogDir)) { return @{} }
    # neueste Hardware-CSV (Name enthält Startzeit; LastWriteTime wird bei offener Datei nicht aktualisiert)
    $f = Get-ChildItem $AmdLogDir -Recurse -Filter 'Hardware*.csv' -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
    if (-not $f) { return @{} }
    try {
        $fs = New-Object IO.FileStream($f.FullName, 'Open', 'Read', 'ReadWrite,Delete')
        $sr = New-Object IO.StreamReader($fs)
        $head = $sr.ReadLine()
        $len = $fs.Length; $fs.Seek([Math]::Max(0, $len - 8192), 'Begin') | Out-Null; $sr.DiscardBufferedData()
        $tail = $sr.ReadToEnd(); $sr.Close()
        $lines = $tail -split "`r?`n" | Where-Object { $_ -match '\d' }
        if (-not $lines) { return @{} }
        $cols = $head -split ','; $vals = $lines[-1] -split ','
        $ts = [datetime]::MinValue
        if (-not [datetime]::TryParse($vals[0], $IC, [Globalization.DateTimeStyles]::None, [ref]$ts) -or ((Get-Date) - $ts).TotalSeconds -gt 30) { return @{} }   # Protokoll läuft nicht
        $h = @{}; for ($i = 0; $i -lt [Math]::Min($cols.Count, $vals.Count); $i++) { $h[$cols[$i].Trim()] = $vals[$i].Trim() }
        $script:amdFile = $f.Name; $script:amdCols = $cols
        $h
    } catch { @{} }
}
function Pick($h, [string[]]$pat) { foreach ($p in $pat) { foreach ($k in $h.Keys) { if ($k -match $p) { $v = 0.0; if ([double]::TryParse(($h[$k] -replace '[^\d.\-]', ''), [Globalization.NumberStyles]::Float, $IC, [ref]$v)) { return $v } } } }; $null }

if (-not (Test-Path $Out)) {
    "time,profile,game,cpuPkgT,cpuCoreMax,cpuW,caseT,vrmT,chipT,gpuEdge,gpuHot,gpuMem,gpuW,gpuFanRpm,gpuFanPct,gpuUtil,fps,rpm1cpu,rpm2back,rpm3bottom,rpm5side,rpm6top,pct1,pct2,pct3,pct5,pct6,probe4" | Set-Content $Out -Encoding UTF8
}
Write-Host "Logge nach $Out (AMD-Protokoll: $AmdLogDir)"
$n = 0
while ($true) {
    $h = Read-Live; $a = Read-Amd
    $prof = ''; try { $prof = ([IO.File]::ReadAllText($cache) | ConvertFrom-Json).CurrentConfigFileName } catch { }
    $game = [int][bool](Get-Process GTA5_Enhanced, GTA5 -ErrorAction SilentlyContinue)
    $row = @(
        (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'), $prof, $game,
        $h['/intelcpu/0/temperature/10'], $h['/intelcpu/0/temperature/0'], $h['/intelcpu/0/power/0'],
        $h['/lpc/nct6797d/0/temperature/2'], $h['/lpc/nct6797d/0/temperature/1'], $h['/lpc/nct6797d/0/temperature/5'],
        (Pick $a 'GPU TEMP|GPU Temperature|^GPU Temp|Edge'), (Pick $a 'HOTSPOT|Junction|Hot Spot'), (Pick $a 'MEM TEMP|Memory Temp|VRAM Temp'),
        (Pick $a 'GPU PWR|Board Power|TBP|GPU Power'), (Pick $a 'FAN SPD|Fan Speed.*RPM|FAN RPM'), (Pick $a 'FAN %|Fan Speed.*%|FAN PCT'),
        (Pick $a 'GPU UTIL|GPU Utilization|GPU Usage'), (Pick $a '^FPS|Framerate|FPS'),
        $h['/lpc/nct6797d/0/fan/1'], $h['/lpc/nct6797d/0/fan/2'], $h['/lpc/nct6797d/0/fan/3'], $h['/lpc/nct6797d/0/fan/5'], $h['/lpc/nct6797d/0/fan/6'],
        $h['/lpc/nct6797d/0/control/1'], $h['/lpc/nct6797d/0/control/2'], $h['/lpc/nct6797d/0/control/3'], $h['/lpc/nct6797d/0/control/5'], $h['/lpc/nct6797d/0/control/6'], $h['/lpc/nct6797d/0/control/4']
    )
    ($row | ForEach-Object { if ($_ -is [double]) { $_.ToString('0.#', $IC) } else { "$_" } }) -join ',' | Add-Content $Out -Encoding UTF8
    if ($n -eq 0 -and $amdCols) { Write-Host "AMD-Spalten ($amdFile): $($amdCols -join ' | ')" }
    $n++
    Start-Sleep $IntervalSec
}
