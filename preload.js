'use strict';

const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('hydraApp', {
  isElectron: true,
  minimize: () => ipcRenderer.send('window:minimize'),
  toggleMaximize: () => ipcRenderer.send('window:maximize'),
  closeToTray: () => ipcRenderer.send('window:close'),
  quitApp: () => ipcRenderer.send('app:quit'),
  pickFolder: () => ipcRenderer.invoke('dialog:pickFolder'),
  onMaximizeChange: (cb) => {
    ipcRenderer.on('window:maximized', (_e, val) => cb(!!val));
  }
});
