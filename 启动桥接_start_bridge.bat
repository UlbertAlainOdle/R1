@echo off
setlocal
chcp 65001 >nul
set PYTHONUTF8=1
set PYTHONIOENCODING=utf-8
title DearLink Local Bridge (127.0.0.1:18765)
pushd "%~dp0bridge"
python local_bridge.py
popd
pause
