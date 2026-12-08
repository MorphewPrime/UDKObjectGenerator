# Rebuilds UDKObjectGenerator.dll (the app itself) from _patch\app into _patch\bin, without a .NET SDK:
# Visual Studio 2022's Roslyn compiles against the installed .NET 9 runtime assemblies
# (Microsoft.NETCore.App + Microsoft.WindowsDesktop.App), the shipped ..\Eliot.UELib.dll and
# RLUpkSuite 1.1.1's Core.dll (+ its dependencies), which PaintedVertexColors uses.
# The existing ..\UDKObjectGenerator.exe launcher loads it; its runtimeconfig must say net9.0, and the RLUpkSuite
# DLLs listed in bin\runtime-dlls.txt must sit next to it (install-app.ps1 does both).

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$appDir = Split-Path -Parent $here
$suite = 'D:\Projects\Rocket\RLUpkSuite-1.1.1-master'
$csc = @(
    'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe',
    'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw 'Roslyn csc.exe not found (Visual Studio 2022 / Build Tools)' }

function Get-Latest([string]$name, [string]$major) {
    $dir = Get-ChildItem "C:\Program Files\dotnet\shared\$name" -Directory |
        Where-Object { $_.Name -like "$major.0.*" } |
        Sort-Object { [version]$_.Name } | Select-Object -Last 1
    if (-not $dir) { throw "$name $major.0 runtime not installed" }
    $dir.FullName
}

# Managed assemblies only (the runtime folders also hold native DLLs); first folder wins on duplicates.
$refs = @{}
foreach ($dir in (Get-Latest 'Microsoft.NETCore.App' 9), (Get-Latest 'Microsoft.WindowsDesktop.App' 9)) {
    foreach ($dll in Get-ChildItem $dir -Filter *.dll) {
        if ($refs.ContainsKey($dll.Name)) { continue }
        try { [void][Reflection.AssemblyName]::GetAssemblyName($dll.FullName); $refs[$dll.Name] = $dll.FullName } catch { }
    }
}
$refs['Eliot.UELib.dll'] = Join-Path $appDir 'Eliot.UELib.dll'
# RLUpkSuite's non-UI assemblies (Core + DI + caching + binary IO)
$suiteDlls = Get-ChildItem $suite -Filter *.dll | Where-Object { $_.Name -notmatch '^(MahApps|MaterialDesign|ControlzEx|CommunityToolkit|RLUpkSuite)' }
foreach ($dll in $suiteDlls) { if (-not $refs.ContainsKey($dll.Name)) { $refs[$dll.Name] = $dll.FullName } }

$out = Join-Path $here 'bin'
New-Item -ItemType Directory -Force $out | Out-Null
$suiteDlls | ForEach-Object { $_.Name } | Set-Content (Join-Path $out 'runtime-dlls.txt')
$sources = Get-ChildItem (Join-Path $here 'app') -Recurse -Filter *.cs | ForEach-Object { $_.FullName }
$rsp = Join-Path $out 'app.rsp'
$lines = @('/nologo', '/nostdlib+', '/target:winexe', '/optimize+', '/debug:portable', '/langversion:latest',
           '/nowarn:CS1701,CS1702,SYSLIB0011,CA1416', "/out:`"$out\UDKObjectGenerator.dll`"")
$lines += $refs.Values | ForEach-Object { "/reference:`"$_`"" }
$lines += $sources | ForEach-Object { "`"$_`"" }
Set-Content -Path $rsp -Value $lines -Encoding UTF8

# /noconfig only works on the command line (inside the .rsp csc ignores it and adds .NET Framework refs)
& $csc /noconfig "@$rsp"
if ($LASTEXITCODE -ne 0) { throw "csc failed ($LASTEXITCODE)" }
Get-Item "$out\UDKObjectGenerator.dll" | Select-Object FullName, Length, LastWriteTime
