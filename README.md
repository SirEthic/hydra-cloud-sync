# Hydra Cloud — Free Google Drive Cloud Saves for Hydra Launcher

A standalone, Hydra-styled Windows desktop app that automatically backs up and syncs your Hydra Launcher game saves **and** local achievements directly to your own **Google Drive (`My Drive / HydraCloudSaves`)** for free.

## Quick Install (Recommended — Zero Setup!)
1. Download **`Hydra-Cloud-Setup-1.0.0.exe`** from the **[Releases](https://github.com/SirEthic/hydra-cloud-sync/releases)** page and run the installer.
   - Completely self-contained (`ludusavi.exe` and `rclone.exe` are bundled inside—no Node.js, winget, or extra tools needed!).
2. Open **Hydra Cloud** and click **Sign in** at the top-left to connect your **Google Drive** account.
3. Open **Settings** → toggle on **Start silently with Windows**.
4. Launch games from **Hydra Launcher** like normal—whenever you exit a game, Hydra Cloud automatically zips your saves + achievements and uploads them to your Google Drive!

## Switching Between PCs
- **Before playing on another PC:** Open **Hydra Cloud** → click **Pull from Drive** → click the game → **Restore Latest**.
- **After closing a game:** Your updated progress automatically syncs back to Google Drive (`My Drive / HydraCloudSaves`).

## Features
- **Hydra Launcher Design:** Frameless dark window, custom titlebar, native system tray icon, top-left Google Account profile card (with avatar, Drive storage meter, Switch Account & Sign Out), official square Steam icons, widescreen cover art, and full-bleed Hero Game Pages.
- **Smart Auto-Detection:** Reads `steam_appid.txt` / emulator `.ini` files and verifies save presence on disk so games launched from Hydra are matched accurately.
- **Saves + Local Achievements:** Supports 53,000+ PCGamingWiki games plus dedicated buckets for Goldberg UplayEmu, Goldberg SteamEmu / GSE, RUNE & CODEX, OnlineFix, and EMPRESS.
- **Version History:** Keeps up to 3 (configurable up to 10) compressed ZIP snapshots per game with one-click restore.
- **Optional Google Drive Speed Boost:** Paste your own free Google Cloud OAuth Client ID & Secret in **Settings** and click **Save & Reconnect** for faster uploads without shared rate limits.

## Building From Source
```powershell
npm install
# Copy ludusavi.exe and rclone.exe into ./vendor/
npm run build:win
```
