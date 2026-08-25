@echo off
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo [Relationship and Memory Lab] .NET SDK was not found.
  pause
  exit /b 1
)

dotnet build ".\tools\RelationshipLab\RelationshipLab.csproj" -c Release --nologo
if errorlevel 1 (
  echo [Relationship and Memory Lab] Build failed.
  pause
  exit /b 1
)

start "Firefly Relationship and Memory Lab" ".\tools\RelationshipLab\bin\Release\net10.0-windows\Firefly.RelationshipLab.exe"
endlocal
