# Hydra Cloud — Free Google Drive Cloud Saves for Hydra Launcher

A lightweight (~295 KB installer!), Hydra-styled Windows desktop app that automatically backs up and syncs your Hydra Launcher game saves **and** local achievements directly to your own **Google Drive (`My Drive / HydraCloudSaves`)** for free.

## Quick Install (Zero Setup — ~295 KB!)
1. Download and run **`Hydra-Cloud-Setup-2.0.0.exe`** from **[Releases](https://github.com/SirEthic/hydra-cloud-sync/releases)**.
   - Built natively on Windows **.NET Framework 4.8 + Edge WebView2** (both pre-installed on Windows 10 & 11 — no Node.js or extra runtimes needed!).
   - Automatically fetches `ludusavi.exe` and `rclone.exe` once on first launch into `%APPDATA%\HydraCloud\bin\`.
2. Click **Sign in** at the top-left to connect your **Google Drive** account.
3. Go to **Settings** → toggle on **Start silently with Windows**.
4. Play games in **Hydra Launcher** like normal—whenever you close a game, Hydra Cloud automatically zips your saves + achievements and uploads them to your Google Drive!

## Switching Between PCs
- **Before playing on another PC:** Open **Hydra Cloud** → click **Pull from Drive** → click the game → **Restore Latest**.
- **After closing a game:** Your updated progress automatically syncs back to Google Drive (`My Drive / HydraCloudSaves`).

## Features
- **Ultra-Lightweight Native Shell:** ~295 KB installer (down from 110 MB Electron!), instant startup, native Windows 11 rounded corners, Aero Snap, and system tray icon.
- **Hydra Launcher Look & Feel:** Frameless dark window, top-left Google Sign-In & Account card (real Google avatar, name, Drive storage meter, Switch Account & Sign Out), official square Steam icons, widescreen cover art, and full-bleed Hero Game Pages.
- **Smart Auto-Detection:** Native WMI process watcher reads `steam_appid.txt` / emulator `.ini` files and verifies save presence on disk so games launched from Hydra are matched accurately.
- **Saves + Local Achievements:** Covers 53,000+ PCGamingWiki games plus dedicated buckets for Goldberg UplayEmu, Goldberg SteamEmu / GSE, RUNE & CODEX, OnlineFix, and EMPRESS.
- **Version History & Speed Boost:** Keeps up to 3 (configurable up to 10) compressed ZIP snapshots per game, with optional personal Google OAuth Client ID + 1-click **Save & Reconnect** in Settings.

## Building From Source (Windows)
```powershell
powershell -ExecutionPolicy Bypass -File .\native\build.ps1
```
