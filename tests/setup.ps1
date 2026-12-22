# Installs M933 for real with the built Setup, checks the result, starts the app, then removes it and checks again.
# Made for a throwaway machine (GitHub's): it stops with an error if M933 is already installed.
param([Parameter(Mandatory)][string]$Setup, [string]$Shots = '.')
$ErrorActionPreference = 'Stop'
$env:M933_SETUP_QUIET = '1'
$Setup = (Resolve-Path $Setup).Path
$dest = Join-Path $env:ProgramFiles 'M933'
$apps = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\M933 Configurator'
if (Test-Path $dest) { throw 'M933 is installed on this PC. Run this test on a clean machine.' }
$script:bad = 0
function Check([bool]$Ok, [string]$What) { if (-not $Ok) { $script:bad++ }; Write-Host "$(if ($Ok) { 'ok  ' } else { 'FAIL' }) $What" }
function Tasks { @(Get-ScheduledTask -TaskName 'M933 Configurator*' -ErrorAction SilentlyContinue | ForEach-Object TaskName | Sort-Object) -join ', ' }

# The same call the Install button makes: Setup starts itself as administrator and waits.
$type = [Reflection.Assembly]::LoadFile($Setup).GetType('Setup')
function Run-Setup([bool]$Remove, [bool]$Startup) { $type.GetMethod('RunAsAdmin').Invoke($null, @($Remove, $Startup)) }

$links = @((Join-Path ([Environment]::GetFolderPath('Desktop')) 'M933.lnk'), (Join-Path ([Environment]::GetFolderPath('Programs')) 'M933.lnk'))
Write-Host '--- install, with start at sign-in'
Check ((Run-Setup $false $true) -eq 0) 'Setup reports success'
foreach ($f in 'M933.exe', 'M933cli.exe', 'M933Meter.exe', 'Setup.exe', 'install-m933.ps1', 'setup-8k-meter.ps1', 'LICENSE.txt') { Check (Test-Path "$dest\$f") "installed $f" }
Check ((Get-FileHash "$dest\Setup.exe").Hash -eq (Get-FileHash $Setup).Hash) 'the installed Setup.exe is this Setup'
Check ((Tasks) -eq 'M933 Configurator, M933 Configurator open') "tasks: $(Tasks)"
Check ((Get-ScheduledTask 'M933 Configurator open').Principal.RunLevel -eq 'Highest') 'the task runs as administrator'
foreach ($l in $links) { Check (Test-Path $l) "shortcut $l" }
$e = Get-ItemProperty $apps
Check ($e.DisplayVersion -eq (Get-Item $Setup).VersionInfo.ProductVersion.Substring(0, 5)) "Installed apps: $($e.DisplayName) $($e.DisplayVersion), $($e.UninstallString)"

Write-Host '--- start the app'
Get-Process M933 -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 1
$p = Start-Process "$dest\M933.exe" -ArgumentList '--here' -PassThru -ErrorAction SilentlyContinue
Start-Sleep 1
if ($p.HasExited) { $p = Start-Process "$dest\M933.exe" -PassThru }
Start-Sleep 8
$p.Refresh()
Check (-not $p.HasExited) 'M933 keeps running'
Check ($p.MainWindowTitle -eq 'M933 Configurator') "window title: $($p.MainWindowTitle)"
try {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $s = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $b = New-Object Drawing.Bitmap $s.Width, $s.Height
    [Drawing.Graphics]::FromImage($b).CopyFromScreen(0, 0, 0, 0, $b.Size)
    $b.Save((Join-Path (Resolve-Path $Shots) 'installed-app.png'))
} catch { Write-Host "no screenshot: $_" }

Write-Host '--- update while it runs, without start at sign-in'
Set-Content "$env:APPDATA\M933\settings.ini" 'autoRate=0', 'gameRate=2000'
Check ((Run-Setup $false $false) -eq 0) 'Setup reports success'
Check ((Tasks) -eq 'M933 Configurator open') "tasks: $(Tasks)"
Check ((Get-Content "$env:APPDATA\M933\settings.ini") -contains 'gameRate=2000') 'settings kept'

Write-Host '--- remove'
Check ((Run-Setup $true $false) -eq 0) 'Setup reports success'
Check (-not (Test-Path $dest)) 'program folder is gone'
Check ((Tasks) -eq '') 'tasks are gone'
Check (-not (Test-Path $apps)) 'Installed apps entry is gone'
foreach ($l in $links) { Check (-not (Test-Path $l)) "gone: $l" }
Check (Test-Path "$env:APPDATA\M933\settings.ini") 'settings kept'

if ($script:bad) { throw "$script:bad checks failed" }
Write-Host 'ALL OK'
