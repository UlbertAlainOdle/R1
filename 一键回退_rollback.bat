@echo off
setlocal
chcp 65001 >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0safety\manage_deployment.ps1" -Action rollback
if errorlevel 1 (
  echo [FAILED] Rollback did not complete. Close the games first and retry.
  pause
  exit /b 1
)
echo [OK] DearLink plugins removed and 100%% baseline SHA-256 parity verified.
pause
