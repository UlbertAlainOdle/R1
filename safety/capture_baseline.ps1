$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$illusionRoot = Split-Path -Parent $root
$manifestPath = Join-Path $PSScriptRoot 'baseline_manifest.json'

if (Test-Path $manifestPath) {
    Write-Output "Baseline manifest already exists at: $manifestPath (refusing to overwrite original baseline)."
    exit 0
}

function Get-TreeSnapshot([string]$baseDir, [string]$filter = '*', [string[]]$excludeRel = @()) {
    if (-not (Test-Path $baseDir)) { return @() }
    $resolved = (Resolve-Path $baseDir).Path
    Get-ChildItem -Path $resolved -Recurse -File -Filter $filter | Sort-Object FullName | ForEach-Object {
        $rel = $_.FullName.Substring($resolved.Length).TrimStart('\', '/')
        if ($excludeRel -notcontains $rel) {
            [ordered]@{
                relPath = $rel
                size    = $_.Length
                sha256  = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash
            }
        }
    }
}

$aiRoot = Join-Path $illusionRoot 'AI-Syoujyo\AI1116'
$hsRoot = Join-Path $illusionRoot 'HoneySelect 2'

$snapshot = [ordered]@{
    createdAtUtc = [DateTime]::UtcNow.ToString('o')
    aiSyoujyo = [ordered]@{
        saves   = @(Get-TreeSnapshot (Join-Path $aiRoot 'UserData\save'))
        plugins = @(Get-TreeSnapshot (Join-Path $aiRoot 'BepInEx\Plugins') '*' @('AI1116_DearLink.dll'))
        scripts = @(Get-TreeSnapshot (Join-Path $aiRoot 'scripts'))
    }
    honeySelect2 = [ordered]@{
        saves   = @(Get-TreeSnapshot (Join-Path $hsRoot 'UserData\save'))
        plugins = @(Get-TreeSnapshot (Join-Path $hsRoot 'BepInEx\plugins') '*' @('HS2_DearMemoryLogger.dll'))
        scripts = @(Get-TreeSnapshot (Join-Path $hsRoot 'scripts'))
    }
}

$json = $snapshot | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($manifestPath, $json, [System.Text.UTF8Encoding]::new($false))
Write-Output "Saved baseline manifest: $manifestPath"
Write-Output ("AI-Syoujyo plugins: {0}, saves: {1}, scripts: {2}" -f $snapshot.aiSyoujyo.plugins.Count, $snapshot.aiSyoujyo.saves.Count, $snapshot.aiSyoujyo.scripts.Count)
Write-Output ("HoneySelect 2 plugins: {0}, saves: {1}, scripts: {2}" -f $snapshot.honeySelect2.plugins.Count, $snapshot.honeySelect2.saves.Count, $snapshot.honeySelect2.scripts.Count)
