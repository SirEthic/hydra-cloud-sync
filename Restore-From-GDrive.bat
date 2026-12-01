@echo off
title Hydra Cloud Sync - Restore from Google Drive
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0HydraCloudSync.ps1" -Restore
if %errorlevel% neq 0 (
    echo.
    echo [!] Download encountered an error. Check sync.log for details.
    pause
)
