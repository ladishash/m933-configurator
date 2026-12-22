@echo off
rem Removes M933. Your settings, battery log and backups stay in %%APPDATA%%\M933.
cd /d "%SystemRoot%" & powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install-m933.ps1" -Remove & exit /b
