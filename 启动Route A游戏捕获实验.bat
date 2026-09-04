@echo off
setlocal
cd /d "%~dp0"
dotnet run --project "tools\GameCaptureProbe\GameCaptureProbe.csproj" -c Debug -p:Platform=x64
if errorlevel 1 (
  echo.
  echo Route A capture probe failed to start. Read the message above, then press any key to close.
  pause >nul
)
endlocal
