@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0Build.ps1" -Launch
if not errorlevel 1 exit /b 0
echo.
echo ShotBrowser could not start. See the error above.
pause
exit /b 1
