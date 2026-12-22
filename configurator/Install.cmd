@echo off
rem Installs or updates M933. Windows asks for administrator approval once.
if not exist "%~dp0M933.exe" goto extract
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install-m933.ps1"
if errorlevel 1 pause
exit /b
:extract
echo Extract the whole zip to a folder first, then run Install.cmd from there.
pause
