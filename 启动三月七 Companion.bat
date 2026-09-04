@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\start_companion.ps1" -CharacterId march7 -RestartExisting
if errorlevel 1 (
  echo.
  echo March 7th Companion startup failed. Read the message above, then press any key to close.
  pause >nul
)
endlocal
