param(
    [ValidateSet('AI', 'AI_Settings', 'HS2', 'BridgeOnly')]
    [string]$Target = 'AI',
    [switch]$Silent
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$safetyDir = $PSScriptRoot
$dearLinkRoot = Split-Path -Parent $safetyDir
$illusionRoot = Split-Path -Parent $dearLinkRoot
$bridgeScript = Join-Path $dearLinkRoot 'bridge\local_bridge.py'
$aiDir = Join-Path $illusionRoot 'AI-Syoujyo\AI1116'
$hsDir = Join-Path $illusionRoot 'HoneySelect 2'

function Ensure-PluginsUpToDate {
    $running = Get-Process -Name 'AI-Syoujyo', 'StudioNEOV2', 'HoneySelect2', 'HoneySelect2VR' -ErrorAction SilentlyContinue
    if ($running) { return }
    $pairs = @(
        @{ src = Join-Path $dearLinkRoot 'staging\AI1116_DearLink.dll'; dst = Join-Path $aiDir 'BepInEx\Plugins\AI1116_DearLink.dll' },
        @{ src = Join-Path $dearLinkRoot 'staging\HS2_DearMemoryLogger.dll'; dst = Join-Path $hsDir 'BepInEx\plugins\HS2_DearMemoryLogger.dll' }
    )
    foreach ($p in $pairs) {
        if ((Test-Path $p.src) -and (Test-Path (Split-Path -Parent $p.dst))) {
            $needCopy = -not (Test-Path $p.dst)
            if (-not $needCopy) {
                $h1 = (Get-FileHash -Path $p.src -Algorithm SHA256).Hash
                $h2 = (Get-FileHash -Path $p.dst -Algorithm SHA256).Hash
                $needCopy = ($h1 -ne $h2)
            }
            if ($needCopy) {
                Copy-Item -Path $p.src -Destination $p.dst -Force
                if (-not $Silent) { Write-Host "[DearLink] 已自动同步最新插件: $(Split-Path -Leaf $p.dst)" -ForegroundColor Cyan }
            }
        }
    }
}

function Ensure-BridgeDaemon {
    $status = $null
    try {
        $status = Invoke-RestMethod -Uri 'http://127.0.0.1:18765/status' -TimeoutSec 2
    } catch { }

    if ($null -eq $status -or $status.bridge_version -ne '5.1.0') {
        $pyw = (Get-Command 'pythonw.exe' -ErrorAction SilentlyContinue)
        $py  = (Get-Command 'python.exe' -ErrorAction SilentlyContinue)
        if ($pyw) {
            Start-Process -FilePath $pyw.Source -ArgumentList "`"$bridgeScript`"" -WorkingDirectory (Split-Path -Parent $bridgeScript) -WindowStyle Hidden | Out-Null
        } elseif ($py) {
            Start-Process -FilePath $py.Source -ArgumentList "`"$bridgeScript`"" -WorkingDirectory (Split-Path -Parent $bridgeScript) -WindowStyle Hidden | Out-Null
        } else {
            throw "未检测到 Python 环境 (pythonw.exe / python.exe)。"
        }
        for ($i = 0; $i -lt 16; $i++) {
            Start-Sleep -Milliseconds 250
            try {
                $status = Invoke-RestMethod -Uri 'http://127.0.0.1:18765/status' -TimeoutSec 2
                if ($status -and $status.bridge_online) { break }
            } catch { }
        }
    }
    return $status
}

Ensure-PluginsUpToDate
$st = Ensure-BridgeDaemon

if (-not $Silent) {
    if ($st -and $st.bridge_online) {
        $sparkLabel = if ($st.spark_online) { "DGX Spark 在线 (主控 Saya: $($st.main_saya_name))" } else { "离线回退模式 ($($st.spark_last_error))" }
        Write-Host "[DearLink v$($st.bridge_version)] 本机静默桥接已就绪 -> $sparkLabel" -ForegroundColor Green
    } else {
        Write-Host "[DearLink] 桥接正在后台初始化（进入游戏后插件亦会自动守护重连）。" -ForegroundColor Yellow
    }
}

if ($Target -eq 'BridgeOnly') { exit 0 }

if ($Target -eq 'AI') {
    $exe = Join-Path $aiDir 'AI-Syoujyo.exe'
    if (-not (Test-Path $exe)) { throw "未找到游戏主程序: $exe" }
    if (-not (Get-Process -Name 'AI-Syoujyo' -ErrorAction SilentlyContinue)) {
        if (-not $Silent) { Write-Host "[DearLink] 正在启动 AI-Syoujyo..." -ForegroundColor Cyan }
        Start-Process -FilePath $exe -WorkingDirectory $aiDir | Out-Null
    }
} elseif ($Target -eq 'AI_Settings') {
    $exe = Join-Path $aiDir 'InitSetting.exe'
    if (Test-Path $exe) { Start-Process -FilePath $exe -WorkingDirectory $aiDir | Out-Null }
} elseif ($Target -eq 'HS2') {
    $exe = Join-Path $hsDir 'HoneySelect2.exe'
    if (Test-Path $exe) { Start-Process -FilePath $exe -WorkingDirectory $hsDir | Out-Null }
}