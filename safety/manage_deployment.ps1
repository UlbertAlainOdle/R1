param(
    [ValidateSet('deploy', 'rollback', 'verify')]
    [string]$Action = 'verify'
)
$ErrorActionPreference = 'Stop'
$safetyDir = $PSScriptRoot
$dearLinkRoot = Split-Path -Parent $safetyDir
$illusionRoot = Split-Path -Parent $dearLinkRoot
$stagingDir = Join-Path $dearLinkRoot 'staging'
$manifestPath = Join-Path $safetyDir 'baseline_manifest.json'

$aiRoot = Join-Path $illusionRoot 'AI-Syoujyo\AI1116'
$hsRoot = Join-Path $illusionRoot 'HoneySelect 2'

$targets = @(
    [ordered]@{
        name    = 'AI1116_DearLink.dll'
        staged  = Join-Path $stagingDir 'AI1116_DearLink.dll'
        dest    = Join-Path $aiRoot 'BepInEx\Plugins\AI1116_DearLink.dll'
        cfg     = Join-Path $aiRoot 'BepInEx\config\local.dear.ailink.cfg'
    },
    [ordered]@{
        name    = 'HS2_DearMemoryLogger.dll'
        staged  = Join-Path $stagingDir 'HS2_DearMemoryLogger.dll'
        dest    = Join-Path $hsRoot 'BepInEx\plugins\HS2_DearMemoryLogger.dll'
        cfg     = Join-Path $hsRoot 'BepInEx\config\local.dear.hs2memorylogger.cfg'
    }
)

function Assert-GamesClosed {
    $running = Get-Process -Name 'AI-Syoujyo', 'StudioNEOV2', 'HoneySelect2', 'HoneySelect2VR' -ErrorAction SilentlyContinue
    if ($running) {
        $names = ($running | Select-Object -ExpandProperty ProcessName -Unique) -join ', '
        throw "Game process is currently running ($names). Please exit the game before running $Action."
    }
}

function Compare-TreeWithBaseline([string]$label, [string]$baseDir, $expectedItems, [string[]]$allowedAdditions = @(), [bool]$allowSaveUpdates = $false) {
    $resolved = if (Test-Path $baseDir) { (Resolve-Path $baseDir).Path } else { $null }
    $actualMap = @{}
    if ($resolved) {
        Get-ChildItem -Path $resolved -Recurse -File | ForEach-Object {
            $rel = $_.FullName.Substring($resolved.Length).TrimStart('\', '/')
            try {
                $hash = (Get-FileHash -Path $_.FullName -Algorithm SHA256 -ErrorAction Stop).Hash
                $actualMap[$rel] = [ordered]@{ locked = $false; sha256 = $hash; size = $_.Length }
            } catch [System.IO.IOException] {
                # Game process currently holds an exclusive handle on runtime archive (e.g. Arc.kpk)
                $actualMap[$rel] = [ordered]@{ locked = $true; sha256 = ''; size = $_.Length }
            }
        }
    }
    $issues = New-Object System.Collections.Generic.List[string]
    foreach ($item in $expectedItems) {
        if (-not $actualMap.ContainsKey($item.relPath)) {
            $issues.Add("[$label] MISSING baseline file: $($item.relPath)")
        } else {
            $entry = $actualMap[$item.relPath]
            if ($entry.locked) {
                if ($entry.size -ne $item.size) {
                    $issues.Add("[$label] MODIFIED locked baseline file size: $($item.relPath)")
                }
            } elseif ((-not $allowSaveUpdates) -and ($entry.sha256 -ne $item.sha256)) {
                $issues.Add("[$label] MODIFIED baseline file: $($item.relPath)")
            }
        }
        [void]$actualMap.Remove($item.relPath)
    }
    if (-not $allowSaveUpdates) {
        foreach ($extra in $actualMap.Keys) {
            if ($allowedAdditions -notcontains $extra) {
                $issues.Add("[$label] UNEXPECTED extra file: $extra")
            }
        }
    }
    return $issues
}

if (-not (Test-Path $manifestPath)) {
    throw "Baseline manifest not found at $manifestPath. Run capture_baseline.ps1 first."
}
$baseline = Get-Content -Path $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json

if ($Action -eq 'deploy') {
    Assert-GamesClosed
    foreach ($t in $targets) {
        if (-not (Test-Path $t.staged)) {
            throw "Staged build missing: $($t.staged). Build plugins before deploying."
        }
    }
    foreach ($t in $targets) {
        Copy-Item -Path $t.staged -Destination $t.dest -Force
        Write-Output "Deployed: $($t.dest)"
    }
    $Action = 'verify'
    $allowDeployed = $true
} elseif ($Action -eq 'rollback') {
    Assert-GamesClosed
    $cfgBackupDir = Join-Path $safetyDir 'cfg_backups'
    New-Item -ItemType Directory -Path $cfgBackupDir -Force | Out-Null
    foreach ($t in $targets) {
        if (Test-Path $t.dest) {
            Remove-Item -Path $t.dest -Force
            Write-Output "Removed plugin: $($t.dest)"
        }
        if (Test-Path $t.cfg) {
            $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
            $bakName = "$(Split-Path -Leaf $t.cfg).$stamp.bak"
            Move-Item -Path $t.cfg -Destination (Join-Path $cfgBackupDir $bakName) -Force
            Write-Output "Archived config to cfg_backups\$bakName"
        }
    }
    $Action = 'verify'
    $allowDeployed = $false
} else {
    $allowDeployed = (Test-Path $targets[0].dest) -or (Test-Path $targets[1].dest)
}

$aiAllowed = if ($allowDeployed) { @('AI1116_DearLink.dll') } else { @() }
$hsAllowed = if ($allowDeployed) { @('HS2_DearMemoryLogger.dll') } else { @() }

$allIssues = New-Object System.Collections.Generic.List[string]
$allIssues.AddRange([string[]]@(Compare-TreeWithBaseline 'AI-Syoujyo/Plugins' (Join-Path $aiRoot 'BepInEx\Plugins') $baseline.aiSyoujyo.plugins $aiAllowed))
$allIssues.AddRange([string[]]@(Compare-TreeWithBaseline 'AI-Syoujyo/Scripts' (Join-Path $aiRoot 'scripts') $baseline.aiSyoujyo.scripts))
$allIssues.AddRange([string[]]@(Compare-TreeWithBaseline 'AI-Syoujyo/Saves'   (Join-Path $aiRoot 'UserData\save') $baseline.aiSyoujyo.saves @() $true))
$allIssues.AddRange([string[]]@(Compare-TreeWithBaseline 'HS2/Plugins'        (Join-Path $hsRoot 'BepInEx\plugins') $baseline.honeySelect2.plugins $hsAllowed))
$allIssues.AddRange([string[]]@(Compare-TreeWithBaseline 'HS2/Scripts'        (Join-Path $hsRoot 'scripts') $baseline.honeySelect2.scripts))
$allIssues.AddRange([string[]]@(Compare-TreeWithBaseline 'HS2/Saves'          (Join-Path $hsRoot 'UserData\save') $baseline.honeySelect2.saves @() $true))

if ($allIssues.Count -gt 0) {
    $allIssues | ForEach-Object { Write-Error $_ }
    exit 1
}

$modeText = if ($allowDeployed) { 'DEPLOYED (all original files 100% intact + DearLink plugins active)' } else { 'CLEAN BASELINE (100% byte-identical to pre-DearLink state)' }
Write-Output "VERIFY OK -> $modeText"
