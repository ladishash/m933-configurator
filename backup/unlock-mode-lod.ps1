# Adds the OM76 sensor to the Redragon app's Mode Select and LOD support lists.
# Run as administrator, with the Redragon app closed.
# Undo: run restore-mode-lod.ps1 in this folder, also as administrator.
$ErrorActionPreference = 'Stop'
$file = 'C:\Program Files\Redragon  M933-ULT Gaming Mouse\Sys64\driver_sensor.h'
$log  = Join-Path $PSScriptRoot 'unlock-result.txt'

if (Get-Process | Where-Object { $_.Path -like '*Redragon*' }) {
    'ABORTED: close the Redragon app first.' | Tee-Object $log
    Read-Host 'Press Enter to close'
    exit 1
}

# Latin-1 keeps every byte as-is, so the file's Chinese comments are not damaged.
$enc  = [Text.Encoding]::GetEncoding(28591)
$text = [IO.File]::ReadAllText($file, $enc)
$new  = $text `
  -replace '(#define SUPPORT_SENSOR_MODE_SEL\s+3395,3311,3370,3335,3950)(?!,OM76)', '$1,OM76' `
  -replace '(#define SUPPORT_LOD_CAL\s+3395,3370,3399,3335,3950)(?!,OM76)', '$1,OM76'

if ($new -eq $text) {
    'NO CHANGE: lines not found or already edited.' | Tee-Object $log
} else {
    [IO.File]::WriteAllText($file, $new, $enc)
    'DONE: OM76 added to Mode Select and LOD lists.' | Tee-Object $log
}
Get-Content $file -TotalCount 7 | Tee-Object $log -Append
Read-Host 'Press Enter to close'
