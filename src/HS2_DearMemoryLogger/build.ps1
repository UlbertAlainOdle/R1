$ErrorActionPreference = 'Stop'
$dearLinkRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$illusionRoot = Split-Path -Parent $dearLinkRoot
$hsRoot = Join-Path $illusionRoot 'HoneySelect 2'
$managed = Join-Path $hsRoot 'HoneySelect2_Data\Managed'
$core = Join-Path $hsRoot 'BepInEx\core'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$stagingDir = Join-Path $dearLinkRoot 'staging'

New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null

$references = @(
    (Join-Path $core 'BepInEx.dll')
    (Join-Path $core '0Harmony.dll')
    (Join-Path $managed 'Assembly-CSharp.dll')
    (Join-Path $managed 'IL.dll')
    (Join-Path $managed 'UnityEngine.dll')
    (Join-Path $managed 'UnityEngine.CoreModule.dll')
) | Where-Object { Test-Path $_ } | ForEach-Object { "/r:$_" }

$output = Join-Path $stagingDir 'HS2_DearMemoryLogger.dll'
$source = Join-Path $PSScriptRoot 'HS2_DearMemoryLogger.cs'

& $compiler /nologo /target:library /optimize+ /codepage:65001 "/out:$output" @references $source
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed for HS2_DearMemoryLogger (exit code $LASTEXITCODE)."
}
Write-Output "Built successfully -> $output ($((Get-Item $output).Length) bytes)"
