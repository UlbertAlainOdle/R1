@echo off
setlocal
chcp 65001 >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0safety\launch_game.ps1" -Target Menu
if errorlevel 1 pause
