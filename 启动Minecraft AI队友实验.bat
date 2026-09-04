@echo off
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\start_minecraft_agent_bridge.ps1"
if errorlevel 1 (
  echo.
  echo Minecraft AI teammate experiment failed to start. Read the message above, then press any key to close.
  pause >nul
)
endlocal
