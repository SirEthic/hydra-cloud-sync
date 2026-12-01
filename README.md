# Hydra Cloud — Free Google Drive Cloud Saves for Hydra Launcher

A standalone, Hydra-styled dark desktop app (Electron) that automatically backs up and syncs your Hydra Launcher game saves **and** local achievements directly to **Google Drive (`My Drive / HydraCloudSaves`)** for free, powered by **Ludusavi** + **Rclone**.

## Setting Up on Another PC / Laptop (1-Click)
1. Clone this repository (or download & unzip it):
   ```powershell
   git clone https://github.com/SirEthic/hydra-cloud-sync.git
   ```
2. Double-click **`Setup-New-PC.bat`**.
   - Automatically installs Node.js, Ludusavi, and Rclone (via `winget`) if needed.
   - Signs into your Google Drive account and configures `HydraCloudSaves` + all 5 emulator save buckets.
   - Installs Electron, creates the **Start Menu → `Hydra Cloud`** shortcut, pulls your existing cloud saves from Google Drive, and launches the app!
3. *(Optional)* In **Settings → Google Drive Speed Boost**, paste your personal Google OAuth Client ID & Secret, then run `rclone config reconnect <remote-id>:` for 10x faster uploads.

## Switching Between PCs
- **Before playing on another PC:** Open **Hydra Cloud** → click **Pull from Drive** → open the game → click **Restore Latest**.
- **After closing a game:** Hydra Cloud detects the game exit automatically, creates a versioned ZIP snapshot, and uploads your updated saves + achievements straight to Google Drive.

## Features
- **Hydra Launcher Look & Feel:** Frameless dark desktop window, custom titlebar, native system tray icon, official square Steam icons, widescreen cover art, and full-bleed Hero Game Pages.
- **Smart Auto-Detection:** Reads `steam_appid.txt` / emulator `.ini` files and verifies save presence on disk so games launched from Hydra are matched accurately.
- **Saves + Local Achievements:** Covers 53,000+ PCGamingWiki games plus dedicated buckets for Goldberg UplayEmu, Goldberg SteamEmu / GSE, RUNE & CODEX, OnlineFix, and EMPRESS.
- **Version History:** Keeps up to 3 (configurable up to 10) compressed ZIP snapshots per game with one-click restore.
