# Kompiliert Tests + PowerTray-Quellcode zu einer Konsolen-EXE und führt sie aus. Exitcode 0 = alles ok.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out  = Join-Path $root 'bin\tests'
New-Item -ItemType Directory -Force $out | Out-Null
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /codepage:65001 /main:PowerTray.Tests `
    /out:"$out\Tests.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Management.dll /r:System.Web.Extensions.dll `
    "$root\tests\*.cs" "$root\src\PowerTray\*.cs" "$root\src\Shared\*.cs"
if ($LASTEXITCODE -ne 0) { throw 'Tests lassen sich nicht kompilieren' }
& "$out\Tests.exe"
exit $LASTEXITCODE
