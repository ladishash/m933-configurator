# One-time setup for M933's "Accurate 8K test" button (run once as administrator).
#
# Counting a full 8000 Hz needs Realtime process priority, which Windows only grants to admin
# (Razer's Polling Rate Tester asks for admin for the same reason). To avoid an admin prompt
# on every test, this:
#   1. copies M933Meter.exe to "C:\Program Files\M933 Meter\" - only admins can change files
#      there, so nothing can swap the meter for something else;
#   2. registers a scheduled task "M933 8K meter" that runs ONLY that file, with highest
#      privileges, only when started (no schedule, no trigger), only for this user.
# M933's button then starts the task with no prompt.
#
# Undo:  run this script again as administrator with -Remove
param([string]$User, [switch]$Remove)
$ErrorActionPreference = 'Stop'
$TaskName = 'M933 8K meter'
$Dir = Join-Path $env:ProgramFiles 'M933 Meter'
$Exe = Join-Path $Dir 'M933Meter.exe'

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Write-Host 'Run this as administrator.' -ForegroundColor Red; exit 1 }

if ($Remove) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    if (Test-Path $Dir) { Remove-Item $Dir -Recurse -Force }
    Write-Host 'Removed the M933 8K meter task and folder.' -ForegroundColor Green
    exit 0
}

if (-not $User) { $User = "$env:USERDOMAIN\$env:USERNAME" }
$src = Join-Path $PSScriptRoot 'M933Meter.exe'
if (-not (Test-Path $src)) { Write-Host "Missing $src" -ForegroundColor Red; exit 1 }

New-Item -ItemType Directory -Force $Dir | Out-Null
Copy-Item $src $Exe -Force

$action    = New-ScheduledTaskAction -Execute $Exe -Argument '30 gui'
$principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
               -ExecutionTimeLimit (New-TimeSpan -Minutes 10) -MultipleInstances IgnoreNew -StartWhenAvailable:$false
Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $principal -Settings $settings `
    -Description 'Runs the M933 polling meter at Realtime priority when started from M933 (no trigger).' -Force | Out-Null

Write-Host "Installed $Exe" -ForegroundColor Green
Write-Host "Registered task '$TaskName' for $User (runs only when started from M933)." -ForegroundColor Green
