# Compiles FinishTest.cs to <test>\FinishTest.dll (a folder holding a copy of the app + keys.txt + FinishTest.runtimeconfig.json)
param([Parameter(Mandatory = $true)][string]$test)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe'
if (-not (Test-Path $csc)) { $csc = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe' }
function Latest($n) { (Get-ChildItem "C:\Program Files\dotnet\shared\$n" -Directory | Where-Object Name -like '9.0.*' | Sort-Object { [version]$_.Name } | Select-Object -Last 1).FullName }
$refs = @{}
foreach ($d in (Latest 'Microsoft.NETCore.App'), (Latest 'Microsoft.WindowsDesktop.App')) {
  foreach ($dll in Get-ChildItem $d -Filter *.dll) { if (-not $refs.ContainsKey($dll.Name)) { try { [void][Reflection.AssemblyName]::GetAssemblyName($dll.FullName); $refs[$dll.Name] = $dll.FullName } catch {} } }
}
$args2 = @('/noconfig', '/nologo', '/nostdlib+', '/target:exe', '/langversion:latest', "/out:$test\FinishTest.dll") + ($refs.Values | ForEach-Object { "/reference:$_" }) + @("$here\FinishTest.cs")
& $csc @args2
if ($LASTEXITCODE -ne 0) { throw 'csc failed' }
Copy-Item "$here\FinishTest.runtimeconfig.json" $test -Force
