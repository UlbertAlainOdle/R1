$ErrorActionPreference = 'Stop'
$dearLinkRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$illusionRoot = Split-Path -Parent $dearLinkRoot
$aiRoot = Join-Path $illusionRoot 'AI-Syoujyo\AI1116'
$managed = Join-Path $aiRoot 'AI-Syoujyo_Data\Managed'
$core = Join-Path $aiRoot 'BepInEx\core'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$stagingDir = Join-Path $dearLinkRoot 'staging'

New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null

$references = @(
    (Join-Path $core 'BepInEx.dll')
    (Join-Path $core '0Harmony.dll')
    (Join-Path $managed 'Assembly-CSharp.dll')
    (Join-Path $managed 'Assembly-CSharp-firstpass.dll')
    (Join-Path $managed 'BehaviorDesigner.Runtime.dll')
    (Join-Path $managed 'IL.dll')
    (Join-Path $managed 'Sirenix.Serialization.dll')
    (Join-Path $managed 'UniRx.dll')
    (Join-Path $managed 'UnityEngine.dll')
    (Join-Path $managed 'UnityEngine.CoreModule.dll')
    (Join-Path $managed 'UnityEngine.PhysicsModule.dll')
    (Join-Path $managed 'UnityEngine.AIModule.dll')
    (Join-Path $managed 'UnityEngine.AudioModule.dll')
    (Join-Path $managed 'UnityEngine.IMGUIModule.dll')
    (Join-Path $managed 'UnityEngine.TextRenderingModule.dll')
    (Join-Path $managed 'UnityEngine.UI.dll')
    (Join-Path $managed 'UnityEngine.UIModule.dll')
) | Where-Object { Test-Path $_ } | ForEach-Object { "/r:$_" }

$sources = @(
    (Join-Path $PSScriptRoot 'BridgeClient.cs')
    (Join-Path $PSScriptRoot 'VoiceCoordinator.cs')
    (Join-Path $PSScriptRoot 'IslandEventJournal.cs')
    (Join-Path $PSScriptRoot 'PerceptionAndArbiter.cs')
    (Join-Path $PSScriptRoot 'HSceneLinkage.cs')
    (Join-Path $PSScriptRoot 'DearLinkPanel.cs')
    (Join-Path $PSScriptRoot 'NativeDialogueUI.cs')
    (Join-Path $PSScriptRoot 'DearLinkPlugin.cs')
)

$output = Join-Path $stagingDir 'AI1116_DearLink.dll'
& $compiler /nologo /target:library /optimize+ /codepage:65001 "/out:$output" @references @sources
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed for AI1116_DearLink (exit code $LASTEXITCODE)."
}
Write-Output "Built successfully -> $output ($((Get-Item $output).Length) bytes)"
