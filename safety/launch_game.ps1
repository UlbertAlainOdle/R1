param(
    [ValidateSet('Menu', 'AI', 'AI_Settings', 'HS2', 'HS2_Settings', 'BridgeOnly', 'CleanVanilla')]
    [string]$Target = 'AI',
    [switch]$Silent
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$ExpectedBridgeVersion = '5.2.0'
$safetyDir = $PSScriptRoot
$dearLinkRoot = Split-Path -Parent $safetyDir
$illusionRoot = Split-Path -Parent $dearLinkRoot
$bridgeScript = Join-Path $dearLinkRoot 'bridge\local_bridge.py'
$watcherScript = Join-Path $safetyDir 'cleanup_watcher.ps1'
$manageScript = Join-Path $safetyDir 'manage_deployment.ps1'
$aiDir = Join-Path $illusionRoot 'AI-Syoujyo\AI1116'
$hsDir = Join-Path $illusionRoot 'HoneySelect 2'
$aiPluginSrc = Join-Path $dearLinkRoot 'staging\AI1116_DearLink.dll'
$aiPluginDst = Join-Path $aiDir 'BepInEx\Plugins\AI1116_DearLink.dll'
$hsPluginSrc = Join-Path $dearLinkRoot 'staging\HS2_DearMemoryLogger.dll'
$hsPluginDst = Join-Path $hsDir 'BepInEx\plugins\HS2_DearMemoryLogger.dll'

function Clean-StrayPluginsIfIdle {
    if (-not (Get-Process -Name 'AI-Syoujyo', 'InitSetting', 'StudioNEOV2' -ErrorAction SilentlyContinue)) {
        if (Test-Path $aiPluginDst) {
            Remove-Item -Path $aiPluginDst -Force -ErrorAction SilentlyContinue
        }
    }
    if (-not (Get-Process -Name 'HoneySelect2', 'HoneySelect2VR', 'InitSetting' -ErrorAction SilentlyContinue)) {
        if (Test-Path $hsPluginDst) {
            Remove-Item -Path $hsPluginDst -Force -ErrorAction SilentlyContinue
        }
    }
}

function Ensure-BridgeDaemon {
    param([switch]$ForceReplace)
    $status = $null
    if (-not $ForceReplace) {
        try {
            $status = Invoke-RestMethod -Uri 'http://127.0.0.1:18765/status' -TimeoutSec 2
        } catch { }
    }

    if ($ForceReplace -or $null -eq $status -or $status.bridge_version -ne $ExpectedBridgeVersion) {
        $pyw = (Get-Command 'pythonw.exe' -ErrorAction SilentlyContinue)
        $py  = (Get-Command 'python.exe' -ErrorAction SilentlyContinue)
        $argStr = "`"$bridgeScript`" --replace"
        if ($pyw) {
            Start-Process -FilePath $pyw.Source -ArgumentList $argStr -WorkingDirectory (Split-Path -Parent $bridgeScript) -WindowStyle Hidden | Out-Null
        } elseif ($py) {
            Start-Process -FilePath $py.Source -ArgumentList $argStr -WorkingDirectory (Split-Path -Parent $bridgeScript) -WindowStyle Hidden | Out-Null
        } else {
            throw "未检测到 Python 环境 (pythonw.exe / python.exe)。"
        }
        for ($i = 0; $i -lt 20; $i++) {
            Start-Sleep -Milliseconds 250
            try {
                $status = Invoke-RestMethod -Uri 'http://127.0.0.1:18765/status' -TimeoutSec 2
                if ($status -and $status.bridge_online -and $status.bridge_version -eq $ExpectedBridgeVersion) { break }
            } catch { }
        }
    }
    return $status
}

function Show-BridgeStatusLine {
    param($st)
    if ($st -and $st.bridge_online) {
        $sparkLabel = if ($st.spark_online) { "DGX Spark 在线 (主控 Saya: $($st.main_saya_name) | TTS: $($st.tts_online) | ASR: $($st.asr_online))" } else { "离线回退模式 ($($st.spark_last_error))" }
        Write-Host "[DearLink v$($st.bridge_version)] 本机静默桥接已就绪 -> $sparkLabel" -ForegroundColor Green
    } else {
        Write-Host "[DearLink] 桥接正在后台初始化（进入游戏后插件亦会自动守护重连）。" -ForegroundColor Yellow
    }
}

function Start-IsolatedGameSession {
    param(
        [string]$Label,
        [string]$GameDir,
        [string]$ExeName,
        [string]$PluginSrc,
        [string]$PluginDst,
        [string[]]$WatchProcessNames
    )
    $exePath = Join-Path $GameDir $ExeName
    if (-not (Test-Path $exePath)) { throw "未找到游戏主程序: $exePath" }
    if (-not (Test-Path $PluginSrc)) { throw "未找到预编译插件: $PluginSrc" }

    $st = Ensure-BridgeDaemon
    if (-not $Silent) { Show-BridgeStatusLine $st }

    # Temporarily stage plugin DLL exclusively for this DearLink isolated session
    $dstDir = Split-Path -Parent $PluginDst
    if (-not (Test-Path $dstDir)) { throw "未找到游戏 BepInEx 插件目录: $dstDir" }
    Copy-Item -Path $PluginSrc -Destination $PluginDst -Force

    # Launch game with DEARLINK_SESSION=1 (dual-layer isolation: vanilla direct launch stays 100% untouched!)
    $prevSession = $env:DEARLINK_SESSION
    try {
        $env:DEARLINK_SESSION = '1'
        if (-not $Silent) {
            Write-Host "[DearLink 一键端] 正在以隔离联动模式启动 $Label ..." -ForegroundColor Cyan
            Write-Host "[原版隔离保障] 游戏退出后将自动清除临时插件，直接打开原版游戏完全不受影响。" -ForegroundColor DarkGray
        }
        Start-Process -FilePath $exePath -WorkingDirectory $GameDir | Out-Null
    } finally {
        if ($null -eq $prevSession) {
            Remove-Item Env:DEARLINK_SESSION -ErrorAction SilentlyContinue
        } else {
            $env:DEARLINK_SESSION = $prevSession
        }
    }

    # Spawn invisible background watcher that removes the temporary plugin DLL the moment the game closes
    $procArg = ($WatchProcessNames | ForEach-Object { "'$_'" }) -join ','
    $watchCmd = "& '$watcherScript' -ProcessNames @($procArg) -TempPluginPath '$PluginDst'"
    Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-WindowStyle', 'Hidden', '-Command', $watchCmd) -WindowStyle Hidden | Out-Null
}

Clean-StrayPluginsIfIdle

if ($Target -eq 'CleanVanilla') {
    & $manageScript -Action rollback
    exit $LASTEXITCODE
}

if ($Target -eq 'BridgeOnly') {
    $st = Ensure-BridgeDaemon
    if (-not $Silent) { Show-BridgeStatusLine $st }
    exit 0
}

if ($Target -eq 'Menu') {
    while ($true) {
        Clear-Host
        $st = Ensure-BridgeDaemon
        Write-Host "==================================================================" -ForegroundColor Cyan
        Write-Host "   DearLink 游戏一键端 v$ExpectedBridgeVersion （原版游戏零侵入完全隔离）" -ForegroundColor Cyan
        Write-Host "==================================================================" -ForegroundColor Cyan
        Show-BridgeStatusLine $st
        $aiClean = if (Test-Path $aiPluginDst) { "联动运行中" } else { "纯净原版状态（无残留插件）" }
        $hsClean = if (Test-Path $hsPluginDst) { "联动运行中" } else { "纯净原版状态（无残留插件）" }
        Write-Host "  AI少女目录状态      : $aiClean" -ForegroundColor Gray
        Write-Host "  HoneySelect 2 状态  : $hsClean" -ForegroundColor Gray
        Write-Host "------------------------------------------------------------------" -ForegroundColor DarkGray
        Write-Host "  [1] 启动《AI少女》DearLink 联动版（直进游戏，退出自动还原原版）" -ForegroundColor White
        Write-Host "  [2] 启动《AI少女》画面设置 + DearLink 联动版 (InitSetting.exe)" -ForegroundColor White
        Write-Host "  [3] 启动《HoneySelect 2》跨游戏记忆联动版（退出自动还原原版）" -ForegroundColor White
        Write-Host "  [4] 启动《HoneySelect 2》画面设置 + 联动版 (InitSetting.exe)" -ForegroundColor White
        Write-Host "  [5] 强制重启本地桥接并刷新 DGX Spark 连通状态" -ForegroundColor Yellow
        Write-Host "  [6] 立即清理残留并校验原版游戏 100% 基线完整性" -ForegroundColor Green
        Write-Host "  [0] 退出一键端" -ForegroundColor DarkGray
        Write-Host "------------------------------------------------------------------" -ForegroundColor DarkGray
        $choice = Read-Host "请输入编号并按 Enter"
        switch ($choice.Trim()) {
            '1' {
                Start-IsolatedGameSession -Label '《AI少女》' -GameDir $aiDir -ExeName 'AI-Syoujyo.exe' -PluginSrc $aiPluginSrc -PluginDst $aiPluginDst -WatchProcessNames @('AI-Syoujyo', 'InitSetting')
                Start-Sleep -Seconds 2
                exit 0
            }
            '2' {
                Start-IsolatedGameSession -Label '《AI少女》设置器' -GameDir $aiDir -ExeName 'InitSetting.exe' -PluginSrc $aiPluginSrc -PluginDst $aiPluginDst -WatchProcessNames @('AI-Syoujyo', 'InitSetting')
                Start-Sleep -Seconds 2
                exit 0
            }
            '3' {
                Start-IsolatedGameSession -Label '《HoneySelect 2》' -GameDir $hsDir -ExeName 'HoneySelect2.exe' -PluginSrc $hsPluginSrc -PluginDst $hsPluginDst -WatchProcessNames @('HoneySelect2', 'HoneySelect2VR', 'InitSetting')
                Start-Sleep -Seconds 2
                exit 0
            }
            '4' {
                Start-IsolatedGameSession -Label '《HoneySelect 2》设置器' -GameDir $hsDir -ExeName 'InitSetting.exe' -PluginSrc $hsPluginSrc -PluginDst $hsPluginDst -WatchProcessNames @('HoneySelect2', 'HoneySelect2VR', 'InitSetting')
                Start-Sleep -Seconds 2
                exit 0
            }
            '5' {
                $st2 = Ensure-BridgeDaemon -ForceReplace
                Show-BridgeStatusLine $st2
                Read-Host "按 Enter 返回菜单" | Out-Null
            }
            '6' {
                & $manageScript -Action rollback
                Read-Host "按 Enter 返回菜单" | Out-Null
            }
            '0' { exit 0 }
        }
    }
}

if ($Target -eq 'AI') {
    Start-IsolatedGameSession -Label '《AI少女》' -GameDir $aiDir -ExeName 'AI-Syoujyo.exe' -PluginSrc $aiPluginSrc -PluginDst $aiPluginDst -WatchProcessNames @('AI-Syoujyo', 'InitSetting')
} elseif ($Target -eq 'AI_Settings') {
    Start-IsolatedGameSession -Label '《AI少女》设置器' -GameDir $aiDir -ExeName 'InitSetting.exe' -PluginSrc $aiPluginSrc -PluginDst $aiPluginDst -WatchProcessNames @('AI-Syoujyo', 'InitSetting')
} elseif ($Target -eq 'HS2') {
    Start-IsolatedGameSession -Label '《HoneySelect 2》' -GameDir $hsDir -ExeName 'HoneySelect2.exe' -PluginSrc $hsPluginSrc -PluginDst $hsPluginDst -WatchProcessNames @('HoneySelect2', 'HoneySelect2VR', 'InitSetting')
} elseif ($Target -eq 'HS2_Settings') {
    Start-IsolatedGameSession -Label '《HoneySelect 2》设置器' -GameDir $hsDir -ExeName 'InitSetting.exe' -PluginSrc $hsPluginSrc -PluginDst $hsPluginDst -WatchProcessNames @('HoneySelect2', 'HoneySelect2VR', 'InitSetting')
}
