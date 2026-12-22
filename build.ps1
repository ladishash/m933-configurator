# Builds everything from source. Needs only the C# compiler that comes with Windows (.NET Framework 4).
#   .\build.ps1              the app, the CLI, the meter and build\M933-Setup-<version>.exe
#   .\build.ps1 -Only app    without Setup
#   .\build.ps1 -Only setup  only Setup, from the exes already in configurator\ (so they can be signed in between)
param([string]$Version = '1.1.0', [ValidateSet('all', 'app', 'setup')][string]$Only = 'all')
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$app = Join-Path $root 'configurator'
$out = Join-Path $root 'build'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Force $out | Out-Null

# Every exe gets the same product name and version.
function Build([string]$Exe, [string]$Target, [string]$Source, [string]$Title, [string[]]$Resources) {
    $info = Join-Path $out 'AssemblyInfo.cs'
    @"
using System.Reflection;
[assembly: AssemblyTitle("$Title")]
[assembly: AssemblyDescription("Unofficial configurator for the Redragon M933-ULT mouse")]
[assembly: AssemblyProduct("M933 Configurator")]
[assembly: AssemblyCompany("ladishash")]
[assembly: AssemblyCopyright("Copyright (c) 2026 ladishash, MIT licence")]
[assembly: AssemblyVersion("$Version.0")]
[assembly: AssemblyFileVersion("$Version.0")]
"@ | Out-File $info -Encoding utf8
    $a = @('/nologo', '/platform:x64', '/nowarn:1691,0618', "/target:$Target", "/win32icon:$app\m933.ico", "/out:$Exe")
    foreach ($r in $Resources) { $a += "/resource:$r,$(Split-Path $r -Leaf)" }
    & $csc @a $Source $info
    if ($LASTEXITCODE -ne 0) { throw "Couldn't build $Exe" }
    Write-Host "Built $Exe"
}

if ($Only -ne 'setup') {
    $res = "$app\m933.ico", "$app\mouse.png"
    Build "$app\M933.exe"      winexe "$app\M933.cs"            'M933 Configurator'              $res
    Build "$app\M933cli.exe"   exe    "$app\M933.cs"            'M933 Configurator command line' $res
    Build "$app\M933Meter.exe" winexe "$root\native\RawRate.cs" 'M933 polling-rate meter'        @()
}
if ($Only -ne 'app') {
    Copy-Item "$root\LICENSE" "$out\LICENSE.txt" -Force
    Build "$out\M933-Setup-$Version.exe" winexe "$app\Setup.cs" 'M933 Setup' `
        "$app\M933.exe", "$app\M933cli.exe", "$app\M933Meter.exe", "$app\install-m933.ps1", "$app\setup-8k-meter.ps1", "$out\LICENSE.txt"
}
