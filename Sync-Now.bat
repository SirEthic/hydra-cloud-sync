@echo off
title Hydra Cloud Sync - Manual Backup to Google Drive
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0HydraCloudSync.ps1" -SyncNow
echo.
if %errorlevel%==0 (
    echo [OK] All tracked game saves synced to Google Drive!
) else (
    echo [!] Sync encountered an error. Check sync.log for details.
)
pause
