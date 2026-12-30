@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0update-phone-ui.ps1" %*
if errorlevel 1 pause
