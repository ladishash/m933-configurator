# Dumps the mouse memory (0x0000 to Len) with a name and lists bytes that differ from 00-base.bin.
param([string]$Name, [string]$Len = '400')
$here = $PSScriptRoot; $cli = Join-Path (Split-Path (Split-Path $here)) 'M933cli.exe'
$n = (Get-ChildItem $here -Filter *.bin).Count
$file = Join-Path $here ('{0:D2}-{1}.bin' -f $n, $Name)
& $cli dump $file $Len | Select-Object -Last 1
$a = [IO.File]::ReadAllBytes((Join-Path $here '00-base.bin')); $b = [IO.File]::ReadAllBytes($file)
$diff = @(); for ($i = 0; $i -lt $b.Length; $i++) { if ($a[$i] -ne $b[$i]) { $diff += $i } }
"changed bytes: $($diff.Count)"
# print changed 16-byte rows
$rows = $diff | ForEach-Object { [int]([math]::Floor($_ / 16)) * 16 } | Select-Object -Unique
foreach ($r in ($rows | Select-Object -First 40)) {
  '{0:X4}: {1}   (was {2})' -f $r, (($b[$r..($r+15)] | ForEach-Object { $_.ToString('X2') }) -join ' '), (($a[$r..($r+15)] | ForEach-Object { $_.ToString('X2') }) -join ' ')
}
