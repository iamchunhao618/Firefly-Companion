@echo off
chcp 65001 >nul
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\start_minecraft_companion.ps1"
if errorlevel 1 (
  echo Minecraft AI 队友后台模式启动失败，请查看上方提示。
  pause
)
