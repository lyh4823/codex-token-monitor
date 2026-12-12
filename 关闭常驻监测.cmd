@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0windows\Autostart.ps1" -Mode Disable
set "monitor_result=%errorlevel%"
if not "%monitor_result%"=="0" pause
exit /b %monitor_result%
