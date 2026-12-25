$ErrorActionPreference = 'Stop'
$bin = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force -Path $bin | Out-Null
$interop = Join-Path $bin 'Interop.UIAutomationClient.dll'
$tlb = Get-ChildItem -Path "${env:ProgramFiles(x86)}\Microsoft SDKs\Windows\*\bin\NETFX * Tools\x64\TlbImp.exe" | Sort-Object FullName -Descending | Select-Object -First 1
if (-not (Test-Path $interop)) {
    if (-not $tlb) { throw 'Missing NETFX Tools (TlbImp.exe)' }
    & $tlb.FullName "$env:windir\System32\UIAutomationCore.dll" "/out:$interop" /namespace:UIAutomationClient /machine:X64 /silent
    if ($LASTEXITCODE -ne 0) { throw 'TlbImp failed' }
}
& "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x64 /optimize+ "/reference:$interop" "/out:$bin\NavProbe.exe" "$PSScriptRoot\NavProbe.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }