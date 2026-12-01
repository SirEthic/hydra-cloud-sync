# Hydra Cloud Sync - One-Click Setup for a New Windows PC / Laptop
# Installs Ludusavi, Rclone, Node/Electron, connects Google Drive, configures emulator buckets,
# creates the Start Menu shortcut, and launches Hydra Cloud.

$ErrorActionPreference = 'Stop'
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path

function Write-Step($msg) {
    Write-Host ""
    Write-Host "==> $msg" -ForegroundColor Cyan
}

function Find-Exe($exeName, $wingetPrefix) {
    $pkgRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages'
    if (Test-Path $pkgRoot) {
        $dirs = Get-ChildItem -Path $pkgRoot -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like "$wingetPrefix*" }
        foreach ($d in $dirs) {
            $found = Get-ChildItem -Path $d.FullName -Filter $exeName -Recurse -Depth 2 -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($found) { return $found.FullName }
        }
    }
    $cmd = Get-Command $exeName -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

Write-Host "==============================================" -ForegroundColor White
Write-Host "   Hydra Cloud - New PC Automatic Setup" -ForegroundColor White
Write-Host "==============================================" -ForegroundColor White

# 1. Check / Install Node.js
Write-Step "Checking Node.js..."
$nodeExe = (Get-Command node.exe -ErrorAction SilentlyContinue).Source
if (-not $nodeExe -and (Test-Path "C:\Program Files\nodejs\node.exe")) {
    $nodeExe = "C:\Program Files\nodejs\node.exe"
    $env:PATH = "C:\Program Files\nodejs;$env:PATH"
}
if (-not $nodeExe) {
    Write-Host "Node.js not found. Installing Node.js LTS via winget..." -ForegroundColor Yellow
    winget install --id OpenJS.NodeJS.LTS --exact --accept-source-agreements --accept-package-agreements
    $env:PATH = "C:\Program Files\nodejs;$env:PATH"
    $nodeExe = "C:\Program Files\nodejs\node.exe"
}
Write-Host "Node.js ready: $nodeExe" -ForegroundColor Green

# 2. Check / Install Ludusavi & Rclone
Write-Step "Checking Ludusavi and Rclone..."
$ludusaviExe = Find-Exe 'ludusavi.exe' 'mtkennerly.ludusavi'
if (-not $ludusaviExe) {
    Write-Host "Installing Ludusavi via winget..." -ForegroundColor Yellow
    winget install --id mtkennerly.ludusavi --exact --accept-source-agreements --accept-package-agreements
    $ludusaviExe = Find-Exe 'ludusavi.exe' 'mtkennerly.ludusavi'
}
if (-not $ludusaviExe) { throw "Could not locate ludusavi.exe after installation." }
Write-Host "Ludusavi ready: $ludusaviExe" -ForegroundColor Green

$rcloneExe = Find-Exe 'rclone.exe' 'Rclone.Rclone'
if (-not $rcloneExe) {
    Write-Host "Installing Rclone via winget..." -ForegroundColor Yellow
    winget install --id Rclone.Rclone --exact --accept-source-agreements --accept-package-agreements
    $rcloneExe = Find-Exe 'rclone.exe' 'Rclone.Rclone'
}
if (-not $rcloneExe) { throw "Could not locate rclone.exe after installation." }
Write-Host "Rclone ready: $rcloneExe" -ForegroundColor Green

$rcloneDir = Split-Path -Parent $rcloneExe
$env:PATH = "$rcloneDir;$env:PATH"

# 3. Link Google Drive if not already configured in Ludusavi
Write-Step "Checking Google Drive connection..."
$ludConfigPath = Join-Path $env:APPDATA 'ludusavi\config.yaml'
$remoteId = $null
if (Test-Path $ludConfigPath) {
    $rawCfg = Get-Content -Path $ludConfigPath -Raw
    if ($rawCfg -match 'GoogleDrive:\s*\r?\n\s+id:\s*(\S+)') {
        $remoteId = $Matches[1].Trim()
    }
}

if (-not $remoteId) {
    Write-Host "Opening your browser to sign in to Google Drive..." -ForegroundColor Yellow
    & $ludusaviExe cloud set google-drive
    if (Test-Path $ludConfigPath) {
        $rawCfg = Get-Content -Path $ludConfigPath -Raw
        if ($rawCfg -match 'GoogleDrive:\s*\r?\n\s+id:\s*(\S+)') {
            $remoteId = $Matches[1].Trim()
        }
    }
}
if (-not $remoteId) { throw "Google Drive authorization did not complete. Re-run Setup-New-PC.bat to try again." }
Write-Host "Google Drive connected (remote: $remoteId)" -ForegroundColor Green

# 4. Write clean portable Ludusavi config.yaml (UTF-8 without BOM)
Write-Step "Configuring Ludusavi (HydraCloudSaves, 3 ZIP snapshots, emulator save buckets)..."
$backupDirSlash = (Join-Path $env:USERPROFILE 'ludusavi-backup') -replace '\\', '/'
$rcloneSlash = $rcloneExe -replace '\\', '/'

$yaml = @"
---
runtime:
  threads: ~
  networkSecurity: safe
release:
  check: true
manifest:
  enable: true
language: en-US
theme: dark
roots: []
redirects: []
backup:
  path: "$backupDirSlash"
  ignoredGames: []
  filter:
    excludeStoreScreenshots: false
    cloud:
      exclude: false
      epic: false
      gog: false
      origin: false
      steam: false
      uplay: false
    ignoredPaths: []
    ignoredRegistry: []
  toggledPaths: {}
  toggledRegistry: {}
  sort:
    key: status
    reversed: false
  retention:
    full: 3
    differential: 0
  format:
    chosen: zip
    zip:
      compression: deflate
    compression:
      deflate:
        level: 6
      bzip2:
        level: 6
      zstd:
        level: 10
  onlyConstructive: false
restore:
  path: "$backupDirSlash"
  ignoredGames: []
  toggledPaths: {}
  toggledRegistry: {}
  sort:
    key: status
    reversed: false
  reverseRedirects: false
scan:
  showDeselectedGames: true
  showUnchangedGames: true
  showUnscannedGames: true
cloud:
  remote:
    GoogleDrive:
      id: $remoteId
  path: HydraCloudSaves
  synchronize: true
apps:
  rclone:
    path: "$rcloneSlash"
    arguments: "--fast-list --ignore-checksum"
customGames:
  - name: "Hydra - Goldberg UplayEmu Saves"
    files:
      - "<winAppData>/Goldberg UplayEmu Saves"
    registry: []
  - name: "Hydra - Goldberg SteamEmu Saves"
    files:
      - "<winAppData>/Goldberg SteamEmu Saves"
      - "<winAppData>/GSE Saves"
    registry: []
  - name: "Hydra - RUNE & CODEX Saves"
    files:
      - "<winPublic>/Documents/Steam/RUNE"
      - "<winPublic>/Documents/Steam/CODEX"
      - "<winAppData>/Steam/CODEX"
    registry: []
  - name: "Hydra - OnlineFix Saves"
    files:
      - "<winPublic>/Documents/OnlineFix"
    registry: []
  - name: "Hydra - EMPRESS & Other Emu Saves"
    files:
      - "<winPublic>/Documents/EMPRESS"
      - "<winAppData>/EMPRESS"
      - "<winProgramData>/RLD!"
      - "<winPublic>/Documents/uPlay"
      - "<winAppData>/uplay_emu"
    registry: []
"@

New-Item -ItemType Directory -Path (Split-Path -Parent $ludConfigPath) -Force | Out-Null
[System.IO.File]::WriteAllText($ludConfigPath, $yaml, [System.Text.UTF8Encoding]::new($false))

Write-Step "Updating Ludusavi game save database..."
& $ludusaviExe manifest update

# 5. Install Electron app runtime
Write-Step "Installing Hydra Cloud desktop app dependencies..."
Set-Location $ScriptDir
npm.cmd install

$electronExe = Join-Path $ScriptDir 'node_modules\electron\dist\electron.exe'
if (-not (Test-Path $electronExe)) {
    Write-Host "Downloading Electron runtime binary..." -ForegroundColor Yellow
    Remove-Item Env:ELECTRON_SKIP_BINARY_DOWNLOAD -ErrorAction SilentlyContinue
    Push-Location (Join-Path $ScriptDir 'node_modules\electron')
    try { & $nodeExe install.js } catch {}
    Pop-Location

    # Fallback for Node v26 extract-zip quirk: extract cached zip with native tar.exe
    if (-not (Test-Path $electronExe)) {
        $elPkg = Get-Content (Join-Path $ScriptDir 'node_modules\electron\package.json') -Raw | ConvertFrom-Json
        $zip = Get-ChildItem (Join-Path $env:LOCALAPPDATA 'electron\Cache') -Filter "electron-v$($elPkg.version)-win32-x64.zip" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($zip) {
            $distDir = Join-Path $ScriptDir 'node_modules\electron\dist'
            New-Item -ItemType Directory -Path $distDir -Force | Out-Null
            tar.exe -xf $zip.FullName -C $distDir
            [System.IO.File]::WriteAllText((Join-Path $ScriptDir 'node_modules\electron\path.txt'), 'electron.exe', [System.Text.UTF8Encoding]::new($false))
        }
    }
}
if (-not (Test-Path $electronExe)) { throw "Electron binary failed to install. Try running 'node node_modules/electron/install.js' manually." }
Write-Host "Electron runtime ready!" -ForegroundColor Green

# 6. Create Start Menu shortcut
Write-Step "Creating Start Menu shortcut ('Hydra Cloud')..."
$ws = New-Object -ComObject WScript.Shell
$startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Hydra Cloud.lnk'
$sc = $ws.CreateShortcut($startMenu)
$sc.TargetPath = $electronExe
$sc.Arguments = "`"$ScriptDir`""
$sc.WorkingDirectory = $ScriptDir
$icoPath = Join-Path $ScriptDir 'assets\icon.ico'
if (Test-Path $icoPath) { $sc.IconLocation = $icoPath }
$sc.Description = 'Hydra Cloud - Google Drive Saves'
$sc.Save()

# 7. Pull existing cloud saves from Google Drive
Write-Step "Pulling your existing cloud saves from Google Drive (HydraCloudSaves)..."
try {
    & $ludusaviExe --no-manifest-update cloud download --force
    Write-Host "Cloud saves downloaded! You can now restore any game inside Hydra Cloud." -ForegroundColor Green
} catch {
    Write-Host "Note: Could not pull cloud saves yet (you can click 'Pull from Drive' inside the app)." -ForegroundColor Yellow
}

Write-Host ""
Write-Host "==============================================" -ForegroundColor Green
Write-Host "   Setup Complete! Launching Hydra Cloud..." -ForegroundColor Green
Write-Host "==============================================" -ForegroundColor Green
Write-Host "Tip: In Settings, paste your Google OAuth Client ID & Secret if you use one,"
Write-Host "and toggle on 'Start silently with Windows'."

Start-Process -FilePath $electronExe -ArgumentList "`"$ScriptDir`"" -WorkingDirectory $ScriptDir
