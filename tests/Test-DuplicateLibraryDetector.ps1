# Runs the DuplicateLibraryDetector fixture self-check against the built Foundation DLL.
# Usage: .\tests\Test-DuplicateLibraryDetector.ps1 [-Dll <path to ModReady.Foundation.dll>]
param([string]$Dll = (Join-Path $PSScriptRoot '..\src\ModReady.Foundation\bin\Release\net472\ModReady.Foundation.dll'))
$ErrorActionPreference = 'Stop'
$Dll = (Resolve-Path $Dll).Path
$asm = [System.Reflection.Assembly]::LoadFrom($Dll)
$t = $asm.GetType('ModReady.Foundation.DuplicateLibraryDetector')
$lines = New-Object 'System.Collections.Generic.List[string]'
$args2 = New-Object 'object[]' 3
$args2[0] = 0; $args2[1] = 0; $args2[2] = $lines.PSObject.BaseObject
$m = $t.GetMethod('RunFixtureSelfCheck')
[void]$m.Invoke($null, $args2)
$lines | ForEach-Object { Write-Host $_ }
Write-Host ("DuplicateLibraryDetector fixture self-check: pass={0} fail={1} total={2}" -f $args2[0], $args2[1], ($args2[0] + $args2[1]))
if ($args2[1] -ne 0 -or ($args2[0] + $args2[1]) -eq 0) { exit 1 }
