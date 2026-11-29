<#
.SYNOPSIS
  Nimmt einige Sekunden vom Mikrofon als WAV auf (Windows-Bordmittel, WinRT MediaCapture, Raw-Modus ohne
  Rauschunterdrückung) und gibt den A-bewerteten Pegel (relativ, dBFS) zurück. Kein Compiler, keine Zusatzsoftware.
.EXAMPLE
  .\Record-Mic.ps1 -Mic Brio -Seconds 5
#>
param(
    [string]$Mic = 'Brio',
    [double]$Seconds = 5,
    [string]$Wav = (Join-Path $env:TEMP 'pt-mic.wav'),
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Media.Capture.MediaCapture, Windows.Media.Capture, ContentType = WindowsRuntime]
$null = [Windows.Devices.Enumeration.DeviceInformation, Windows.Devices.Enumeration, ContentType = WindowsRuntime]
$null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
$null = [Windows.Media.MediaProperties.MediaEncodingProfile, Windows.Media.MediaProperties, ContentType = WindowsRuntime]

$asTaskT = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
$asTaskA = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' })[0]
function Await($op, [Type]$t) { $task = $asTaskT.MakeGenericMethod($t).Invoke($null, @($op)); $task.Wait(-1) | Out-Null; $task.Result }
function AwaitA($op) { $task = $asTaskA.Invoke($null, @($op)); $task.Wait(-1) | Out-Null }

$devs = Await ([Windows.Devices.Enumeration.DeviceInformation]::FindAllAsync([Windows.Devices.Enumeration.DeviceClass]::AudioCapture)) ([Windows.Devices.Enumeration.DeviceInformationCollection])
$dev = $devs | Where-Object { $_.Name -like "*$Mic*" } | Select-Object -First 1
if (-not $dev) { throw "Mikrofon '$Mic' nicht gefunden: $(($devs | ForEach-Object Name) -join ', ')" }

$set = New-Object Windows.Media.Capture.MediaCaptureInitializationSettings
$set.StreamingCaptureMode = [Windows.Media.Capture.StreamingCaptureMode]::Audio
$set.AudioDeviceId = $dev.Id
$set.AudioProcessing = [Windows.Media.AudioProcessing]::Raw
$mc = New-Object Windows.Media.Capture.MediaCapture
AwaitA ($mc.InitializeAsync($set))

if (Test-Path $Wav) { Remove-Item $Wav -Force }
$folder = Await ([Windows.Storage.StorageFolder]::GetFolderFromPathAsync((Split-Path $Wav))) ([Windows.Storage.StorageFolder])
$file = Await ($folder.CreateFileAsync((Split-Path $Wav -Leaf), [Windows.Storage.CreationCollisionOption]::ReplaceExisting)) ([Windows.Storage.StorageFile])
$prof = [Windows.Media.MediaProperties.MediaEncodingProfile]::CreateWav([Windows.Media.MediaProperties.AudioEncodingQuality]::High)
$prof.Audio.ChannelCount = 1
AwaitA ($mc.StartRecordToStorageFileAsync($prof, $file))
Start-Sleep -Milliseconds ([int]($Seconds * 1000 + 300))
AwaitA ($mc.StopRecordAsync())
$mc.Dispose()

# ---- WAV lesen (PCM 16 bit) ----
$b = [IO.File]::ReadAllBytes($Wav)
$pos = 12; $rate = 48000; $ch = 1; $bits = 16; $dataOff = -1; $dataLen = 0
while ($pos -lt $b.Length - 8) {
    $id = [Text.Encoding]::ASCII.GetString($b, $pos, 4); $len = [BitConverter]::ToInt32($b, $pos + 4)
    if ($id -eq 'fmt ') { $ch = [BitConverter]::ToInt16($b, $pos + 10); $rate = [BitConverter]::ToInt32($b, $pos + 12); $bits = [BitConverter]::ToInt16($b, $pos + 22) }
    if ($id -eq 'data') { $dataOff = $pos + 8; $dataLen = [Math]::Min($len, $b.Length - $pos - 8); break }
    $pos += 8 + $len
}
if ($dataOff -lt 0 -or $bits -ne 16) { throw "WAV-Format nicht unterstützt (bits=$bits)" }
$n = [int]($dataLen / (2 * $ch))
$skip = [int]($rate * 0.3)   # Einschwingen überspringen

# ---- A-Bewertung: analoges A-Filter per bilinearer Transformation -> 3 Biquads, auf 1 kHz = 0 dB normiert ----
function Pz([double]$f) { $w = 2 * [Math]::PI * $f / (2 * $rate); (1 - $w) / (1 + $w) }
$p1 = Pz 20.598997; $p2 = Pz 107.65265; $p3 = Pz 737.86223; $p4 = Pz 12194.217
$sos = @(@(1.0, -2.0, 1.0, (-2 * $p1), ($p1 * $p1)), @(1.0, -2.0, 1.0, (-($p2 + $p3)), ($p2 * $p3)), @(1.0, 2.0, 1.0, (-2 * $p4), ($p4 * $p4)))
$om = 2 * [Math]::PI * 1000 / $rate; $g = 1.0
foreach ($c in $sos) {   # |H(e^jw)| je Biquad bei 1 kHz
    $nr = $c[0] + $c[1] * [Math]::Cos(-$om) + $c[2] * [Math]::Cos(-2 * $om); $ni = $c[1] * [Math]::Sin(-$om) + $c[2] * [Math]::Sin(-2 * $om)
    $dr = 1 + $c[3] * [Math]::Cos(-$om) + $c[4] * [Math]::Cos(-2 * $om); $di = $c[3] * [Math]::Sin(-$om) + $c[4] * [Math]::Sin(-2 * $om)
    $g *= [Math]::Sqrt(($nr * $nr + $ni * $ni) / ($dr * $dr + $di * $di))
}
$k = 1.0 / $g
$smp = New-Object 'int16[]' ($dataLen / 2); [Buffer]::BlockCopy($b, $dataOff, $smp, 0, $smp.Length * 2)
# Achtung: PowerShell-Variablen sind nicht case-sensitiv -> Zustände s*, Koeffizienten q*
[double]$s10 = 0; [double]$s11 = 0; [double]$s20 = 0; [double]$s21 = 0; [double]$s30 = 0; [double]$s31 = 0
[double]$q11 = $sos[0][3]; [double]$q12 = $sos[0][4]; [double]$q21 = $sos[1][3]; [double]$q22 = $sos[1][4]; [double]$q31 = $sos[2][3]; [double]$q32 = $sos[2][4]
$blk = [int]($rate / 10); [double]$acc = 0; $cnt = 0; $levels = New-Object System.Collections.Generic.List[double]
for ($i = 0; $i -lt $smp.Length; $i += $ch) {
    [double]$x = $smp[$i] / 32768.0 * $k
    # Direktform II transponiert; Zähler (1,-2,1), (1,-2,1), (1,2,1)
    $y = $x + $s10; $s10 = -2 * $x - $q11 * $y + $s11; $s11 = $x - $q12 * $y; $x = $y
    $y = $x + $s20; $s20 = -2 * $x - $q21 * $y + $s21; $s21 = $x - $q22 * $y; $x = $y
    $y = $x + $s30; $s30 = 2 * $x - $q31 * $y + $s31; $s31 = $x - $q32 * $y; $x = $y
    if ($i -lt $skip * $ch) { continue }
    $acc += $x * $x; $cnt++
    if ($cnt -eq $blk) { $levels.Add(10 * [Math]::Log10($acc / $cnt * 2 + 1e-20)); $acc = 0; $cnt = 0 }
}
if (-not $Keep) { Remove-Item $Wav -Force -ErrorAction SilentlyContinue }
$sorted = $levels | Sort-Object
$energy = 10 * [Math]::Log10((($levels | ForEach-Object { [Math]::Pow(10, $_ / 10) }) | Measure-Object -Average).Average)
[pscustomobject]@{
    Mic = $dev.Name; Rate = $rate
    dBA_median = [Math]::Round($sorted[[int]($sorted.Count / 2)], 1)
    dBA_p20 = [Math]::Round($sorted[[int]($sorted.Count * 0.2)], 1)
    dBA_energy = [Math]::Round($energy, 1)
    dBA_max = [Math]::Round($sorted[-1], 1)
}
