@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
set "AUTO="
set "GAMEDIR="
if /I "%~1"=="--auto" (
    set "AUTO=-Auto"
) else if not "%~1"=="" (
    set "GAMEDIR=%~1"
)
if defined GAMEDIR (
    powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Manage-Mod.ps1" -Action Uninstall -GameDir "%GAMEDIR%" %AUTO%
) else (
    powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Manage-Mod.ps1" -Action Uninstall %AUTO%
)
set "RESULT=%ERRORLEVEL%"
if not "%RESULT%"=="0" echo 操作未完成，请查看上方提示或按安装说明手动操作。
if not defined AUTO pause
exit /b %RESULT%
