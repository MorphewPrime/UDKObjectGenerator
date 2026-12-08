# Builds the patched RLUPKT.Core.dll into _patch\bin with Visual Studio 2022's Roslyn compiler.
# No .NET SDK needed: compiles against the .NET Framework 4.7.1 reference assemblies (like Eliot.UELib.dll,
# which is a .NET Framework 4.7.2 library); .NET 8 loads it through its compatibility shims.
# Install: copy bin\RLUPKT.Core.dll over ..\RLUPKT.Core.dll (the original is kept as ..\RLUPKT.Core.dll.orig).

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = @(
    'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe',
    'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw 'Roslyn csc.exe not found (Visual Studio 2022 / Build Tools)' }

$ref = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.1'
$zip = Join-Path (Split-Path -Parent $here) 'ICSharpCode.SharpZipLib.dll'
$out = Join-Path $here 'bin'
New-Item -ItemType Directory -Force $out | Out-Null
$sources = Get-ChildItem (Join-Path $here 'RLUPKT.Core') -Recurse -Filter *.cs | ForEach-Object { $_.FullName }

& $csc /nologo /noconfig /nostdlib+ /target:library /optimize+ /debug:portable /langversion:latest `
    /out:"$out\RLUPKT.Core.dll" `
    /reference:"$ref\mscorlib.dll" /reference:"$ref\System.dll" /reference:"$ref\System.Core.dll" `
    /reference:"$ref\Facades\netstandard.dll" /reference:"$ref\Facades\System.Runtime.dll" `
    /reference:"$zip" `
    $sources
if ($LASTEXITCODE -ne 0) { throw "csc failed ($LASTEXITCODE)" }
Get-Item "$out\RLUPKT.Core.dll" | Select-Object FullName, Length, LastWriteTime
