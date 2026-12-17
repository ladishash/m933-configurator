# Installs M933 to run as administrator without a prompt (run once as administrator).
#
# Why admin: the Live test needs Realtime priority to count a full 8000 Hz, and Windows only
# grants that to admin (Razer's Polling Rate Tester asks for admin for the same reason).
#
# What it does:
#   1. copies M933 to "C:\Program Files\M933" - only admins can change files there, so nothing
#      can swap the program that runs as admin;
#   2. moves settings, battery log and backups to %APPDATA%\M933 (kept on uninstall);
#   3. registers scheduled tasks for this user with highest privileges:
#        "M933 Configurator open"  - opens the window, only when started (by the shortcuts);
#        "M933 Configurator"       - starts in the tray at sign-in (if "Start with Windows" was on);
#      a normal launch of M933.exe hands over to these tasks, so there's no prompt;
#   4. replaces the old "Start with Windows" registry entry, adds Desktop and Start menu shortcuts.
#
# Update after rebuilding:  run it again.     Uninstall:  run it with -Remove
param([string]$From = $PSScriptRoot, [string]$AppData = $env:APPDATA, [switch]$Remove)
$ErrorActionPreference = 'Stop'
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Write-Host 'Run this as administrator.' -ForegroundColor Red; exit 1 }

$Dest = Join-Path $env:ProgramFiles 'M933'
$User = "$env:USERDOMAIN\$env:USERNAME"
$AppTask = 'M933 Configurator'; $OpenTask = 'M933 Configurator open'
$RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'; $RunName = 'M933 Configurator'
$Links = @((Join-Path ([Environment]::GetFolderPath('Desktop')) 'M933.lnk'),
           (Join-Path ([Environment]::GetFolderPath('Programs')) 'M933.lnk'))

Get-Process M933 -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800

if ($Remove) {
    foreach ($t in $AppTask, $OpenTask) { Unregister-ScheduledTask -TaskName $t -Confirm:$false -ErrorAction SilentlyContinue }
    foreach ($l in $Links) { Remove-Item $l -Force -ErrorAction SilentlyContinue }
    if (Test-Path $Dest) { Remove-Item $Dest -Recurse -Force }
    Write-Host "Removed M933 from Program Files, its tasks and shortcuts. Your data stays in $AppData\M933." -ForegroundColor Green
    exit 0
}

# 1. program files
New-Item -ItemType Directory -Force $Dest | Out-Null
foreach ($f in 'M933.exe', 'M933cli.exe', 'M933Meter.exe', 'redragon.ico', 'setup-8k-meter.ps1', 'install-m933.ps1') {
    $s = Join-Path $From $f
    if (Test-Path $s) { if ((Resolve-Path $s).Path -ne (Join-Path $Dest $f)) { Copy-Item $s $Dest -Force } }
    elseif ($f -like '*.exe') { Write-Host "Missing $s" -ForegroundColor Red; exit 1 }
}

# 2. data
$Data = Join-Path $AppData 'M933'
New-Item -ItemType Directory -Force (Join-Path $Data 'backups') | Out-Null
foreach ($f in 'settings.ini', 'battery-log.csv') {
    $s = Join-Path $From $f; $d = Join-Path $Data $f
    if ((Test-Path $s) -and -not (Test-Path $d)) { Copy-Item $s $d }
}
if (Test-Path (Join-Path $From 'backups')) {
    Get-ChildItem (Join-Path $From 'backups') -File | ForEach-Object {
        $d = Join-Path $Data "backups\$($_.Name)"; if (-not (Test-Path $d)) { Copy-Item $_.FullName $d } }
}

# 3. tasks
$exe = Join-Path $Dest 'M933.exe'
$principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $OpenTask -Action (New-ScheduledTaskAction -Execute $exe) -Principal $principal -Settings $settings `
    -Description 'Opens M933 as administrator (Realtime Live test). Started by the M933 shortcuts; no trigger.' -Force | Out-Null
$startup = (Get-ItemProperty $RunKey -Name $RunName -ErrorAction SilentlyContinue) -or (Get-ScheduledTask -TaskName $AppTask -ErrorAction SilentlyContinue)
if ($startup) {
    Register-ScheduledTask -TaskName $AppTask -Action (New-ScheduledTaskAction -Execute $exe -Argument '--tray') -Principal $principal `
        -Settings $settings -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $User) `
        -Description 'Starts M933 in the tray at sign-in, as administrator.' -Force | Out-Null
}
Remove-ItemProperty $RunKey -Name $RunName -ErrorAction SilentlyContinue

# 4. shortcuts (they start M933.exe, which hands over to the task: no prompt)
$sh = New-Object -ComObject WScript.Shell
foreach ($l in $Links) {
    $k = $sh.CreateShortcut($l); $k.TargetPath = $exe; $k.WorkingDirectory = $Dest
    $k.IconLocation = (Join-Path $Dest 'redragon.ico'); $k.Description = 'M933 Configurator'; $k.Save()
}

Write-Host "Installed to $Dest, data in $Data." -ForegroundColor Green
Write-Host ("Tasks: '$OpenTask'" + $(if ($startup) { ", '$AppTask' (at sign-in)" } else { '' })) -ForegroundColor Green
Start-ScheduledTask -TaskName $(if ($startup) { $AppTask } else { $OpenTask })
