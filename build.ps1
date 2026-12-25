param([switch]$CoreOnly, [switch]$UseRoslyn, [switch]$NoDesktop)
$ErrorActionPreference = 'Stop'
$out = Join-Path $PSScriptRoot 'artifacts'
New-Item -Path $out -ItemType Directory -Force | Out-Null
$interop = Join-Path $out 'Interop.UIAutomationClient.dll'
if (-not $CoreOnly -and -not (Test-Path -LiteralPath $interop)) {
    $tools = "${env:ProgramFiles(x86)}\Microsoft SDKs\Windows\*\bin\NETFX * Tools\x64\TlbImp.exe"
    $tlb = Get-ChildItem -Path $tools | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $tlb) { throw 'Install .NET Framework SDK tools or use -CoreOnly.' }
    & $tlb.FullName "$env:windir\System32\UIAutomationCore.dll" "/out:$interop" /namespace:UIAutomationClient /machine:X64 /silent
    if ($LASTEXITCODE -ne 0) { throw 'UI Automation type import failed.' }
}
$projects = @('src/ChatNav.Core','test/ChatNav.Tests')
if (-not $CoreOnly) { $projects += 'src/ChatNav.Windows' }
$sdk = !$UseRoslyn -and (dotnet --list-sdks | Where-Object { $_ -match '^(1[0-9]|[2-9][0-9])\.' })
if ($sdk) {
    foreach ($project in $projects) {
        $name = Split-Path $project -Leaf
        dotnet build "$PSScriptRoot/$project/$name.csproj" -c Release -m:1 --disable-build-servers
        if ($LASTEXITCODE -ne 0) { throw "$project build failed." }
        Get-ChildItem -File "$PSScriptRoot/$project/bin/Release/net10.0" | Copy-Item -Destination $out -Force
    }
} else {
    # Compile the same sources with PowerShell 7.6's bundled Roslyn, without SDK restore.
    if ([Environment]::Version.Major -ne 10) { throw 'Use .NET 10 SDK or PowerShell 7.6.' }
    Write-Host 'Building with bundled Roslyn on .NET 10'
    $refs = [Microsoft.CodeAnalysis.MetadataReference[]]@(Get-ChildItem "$PSHOME/ref/*.dll" | ForEach-Object {
        [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($_.FullName)
    })
    foreach ($project in $projects) {
        $name = Split-Path $project -Leaf
        $lib = $name -eq 'ChatNav.Core'
        $deps = $refs
        if (!$lib) { $deps += [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile("$out/ChatNav.Core.dll") }
        if ($name -eq 'ChatNav.Windows') { $deps += [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($interop) }
        $sources = [Microsoft.CodeAnalysis.SyntaxTree[]]@(Get-ChildItem -File "$PSScriptRoot/$project/*.cs" | ForEach-Object {
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($_.FullName),$null,$_.Name)
        })
        $kind = if ($lib) { 'DynamicallyLinkedLibrary' } else { 'ConsoleApplication' }
        $opts = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]$kind)
        $opts = $opts.WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Enable)
        $opts = $opts.WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release)
        $opts = $opts.WithGeneralDiagnosticOption([Microsoft.CodeAnalysis.ReportDiagnostic]::Error)
        $comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($name,$sources,[Microsoft.CodeAnalysis.MetadataReference[]]$deps,$opts)
        $stream = [IO.MemoryStream]::new()
        try {
            $result = $comp.Emit($stream)
            if (!$result.Success) { throw ($result.Diagnostics -join [Environment]::NewLine) }
            [IO.File]::WriteAllBytes("$out/$name.dll",$stream.ToArray())
        } finally { $stream.Dispose() }
        if (!$lib) {
            [IO.File]::WriteAllText("$out/$name.runtimeconfig.json",'{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}')
        }
    }
}
dotnet "$out/ChatNav.Tests.dll"
if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
if (!$CoreOnly -and !$NoDesktop) {
    if (!$sdk) {
        Write-Warning 'Only the CLI was built. ChatNav.Desktop needs .NET 10 SDK.'
        return
    }
    $desktop = Join-Path $out 'desktop'
    New-Item -ItemType Directory -Force -Path $desktop | Out-Null
    dotnet build "$PSScriptRoot/test/ChatNav.Desktop.Tests/ChatNav.Desktop.Tests.csproj" -c Release -m:1 --disable-build-servers
    if ($LASTEXITCODE -ne 0) { throw 'WPF build failed.' }
    dotnet "$PSScriptRoot/test/ChatNav.Desktop.Tests/bin/Release/net10.0-windows/ChatNav.Desktop.Tests.dll" $out
    if ($LASTEXITCODE -ne 0) { throw 'Desktop checks failed.' }
    $source = Join-Path $PSScriptRoot 'src/ChatNav.Desktop/bin/Release/net10.0-windows'
    Get-ChildItem -File -Path $source | Where-Object {
        $_.Name -like 'ChatNav.Desktop.*' -or $_.Extension -eq '.dll'
    } | Copy-Item -Destination $desktop -Force
    Write-Host "Desktop executable: $desktop\ChatNav.Desktop.exe"
}
