'use strict';

const http = require('http');
const https = require('https');
const fs = require('fs');
const path = require('path');
const os = require('os');
const { spawn, execFile } = require('child_process');

const ROOT_DIR = __dirname;
const UI_DIR = path.join(ROOT_DIR, 'ui');
const APPDATA = process.env.APPDATA || path.join(os.homedir(), 'AppData', 'Roaming');
const LOCALAPPDATA = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local');

// Writable user-data folder (works cleanly even when installed in read-only Program Files / app.asar)
const DATA_DIR = path.join(APPDATA, 'HydraCloud');
const BIN_DIR = path.join(DATA_DIR, 'bin');
try { fs.mkdirSync(BIN_DIR, { recursive: true }); } catch {}

const CONFIG_PATH = path.join(DATA_DIR, 'config.json');
const ICON_CACHE_PATH = path.join(DATA_DIR, 'icon-cache.json');
const LOG_PATH = path.join(DATA_DIR, 'sync.log');

const LUDUSAVI_DIR = path.join(APPDATA, 'ludusavi');
const LUDUSAVI_CONFIG_PATH = path.join(LUDUSAVI_DIR, 'config.yaml');
const LUDUSAVI_MANIFEST_PATH = path.join(LUDUSAVI_DIR, 'manifest.yaml');
const RCLONE_CONFIG_PATH = path.join(APPDATA, 'rclone', 'rclone.conf');
const STARTUP_LNK = path.join(APPDATA, 'Microsoft', 'Windows', 'Start Menu', 'Programs', 'Startup', 'HydraCloudSync.lnk');

const DEFAULT_CONFIG = {
  port: 47821,
  ludusaviPath: 'auto',
  rclonePath: 'auto',
  backupPath: 'auto',
  cloudFolder: 'HydraCloudSaves',
  autoSyncOnExit: true,
  pollIntervalMs: 4000,
  postExitDelaySeconds: 3,
  emulatorSaveBuckets: [
    'Hydra - Goldberg UplayEmu Saves',
    'Hydra - Goldberg SteamEmu Saves',
    'Hydra - RUNE & CODEX Saves',
    'Hydra - OnlineFix Saves',
    'Hydra - EMPRESS & Other Emu Saves'
  ],
  trackedGames: [],
  hiddenGames: [],
  ignoredProcessNames: [
    'hydra.exe', 'conhost.exe', 'cmd.exe', 'powershell.exe', 'pwsh.exe',
    'wscript.exe', 'cscript.exe', 'crashpad_handler.exe', 'aria2c.exe',
    'ludusavi.exe', 'rclone.exe', 'python.exe', 'pythonw.exe', 'node.exe',
    'msedge.exe', 'explorer.exe', 'werfault.exe', 'setup.exe', 'unins000.exe',
    'dxsetup.exe', 'vcredist_x64.exe', 'vcredist_x86.exe', 'vc_redist.x64.exe',
    'vc_redist.x86.exe', 'unitycrashhandler64.exe', 'unitycrashhandler32.exe',
    'crashreportclient.exe', 'ue4prereqsetup_x64.exe', 'easyanticheat_eos.exe',
    'battleye.exe', 'hydra cloud.exe', 'electron.exe'
  ]
};

const EMULATOR_LABELS = {
  'Hydra - Goldberg UplayEmu Saves': {
    short: 'Goldberg UplayEmu',
    sub: 'Ubisoft / Uplay emulator save folder',
    iconUrl: '/logos/emu-uplay.svg',
    coverUrl: '/logos/banner-uplay.svg',
    heroUrl: '/logos/banner-uplay.svg'
  },
  'Hydra - Goldberg SteamEmu Saves': {
    short: 'Goldberg SteamEmu',
    sub: 'Goldberg & GSE Steam emulator save folder',
    iconUrl: '/logos/emu-goldberg.svg',
    coverUrl: '/logos/banner-goldberg.svg',
    heroUrl: '/logos/banner-goldberg.svg'
  },
  'Hydra - RUNE & CODEX Saves': {
    short: 'RUNE & CODEX',
    sub: 'RUNE and CODEX Steam emulator save folders',
    iconUrl: '/logos/emu-rune.svg',
    coverUrl: '/logos/banner-rune.svg',
    heroUrl: '/logos/banner-rune.svg'
  },
  'Hydra - OnlineFix Saves': {
    short: 'OnlineFix',
    sub: 'OnlineFix multiplayer & co-op save folders',
    iconUrl: '/logos/emu-onlinefix.svg',
    coverUrl: '/logos/banner-onlinefix.svg',
    heroUrl: '/logos/banner-onlinefix.svg'
  },
  'Hydra - EMPRESS & Other Emu Saves': {
    short: 'EMPRESS & Other Emus',
    sub: 'EMPRESS, RLD!, and uPlay emulator save folders',
    iconUrl: '/logos/emu-empress.svg',
    coverUrl: '/logos/banner-empress.svg',
    heroUrl: '/logos/banner-empress.svg'
  }
};

let hooks = {
  isPackaged: false,
  resourcesPath: null,
  getStartupEnabled: null,
  setStartupEnabled: null,
  onStateChange: null,
  onToast: null,
  onOpenUi: null,
  onShutdown: null
};

let config = null;
let PORT = 47821;
let iconCache = {};
const pendingIconFetches = new Set();

const state = {
  status: 'idle', // idle | playing | syncing | error
  statusText: 'Watching Hydra Launcher',
  hydraRunning: false,
  activeGame: null,
  syncProgress: { active: false, label: '', target: null, startedAt: null },
  lastSyncAt: null,
  logs: [],
  manifestCount: 0,
  auth: {
    signedIn: false,
    signingIn: false,
    remoteId: null,
    user: null,
    quota: null
  }
};

let manifestTitles = [];
const manifestSteamIds = new Map();
const steamIdToTitle = new Map();
const sseClients = new Set();

const activePids = new Map();
let sessionCandidates = [];
let sessionExePaths = [];
let exitSyncTimer = null;
let pollInFlight = false;

function findBinary(configuredPath, exeName, wingetPrefix) {
  // 1. Auto-downloaded companion binaries in %APPDATA%\HydraCloud\bin\
  const appBin = path.join(BIN_DIR, exeName);
  if (fs.existsSync(appBin)) return appBin;

  // 2. Bundled inside packaged Electron installer (resources/bin/) if present
  if (hooks.resourcesPath) {
    const bundled = path.join(hooks.resourcesPath, 'bin', exeName);
    if (fs.existsSync(bundled)) return bundled;
  }
  // 3. Local vendor folder (dev/build workspace)
  const vendorBin = path.join(ROOT_DIR, 'vendor', exeName);
  if (fs.existsSync(vendorBin)) return vendorBin;

  // 4. Explicit configured path
  if (configuredPath && configuredPath !== 'auto' && fs.existsSync(configuredPath)) {
    return configuredPath;
  }

  // 5. WinGet Packages under current user's LOCALAPPDATA
  const wingetRoot = path.join(LOCALAPPDATA, 'Microsoft', 'WinGet', 'Packages');
  if (fs.existsSync(wingetRoot)) {
    try {
      const dirs = fs.readdirSync(wingetRoot, { withFileTypes: true })
        .filter((d) => d.isDirectory() && d.name.toLowerCase().startsWith(wingetPrefix.toLowerCase()));
      for (const d of dirs) {
        const base = path.join(wingetRoot, d.name);
        const direct = path.join(base, exeName);
        if (fs.existsSync(direct)) return direct;
        for (const sub of fs.readdirSync(base, { withFileTypes: true })) {
          if (!sub.isDirectory()) continue;
          const nested = path.join(base, sub.name, exeName);
          if (fs.existsSync(nested)) return nested;
        }
      }
    } catch {}
  }

  // 6. System PATH
  const pathDirs = (process.env.PATH || '').split(';').filter(Boolean);
  for (const pd of pathDirs) {
    const candidate = path.join(pd, exeName);
    if (fs.existsSync(candidate)) return candidate;
  }
  return null;
}

function downloadFileFollowingRedirects(url, destPath, redirectsLeft = 6) {
  return new Promise((resolve, reject) => {
    if (redirectsLeft < 0) return reject(new Error('Too many redirects'));
    const req = https.get(url, { headers: { 'User-Agent': 'HydraCloud/1.0' }, timeout: 60000 }, (res) => {
      if (res.statusCode >= 300 && res.statusCode < 400 && res.headers.location) {
        res.resume();
        return downloadFileFollowingRedirects(res.headers.location, destPath, redirectsLeft - 1).then(resolve, reject);
      }
      if (res.statusCode !== 200) {
        res.resume();
        return reject(new Error(`HTTP ${res.statusCode} downloading ${url}`));
      }
      const out = fs.createWriteStream(destPath);
      res.pipe(out);
      out.on('finish', () => out.close(() => resolve(destPath)));
      out.on('error', reject);
    });
    req.on('error', reject);
    req.on('timeout', () => { req.destroy(); reject(new Error('Download timed out')); });
  });
}

async function ensureRequiredBinaries() {
  let changed = false;

  if (!config.ludusaviPath || !fs.existsSync(config.ludusaviPath)) {
    state.status = 'syncing';
    state.statusText = 'First-time setup: downloading Ludusavi save engine...';
    broadcastState();
    addLog('Downloading Ludusavi v0.31.0 (first-time setup)...');
    const zipPath = path.join(BIN_DIR, 'ludusavi.zip');
    try {
      await downloadFileFollowingRedirects('https://github.com/mtkennerly/ludusavi/releases/download/v0.31.0/ludusavi-v0.31.0-win64.zip', zipPath);
      await runCommand('tar.exe', ['-xf', zipPath, '-C', BIN_DIR], 60000);
      try { fs.unlinkSync(zipPath); } catch {}
      const exe = path.join(BIN_DIR, 'ludusavi.exe');
      if (fs.existsSync(exe)) {
        config.ludusaviPath = exe;
        changed = true;
        addLog('Ludusavi installed cleanly.', 'SUCCESS');
      }
    } catch (err) {
      addLog(`Failed to download Ludusavi: ${err.message}`, 'ERROR');
    }
  }

  if (!config.rclonePath || !fs.existsSync(config.rclonePath)) {
    state.status = 'syncing';
    state.statusText = 'First-time setup: downloading Rclone Google Drive engine...';
    broadcastState();
    addLog('Downloading Rclone v1.76.0 (first-time setup)...');
    const zipPath = path.join(BIN_DIR, 'rclone.zip');
    const tmpDir = path.join(BIN_DIR, 'rclone-tmp');
    try {
      fs.mkdirSync(tmpDir, { recursive: true });
      await downloadFileFollowingRedirects('https://github.com/rclone/rclone/releases/download/v1.76.0/rclone-v1.76.0-windows-amd64.zip', zipPath);
      await runCommand('tar.exe', ['-xf', zipPath, '-C', tmpDir], 60000);
      // Locate extracted rclone.exe
      let foundExe = null;
      for (const entry of fs.readdirSync(tmpDir, { withFileTypes: true })) {
        const cand = entry.isDirectory() ? path.join(tmpDir, entry.name, 'rclone.exe') : path.join(tmpDir, entry.name);
        if (cand.endsWith('rclone.exe') && fs.existsSync(cand)) { foundExe = cand; break; }
      }
      if (foundExe) {
        const dest = path.join(BIN_DIR, 'rclone.exe');
        fs.copyFileSync(foundExe, dest);
        config.rclonePath = dest;
        changed = true;
        addLog('Rclone installed cleanly.', 'SUCCESS');
      }
    } catch (err) {
      addLog(`Failed to download Rclone: ${err.message}`, 'ERROR');
    } finally {
      try { fs.unlinkSync(zipPath); } catch {}
      try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch {}
    }
  }

  if (changed) {
    ensureLudusaviConfigured(readActiveRemoteId());
    state.status = 'idle';
    state.statusText = state.auth.signedIn ? 'Watching Hydra Launcher' : 'Sign in with Google to enable cloud sync';
    broadcastState();
  }
  return !!(config.ludusaviPath && fs.existsSync(config.ludusaviPath) && config.rclonePath && fs.existsSync(config.rclonePath));
}

function resolveBackupPath(configuredPath) {
  if (configuredPath && configuredPath !== 'auto' && fs.existsSync(configuredPath)) {
    return configuredPath;
  }
  try {
    const yaml = fs.readFileSync(LUDUSAVI_CONFIG_PATH, 'utf8');
    const m = yaml.match(/backup:\s*\r?\n\s+path:\s*"?([^\r\n"]+)"?/);
    if (m && m[1]) return m[1].replace(/\//g, path.sep);
  } catch {}
  return path.join(os.homedir(), 'ludusavi-backup');
}

function initUserDataFiles() {
  if (!fs.existsSync(CONFIG_PATH)) {
    const devCfgPath = path.join(ROOT_DIR, 'config.json');
    if (!hooks.isPackaged && fs.existsSync(devCfgPath)) {
      try {
        fs.copyFileSync(devCfgPath, CONFIG_PATH);
      } catch {
        fs.writeFileSync(CONFIG_PATH, JSON.stringify(DEFAULT_CONFIG, null, 2) + '\n', 'utf8');
      }
    } else {
      fs.writeFileSync(CONFIG_PATH, JSON.stringify(DEFAULT_CONFIG, null, 2) + '\n', 'utf8');
    }
  }

  if (!fs.existsSync(ICON_CACHE_PATH)) {
    const seedIcons = path.join(ROOT_DIR, 'icon-cache.json');
    if (fs.existsSync(seedIcons)) {
      try { fs.copyFileSync(seedIcons, ICON_CACHE_PATH); } catch {}
    }
  }
  try {
    if (fs.existsSync(ICON_CACHE_PATH)) iconCache = JSON.parse(fs.readFileSync(ICON_CACHE_PATH, 'utf8'));
  } catch { iconCache = {}; }
}

function loadConfig() {
  let raw = {};
  try { raw = JSON.parse(fs.readFileSync(CONFIG_PATH, 'utf8')); } catch {}
  const cfg = { ...DEFAULT_CONFIG, ...raw };
  cfg.ludusaviPath = findBinary(cfg.ludusaviPath, 'ludusavi.exe', 'mtkennerly.ludusavi');
  cfg.rclonePath = findBinary(cfg.rclonePath, 'rclone.exe', 'Rclone.Rclone');
  cfg.backupPath = resolveBackupPath(cfg.backupPath);
  return cfg;
}

function saveConfig() {
  const toSave = { ...config };
  const autoLud = findBinary('auto', 'ludusavi.exe', 'mtkennerly.ludusavi');
  const autoRcl = findBinary('auto', 'rclone.exe', 'Rclone.Rclone');
  if (toSave.ludusaviPath === autoLud) toSave.ludusaviPath = 'auto';
  if (toSave.rclonePath === autoRcl) toSave.rclonePath = 'auto';
  if (toSave.backupPath === path.join(os.homedir(), 'ludusavi-backup')) toSave.backupPath = 'auto';
  fs.writeFileSync(CONFIG_PATH, JSON.stringify(toSave, null, 2) + '\n', 'utf8');
}

function addLog(message, level = 'INFO') {
  const ts = new Date().toISOString();
  const entry = { ts, level, message };
  state.logs.unshift(entry);
  if (state.logs.length > 100) state.logs.length = 100;
  const line = `[${ts.replace('T', ' ').slice(0, 19)}] [${level}] ${message}\n`;
  try { fs.appendFileSync(LOG_PATH, line, 'utf8'); } catch {}
  broadcast('log', entry);
}

function broadcast(event, data) {
  const payload = `event: ${event}\ndata: ${JSON.stringify(data)}\n\n`;
  for (const res of sseClients) {
    try { res.write(payload); } catch { sseClients.delete(res); }
  }
}

function broadcastState() {
  const full = buildFullState();
  broadcast('state', full);
  if (hooks.onStateChange) {
    try { hooks.onStateChange(full); } catch {}
  }
}

function sendToast(title, body, type = 'info') {
  const toast = { title, body, type, ts: Date.now() };
  broadcast('toast', toast);
  if (hooks.onToast) {
    try { hooks.onToast(toast); } catch {}
  }
}

function getEnvWithRclone() {
  const rcloneDir = path.dirname(config.rclonePath || '');
  const curPath = process.env.PATH || '';
  return {
    ...process.env,
    PATH: rcloneDir && !curPath.includes(rcloneDir) ? `${rcloneDir};${curPath}` : curPath
  };
}

function runCommand(exe, args, timeoutMs = 600000, stdinText = null) {
  return new Promise((resolve) => {
    const child = spawn(exe, args, {
      env: getEnvWithRclone(),
      windowsHide: true,
      stdio: [stdinText !== null ? 'pipe' : 'ignore', 'pipe', 'pipe']
    });
    let stdout = '';
    let stderr = '';
    const timer = setTimeout(() => {
      try { child.kill(); } catch {}
    }, timeoutMs);

    if (stdinText !== null && child.stdin) {
      try {
        child.stdin.write(stdinText);
        child.stdin.end();
      } catch {}
    }

    child.stdout.on('data', (d) => { stdout += d.toString('utf8'); });
    child.stderr.on('data', (d) => { stderr += d.toString('utf8'); });
    child.on('error', (err) => {
      clearTimeout(timer);
      resolve({ code: -1, stdout, stderr: err.message });
    });
    child.on('close', (code) => {
      clearTimeout(timer);
      resolve({ code: code ?? -1, stdout: stdout.trim(), stderr: stderr.trim() });
    });
  });
}

// --- Google Account & Ludusavi Configuration ---
function readActiveRemoteId() {
  try {
    const yaml = fs.readFileSync(LUDUSAVI_CONFIG_PATH, 'utf8');
    const m = yaml.match(/GoogleDrive:\s*\r?\n\s+id:\s*(\S+)/);
    return m ? m[1].trim() : null;
  } catch {
    return null;
  }
}

function readRcloneAccessToken(remoteId) {
  if (!remoteId || !fs.existsSync(RCLONE_CONFIG_PATH)) return null;
  try {
    const conf = fs.readFileSync(RCLONE_CONFIG_PATH, 'utf8');
    const escaped = remoteId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    const secRe = new RegExp(`\\[${escaped}\\]([\\s\\S]*?)(?=\\r?\\n\\[|$)`);
    const secMatch = conf.match(secRe);
    if (!secMatch) return null;
    const tokMatch = secMatch[1].match(/"access_token"\s*:\s*"([^"]+)"/);
    return tokMatch ? tokMatch[1] : null;
  } catch {
    return null;
  }
}

function fetchGoogleAbout(accessToken) {
  return new Promise((resolve) => {
    if (!accessToken) return resolve(null);
    const url = 'https://www.googleapis.com/drive/v3/about?fields=user(displayName,emailAddress,photoLink),storageQuota(limit,usage)';
    const req = https.get(url, {
      headers: { Authorization: `Bearer ${accessToken}` },
      timeout: 8000
    }, (res) => {
      let body = '';
      res.on('data', (c) => { body += c; });
      res.on('end', () => {
        if (res.statusCode !== 200) return resolve(null);
        try { resolve(JSON.parse(body)); } catch { resolve(null); }
      });
    });
    req.on('error', () => resolve(null));
    req.on('timeout', () => { req.destroy(); resolve(null); });
  });
}

function ensureLudusaviConfigured(remoteId) {
  fs.mkdirSync(LUDUSAVI_DIR, { recursive: true });
  const backupSlash = (config.backupPath || path.join(os.homedir(), 'ludusavi-backup')).replace(/\\/g, '/');
  const rcloneSlash = (config.rclonePath || '').replace(/\\/g, '/');
  const cloudFolder = config.cloudFolder || 'HydraCloudSaves';

  // Preserve existing retention & user customGames if config.yaml already exists
  let retentionFull = 3;
  let existingCustomGamesBlock = null;
  try {
    const existing = fs.readFileSync(LUDUSAVI_CONFIG_PATH, 'utf8');
    const mRet = existing.match(/retention:\s*\r?\n\s+full:\s*(\d+)/);
    if (mRet) retentionFull = parseInt(mRet[1], 10) || 3;
    const mCustom = existing.match(/^customGames:\r?\n([\s\S]*)$/m);
    if (mCustom && mCustom[1].includes('Hydra - Goldberg UplayEmu Saves')) {
      existingCustomGamesBlock = 'customGames:\n' + mCustom[1].trimEnd();
    }
  } catch {}

  const defaultCustomGames = [
    'customGames:',
    '  - name: "Hydra - Goldberg UplayEmu Saves"',
    '    files:',
    '      - "<winAppData>/Goldberg UplayEmu Saves"',
    '    registry: []',
    '  - name: "Hydra - Goldberg SteamEmu Saves"',
    '    files:',
    '      - "<winAppData>/Goldberg SteamEmu Saves"',
    '      - "<winAppData>/GSE Saves"',
    '    registry: []',
    '  - name: "Hydra - RUNE & CODEX Saves"',
    '    files:',
    '      - "<winPublic>/Documents/Steam/RUNE"',
    '      - "<winPublic>/Documents/Steam/CODEX"',
    '      - "<winAppData>/Steam/CODEX"',
    '    registry: []',
    '  - name: "Hydra - OnlineFix Saves"',
    '    files:',
    '      - "<winPublic>/Documents/OnlineFix"',
    '    registry: []',
    '  - name: "Hydra - EMPRESS & Other Emu Saves"',
    '    files:',
    '      - "<winPublic>/Documents/EMPRESS"',
    '      - "<winAppData>/EMPRESS"',
    '      - "<winProgramData>/RLD!"',
    '      - "<winPublic>/Documents/uPlay"',
    '      - "<winAppData>/uplay_emu"',
    '    registry: []'
  ].join('\n');

  const remoteBlock = remoteId
    ? `  remote:\n    GoogleDrive:\n      id: ${remoteId}`
    : '  remote: ~';

  const yaml = [
    '---',
    'runtime:',
    '  threads: ~',
    '  networkSecurity: safe',
    'release:',
    '  check: true',
    'manifest:',
    '  enable: true',
    'language: en-US',
    'theme: dark',
    'roots: []',
    'redirects: []',
    'backup:',
    `  path: "${backupSlash}"`,
    '  ignoredGames: []',
    '  filter:',
    '    excludeStoreScreenshots: false',
    '    cloud:',
    '      exclude: false',
    '      epic: false',
    '      gog: false',
    '      origin: false',
    '      steam: false',
    '      uplay: false',
    '    ignoredPaths: []',
    '    ignoredRegistry: []',
    '  toggledPaths: {}',
    '  toggledRegistry: {}',
    '  sort:',
    '    key: status',
    '    reversed: false',
    '  retention:',
    `    full: ${retentionFull}`,
    '    differential: 0',
    '  format:',
    '    chosen: zip',
    '    zip:',
    '      compression: deflate',
    '    compression:',
    '      deflate:',
    '        level: 6',
    '      bzip2:',
    '        level: 6',
    '      zstd:',
    '        level: 10',
    '  onlyConstructive: false',
    'restore:',
    `  path: "${backupSlash}"`,
    '  ignoredGames: []',
    '  toggledPaths: {}',
    '  toggledRegistry: {}',
    '  sort:',
    '    key: status',
    '    reversed: false',
    '  reverseRedirects: false',
    'scan:',
    '  showDeselectedGames: true',
    '  showUnchangedGames: true',
    '  showUnscannedGames: true',
    'cloud:',
    remoteBlock,
    `  path: ${cloudFolder}`,
    `  synchronize: ${remoteId ? 'true' : 'false'}`,
    'apps:',
    '  rclone:',
    `    path: "${rcloneSlash}"`,
    '    arguments: "--fast-list --ignore-checksum"',
    existingCustomGamesBlock || defaultCustomGames,
    ''
  ].join('\n');

  fs.writeFileSync(LUDUSAVI_CONFIG_PATH, yaml, 'utf8');
}

async function refreshGoogleAccountAsync() {
  const remoteId = readActiveRemoteId();
  if (!remoteId) {
    state.auth = { signedIn: false, signingIn: false, remoteId: null, user: null, quota: null };
    if (state.status === 'idle') state.statusText = 'Sign in with Google to enable cloud sync';
    broadcastState();
    return;
  }

  state.auth.signedIn = true;
  state.auth.remoteId = remoteId;
  if (state.status === 'idle' && state.statusText.startsWith('Sign in')) {
    state.statusText = 'Watching Hydra Launcher';
  }
  broadcastState();

  // Trigger rclone about to keep OAuth access_token fresh and read quota
  const aboutRes = await runCommand(config.rclonePath, ['about', `${remoteId}:`, '--json'], 20000);
  let fallbackQuota = null;
  if (aboutRes.code === 0 && aboutRes.stdout) {
    try {
      const q = JSON.parse(aboutRes.stdout);
      if (q && q.total) fallbackQuota = { usage: Number(q.used || 0), limit: Number(q.total || 0) };
    } catch {}
  }

  const token = readRcloneAccessToken(remoteId);
  const gAbout = await fetchGoogleAbout(token);
  if (gAbout && gAbout.user) {
    state.auth.user = {
      displayName: gAbout.user.displayName || 'Google Account',
      emailAddress: gAbout.user.emailAddress || '',
      photoLink: gAbout.user.photoLink || null
    };
  }
  if (gAbout && gAbout.storageQuota) {
    state.auth.quota = {
      usage: Number(gAbout.storageQuota.usage || 0),
      limit: Number(gAbout.storageQuota.limit || 0)
    };
  } else if (fallbackQuota) {
    state.auth.quota = fallbackQuota;
  }
  broadcastState();
}

async function performGoogleSignIn() {
  if (state.auth.signingIn) return { ok: false, error: 'Sign-in is already in progress.' };
  state.auth.signingIn = true;
  state.status = 'syncing';
  state.statusText = 'Preparing Google Sign-In...';
  broadcastState();

  const ready = await ensureRequiredBinaries();
  if (!ready) {
    state.auth.signingIn = false;
    state.status = 'error';
    state.statusText = 'Could not download Ludusavi/Rclone. Check internet connection.';
    broadcastState();
    return { ok: false, error: 'Required sync engines could not be downloaded.' };
  }

  state.statusText = 'Waiting for Google Sign-In in your browser...';
  broadcastState();

  addLog('Opening browser for Google Drive sign-in...');
  // Ensure apps.rclone.path is known before calling ludusavi cloud set
  if (!fs.existsSync(LUDUSAVI_CONFIG_PATH)) ensureLudusaviConfigured(null);

  const res = await runCommand(config.ludusaviPath, ['--no-manifest-update', 'cloud', 'set', 'google-drive'], 240000);
  state.auth.signingIn = false;

  if (res.code !== 0) {
    state.status = 'idle';
    state.statusText = state.auth.signedIn ? 'Watching Hydra Launcher' : 'Sign in with Google to enable cloud sync';
    const errMsg = (res.stderr || res.stdout || 'Google sign-in was cancelled or failed.').slice(0, 220);
    addLog(`Google sign-in did not complete: ${errMsg}`, 'ERROR');
    sendToast('Sign-In Cancelled', errMsg, 'error');
    broadcastState();
    return { ok: false, error: errMsg };
  }

  const remoteId = readActiveRemoteId();
  if (!remoteId) {
    state.status = 'error';
    state.statusText = 'Could not read Google Drive remote after sign-in';
    broadcastState();
    return { ok: false, error: 'Google Drive remote not found in config.' };
  }

  ensureLudusaviConfigured(remoteId);
  addLog(`Connected Google Drive (remote: ${remoteId}).`, 'SUCCESS');

  // Ensure PCGamingWiki save manifest is downloaded on fresh installs
  if (!fs.existsSync(LUDUSAVI_MANIFEST_PATH)) {
    state.statusText = 'Downloading game save database (53,000+ games)...';
    broadcastState();
    await runCommand(config.ludusaviPath, ['manifest', 'update'], 90000);
    loadManifestIndexAsync();
  }

  await refreshGoogleAccountAsync();

  // Pull any existing backups from this Google account's HydraCloudSaves folder (for multi-PC users)
  state.statusText = 'Checking Google Drive for existing cloud saves...';
  broadcastState();
  const pullRes = await runCommand(config.ludusaviPath, ['--no-manifest-update', 'cloud', 'download', '--force'], 180000);
  if (pullRes.code === 0) {
    addLog('Checked & synced existing saves from Google Drive.', 'SUCCESS');
  }

  state.status = 'idle';
  state.statusText = 'Watching Hydra Launcher';
  const name = (state.auth.user && state.auth.user.displayName) || 'Google Drive';
  sendToast('Signed In', `Connected to ${name}. Your Hydra saves will sync to My Drive / ${config.cloudFolder}.`, 'success');
  broadcastState();
  return { ok: true };
}

async function performGoogleSignOut() {
  const remoteId = readActiveRemoteId();
  await runCommand(config.ludusaviPath, ['--no-manifest-update', 'cloud', 'set', 'none'], 20000);
  if (remoteId) {
    await runCommand(config.rclonePath, ['config', 'delete', remoteId], 15000);
  }
  ensureLudusaviConfigured(null);
  state.auth = { signedIn: false, signingIn: false, remoteId: null, user: null, quota: null };
  state.status = 'idle';
  state.statusText = 'Sign in with Google to enable cloud sync';
  addLog('Signed out of Google Drive.');
  sendToast('Signed Out', 'Disconnected Google Drive. Local saves and backups were kept safe.', 'info');
  broadcastState();
  return { ok: true };
}

async function performReconnectOAuth() {
  const remoteId = readActiveRemoteId();
  if (!remoteId) return performGoogleSignIn();
  state.auth.signingIn = true;
  state.status = 'syncing';
  state.statusText = 'Re-authorizing Google Drive in your browser...';
  broadcastState();

  const res = await runCommand(config.rclonePath, ['config', 'reconnect', `${remoteId}:`], 240000, 'y\ny\nn\n');
  state.auth.signingIn = false;
  state.status = 'idle';
  state.statusText = 'Watching Hydra Launcher';
  if (res.code === 0) {
    await refreshGoogleAccountAsync();
    addLog('Re-authorized Google Drive with personal OAuth credentials.', 'SUCCESS');
    sendToast('Google Drive Connected', 'Personal fast API credentials are now active!', 'success');
    broadcastState();
    return { ok: true };
  }
  const msg = (res.stderr || res.stdout || 'Re-authorization failed.').slice(0, 220);
  addLog(`Reconnect failed: ${msg}`, 'ERROR');
  sendToast('Reconnect Failed', msg, 'error');
  broadcastState();
  return { ok: false, error: msg };
}

// --- Steam Square Icons ---
function fetchSteamSquareIconAsync(steamId) {
  const id = String(steamId || '');
  if (!id || iconCache[id] || pendingIconFetches.has(id)) return;
  pendingIconFetches.add(id);
  const req = https.get(`https://api.steamcmd.net/v1/info/${id}`, { timeout: 8000 }, (res) => {
    let body = '';
    res.on('data', (c) => { body += c; });
    res.on('end', () => {
      pendingIconFetches.delete(id);
      try {
        const json = JSON.parse(body);
        const hash = json && json.data && json.data[id] && json.data[id].common && json.data[id].common.icon;
        if (hash) {
          iconCache[id] = `https://cdn.fastly.steamstatic.com/steamcommunity/public/images/apps/${id}/${hash}.jpg`;
          fs.writeFileSync(ICON_CACHE_PATH, JSON.stringify(iconCache, null, 2) + '\n', 'utf8');
          broadcastState();
        }
      } catch {}
    });
  });
  req.on('error', () => pendingIconFetches.delete(id));
  req.on('timeout', () => { req.destroy(); pendingIconFetches.delete(id); });
}

function getSteamArt(steamId, fetchIcon = false) {
  if (!steamId) return { steamId: null, iconUrl: null, coverUrl: null, heroUrl: null, capsuleUrl: null };
  const id = String(steamId);
  const base = `https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/${id}`;
  if (fetchIcon && !iconCache[id]) fetchSteamSquareIconAsync(id);
  return {
    steamId: id,
    iconUrl: iconCache[id] || null,
    coverUrl: `${base}/header.jpg`,
    heroUrl: `${base}/library_hero.jpg`,
    capsuleUrl: `${base}/capsule_231x87.jpg`
  };
}

// --- Backup Inspection ---
function parseMappingYaml(filePath, gameDir) {
  if (!fs.existsSync(filePath)) return { canonicalName: null, snapshots: [], files: [], totalSize: 0 };
  const text = fs.readFileSync(filePath, 'utf8');
  const lines = text.split(/\r?\n/);
  let canonicalName = null;
  const snapshots = [];
  let cur = null;
  let inFiles = false;

  for (const rawLine of lines) {
    if (!canonicalName && /^name:\s+/.test(rawLine)) {
      let n = rawLine.replace(/^name:\s+/, '').trim();
      if (n.startsWith('"') && n.endsWith('"')) {
        try { n = JSON.parse(n); } catch { n = n.slice(1, -1); }
      }
      if (n) canonicalName = n;
      continue;
    }
    const mName = rawLine.match(/^\s{2}-\s+name:\s+"?([^"]+)"?\s*$/);
    if (mName) {
      cur = { name: mName[1].trim(), when: null, files: [], size: 0, hasRegistry: false };
      snapshots.push(cur);
      inFiles = false;
      continue;
    }
    if (!cur) continue;
    const mWhen = rawLine.match(/^\s{4}when:\s+"?([^"]+)"?\s*$/);
    if (mWhen) { cur.when = mWhen[1].trim(); continue; }
    if (/^\s{4}files:\s*$/.test(rawLine)) { inFiles = true; continue; }
    if (/^\s{4}registry:\s*$/.test(rawLine)) { inFiles = false; continue; }
    if (/^\s{6}hash:\s+(?!~)(\S+)/.test(rawLine) && !inFiles) { cur.hasRegistry = true; continue; }
    if (inFiles) {
      const mFile = rawLine.match(/^\s{6}"?(.+?)"?:\s*$/);
      if (mFile) { cur.files.push({ path: mFile[1], size: 0 }); continue; }
      const mSize = rawLine.match(/^\s{8}size:\s+(\d+)/);
      if (mSize && cur.files.length > 0) {
        const sz = parseInt(mSize[1], 10);
        cur.files[cur.files.length - 1].size = sz;
        cur.size += sz;
      }
    }
  }

  let totalArchiveSize = 0;
  for (const snap of snapshots) {
    const zipPath = path.join(gameDir, snap.name);
    let archiveSize = snap.size;
    try {
      const st = fs.statSync(zipPath);
      if (st.isFile()) archiveSize = st.size;
    } catch {}
    snap.archiveSize = archiveSize;
    totalArchiveSize += archiveSize;
  }

  snapshots.sort((a, b) => (b.when || '').localeCompare(a.when || ''));
  const latest = snapshots[0];
  return {
    canonicalName,
    snapshots: snapshots.map((s) => ({
      name: s.name,
      when: s.when,
      rawSize: s.size,
      archiveSize: s.archiveSize,
      filesCount: s.files.length,
      hasRegistry: s.hasRegistry
    })),
    files: latest ? latest.files : [],
    totalSize: totalArchiveSize,
    latestSize: latest ? latest.archiveSize : 0,
    lastBackupAt: latest ? latest.when : null
  };
}

function readLudusaviSettings() {
  let retentionFull = 3;
  let cloudPath = config.cloudFolder || 'HydraCloudSaves';
  try {
    const yaml = fs.readFileSync(LUDUSAVI_CONFIG_PATH, 'utf8');
    const mRet = yaml.match(/retention:\s*\r?\n\s+full:\s*(\d+)/);
    if (mRet) retentionFull = parseInt(mRet[1], 10);
    const mCloud = yaml.match(/cloud:[\s\S]*?\n\s+path:\s*"?([^\r\n"]+)"?/);
    if (mCloud) cloudPath = mCloud[1].trim();
  } catch {}
  return { retentionFull, cloudPath };
}

function hasCustomGdriveClientId() {
  try {
    const remoteId = readActiveRemoteId();
    const conf = fs.readFileSync(RCLONE_CONFIG_PATH, 'utf8');
    if (remoteId) {
      const escaped = remoteId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
      const m = conf.match(new RegExp(`\\[${escaped}\\]([\\s\\S]*?)(?=\\r?\\n\\[|$)`));
      return !!(m && /^\s*client_id\s*=\s*\S+/m.test(m[1]));
    }
    return /^\s*client_id\s*=\s*\S+/m.test(conf);
  } catch {
    return false;
  }
}

function getStartupEnabled() {
  if (hooks.getStartupEnabled) {
    const v = hooks.getStartupEnabled();
    if (typeof v === 'boolean') return v;
  }
  return fs.existsSync(STARTUP_LNK);
}

function getGamesData() {
  const backupRoot = config.backupPath || path.join(os.homedir(), 'ludusavi-backup');
  const emuSet = new Set(config.emulatorSaveBuckets || []);
  const trackedSet = new Set(config.trackedGames || []);
  const hiddenSet = new Set(config.hiddenGames || []);

  const backupByCanonical = new Map();
  if (fs.existsSync(backupRoot)) {
    try {
      for (const entry of fs.readdirSync(backupRoot, { withFileTypes: true })) {
        if (!entry.isDirectory() || entry.name.startsWith('.')) continue;
        const dir = path.join(backupRoot, entry.name);
        const parsed = parseMappingYaml(path.join(dir, 'mapping.yaml'), dir);
        const canonical = parsed.canonicalName || entry.name;
        backupByCanonical.set(canonical, parsed);
      }
    } catch {}
  }

  const names = new Set([...trackedSet, ...emuSet, ...backupByCanonical.keys()]);
  const games = [];
  let newestBackup = null;
  let totalCloudBytes = 0;

  for (const name of names) {
    if (hiddenSet.has(name) && !emuSet.has(name)) continue;

    const parsed = backupByCanonical.get(name) || { snapshots: [], files: [], totalSize: 0, latestSize: 0, lastBackupAt: null };
    const isEmu = emuSet.has(name);
    const emuMeta = EMULATOR_LABELS[name];
    totalCloudBytes += parsed.totalSize;
    if (parsed.lastBackupAt && (!newestBackup || parsed.lastBackupAt > newestBackup)) {
      newestBackup = parsed.lastBackupAt;
    }
    if (isEmu && parsed.snapshots.length === 0) continue;

    const steamId = isEmu ? null : (manifestSteamIds.get(name) || null);
    const art = isEmu && emuMeta
      ? { steamId: null, iconUrl: emuMeta.iconUrl, coverUrl: emuMeta.coverUrl, heroUrl: emuMeta.heroUrl, capsuleUrl: emuMeta.iconUrl }
      : getSteamArt(steamId, true);

    games.push({
      name,
      displayName: emuMeta ? emuMeta.short : name,
      subtitle: emuMeta
        ? emuMeta.sub
        : (parsed.files.length > 0 ? `${parsed.files.length} save file${parsed.files.length === 1 ? '' : 's'} protected` : 'Ready for first backup'),
      isEmulatorBucket: isEmu,
      tracked: trackedSet.has(name) || isEmu,
      hasBackup: parsed.snapshots.length > 0,
      totalSize: parsed.totalSize,
      latestSize: parsed.latestSize,
      lastBackupAt: parsed.lastBackupAt,
      snapshots: parsed.snapshots,
      files: parsed.files.slice(0, 80),
      totalFilesCount: parsed.files.length,
      ...art
    });
  }

  games.sort((a, b) => {
    if (a.isEmulatorBucket !== b.isEmulatorBucket) return a.isEmulatorBucket ? 1 : -1;
    if (a.hasBackup !== b.hasBackup) return a.hasBackup ? -1 : 1;
    if (a.lastBackupAt && b.lastBackupAt && a.lastBackupAt !== b.lastBackupAt) {
      return b.lastBackupAt.localeCompare(a.lastBackupAt);
    }
    return a.displayName.localeCompare(b.displayName);
  });

  return { games, totalCloudBytes, newestBackup };
}

function buildFullState() {
  const { games, totalCloudBytes, newestBackup } = getGamesData();
  const lud = readLudusaviSettings();
  return {
    status: state.status,
    statusText: state.statusText,
    hydraRunning: state.hydraRunning,
    activeGame: state.activeGame,
    syncProgress: state.syncProgress,
    lastSyncAt: state.lastSyncAt || newestBackup,
    totalCloudBytes,
    protectedCount: games.filter((g) => g.hasBackup).length,
    manifestCount: state.manifestCount,
    username: os.userInfo().username || 'Player',
    auth: state.auth,
    config: {
      cloudFolder: lud.cloudPath,
      autoSyncOnExit: config.autoSyncOnExit !== false,
      postExitDelaySeconds: config.postExitDelaySeconds || 3,
      retentionFull: lud.retentionFull,
      startWithWindows: getStartupEnabled(),
      hasCustomClientId: hasCustomGdriveClientId(),
      backupPath: config.backupPath
    },
    games,
    logs: state.logs.slice(0, 50)
  };
}

// --- Manifest Index & Accurate Game Detection ---
function loadManifestIndexAsync() {
  if (!fs.existsSync(LUDUSAVI_MANIFEST_PATH)) return;
  fs.readFile(LUDUSAVI_MANIFEST_PATH, 'utf8', (err, data) => {
    if (err || !data) return;
    const titles = [];
    const lines = data.split(/\r?\n/);
    let currentTitle = null;
    let inSteamBlock = false;

    for (let i = 0; i < lines.length; i++) {
      const line = lines[i];
      if (!line) continue;
      const c0 = line[0];
      if (c0 !== ' ' && c0 !== '-' && c0 !== '#') {
        inSteamBlock = false;
        if (line.endsWith(':')) {
          let title = line.slice(0, -1).trim();
          if (title.startsWith('"') && title.endsWith('"')) {
            try { title = JSON.parse(title); } catch { title = title.slice(1, -1); }
          }
          if (title && title.length >= 2) {
            titles.push(title);
            currentTitle = title;
          } else {
            currentTitle = null;
          }
        }
        continue;
      }
      if (!currentTitle) continue;
      if (line === '  steam:') {
        inSteamBlock = true;
      } else if (inSteamBlock) {
        if (line.startsWith('    id:')) {
          const idVal = line.slice(7).trim();
          if (/^\d+$/.test(idVal)) {
            manifestSteamIds.set(currentTitle, idVal);
            if (!steamIdToTitle.has(idVal)) steamIdToTitle.set(idVal, currentTitle);
          }
          inSteamBlock = false;
        } else if (!line.startsWith('    ')) {
          inSteamBlock = false;
        }
      }
    }

    manifestTitles = titles;
    state.manifestCount = titles.length;
    addLog(`Indexed ${titles.length.toLocaleString()} games & Steam cover art.`);
    broadcastState();
  });
}

function searchManifest(query, limit = 16) {
  const q = (query || '').trim().toLowerCase();
  if (q.length < 2) return [];
  const exact = [];
  const starts = [];
  const contains = [];
  for (let i = 0; i < manifestTitles.length; i++) {
    const t = manifestTitles[i];
    const tl = t.toLowerCase();
    if (tl === q) exact.push(t);
    else if (tl.startsWith(q)) starts.push(t);
    else if (tl.includes(q)) contains.push(t);
    if (exact.length + starts.length >= limit * 2 && contains.length >= limit) break;
  }
  return [...exact, ...starts, ...contains].slice(0, limit).map((title) => ({
    title,
    ...getSteamArt(manifestSteamIds.get(title) || null)
  }));
}

function detectSteamAppIdFromExe(exePath) {
  if (!exePath) return null;
  const dirs = [];
  let dir = path.dirname(exePath);
  for (let i = 0; i < 3 && dir; i++) {
    dirs.push(dir);
    const parent = path.dirname(dir);
    if (parent === dir) break;
    dir = parent;
  }

  for (const d of dirs) {
    for (const rel of ['steam_appid.txt', path.join('steam_settings', 'steam_appid.txt')]) {
      const f = path.join(d, rel);
      try {
        if (fs.existsSync(f)) {
          const m = fs.readFileSync(f, 'utf8').match(/\b(\d{4,8})\b/);
          if (m) return m[1];
        }
      } catch {}
    }
    const iniNames = ['steam_emu.ini', 'codex.ini', 'rune.ini', 'tenoke.ini', 'flt.ini', 'OnlineFix.ini', 'steam_api.ini', 'steam_api64.ini', 'valve.ini'];
    for (const ini of iniNames) {
      const f = path.join(d, ini);
      try {
        if (fs.existsSync(f)) {
          const content = fs.readFileSync(f, 'utf8');
          const m = content.match(/^\s*(?:AppId|RealAppId|SteamAppId)\s*=\s*(\d{4,8})\b/im);
          if (m) return m[1];
        }
      } catch {}
    }
  }
  return null;
}

function findManifestCandidates(rawQuery, limit = 8) {
  const q = (rawQuery || '').trim().toLowerCase();
  if (q.length < 2) return [];
  const exact = [];
  const colonPrefix = [];
  const wordPrefix = [];
  const wordContains = [];
  const escaped = q.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const wordRe = new RegExp(`\\b${escaped}\\b`, 'i');

  for (let i = 0; i < manifestTitles.length; i++) {
    const t = manifestTitles[i];
    const tl = t.toLowerCase();
    if (tl === q) exact.push(t);
    else if (tl.startsWith(q + ':') || tl.startsWith(q + ' -') || tl.startsWith(q + ' –')) colonPrefix.push(t);
    else if (tl.startsWith(q + ' ')) wordPrefix.push(t);
    else if (q.length >= 4 && wordRe.test(t)) wordContains.push(t);
  }

  const byLen = (a, b) => a.length - b.length;
  colonPrefix.sort(byLen);
  wordPrefix.sort(byLen);
  wordContains.sort(byLen);
  return [...exact, ...colonPrefix, ...wordPrefix, ...wordContains].slice(0, limit);
}

async function resolveLudusaviTitle(candidates, exePaths = []) {
  for (const exe of (exePaths || [])) {
    const appId = detectSteamAppIdFromExe(exe);
    if (appId) {
      const byMap = steamIdToTitle.get(appId);
      if (byMap) {
        addLog(`Identified Steam AppID ${appId} from game folder -> "${byMap}"`);
        return byMap;
      }
      const r = await runCommand(config.ludusaviPath, ['--no-manifest-update', 'find', '--backup', '--steam-id', appId], 15000);
      if (r.code === 0 && r.stdout) {
        const first = r.stdout.split(/\r?\n/).find((l) => l.trim());
        if (first) return first.trim();
      }
    }
  }

  const clean = [...new Set((candidates || []).map((s) => (s || '').trim()).filter((s) => s.length >= 2))];
  const pool = [];
  const addPool = (t) => { if (t && !pool.includes(t)) pool.push(t); };

  for (const cand of clean) {
    for (const m of findManifestCandidates(cand, 6)) addPool(m);
  }
  for (const cand of clean) {
    const r = await runCommand(config.ludusaviPath, ['--no-manifest-update', 'find', '--backup', '--normalized', cand], 15000);
    if (r.code === 0 && r.stdout) {
      for (const line of r.stdout.split(/\r?\n/)) {
        if (line.trim()) addPool(line.trim());
      }
    }
  }

  if (pool.length === 0) return null;

  const checkList = pool.slice(0, 12);
  const preview = await runCommand(
    config.ludusaviPath,
    ['--no-manifest-update', 'backup', '--preview', '--no-cloud-sync', '--api', ...checkList],
    20000
  );
  if (preview.code === 0 && preview.stdout) {
    try {
      const data = JSON.parse(preview.stdout);
      const foundGames = data && data.games ? Object.keys(data.games) : [];
      if (foundGames.length > 0) {
        for (const p of checkList) {
          if (foundGames.includes(p)) return p;
        }
        return foundGames[0];
      }
    } catch {}
  }

  return findManifestCandidates(clean[0], 1)[0] || null;
}

// --- Sync, Pull, Restore ---
async function performSync({ singleGame = null, candidates = null, exePaths = null, reason = 'Manual sync' } = {}) {
  if (!state.auth.signedIn) {
    sendToast('Sign In Required', 'Click "Sign in with Google" at the top-left first to sync to Google Drive.', 'info');
    return { ok: false, error: 'Not signed in to Google Drive.' };
  }
  if (state.syncProgress.active) return { ok: false, error: 'A sync is already running.' };

  state.status = 'syncing';
  state.syncProgress = {
    active: true,
    label: singleGame ? `Syncing ${singleGame} to Google Drive...` : 'Syncing cloud saves to Google Drive...',
    target: singleGame || 'all',
    startedAt: new Date().toISOString()
  };
  state.statusText = state.syncProgress.label;
  broadcastState();

  try {
    const targets = new Set();
    let matchedTitle = singleGame;

    if (!singleGame && ((candidates && candidates.length > 0) || (exePaths && exePaths.length > 0))) {
      matchedTitle = await resolveLudusaviTitle(candidates, exePaths);
      if (matchedTitle) {
        addLog(`Matched exited Hydra game to "${matchedTitle}"`);
        targets.add(matchedTitle);
        if (!config.trackedGames.includes(matchedTitle)) config.trackedGames.push(matchedTitle);
        if (Array.isArray(config.hiddenGames) && config.hiddenGames.includes(matchedTitle)) {
          config.hiddenGames = config.hiddenGames.filter((g) => g !== matchedTitle);
        }
        saveConfig();
      }
    }

    if (singleGame) {
      targets.add(singleGame);
    } else if (matchedTitle) {
      for (const b of (config.emulatorSaveBuckets || [])) targets.add(b);
    } else {
      for (const g of (config.trackedGames || [])) targets.add(g);
      for (const b of (config.emulatorSaveBuckets || [])) targets.add(b);
    }

    const targetList = [...targets];
    addLog(`${reason}: backing up ${targetList.length} target(s)...`);
    state.syncProgress.label = matchedTitle
      ? `Uploading "${matchedTitle}" to Google Drive...`
      : `Uploading ${targetList.length} save sets to Google Drive...`;
    state.statusText = state.syncProgress.label;
    broadcastState();

    const args = ['--no-manifest-update', 'backup', '--force', ...targetList];
    const res = await runCommand(config.ludusaviPath, args, 600000);
    const combined = `${res.stdout}\n${res.stderr}`.trim();

    if (res.code === 0) {
      state.lastSyncAt = new Date().toISOString();
      state.status = activePids.size > 0 ? 'playing' : 'idle';
      state.statusText = activePids.size > 0 && state.activeGame ? `Playing: ${state.activeGame.displayName}` : 'Watching Hydra Launcher';
      state.syncProgress = { active: false, label: '', target: null, startedAt: null };
      const gamesMatch = res.stdout.match(/Games:\s*([^\r\n]+)/);
      const sizeMatch = res.stdout.match(/Size:\s*([^\r\n]+)/);
      const detail = gamesMatch && sizeMatch ? `${gamesMatch[1].trim()} (${sizeMatch[1].trim()})` : 'Up to date';
      addLog(`Synced to Google Drive — ${detail}`, 'SUCCESS');
      sendToast('Cloud Saves Synced', matchedTitle ? `"${matchedTitle}" is backed up to Google Drive.` : `Synced to Google Drive: ${detail}`, 'success');
      broadcastState();
      return { ok: true, detail };
    } else {
      const isConflict = /conflict|Cloud changes|differ/i.test(combined);
      state.status = 'error';
      state.statusText = isConflict ? 'Cloud conflict — Pull from Drive to resolve' : 'Last sync failed — check Activity';
      state.syncProgress = { active: false, label: '', target: null, startedAt: null };
      const msg = isConflict
        ? 'Google Drive has newer saves. Click "Pull from Drive" first.'
        : (res.stderr || res.stdout || `Exit code ${res.code}`).slice(0, 260);
      addLog(`Sync error: ${msg}`, 'ERROR');
      sendToast(isConflict ? 'Cloud Conflict Detected' : 'Sync Failed', msg, 'error');
      broadcastState();
      return { ok: false, error: msg, conflict: isConflict };
    }
  } catch (err) {
    state.status = 'error';
    state.statusText = 'Sync failed';
    state.syncProgress = { active: false, label: '', target: null, startedAt: null };
    addLog(`Unexpected sync error: ${err.message}`, 'ERROR');
    broadcastState();
    return { ok: false, error: err.message };
  }
}

async function performPullFromDrive() {
  if (!state.auth.signedIn) {
    sendToast('Sign In Required', 'Sign in with Google first to pull saves from Google Drive.', 'info');
    return { ok: false, error: 'Not signed in.' };
  }
  if (state.syncProgress.active) return { ok: false, error: 'A sync is already running.' };
  state.status = 'syncing';
  state.syncProgress = { active: true, label: 'Pulling latest saves from Google Drive...', target: 'pull', startedAt: new Date().toISOString() };
  state.statusText = state.syncProgress.label;
  broadcastState();

  addLog('Pulling latest save backups from Google Drive...');
  const res = await runCommand(config.ludusaviPath, ['--no-manifest-update', 'cloud', 'download', '--force'], 600000);
  state.syncProgress = { active: false, label: '', target: null, startedAt: null };

  if (res.code === 0) {
    state.status = 'idle';
    state.statusText = 'Watching Hydra Launcher';
    state.lastSyncAt = new Date().toISOString();
    addLog('Downloaded latest save backups from Google Drive.', 'SUCCESS');
    sendToast('Pulled from Google Drive', 'All snapshots are up to date with Google Drive.', 'success');
    broadcastState();
    return { ok: true };
  } else {
    state.status = 'error';
    state.statusText = 'Pull from Drive failed';
    const msg = (res.stderr || res.stdout || `Exit code ${res.code}`).slice(0, 240);
    addLog(`Pull failed: ${msg}`, 'ERROR');
    sendToast('Pull Failed', msg, 'error');
    broadcastState();
    return { ok: false, error: msg };
  }
}

async function performRestore(gameName, backupId) {
  if (!gameName) return { ok: false, error: 'Missing game name.' };
  if (state.syncProgress.active) return { ok: false, error: 'Wait for current sync to finish first.' };

  state.status = 'syncing';
  state.syncProgress = { active: true, label: `Restoring ${gameName}...`, target: gameName, startedAt: new Date().toISOString() };
  state.statusText = state.syncProgress.label;
  broadcastState();

  const args = ['--no-manifest-update', 'restore', '--force', '--no-cloud-sync'];
  if (backupId) args.push('--backup', backupId);
  args.push(gameName);

  addLog(`Restoring "${gameName}"${backupId ? ` (${backupId})` : ''}...`);
  const res = await runCommand(config.ludusaviPath, args, 120000);
  state.syncProgress = { active: false, label: '', target: null, startedAt: null };

  if (res.code === 0) {
    state.status = 'idle';
    state.statusText = 'Watching Hydra Launcher';
    addLog(`Restored save files for "${gameName}".`, 'SUCCESS');
    sendToast('Save Restored', `Successfully restored "${gameName}" to your PC.`, 'success');
    broadcastState();
    return { ok: true };
  } else {
    state.status = 'error';
    state.statusText = 'Restore failed';
    const msg = (res.stderr || res.stdout || `Exit code ${res.code}`).slice(0, 240);
    addLog(`Restore failed for "${gameName}": ${msg}`, 'ERROR');
    sendToast('Restore Failed', msg, 'error');
    broadcastState();
    return { ok: false, error: msg };
  }
}

function updateLudusaviRetention(retentionFull) {
  const n = Math.max(1, Math.min(20, parseInt(retentionFull, 10) || 3));
  if (!fs.existsSync(LUDUSAVI_CONFIG_PATH)) ensureLudusaviConfigured(readActiveRemoteId());
  let yaml = fs.readFileSync(LUDUSAVI_CONFIG_PATH, 'utf8');
  yaml = yaml.replace(/(retention:\s*\r?\n\s+full:\s*)\d+/, `$1${n}`);
  fs.writeFileSync(LUDUSAVI_CONFIG_PATH, yaml, 'utf8');
}

function appendCustomGameToLudusavi(name, paths) {
  if (!fs.existsSync(LUDUSAVI_CONFIG_PATH)) ensureLudusaviConfigured(readActiveRemoteId());
  let yaml = fs.readFileSync(LUDUSAVI_CONFIG_PATH, 'utf8');
  const normPaths = paths.map((p) => p.replace(/\\/g, '/').trim()).filter(Boolean);
  if (normPaths.length === 0) return;
  const block = [
    `  - name: ${JSON.stringify(name)}`,
    `    files:`,
    ...normPaths.map((p) => `      - ${JSON.stringify(p)}`),
    `    registry: []`
  ].join('\n');
  if (/^customGames:\s*\[\]\s*$/m.test(yaml)) {
    yaml = yaml.replace(/^customGames:\s*\[\]\s*$/m, `customGames:\n${block}`);
  } else if (/^customGames:\s*$/m.test(yaml)) {
    yaml = yaml.trimEnd() + '\n' + block + '\n';
  } else {
    yaml = yaml.trimEnd() + '\ncustomGames:\n' + block + '\n';
  }
  fs.writeFileSync(LUDUSAVI_CONFIG_PATH, yaml, 'utf8');
}

function setWindowsStartup(enable) {
  if (hooks.setStartupEnabled) {
    const handled = hooks.setStartupEnabled(!!enable);
    if (handled === true) return Promise.resolve(true);
  }
  return new Promise((resolve) => {
    const vbsPath = path.join(ROOT_DIR, 'Hydra Cloud Sync.vbs');
    const icoPath = path.join(ROOT_DIR, 'assets', 'icon.ico');
    if (!enable) {
      try { if (fs.existsSync(STARTUP_LNK)) fs.unlinkSync(STARTUP_LNK); } catch {}
      return resolve(true);
    }
    const ps = `$ws=New-Object -ComObject WScript.Shell; $s=$ws.CreateShortcut('${STARTUP_LNK.replace(/'/g, "''")}'); $s.TargetPath='wscript.exe'; $s.Arguments='"${vbsPath}" --silent'; $s.WorkingDirectory='${ROOT_DIR.replace(/'/g, "''")}'; if (Test-Path '${icoPath.replace(/'/g, "''")}') { $s.IconLocation='${icoPath.replace(/'/g, "''")}' }; $s.Description='Hydra Cloud'; $s.Save()`;
    execFile('powershell.exe', ['-NoProfile', '-Command', ps], { windowsHide: true }, () => resolve(true));
  });
}

function updateRcloneClientId(clientId, clientSecret) {
  if (!fs.existsSync(RCLONE_CONFIG_PATH)) throw new Error('Sign in with Google first before adding custom OAuth credentials.');
  let conf = fs.readFileSync(RCLONE_CONFIG_PATH, 'utf8');
  const remoteId = readActiveRemoteId();
  const setKey = (text, key, val) => {
    const re = new RegExp(`^${key}\\s*=.*$`, 'm');
    if (re.test(text)) return text.replace(re, `${key} = ${val}`);
    const headerRe = remoteId
      ? new RegExp(`(\\[${remoteId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\][^\\r\\n]*\\r?\\n)`)
      : /(\[ludusavi[^\]]*\][^\r\n]*\r?\n)/;
    return text.replace(headerRe, `$1${key} = ${val}\n`);
  };
  conf = setKey(conf, 'client_id', clientId.trim());
  conf = setKey(conf, 'client_secret', clientSecret.trim());
  fs.writeFileSync(RCLONE_CONFIG_PATH, conf, 'utf8');
}

function openDrive() {
  const url = `https://drive.google.com/drive/search?q=${encodeURIComponent(config.cloudFolder || 'HydraCloudSaves')}`;
  spawn('cmd.exe', ['/c', 'start', '', url], { detached: true, stdio: 'ignore', windowsHide: true }).unref();
}

function openHydraLauncher() {
  const hydraExe = path.join(LOCALAPPDATA, 'Programs', 'hydra', 'Hydra.exe');
  if (fs.existsSync(hydraExe)) {
    spawn(hydraExe, [], { detached: true, stdio: 'ignore' }).unref();
    return true;
  }
  return false;
}

// --- Hydra Launcher Process Watcher ---
function extractCandidates(exePath, winTitle) {
  const cands = [];
  if (winTitle && winTitle.trim().length >= 2) {
    const clean = winTitle.replace(/\s*\((DX11|DX12|Vulkan|64-bit|32-bit)\)\s*$/i, '').trim();
    if (clean.length >= 2) cands.push(clean);
  }
  if (exePath) {
    const generic = new Set(['bin', 'binaries', 'win64', 'win32', 'x64', 'x86', 'release', 'shipping', 'game', 'games', 'engine', 'retail', 'program files', 'program files (x86)', 'steamapps', 'common', 'downloads', 'hydra', 'desktop']);
    let dir = path.dirname(exePath);
    for (let i = 0; i < 4 && dir; i++) {
      const leaf = path.basename(dir);
      if (leaf && !generic.has(leaf.toLowerCase())) {
        const cleaned = leaf.replace(/\s*[\[\(].*?[\]\)]\s*/g, ' ').replace(/\s+/g, ' ').trim();
        if (cleaned.length >= 2 && !cands.includes(cleaned)) cands.push(cleaned);
      }
      const parent = path.dirname(dir);
      if (parent === dir) break;
      dir = parent;
    }
    const base = path.basename(exePath, path.extname(exePath));
    const cleanExe = base.replace(/(-Win64-Shipping|-Win32-Shipping|_x64|_dx12|_dx11|_plus|_shipping)$/i, '').replace(/[_-]+/g, ' ').trim();
    if (cleanExe.length >= 2 && !cands.includes(cleanExe)) cands.push(cleanExe);
  }
  return cands;
}

function pollHydraProcesses() {
  if (pollInFlight) return;
  pollInFlight = true;

  execFile('tasklist.exe', ['/FI', 'IMAGENAME eq Hydra.exe', '/FO', 'CSV', '/NH'], { windowsHide: true }, (err, out) => {
    const hydraIsOpen = !err && /hydra\.exe/i.test(out || '');
    const prevHydra = state.hydraRunning;
    state.hydraRunning = hydraIsOpen;
    if (prevHydra !== hydraIsOpen) broadcastState();

    if (!hydraIsOpen && activePids.size === 0) {
      pollInFlight = false;
      return;
    }

    const ps = `$p=Get-CimInstance Win32_Process -Property ProcessId,ParentProcessId,Name,ExecutablePath; $w=@{}; Get-Process | Where-Object { $_.MainWindowTitle } | ForEach-Object { $w[$_.Id]=$_.MainWindowTitle }; $p | ForEach-Object { [PSCustomObject]@{id=[int]$_.ProcessId;ppid=[int]$_.ParentProcessId;name=$_.Name;exe=$_.ExecutablePath;title=$w[[int]$_.ProcessId]} } | ConvertTo-Json -Compress`;
    execFile('powershell.exe', ['-NoProfile', '-Command', ps], { windowsHide: true, maxBuffer: 4 * 1024 * 1024 }, (err2, out2) => {
      pollInFlight = false;
      if (err2 || !out2) return;
      let list;
      try {
        list = JSON.parse(out2);
        if (!Array.isArray(list)) list = [list];
      } catch { return; }

      const byPid = new Map();
      const hydraPids = new Set();
      for (const proc of list) {
        if (!proc || !proc.id) continue;
        byPid.set(proc.id, proc);
        if ((proc.name || '').toLowerCase() === 'hydra.exe') hydraPids.add(proc.id);
      }

      const ignored = new Set((config.ignoredProcessNames || []).map((s) => s.toLowerCase()));
      const hydraDir = path.join(LOCALAPPDATA, 'Programs', 'hydra').toLowerCase();
      const winDir = (process.env.SystemRoot || 'C:\\Windows').toLowerCase();

      for (const proc of list) {
        if (!proc || !proc.id || activePids.has(proc.id)) continue;
        if (!hydraPids.has(proc.ppid) && !activePids.has(proc.ppid)) continue;
        const nameLower = (proc.name || '').toLowerCase();
        if (ignored.has(nameLower)) continue;
        const exeLower = (proc.exe || '').toLowerCase();
        if (exeLower && (exeLower.startsWith(hydraDir) || exeLower.startsWith(winDir))) continue;

        const cands = extractCandidates(proc.exe, proc.title);
        for (const c of cands) { if (!sessionCandidates.includes(c)) sessionCandidates.push(c); }
        if (proc.exe && !sessionExePaths.includes(proc.exe)) sessionExePaths.push(proc.exe);
        const appIdImmediate = detectSteamAppIdFromExe(proc.exe);
        const immediateTitle = appIdImmediate ? steamIdToTitle.get(appIdImmediate) : null;
        const displayName = immediateTitle || cands[0] || proc.name;
        activePids.set(proc.id, { name: proc.name, exePath: proc.exe, windowTitle: proc.title || '', displayName });
        if (exitSyncTimer) { clearTimeout(exitSyncTimer); exitSyncTimer = null; }

        state.activeGame = { displayName, exePath: proc.exe, startedAt: new Date().toISOString() };
        if (!state.syncProgress.active) {
          state.status = 'playing';
          state.statusText = `Playing: ${displayName}`;
        }
        addLog(`Detected Hydra game launched: ${displayName}`);
        broadcastState();
      }

      let exitedAny = false;
      for (const [pid, info] of [...activePids.entries()]) {
        const live = byPid.get(pid);
        if (!live) {
          activePids.delete(pid);
          exitedAny = true;
          addLog(`Game exited: ${info.displayName}`);
        } else if (!info.windowTitle && live.title) {
          info.windowTitle = live.title;
          const cands = extractCandidates(info.exePath, live.title);
          for (const c of cands.reverse()) {
            if (!sessionCandidates.includes(c)) sessionCandidates.unshift(c);
          }
          info.displayName = cands[0] || info.displayName;
          if (state.activeGame) state.activeGame.displayName = info.displayName;
          if (!state.syncProgress.active) state.statusText = `Playing: ${info.displayName}`;
          broadcastState();
        }
      }

      if (exitedAny && activePids.size === 0) {
        const lastDisplay = state.activeGame ? state.activeGame.displayName : 'Game';
        state.activeGame = null;
        if (config.autoSyncOnExit !== false && state.auth.signedIn) {
          const delayMs = (config.postExitDelaySeconds || 3) * 1000;
          state.status = 'syncing';
          state.statusText = `${lastDisplay} closed — syncing in ${config.postExitDelaySeconds || 3}s...`;
          broadcastState();
          const candsToSync = [...sessionCandidates];
          const exesToSync = [...sessionExePaths];
          sessionCandidates = [];
          sessionExePaths = [];
          exitSyncTimer = setTimeout(() => {
            exitSyncTimer = null;
            performSync({ candidates: candsToSync, exePaths: exesToSync, reason: `Auto-sync after ${lastDisplay}` });
          }, delayMs);
        } else {
          sessionCandidates = [];
          sessionExePaths = [];
          state.status = 'idle';
          state.statusText = state.auth.signedIn ? 'Watching Hydra Launcher' : 'Sign in with Google to enable cloud sync';
          broadcastState();
        }
      }
    });
  });
}

// --- HTTP API ---
const MIME = {
  '.html': 'text/html; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.js': 'application/javascript; charset=utf-8',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.ico': 'image/x-icon',
  '.json': 'application/json; charset=utf-8'
};

function readBody(req) {
  return new Promise((resolve) => {
    let body = '';
    req.on('data', (chunk) => { body += chunk; if (body.length > 1e6) req.destroy(); });
    req.on('end', () => {
      try { resolve(body ? JSON.parse(body) : {}); } catch { resolve({}); }
    });
  });
}

function sendJson(res, obj, code = 200) {
  res.writeHead(code, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
  res.end(JSON.stringify(obj));
}

function createHttpServer() {
  return http.createServer(async (req, res) => {
    const parsedUrl = new URL(req.url, `http://127.0.0.1:${PORT}`);
    const pathname = parsedUrl.pathname;

    if (pathname === '/api/state' && req.method === 'GET') return sendJson(res, buildFullState());

    if (pathname === '/api/events' && req.method === 'GET') {
      res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache', Connection: 'keep-alive' });
      res.write(`event: state\ndata: ${JSON.stringify(buildFullState())}\n\n`);
      sseClients.add(res);
      req.on('close', () => sseClients.delete(res));
      return;
    }

    if (pathname === '/api/auth/signin' && req.method === 'POST') {
      performGoogleSignIn();
      return sendJson(res, { ok: true, started: true });
    }

    if (pathname === '/api/auth/signout' && req.method === 'POST') {
      const r = await performGoogleSignOut();
      return sendJson(res, r);
    }

    if (pathname === '/api/auth/reconnect' && req.method === 'POST') {
      performReconnectOAuth();
      return sendJson(res, { ok: true, started: true });
    }

    if (pathname === '/api/search' && req.method === 'GET') {
      const q = parsedUrl.searchParams.get('q') || '';
      return sendJson(res, { results: searchManifest(q, 18) });
    }

    if (pathname === '/api/sync' && req.method === 'POST') {
      const body = await readBody(req);
      performSync({ singleGame: body.game || null, reason: body.game ? `Manual sync (${body.game})` : 'Manual full sync' });
      return sendJson(res, { ok: true, started: true });
    }

    if (pathname === '/api/pull' && req.method === 'POST') {
      performPullFromDrive();
      return sendJson(res, { ok: true, started: true });
    }

    if (pathname === '/api/restore' && req.method === 'POST') {
      const body = await readBody(req);
      const result = await performRestore(body.game, body.backup || null);
      return sendJson(res, result, result.ok ? 200 : 400);
    }

    if (pathname === '/api/games/add' && req.method === 'POST') {
      const body = await readBody(req);
      const name = (body.name || '').trim();
      if (!name) return sendJson(res, { ok: false, error: 'Game name is required.' }, 400);
      const customPaths = Array.isArray(body.customPaths) ? body.customPaths.map((p) => p.trim()).filter(Boolean) : [];
      if (customPaths.length > 0) {
        appendCustomGameToLudusavi(name, customPaths);
        addLog(`Added custom save game "${name}" (${customPaths.length} path(s)).`, 'SUCCESS');
      }
      if (!config.trackedGames.includes(name)) config.trackedGames.push(name);
      if (Array.isArray(config.hiddenGames)) config.hiddenGames = config.hiddenGames.filter((g) => g !== name);
      saveConfig();
      addLog(`Added "${name}" to cloud library.`, 'SUCCESS');
      sendToast('Game Added', `"${name}" is now tracked for Google Drive cloud saves.`, 'success');
      broadcastState();
      return sendJson(res, { ok: true, name });
    }

    if (pathname === '/api/games/remove' && req.method === 'POST') {
      const body = await readBody(req);
      const name = (body.name || '').trim();
      config.trackedGames = (config.trackedGames || []).filter((g) => g !== name);
      if (!Array.isArray(config.hiddenGames)) config.hiddenGames = [];
      if (name && !config.hiddenGames.includes(name)) config.hiddenGames.push(name);
      saveConfig();
      addLog(`Removed "${name}" from cloud library.`);
      broadcastState();
      return sendJson(res, { ok: true });
    }

    if (pathname === '/api/games/open-folder' && req.method === 'POST') {
      const body = await readBody(req);
      const targetPath = (body.path || '').replace(/\//g, '\\');
      if (targetPath && fs.existsSync(targetPath)) {
        const stat = fs.statSync(targetPath);
        const dir = stat.isDirectory() ? targetPath : path.dirname(targetPath);
        spawn('explorer.exe', [dir], { detached: true, stdio: 'ignore' }).unref();
        return sendJson(res, { ok: true });
      }
      return sendJson(res, { ok: false, error: 'Folder not found on disk.' }, 404);
    }

    if (pathname === '/api/settings' && req.method === 'POST') {
      const body = await readBody(req);
      try {
        if (typeof body.autoSyncOnExit === 'boolean') config.autoSyncOnExit = body.autoSyncOnExit;
        if (typeof body.postExitDelaySeconds === 'number') config.postExitDelaySeconds = Math.max(1, Math.min(30, body.postExitDelaySeconds));
        saveConfig();
        if (typeof body.retentionFull === 'number') updateLudusaviRetention(body.retentionFull);
        if (typeof body.startWithWindows === 'boolean') await setWindowsStartup(body.startWithWindows);
        if (body.gdriveClientId && body.gdriveClientSecret) {
          updateRcloneClientId(body.gdriveClientId, body.gdriveClientSecret);
          addLog('Saved personal Google Drive OAuth Client ID.', 'SUCCESS');
          if (body.reconnect) {
            performReconnectOAuth();
          } else {
            sendToast('Credentials Saved', 'Personal Google Drive API credentials saved.', 'success');
          }
        }
        broadcastState();
        return sendJson(res, { ok: true });
      } catch (err) {
        return sendJson(res, { ok: false, error: err.message }, 400);
      }
    }

    if (pathname === '/api/open-ludusavi' && req.method === 'POST') {
      spawn(config.ludusaviPath, [], { detached: true, stdio: 'ignore' }).unref();
      return sendJson(res, { ok: true });
    }

    if (pathname === '/api/open-drive' && req.method === 'POST') {
      openDrive();
      return sendJson(res, { ok: true });
    }

    if (pathname === '/api/open-hydra' && req.method === 'POST') {
      return sendJson(res, { ok: openHydraLauncher() });
    }

    if (pathname === '/api/open-ui' && req.method === 'POST') {
      if (hooks.onOpenUi) hooks.onOpenUi();
      return sendJson(res, { ok: true });
    }

    if (pathname === '/api/shutdown' && req.method === 'POST') {
      sendJson(res, { ok: true });
      if (hooks.onShutdown) setTimeout(() => hooks.onShutdown(), 100);
      else setTimeout(() => process.exit(0), 150);
      return;
    }

    let relPath = pathname === '/' ? 'index.html' : pathname.replace(/^\/+/, '');
    relPath = path.normalize(relPath).replace(/^(\.\.[\/\\])+/, '');
    const filePath = path.join(UI_DIR, relPath);
    if (filePath.startsWith(UI_DIR) && fs.existsSync(filePath) && fs.statSync(filePath).isFile()) {
      const ext = path.extname(filePath).toLowerCase();
      res.writeHead(200, { 'Content-Type': MIME[ext] || 'application/octet-stream', 'Cache-Control': 'no-cache' });
      fs.createReadStream(filePath).pipe(res);
      return;
    }

    res.writeHead(404);
    res.end('Not found');
  });
}

function startServer(customHooks = {}) {
  hooks = { ...hooks, ...customHooks };
  initUserDataFiles();
  config = loadConfig();
  PORT = config.port || 47821;

  // Ensure Ludusavi config exists & points to our bundled/detected rclone on first boot
  const existingRemote = readActiveRemoteId();
  if (!fs.existsSync(LUDUSAVI_CONFIG_PATH)) {
    ensureLudusaviConfigured(existingRemote);
  }

  return new Promise((resolve, reject) => {
    const server = createHttpServer();
    server.on('error', (err) => reject(err));
    server.listen(PORT, '127.0.0.1', () => {
      addLog(`Hydra Cloud ready on port ${PORT}`);
      ensureRequiredBinaries().then((ok) => {
        if (!ok) return;
        if (fs.existsSync(LUDUSAVI_MANIFEST_PATH)) {
          loadManifestIndexAsync();
        } else {
          runCommand(config.ludusaviPath, ['manifest', 'update'], 90000).then(() => loadManifestIndexAsync());
        }
        refreshGoogleAccountAsync();
      });
      setInterval(pollHydraProcesses, config.pollIntervalMs || 4000);
      pollHydraProcesses();
      resolve({
        port: PORT,
        server,
        triggerSync: (game) => performSync({ singleGame: game || null, reason: 'Tray sync' }),
        triggerPull: () => performPullFromDrive(),
        openDrive
      });
    });
  });
}

module.exports = startServer;

if (require.main === module) {
  startServer().catch((err) => {
    console.error(err);
    process.exit(1);
  });
}
