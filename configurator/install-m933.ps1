# Installs, updates or removes M933. M933-Setup.exe runs this; it can also be run by itself from a folder with the
# built exes (see build.ps1). It asks for administrator approval if it wasn't started as administrator.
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
#        "M933 Configurator"       - starts in the tray at sign-in, if wanted (also "Start with
#                                    Windows" on the Settings tab);
#      a normal launch of M933.exe hands over to these tasks, so there's no prompt;
#   4. replaces the old "Start with Windows" registry entry, adds Desktop and Start menu shortcuts
#      and, with Setup.exe there, an entry in Windows' Installed apps.
# If the Windows account isn't an administrator (someone else typed an admin password), step 3 is
# left out: M933 then runs without admin, and only the Live test is less accurate above 4000 Hz.
#
# Update:  run it again.     Uninstall:  Windows Settings > Apps, or run this with -Remove
#
# ForUser, Desktop, Programs and Child are filled in by the script itself when it asks for approval,
# or by Setup, which also passes FromSetup.
param([string]$From = $PSScriptRoot, [string]$AppData = $env:APPDATA, [switch]$Remove,
      [ValidateSet('ask', 'yes', 'no')][string]$AtSignIn = 'ask',
      [string]$ForUser, [string]$Desktop, [string]$Programs, [switch]$Child, [switch]$FromSetup)
$ErrorActionPreference = 'Stop'
$StartIt = 10   # exit code: installed, but the script that asked for approval has to open M933

function Finish([int]$Code) { if ($Child) { Read-Host 'Press Enter to close' | Out-Null }; exit $Code }
trap { Write-Host "Something went wrong: $_" -ForegroundColor Red; Finish 1 }

$me = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $ForUser)  { $ForUser  = $me.Name }
if (-not $Desktop)  { $Desktop  = [Environment]::GetFolderPath('Desktop') }
if (-not $Programs) { $Programs = [Environment]::GetFolderPath('Programs') }

$admin = ([Security.Principal.WindowsPrincipal]$me).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    Write-Host 'Asking Windows for administrator approval...'
    $a = '-NoProfile -ExecutionPolicy Bypass -File "{0}" -From "{1}" -AppData "{2}" -ForUser "{3}" -Desktop "{4}" -Programs "{5}" -Child' -f `
         $PSCommandPath, $From.TrimEnd('\'), $AppData, $ForUser, $Desktop, $Programs
    if ($Remove) { $a += ' -Remove' } else { $a += " -AtSignIn $AtSignIn" }
    try { $p = Start-Process powershell.exe -ArgumentList $a -Verb RunAs -Wait -PassThru }
    catch { Write-Host 'Nothing was changed: administrator approval was declined.' -ForegroundColor Yellow; exit 1 }
    if ($p.ExitCode -ne $StartIt) { exit $p.ExitCode }
    # Installed with someone else's admin account: open it from here, as the signed-in user.
    Start-Process (Join-Path $env:ProgramFiles 'M933\M933.exe')
    exit 0
}

$Dest = Join-Path $env:ProgramFiles 'M933'
$SameUser = $ForUser -eq $me.Name
$AppTask = 'M933 Configurator'; $OpenTask = 'M933 Configurator open'
$RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'; $RunName = 'M933 Configurator'
$AppsKey = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\M933 Configurator'
$Links = @((Join-Path $Desktop 'M933.lnk'), (Join-Path $Programs 'M933.lnk'))

if (-not $Remove) {
    if (-not [Environment]::Is64BitOperatingSystem) { Write-Host 'M933 needs 64-bit Windows 10 or 11.' -ForegroundColor Red; Finish 1 }
    foreach ($f in 'M933.exe', 'M933cli.exe', 'M933Meter.exe') {
        if (-not (Test-Path (Join-Path $From $f))) { Write-Host "Missing $f in $From. Run build.ps1 first." -ForegroundColor Red; Finish 1 }
    }
}

Get-Process M933 -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800

if ($Remove) {
    foreach ($t in $AppTask, $OpenTask) { Unregister-ScheduledTask -TaskName $t -Confirm:$false -ErrorAction SilentlyContinue }
    if ($SameUser) { Remove-ItemProperty $RunKey -Name $RunName -ErrorAction SilentlyContinue }
    foreach ($l in $Links) { Remove-Item $l -Force -ErrorAction SilentlyContinue }
    if (Test-Path $AppsKey) { Remove-Item $AppsKey -Force }
    if (Test-Path $Dest) { Remove-Item $Dest -Recurse -Force }
    Write-Host "Removed M933 from Program Files, its tasks and shortcuts. Your data stays in $AppData\M933." -ForegroundColor Green
    Finish 0
}

# 1. program files
New-Item -ItemType Directory -Force $Dest | Out-Null
foreach ($f in 'M933.exe', 'M933cli.exe', 'M933Meter.exe', 'redragon.ico', 'redragon.png', 'setup-8k-meter.ps1', 'install-m933.ps1') {
    $s = Join-Path $From $f; $d = Join-Path $Dest $f
    if ((Test-Path $s) -and (Resolve-Path $s).Path -ne $d) {
        Copy-Item $s $d -Force
        Unblock-File $d   # a copy keeps the "downloaded from the internet" mark, and Windows would ask at every start
    }
}

Remove-Item (Join-Path $Dest 'Uninstall.cmd') -Force -ErrorAction SilentlyContinue   # from version 1.0.0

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
$startup = $false
if ($SameUser) {
    $principal = New-ScheduledTaskPrincipal -UserId $ForUser -LogonType Interactive -RunLevel Highest
    $settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
    $new = -not (Get-ScheduledTask -TaskName $OpenTask -ErrorAction SilentlyContinue)
    $startup = [bool]((Get-ItemProperty $RunKey -Name $RunName -ErrorAction SilentlyContinue) -or (Get-ScheduledTask -TaskName $AppTask -ErrorAction SilentlyContinue))
    if ($AtSignIn -ne 'ask') {
        $startup = $AtSignIn -eq 'yes'
        if (-not $startup) { Unregister-ScheduledTask -TaskName $AppTask -Confirm:$false -ErrorAction SilentlyContinue }
    } elseif ($new -and -not $startup) {
        Write-Host 'Battery warnings and auto rate only work while M933 is running.'
        $startup = (Read-Host 'Start M933 in the tray when you sign in to Windows? [Y/n]') -notmatch '^\s*n'
    }
    Register-ScheduledTask -TaskName $OpenTask -Action (New-ScheduledTaskAction -Execute $exe) -Principal $principal -Settings $settings `
        -Description 'Opens M933 as administrator (Realtime Live test). Started by the M933 shortcuts; no trigger.' -Force | Out-Null
    if ($startup) {
        Register-ScheduledTask -TaskName $AppTask -Action (New-ScheduledTaskAction -Execute $exe -Argument '--tray') -Principal $principal `
            -Settings $settings -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $ForUser) `
            -Description 'Starts M933 in the tray at sign-in, as administrator.' -Force | Out-Null
    }
    Remove-ItemProperty $RunKey -Name $RunName -ErrorAction SilentlyContinue
}

# 4. shortcuts (they start M933.exe, which hands over to the task: no prompt)
$icon = Join-Path $Dest 'redragon.ico'; if (-not (Test-Path $icon)) { $icon = "$exe,0" }
$sh = New-Object -ComObject WScript.Shell
foreach ($l in $Links) {
    $k = $sh.CreateShortcut($l); $k.TargetPath = $exe; $k.WorkingDirectory = $Dest
    $k.IconLocation = $icon; $k.Description = 'M933 Configurator'; $k.Save()
}

$setup = Join-Path $Dest 'Setup.exe'
if (Test-Path $setup) {
    New-Item $AppsKey -Force | Out-Null
    $values = @{ DisplayName = 'M933 Configurator'; Publisher = 'ladishash'; DisplayIcon = $icon; InstallLocation = $Dest
                 DisplayVersion = (Get-Item $exe).VersionInfo.ProductVersion -replace '\.0$', ''
                 UninstallString = "`"$setup`" --uninstall"; URLInfoAbout = 'https://github.com/ladishash/m933-configurator' }
    foreach ($k in $values.Keys) { New-ItemProperty $AppsKey -Name $k -Value $values[$k] -Force | Out-Null }
    foreach ($k in 'NoModify', 'NoRepair') { New-ItemProperty $AppsKey -Name $k -Value 1 -PropertyType DWord -Force | Out-Null }
    $kb = [int]((Get-ChildItem $Dest -File | Measure-Object Length -Sum).Sum / 1KB)
    New-ItemProperty $AppsKey -Name EstimatedSize -Value $kb -PropertyType DWord -Force | Out-Null
}

Write-Host "Installed to $Dest, data in $Data." -ForegroundColor Green
if ($SameUser) {
    Write-Host ("Tasks: '$OpenTask'" + $(if ($startup) { ", '$AppTask' (at sign-in)" } else { '' })) -ForegroundColor Green
    # A new install opens the window; an update goes back to the tray if that's how it starts.
    # Setup has its own Open button, so there it only starts in the tray.
    if ($startup -and ($FromSetup -or -not $new)) { Start-ScheduledTask -TaskName $AppTask }
    elseif (-not $FromSetup) { Start-ScheduledTask -TaskName $OpenTask }
} else {
    Write-Host "$ForUser isn't an administrator, so M933 runs without admin rights: the Live test reads low above about 4000 Hz." -ForegroundColor Yellow
}
Write-Host 'You can open M933 from the Desktop or the Start menu.'
Finish $(if ($SameUser) { 0 } else { $StartIt })
