# Dumps the mouse's settings with a name, and lists bytes that changed since the previous dump.
param([string]$Name)
$d = Split-Path $PSScriptRoot
$prev = Get-ChildItem $PSScriptRoot -Filter *.bin | Sort-Object Name | Select-Object -Last 1
$num = '{0:D2}' -f ([int]$prev.Name.Substring(0, 2) + 1)
$file = Join-Path $PSScriptRoot "$num-$Name.bin"
& "$d\M933cli.exe" dump $file | Select-Object -Last 1
$a = [IO.File]::ReadAllBytes($prev.FullName); $b = [IO.File]::ReadAllBytes($file)
$n = 0
for ($i = 0; $i -lt $a.Length; $i++) { if ($a[$i] -ne $b[$i]) { '0x{0:X2}: {1:X2} -> {2:X2}' -f $i, $a[$i], $b[$i]; $n++ } }
"changed bytes since $($prev.Name): $n"
