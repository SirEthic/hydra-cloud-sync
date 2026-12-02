'use strict';

const path = require('path');
const fs = require('fs');
const { app, BrowserWindow, Tray, Menu, ipcMain, dialog, nativeImage, Notification } = require('electron');

const startServer = require('./server');

const ROOT_DIR = __dirname;
const ASSETS_DIR = path.join(ROOT_DIR, 'assets');
const ICON_ICO = path.join(ASSETS_DIR, 'icon.ico');
const ICON_PNG = path.join(ASSETS_DIR, 'icon.png');

app.setAppUserModelId('com.sirethic.hydracloud');

const gotLock = app.requestSingleInstanceLock();
if (!gotLock) {
  app.quit();
  process.exit(0);
}

let mainWindow = null;
let tray = null;
let isQuitting = false;
let backend = null;

function getAppIcon() {
  if (fs.existsSync(ICON_PNG)) return nativeImage.createFromPath(ICON_PNG);
  if (fs.existsSync(ICON_ICO)) return nativeImage.createFromPath(ICON_ICO);
  return nativeImage.createEmpty();
}

function getTrayIcon(status) {
  const map = {
    idle: 'tray-idle.png',
    playing: 'tray-playing.png',
    syncing: 'tray-syncing.png',
    error: 'tray-error.png'
  };
  const file = path.join(ASSETS_DIR, map[status] || 'tray-idle.png');
  if (fs.existsSync(file)) return nativeImage.createFromPath(file);
  return getAppIcon();
}

function showWindow() {
  if (!mainWindow || mainWindow.isDestroyed()) {
    createWindow();
    return;
  }
  if (mainWindow.isMinimized()) mainWindow.restore();
  mainWindow.show();
  mainWindow.focus();
}

function createWindow() {
  mainWindow = new BrowserWindow({
    width: 1200,
    height: 760,
    minWidth: 940,
    minHeight: 620,
    frame: false,
    backgroundColor: '#151515',
    title: 'Hydra Cloud',
    icon: getAppIcon(),
    show: false,
    webPreferences: {
      preload: path.join(ROOT_DIR, 'preload.js'),
      contextIsolation: true,
      nodeIntegration: false,
      spellcheck: false
    }
  });

  mainWindow.loadURL(`http://127.0.0.1:${backend.port}`);

  mainWindow.once('ready-to-show', () => {
    if (!process.argv.includes('--silent')) {
      mainWindow.show();
    }
  });

  mainWindow.on('maximize', () => {
    mainWindow.webContents.send('window:maximized', true);
  });
  mainWindow.on('unmaximize', () => {
    mainWindow.webContents.send('window:maximized', false);
  });

  mainWindow.on('close', (e) => {
    if (!isQuitting) {
      e.preventDefault();
      mainWindow.hide();
    }
  });
}

function rebuildTrayMenu(st) {
  if (!tray) return;
  const statusLabel = (st && st.statusText) ? st.statusText : 'Watching Hydra Launcher';
  const signedIn = !!(st && st.auth && st.auth.signedIn);
  const menu = Menu.buildFromTemplate([
    { label: 'Open Hydra Cloud', click: () => showWindow() },
    { label: `Status: ${statusLabel}`, enabled: false },
    { type: 'separator' },
    { label: 'Sync All to Google Drive', enabled: signedIn, click: () => backend.triggerSync() },
    { label: 'Pull Latest from Google Drive', enabled: signedIn, click: () => backend.triggerPull() },
    { label: 'Open Google Drive Folder', enabled: signedIn, click: () => backend.openDrive() },
    { type: 'separator' },
    {
      label: 'Quit Hydra Cloud',
      click: () => {
        isQuitting = true;
        app.quit();
      }
    }
  ]);
  tray.setContextMenu(menu);
  tray.setToolTip(`Hydra Cloud — ${statusLabel}`);
  if (st && st.status) {
    tray.setImage(getTrayIcon(st.status));
  }
}

function createTray() {
  tray = new Tray(getTrayIcon('idle'));
  tray.on('click', () => showWindow());
  tray.on('double-click', () => showWindow());
  rebuildTrayMenu({ status: 'idle', statusText: 'Watching Hydra Launcher' });
}

app.on('second-instance', () => {
  showWindow();
});

ipcMain.on('window:minimize', () => {
  if (mainWindow && !mainWindow.isDestroyed()) mainWindow.minimize();
});
ipcMain.on('window:maximize', () => {
  if (!mainWindow || mainWindow.isDestroyed()) return;
  if (mainWindow.isMaximized()) mainWindow.unmaximize();
  else mainWindow.maximize();
});
ipcMain.on('window:close', () => {
  if (mainWindow && !mainWindow.isDestroyed()) mainWindow.hide();
});
ipcMain.on('app:quit', () => {
  isQuitting = true;
  app.quit();
});
ipcMain.handle('dialog:pickFolder', async () => {
  if (!mainWindow) return null;
  const res = await dialog.showOpenDialog(mainWindow, {
    properties: ['openDirectory'],
    title: 'Select Game Save Folder'
  });
  if (res.canceled || !res.filePaths || res.filePaths.length === 0) return null;
  return res.filePaths[0];
});

app.whenReady().then(async () => {
  backend = await startServer({
    isPackaged: app.isPackaged,
    resourcesPath: process.resourcesPath,
    getStartupEnabled: () => {
      if (app.isPackaged) {
        return !!app.getLoginItemSettings().openAtLogin;
      }
      return null;
    },
    setStartupEnabled: (enable) => {
      if (app.isPackaged) {
        app.setLoginItemSettings({
          openAtLogin: !!enable,
          args: ['--silent']
        });
        return true;
      }
      return null;
    },
    onStateChange: (st) => {
      rebuildTrayMenu(st);
    },
    onToast: (toast) => {
      if ((!mainWindow || !mainWindow.isVisible() || !mainWindow.isFocused()) && Notification.isSupported()) {
        try {
          new Notification({
            title: toast.title || 'Hydra Cloud',
            body: toast.body || '',
            icon: getAppIcon()
          }).show();
        } catch {}
      }
    },
    onOpenUi: () => showWindow(),
    onShutdown: () => {
      isQuitting = true;
      app.quit();
    }
  });

  createTray();
  createWindow();
});

app.on('window-all-closed', (e) => {
  e.preventDefault();
});

app.on('before-quit', () => {
  isQuitting = true;
  if (tray) {
    try { tray.destroy(); } catch {}
    tray = null;
  }
});
