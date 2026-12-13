@echo off
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\start_minecraft_companion.ps1" -ShowPet
if errorlevel 1 (
  echo.
  echo Minecraft AI teammate failed to start. Read the message above, then press any key to close.
  pause >nul
)
endlocal
