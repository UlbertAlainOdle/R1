@echo off
setlocal
chcp 65001 >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0safety\manage_deployment.ps1" -Action deploy
if errorlevel 1 (
  echo [FAILED] Deploy did not complete. Close the games first and retry.
  pause
  exit /b 1
)
echo [OK] DearLink plugins deployed and baseline SHA-256 verified.
pause
