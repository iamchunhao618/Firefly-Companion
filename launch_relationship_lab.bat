@echo off
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo [Firefly Companion Lab] .NET SDK was not found.
  pause
  exit /b 1
)

dotnet build ".\tools\RelationshipLab\RelationshipLab.csproj" -c Release --nologo
if errorlevel 1 (
  echo [Firefly Companion Lab] Build failed.
  pause
  exit /b 1
)

start "Firefly Companion Lab" ".\tools\RelationshipLab\bin\Release\net10.0-windows\Firefly.RelationshipLab.exe"
endlocal
