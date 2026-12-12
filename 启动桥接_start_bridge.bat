@echo off
setlocal
chcp 65001 >nul
if /I "%~1"=="--foreground" (
    set PYTHONUTF8=1
    set PYTHONIOENCODING=utf-8
    title DearLink Local Bridge v5.0 (127.0.0.1:18765)
    pushd "%~dp0bridge"
    python local_bridge.py --replace
    popd
    pause
    exit /b 0
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0safety\launch_game.ps1" -Target BridgeOnly
timeout /t 3 >nul
