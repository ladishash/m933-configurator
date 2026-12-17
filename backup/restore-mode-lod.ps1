# Puts back the original Redragon driver_sensor.h from this folder's backup.
# Run as administrator, with the Redragon app closed.
$ErrorActionPreference = 'Stop'
Copy-Item (Join-Path $PSScriptRoot 'driver_sensor.h.orig') 'C:\Program Files\Redragon  M933-ULT Gaming Mouse\Sys64\driver_sensor.h' -Force
'Restored the original driver_sensor.h.'
Read-Host 'Press Enter to close'
