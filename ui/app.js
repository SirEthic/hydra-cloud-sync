'use strict';

let currentState = null;
let currentView = 'library'; // library | detail | activity | settings
let activeFilter = 'all';
let searchQuery = '';
let selectedGameName = null;

const $ = (id) => document.getElementById(id);

function formatBytes(bytes) {
  if (!bytes || bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB'];
  let i = 0;
  let n = bytes;
  while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
  return `${n >= 10 || i === 0 ? n.toFixed(0) : n.toFixed(1)} ${units[i]}`;
}

function timeAgo(iso) {
  if (!iso) return 'Never';
  const d = new Date(iso);
  if (isNaN(d.getTime())) return '—';
  const sec = Math.max(0, Math.floor((Date.now() - d.getTime()) / 1000));
  if (sec < 45) return 'Just now';
  if (sec < 3600) return `${Math.floor(sec / 60)}m ago`;
  if (sec < 86400) return `${Math.floor(sec / 3600)}h ago`;
  return `${Math.floor(sec / 86400)}d ago`;
}

function formatDateTime(iso) {
  if (!iso) return 'Unknown date';
  const d = new Date(iso);
  if (isNaN(d.getTime())) return iso;
  return d.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
}

function escapeHtml(str) {
  return String(str || '').replace(/[&<>"']/g, (m) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
}

function monogram(name) {
  const words = name.replace(/[^a-zA-Z0-9\s]/g, '').trim().split(/\s+/).filter(Boolean);
  if (words.length >= 2) return (words[0][0] + words[1][0]).toUpperCase();
  return (name.slice(0, 2) || 'GS').toUpperCase();
}

function showToast(title, body, type = 'info') {
  const stack = $('toast-stack');
  const el = document.createElement('div');
  el.className = `toast ${type}`;
  el.innerHTML = `<div class="toast-title">${escapeHtml(title)}</div><div class="toast-body">${escapeHtml(body)}</div>`;
  stack.appendChild(el);
  setTimeout(() => {
    el.style.opacity = '0';
    el.style.transform = 'translateY(6px)';
    el.style.transition = 'all 0.2s ease';
    setTimeout(() => el.remove(), 220);
  }, 4000);
}

async function apiPost(url, data = {}) {
  const res = await fetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(data)
  });
  return res.json();
}

// Native Electron window controls
if (window.hydraApp && window.hydraApp.isElectron) {
  $('win-min').addEventListener('click', () => window.hydraApp.minimize());
  $('win-max').addEventListener('click', () => window.hydraApp.toggleMaximize());
  $('win-close').addEventListener('click', () => window.hydraApp.closeToTray());
} else {
  $('window-controls').style.display = 'none';
  $('btn-browse-folder').style.display = 'none';
}

function switchView(view, gameName = null) {
  currentView = view;
  if (view === 'detail' && gameName) selectedGameName = gameName;
  else if (view !== 'detail') selectedGameName = null;

  document.querySelectorAll('.nav-item').forEach((b) => {
    b.classList.toggle('active', b.dataset.view === view);
  });
  document.querySelectorAll('.view').forEach((v) => v.classList.remove('active'));
  const target = $(`view-${view}`);
  if (target) target.classList.add('active');

  renderSidebarGames();
  if (view === 'detail' && selectedGameName) renderDetailView(selectedGameName);
}

const GOOGLE_G_SVG = `<svg viewBox="0 0 24 24" width="18" height="18"><path fill="#EA4335" d="M12 5.38c1.62 0 3.06.56 4.21 1.64l3.15-3.15C17.45 2.09 14.97 1 12 1 7.7 1 3.99 3.47 2.18 7.07l3.66 2.84c.87-2.6 3.3-4.53 6.16-4.53z"/><path fill="#4285F4" d="M22.56 12.25c0-.78-.07-1.53-.2-2.25H12v4.26h5.92c-.26 1.37-1.04 2.53-2.21 3.31v2.77h3.57c2.08-1.92 3.28-4.74 3.28-8.09z"/><path fill="#FBBC05" d="M5.84 14.09c-.22-.66-.35-1.36-.35-2.09s.13-1.43.35-2.09V7.07H2.18C1.43 8.55 1 10.22 1 12s.43 3.45 1.18 4.93l2.85-2.22.81-.62z"/><path fill="#34A853" d="M12 23c2.97 0 5.46-.98 7.28-2.66l-3.57-2.77c-.98.66-2.23 1.06-3.71 1.06-2.86 0-5.29-1.93-6.16-4.53H2.18v2.84C3.99 20.53 7.7 23 12 23z"/></svg>`;

function renderProfileAndAuth(st) {
  const auth = st.auth || { signedIn: false, signingIn: false, user: null, quota: null };
  const card = $('profile-card');
  const avatar = $('profile-avatar');
  const nameEl = $('profile-name');
  const subEl = $('profile-sub');
  const banner = $('signin-banner');

  card.classList.toggle('signed-out', !auth.signedIn);
  banner.classList.toggle('visible', !auth.signedIn);

  if (auth.signingIn) {
    avatar.innerHTML = `<svg class="spin" viewBox="0 0 24 24" fill="none" stroke="#dadada" stroke-width="2.2"><path d="M21 12a9 9 0 1 1-6.219-8.56"/></svg>`;
    nameEl.textContent = 'Signing in...';
    subEl.textContent = 'Check your browser';
  } else if (auth.signedIn) {
    const u = auth.user || {};
    const dotCls = `profile-dot ${st.status || 'idle'}`;
    if (u.photoLink) {
      avatar.innerHTML = `<img class="profile-avatar-img" src="${escapeHtml(u.photoLink)}" alt="" referrerpolicy="no-referrer" onerror="this.remove();"><span class="${dotCls}"></span>`;
    } else {
      avatar.innerHTML = `${GOOGLE_G_SVG}<span class="${dotCls}"></span>`;
    }
    nameEl.textContent = u.displayName || 'Google Drive';
    subEl.textContent = u.emailAddress || `Drive / ${st.config.cloudFolder}`;
  } else {
    avatar.innerHTML = GOOGLE_G_SVG;
    nameEl.textContent = 'Sign in';
    subEl.textContent = 'Connect Google Drive';
  }

  // Update Account modal if open
  if ($('modal-account').classList.contains('open')) renderAccountModal(st);
}

function renderAccountModal(st) {
  const auth = st.auth || {};
  const u = auth.user || {};
  const q = auth.quota || null;
  const pct = q && q.limit > 0 ? Math.min(100, (q.usage / q.limit) * 100) : 0;

  const avatarHtml = u.photoLink
    ? `<img src="${escapeHtml(u.photoLink)}" referrerpolicy="no-referrer" style="width:52px;height:52px;border-radius:12px;object-fit:cover;border:1px solid var(--border-strong);">`
    : `<div style="width:52px;height:52px;border-radius:12px;background:#222;display:flex;align-items:center;justify-content:center;border:1px solid var(--border-strong);">${GOOGLE_G_SVG}</div>`;

  const quotaHtml = q && q.limit > 0
    ? `<div style="margin-top:16px;padding:14px;border-radius:10px;background:#141414;border:1px solid var(--border);">
        <div style="display:flex;justify-content:space-between;font-size:12px;">
          <span style="color:var(--text-muted);">Google Drive Storage</span>
          <strong style="color:var(--text-bright);">${formatBytes(q.usage)} / ${formatBytes(q.limit)}</strong>
        </div>
        <div class="quota-bar-track"><div class="quota-bar-fill" style="width:${pct.toFixed(1)}%;"></div></div>
        <div style="font-size:11.5px;color:var(--text-dim);">Hydra Cloud Saves folder (<code>${escapeHtml(st.config.cloudFolder)}</code>): ${formatBytes(st.totalCloudBytes)}</div>
      </div>`
    : `<div style="margin-top:14px;font-size:12.5px;color:var(--text-muted);">Connected to Google Drive folder <strong>${escapeHtml(st.config.cloudFolder)}</strong> (${formatBytes(st.totalCloudBytes)} synced).</div>`;

  $('account-modal-body').innerHTML = `
    <div style="display:flex;align-items:center;gap:14px;">
      ${avatarHtml}
      <div style="min-width:0;flex:1;">
        <div style="font-size:16px;font-weight:700;color:var(--text-bright);">${escapeHtml(u.displayName || 'Google Account')}</div>
        <div style="font-size:12.5px;color:var(--text-muted);margin-top:2px;">${escapeHtml(u.emailAddress || 'Connected via Rclone OAuth')}</div>
      </div>
      <span class="badge badge-synced">Connected</span>
    </div>
    ${quotaHtml}
    <div style="margin-top:14px;">
      <button class="btn btn-sm" id="btn-account-open-drive" style="width:100%;">Open ${escapeHtml(st.config.cloudFolder)} in Google Drive</button>
    </div>
  `;
  const openBtn = $('btn-account-open-drive');
  if (openBtn) openBtn.addEventListener('click', () => apiPost('/api/open-drive', {}));
}

function renderAll(st) {
  currentState = st;
  renderProfileAndAuth(st);

  // Status indicators
  const dot = $('status-dot');
  dot.className = `dot ${st.status || 'idle'}`;
  $('status-text').textContent = st.statusText || 'Watching Hydra Launcher';

  const syncing = !!(st.syncProgress && st.syncProgress.active) || !!(st.auth && st.auth.signingIn);
  const signedIn = !!(st.auth && st.auth.signedIn);
  $('sync-bar').classList.toggle('active', syncing);
  $('btn-sync-all').disabled = syncing || !signedIn;
  $('btn-pull').disabled = syncing || !signedIn;
  $('sync-all-icon').classList.toggle('spin', syncing);

  // Hydra connection card
  const hDot = $('hydra-dot');
  hDot.className = `dot ${st.hydraRunning ? (st.activeGame ? 'playing' : 'idle') : ''}`;
  $('hydra-state-text').textContent = st.activeGame
    ? `Playing ${st.activeGame.displayName}`
    : (st.hydraRunning ? 'Connected' : 'Not running');

  // Stats
  const nonEmuGames = st.games.filter((g) => !g.isEmulatorBucket);
  const instGames = nonEmuGames.filter((g) => g.installed);
  const uninstGames = nonEmuGames.filter((g) => !g.installed);
  const backedGames = st.games.filter((g) => g.hasBackup);

  $('nav-game-count').textContent = st.games.length;
  $('stat-games').textContent = `${st.protectedCount} backed up`;
  const statSub = $('stat-games').nextElementSibling;
  if (statSub) statSub.textContent = `${instGames.length} installed • ${uninstGames.length} not installed`;

  $('pill-all-cnt').textContent = `(${st.games.length})`;
  $('pill-inst-cnt').textContent = `(${instGames.length})`;
  $('pill-uninst-cnt').textContent = `(${uninstGames.length})`;
  $('pill-backed-cnt').textContent = `(${backedGames.length})`;

  $('stat-size').textContent = formatBytes(st.totalCloudBytes);
  $('stat-folder').textContent = `My Drive / ${st.config.cloudFolder}`;
  $('stat-last').textContent = timeAgo(st.lastSyncAt);
  $('stat-retention').textContent = `${st.config.retentionFull} snapshot${st.config.retentionFull === 1 ? '' : 's'} per game`;
  $('stat-autosync-label').textContent = st.config.autoSyncOnExit ? 'Enabled' : 'Paused';
  $('quick-autosync').checked = !!st.config.autoSyncOnExit;

  // Settings
  $('set-autosync').checked = !!st.config.autoSyncOnExit;
  $('set-startup').checked = !!st.config.startWithWindows;
  $('set-retention').value = String(st.config.retentionFull || 3);
  const cidBadge = $('client-id-badge');
  if (st.config.hasCustomClientId) {
    cidBadge.className = 'badge badge-synced';
    cidBadge.textContent = 'Personal Fast Key';
  } else {
    cidBadge.className = 'badge badge-pending';
    cidBadge.textContent = 'Shared API Key';
  }
  if (st.manifestCount > 0) $('manifest-count').textContent = st.manifestCount.toLocaleString();

  renderSidebarGames();
  renderGamesGrid();
  renderLogs();
  if (currentView === 'detail' && selectedGameName) renderDetailView(selectedGameName);
}

let sidebarUninstalledExpanded = false;

function renderSidebarRow(g) {
  const active = currentView === 'detail' && selectedGameName === g.name;
  const iconSrc = g.iconUrl || g.coverUrl;
  const thumb = iconSrc
    ? `<div class="sidebar-game-thumb"><img src="${escapeHtml(iconSrc)}" alt="" loading="lazy" onerror="this.parentNode.textContent='${escapeHtml(monogram(g.displayName))}'"></div>`
    : `<div class="sidebar-game-thumb">${escapeHtml(monogram(g.displayName))}</div>`;

  return `
    <button class="sidebar-game-item ${active ? 'active' : ''}" data-game="${escapeHtml(g.name)}">
      ${thumb}
      <span class="sidebar-game-name">${escapeHtml(g.displayName)}</span>
      <span class="sync-tiny-dot ${g.hasBackup ? '' : 'pending'}" title="${g.hasBackup ? 'Backed up on Google Drive' : 'Not backed up yet'}"></span>
    </button>
  `;
}

function renderSidebarGames() {
  if (!currentState) return;
  const container = $('sidebar-games');
  const installed = currentState.games.filter((g) => !g.isEmulatorBucket && g.installed);
  const uninstalled = currentState.games.filter((g) => !g.isEmulatorBucket && !g.installed);
  const emu = currentState.games.filter((g) => g.isEmulatorBucket);

  let html = '';
  if (installed.length > 0) {
    html += `<div class="sidebar-group-label" data-group="installed"><span>Installed (${installed.length})</span></div>`;
    html += installed.map(renderSidebarRow).join('');
  }
  if (emu.length > 0) {
    html += `<div class="sidebar-group-label" data-group="emu"><span>Emulator Saves (${emu.length})</span></div>`;
    html += emu.map(renderSidebarRow).join('');
  }
  if (uninstalled.length > 0) {
    html += `<div class="sidebar-group-label" id="toggle-uninstalled-sidebar"><span>Not Installed (${uninstalled.length})</span><span>${sidebarUninstalledExpanded ? '▾' : '▸'}</span></div>`;
    if (sidebarUninstalledExpanded) {
      html += uninstalled.map(renderSidebarRow).join('');
    }
  }

  container.innerHTML = html;

  const toggleBtn = $('toggle-uninstalled-sidebar');
  if (toggleBtn) {
    toggleBtn.addEventListener('click', () => {
      sidebarUninstalledExpanded = !sidebarUninstalledExpanded;
      renderSidebarGames();
    });
  }

  container.querySelectorAll('.sidebar-game-item').forEach((btn) => {
    btn.addEventListener('click', () => switchView('detail', btn.dataset.game));
  });
}

function buildGameCardHtml(g, syncing, signedIn) {
  const isThisSyncing = syncing && (currentState.syncProgress.target === g.name || currentState.syncProgress.target === 'all');
  let badgeHtml;
  if (g.isEmulatorBucket) {
    badgeHtml = `<span class="badge badge-emu">Emulator Saves</span>`;
  } else if (g.hasBackup) {
    badgeHtml = `<span class="badge badge-synced">Synced</span>`;
  } else if (g.installed) {
    badgeHtml = `<span class="badge badge-installed">Installed</span>`;
  } else {
    badgeHtml = `<span class="badge badge-pending">Not Installed</span>`;
  }

  const coverHtml = g.coverUrl
    ? `<img class="game-cover-img" src="${escapeHtml(g.coverUrl)}" alt="${escapeHtml(g.displayName)}" loading="lazy" onerror="this.style.display='none';this.nextElementSibling.style.display='flex';">
       <div class="game-cover-fallback" style="display:none;"><div class="game-cover-fallback-mono">${escapeHtml(monogram(g.displayName))}</div><div class="game-cover-fallback-tag">${g.isEmulatorBucket ? 'Emulator Bucket' : 'Cloud Save'}</div></div>`
    : `<div class="game-cover-fallback"><div class="game-cover-fallback-mono">${escapeHtml(monogram(g.displayName))}</div><div class="game-cover-fallback-tag">${g.isEmulatorBucket ? 'Emulator Bucket' : 'Cloud Save'}</div></div>`;

  const metaLeft = g.hasBackup
    ? `${formatBytes(g.totalSize)} • ${g.snapshots.length} snap${g.snapshots.length === 1 ? '' : 's'}`
    : (g.playTimeHours > 0 ? `${g.playTimeHours}h played` : (g.installed ? 'Installed on PC' : 'Not installed'));
  const metaRight = g.hasBackup ? timeAgo(g.lastBackupAt) : (g.installed ? 'Ready' : 'Hydra');

  const uploadLabel = isThisSyncing ? 'Uploading...' : (g.hasBackup ? 'Sync Save' : 'Upload Save');
  const uploadIcon = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2"><path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4"/><polyline points="17 8 12 3 7 8"/><line x1="12" y1="3" x2="12" y2="15"/></svg>`;

  return `
    <div class="game-card" data-game="${escapeHtml(g.name)}">
      <div class="game-cover-wrap">
        ${coverHtml}
        <div class="game-cover-vignette"></div>
        <div class="cover-badge-top">${badgeHtml}</div>
      </div>
      <div class="game-card-body">
        <div class="game-card-title" title="${escapeHtml(g.displayName)}">${escapeHtml(g.displayName)}</div>
        <div class="game-card-meta">
          <span>${escapeHtml(metaLeft)}</span>
          <span>${escapeHtml(metaRight)}</span>
        </div>
        <div class="game-card-actions">
          <button class="card-action-btn ${g.hasBackup ? '' : 'primary'} js-quick-sync" data-game="${escapeHtml(g.name)}" ${syncing || !signedIn ? 'disabled' : ''}>
            ${uploadIcon} ${uploadLabel}
          </button>
          ${g.hasBackup ? `<button class="card-action-btn js-card-details" data-game="${escapeHtml(g.name)}" style="flex:0 0 auto;">Versions</button>` : ''}
        </div>
      </div>
    </div>
  `;
}

function renderGamesGrid() {
  if (!currentState) return;
  const container = $('games-container');
  const q = searchQuery.trim().toLowerCase();
  const syncing = !!(currentState.syncProgress && currentState.syncProgress.active);
  const signedIn = !!(currentState.auth && currentState.auth.signedIn);

  const filtered = currentState.games.filter((g) => {
    if (activeFilter === 'installed' && (g.isEmulatorBucket || !g.installed)) return false;
    if (activeFilter === 'uninstalled' && (g.isEmulatorBucket || g.installed)) return false;
    if (activeFilter === 'backedup' && !g.hasBackup) return false;
    if (activeFilter === 'emu' && !g.isEmulatorBucket) return false;
    if (q && !g.displayName.toLowerCase().includes(q) && !g.name.toLowerCase().includes(q)) return false;
    return true;
  });

  if (filtered.length === 0) {
    container.innerHTML = `<div class="empty-state">No matching games found. Try a different search or click <strong>+ Add Game</strong> to track any game manually.</div>`;
    return;
  }

  let html = '';
  if (activeFilter === 'all') {
    const installed = filtered.filter((g) => !g.isEmulatorBucket && g.installed);
    const uninstalled = filtered.filter((g) => !g.isEmulatorBucket && !g.installed);
    const emu = filtered.filter((g) => g.isEmulatorBucket);

    if (installed.length > 0) {
      html += `
        <div class="library-section">
          <div class="library-section-head">
            <div class="library-section-title">
              <span class="dot idle"></span>
              <span>Installed on This PC</span>
              <span class="library-section-count">${installed.length}</span>
            </div>
          </div>
          <div class="games-grid">${installed.map((g) => buildGameCardHtml(g, syncing, signedIn)).join('')}</div>
        </div>
      `;
    }
    if (emu.length > 0) {
      html += `
        <div class="library-section">
          <div class="library-section-head">
            <div class="library-section-title">
              <span class="dot" style="background:var(--blue);"></span>
              <span>Emulator &amp; Achievement Saves</span>
              <span class="library-section-count">${emu.length}</span>
            </div>
          </div>
          <div class="games-grid">${emu.map((g) => buildGameCardHtml(g, syncing, signedIn)).join('')}</div>
        </div>
      `;
    }
    if (uninstalled.length > 0) {
      html += `
        <div class="library-section">
          <div class="library-section-head">
            <div class="library-section-title">
              <span class="dot"></span>
              <span>Hydra Account — Not Installed</span>
              <span class="library-section-count">${uninstalled.length}</span>
            </div>
          </div>
          <div class="games-grid">${uninstalled.map((g) => buildGameCardHtml(g, syncing, signedIn)).join('')}</div>
        </div>
      `;
    }
  } else {
    html = `<div class="games-grid">${filtered.map((g) => buildGameCardHtml(g, syncing, signedIn)).join('')}</div>`;
  }

  container.innerHTML = html;

  container.querySelectorAll('.game-card').forEach((card) => {
    card.addEventListener('click', (e) => {
      if (e.target.closest('.js-quick-sync')) return;
      switchView('detail', card.dataset.game);
    });
  });

  container.querySelectorAll('.js-quick-sync').forEach((btn) => {
    btn.addEventListener('click', (e) => {
      e.stopPropagation();
      apiPost('/api/sync', { game: btn.dataset.game });
    });
  });

  container.querySelectorAll('.js-card-details').forEach((btn) => {
    btn.addEventListener('click', (e) => {
      e.stopPropagation();
      switchView('detail', btn.dataset.game);
    });
  });
}

function renderDetailView(gameName) {
  if (!currentState) return;
  const g = currentState.games.find((x) => x.name === gameName);
  if (!g) { switchView('library'); return; }

  const syncing = !!(currentState.syncProgress && currentState.syncProgress.active);
  const heroImg = g.heroUrl || g.coverUrl;
  const latestSnap = g.snapshots[0] || null;
  const firstFile = g.files[0] ? g.files[0].path : null;

  const snapsHtml = g.snapshots.length > 0
    ? g.snapshots.map((s, idx) => `
        <div class="snapshot-row">
          <div>
            <div style="font-weight:600;color:var(--text-bright);font-size:13px;">
              ${idx === 0 ? 'Latest Cloud Snapshot' : `Snapshot #${g.snapshots.length - idx}`}
            </div>
            <div style="font-size:11.5px;color:var(--text-muted);margin-top:2px;">
              ${escapeHtml(formatDateTime(s.when))} • ${formatBytes(s.archiveSize)} • ${s.filesCount} file${s.filesCount === 1 ? '' : 's'}
            </div>
          </div>
          <button class="btn btn-sm js-restore-snap" data-game="${escapeHtml(g.name)}" data-snap="${escapeHtml(s.name)}" ${syncing ? 'disabled' : ''}>
            Restore
          </button>
        </div>
      `).join('')
    : `<div class="empty-state" style="padding:26px;">No backups yet. Click <strong>Backup to Drive</strong> above to create your first snapshot.</div>`;

  const filesHtml = g.files.length > 0
    ? g.files.map((f) => `
        <div class="file-row">
          <span class="file-path" title="${escapeHtml(f.path)}">${escapeHtml(f.path)}</span>
          <span style="font-size:11px;color:var(--text-dim);flex-shrink:0;">${formatBytes(f.size)}</span>
        </div>
      `).join('')
    : `<div style="font-size:12.5px;color:var(--text-dim);padding:8px 0;">Save file paths will appear here after the first backup.</div>`;

  $('view-detail').innerHTML = `
    <div class="hero-header">
      ${heroImg ? `<img class="hero-bg" src="${escapeHtml(heroImg)}" alt="" onerror="this.style.display='none'">` : ''}
      <div class="hero-overlay"></div>
      <div class="hero-top">
        <button class="btn btn-sm" id="btn-back-lib" style="background:rgba(18,18,18,0.75);backdrop-filter:blur(6px);">
          ← Library
        </button>
        ${g.hasBackup ? `<span class="badge badge-synced">Synced on Google Drive</span>` : `<span class="badge badge-pending">Not Synced Yet</span>`}
      </div>
      <div class="hero-bottom">
        <div>
          <div class="hero-title">${escapeHtml(g.displayName)}</div>
          <div class="hero-sub">${escapeHtml(g.subtitle)}</div>
        </div>
      </div>
    </div>

    <div class="hydra-action-bar">
      <div class="action-bar-info">
        <div>Last backup: <strong>${timeAgo(g.lastBackupAt)}</strong></div>
        <div>Storage: <strong>${formatBytes(g.totalSize)}</strong></div>
        <div>Snapshots: <strong>${g.snapshots.length} / ${currentState.config.retentionFull}</strong></div>
      </div>
      <div class="action-bar-btns">
        ${firstFile ? `<button class="btn btn-sm" id="btn-detail-folder">Open Folder</button>` : ''}
        ${latestSnap ? `<button class="btn btn-sm" id="btn-detail-restore-latest" ${syncing ? 'disabled' : ''}>Restore Latest</button>` : ''}
        ${!g.isEmulatorBucket ? `<button class="btn btn-danger btn-sm" id="btn-detail-untrack">Untrack</button>` : ''}
        <button class="btn btn-primary btn-sm" id="btn-detail-sync" ${syncing ? 'disabled' : ''}>
          ${syncing ? 'Syncing...' : 'Backup to Drive'}
        </button>
      </div>
    </div>

    <div class="detail-grid">
      <div class="panel">
        <div class="panel-title">Version History</div>
        <div class="panel-desc">Roll back to any saved snapshot stored in Google Drive.</div>
        ${snapsHtml}
      </div>
      <div class="panel">
        <div class="panel-title">Protected Save Files (${g.totalFilesCount})</div>
        <div class="panel-desc">Files automatically captured for this game.</div>
        <div style="max-height:340px;overflow-y:auto;">${filesHtml}</div>
      </div>
    </div>
  `;

  $('btn-back-lib').addEventListener('click', () => switchView('library'));
  $('btn-detail-sync').addEventListener('click', () => apiPost('/api/sync', { game: g.name }));

  const folderBtn = $('btn-detail-folder');
  if (folderBtn && firstFile) {
    folderBtn.addEventListener('click', () => apiPost('/api/games/open-folder', { path: firstFile }));
  }

  const restoreLatestBtn = $('btn-detail-restore-latest');
  if (restoreLatestBtn && latestSnap) {
    restoreLatestBtn.addEventListener('click', async () => {
      if (!confirm(`Restore "${g.displayName}" from the latest snapshot (${formatDateTime(latestSnap.when)})?\n\nThis overwrites your current local save files.`)) return;
      await apiPost('/api/restore', { game: g.name, backup: latestSnap.name });
    });
  }

  const untrackBtn = $('btn-detail-untrack');
  if (untrackBtn) {
    untrackBtn.addEventListener('click', async () => {
      await apiPost('/api/games/remove', { name: g.name });
      switchView('library');
    });
  }

  $('view-detail').querySelectorAll('.js-restore-snap').forEach((btn) => {
    btn.addEventListener('click', async () => {
      if (!confirm(`Restore "${g.displayName}" from this snapshot?\n\nThis overwrites your current local save files.`)) return;
      await apiPost('/api/restore', { game: btn.dataset.game, backup: btn.dataset.snap });
    });
  });
}

function renderLogs() {
  if (!currentState) return;
  const list = $('log-list');
  if (!currentState.logs || currentState.logs.length === 0) {
    list.innerHTML = `<div class="empty-state">No sync activity yet.</div>`;
    return;
  }
  list.innerHTML = currentState.logs.map((l) => `
    <div class="log-item">
      <span class="log-time">${escapeHtml(formatDateTime(l.ts))}</span>
      <span class="log-tag ${escapeHtml(l.level)}">${escapeHtml(l.level)}</span>
      <span class="log-msg">${escapeHtml(l.message)}</span>
    </div>
  `).join('');
}

// Navigation
document.querySelectorAll('.nav-item').forEach((btn) => {
  btn.addEventListener('click', () => switchView(btn.dataset.view));
});

// Filters
document.querySelectorAll('.pill').forEach((p) => {
  p.addEventListener('click', () => {
    document.querySelectorAll('.pill').forEach((x) => x.classList.remove('active'));
    p.classList.add('active');
    activeFilter = p.dataset.filter;
    renderGamesGrid();
  });
});

$('filter-search').addEventListener('input', (e) => {
  searchQuery = e.target.value;
  $('filter-search-clear').classList.toggle('visible', searchQuery.length > 0);
  renderGamesGrid();
});

$('filter-search-clear').addEventListener('click', () => {
  searchQuery = '';
  $('filter-search').value = '';
  $('filter-search-clear').classList.remove('visible');
  $('filter-search').focus();
  renderGamesGrid();
});

$('btn-refresh-hydra').addEventListener('click', async () => {
  await apiPost('/api/hydra/refresh', {});
  showToast('Hydra Library Refreshed', 'Synced your latest installed & account games from Hydra Launcher.', 'info');
});

// Top-left Google Profile / Sign In card
$('profile-card').addEventListener('click', () => {
  if (!currentState) return;
  if (currentState.auth && currentState.auth.signingIn) return;
  if (currentState.auth && currentState.auth.signedIn) {
    renderAccountModal(currentState);
    $('modal-account').classList.add('open');
  } else {
    apiPost('/api/auth/signin', {});
  }
});

$('btn-banner-signin').addEventListener('click', () => apiPost('/api/auth/signin', {}));
$('close-account').addEventListener('click', () => $('modal-account').classList.remove('open'));
$('modal-account').addEventListener('click', (e) => { if (e.target.id === 'modal-account') $('modal-account').classList.remove('open'); });
$('btn-switch-account').addEventListener('click', () => {
  $('modal-account').classList.remove('open');
  apiPost('/api/auth/signin', {});
});
$('btn-sign-out').addEventListener('click', async () => {
  if (!confirm('Sign out of Google Drive?\n\nYour local game saves and backups on this PC will NOT be deleted.')) return;
  $('modal-account').classList.remove('open');
  await apiPost('/api/auth/signout', {});
});

// Global buttons
$('btn-sync-all').addEventListener('click', () => apiPost('/api/sync', {}));
$('btn-pull').addEventListener('click', () => apiPost('/api/pull', {}));
$('btn-open-drive').addEventListener('click', () => apiPost('/api/open-drive', {}));
$('btn-open-ludusavi').addEventListener('click', () => apiPost('/api/open-ludusavi', {}));
$('btn-launch-hydra').addEventListener('click', () => apiPost('/api/open-hydra', {}));

// Settings
$('quick-autosync').addEventListener('change', (e) => apiPost('/api/settings', { autoSyncOnExit: e.target.checked }));
$('set-autosync').addEventListener('change', (e) => apiPost('/api/settings', { autoSyncOnExit: e.target.checked }));
$('set-startup').addEventListener('change', async (e) => {
  await apiPost('/api/settings', { startWithWindows: e.target.checked });
  showToast('Startup Updated', e.target.checked ? 'Hydra Cloud will start silently with Windows.' : 'Removed from Windows Startup.', 'info');
});
$('set-retention').addEventListener('change', async (e) => {
  await apiPost('/api/settings', { retentionFull: parseInt(e.target.value, 10) });
  showToast('Retention Updated', `Keeping up to ${e.target.value} snapshots per game.`, 'info');
});
$('btn-save-gdrive').addEventListener('click', async () => {
  const id = $('set-gdrive-id').value.trim();
  const secret = $('set-gdrive-secret').value.trim();
  if (!id || !secret) {
    showToast('Missing Fields', 'Enter both Client ID and Client Secret.', 'error');
    return;
  }
  const r = await apiPost('/api/settings', { gdriveClientId: id, gdriveClientSecret: secret, reconnect: true });
  if (r.ok) {
    $('set-gdrive-id').value = '';
    $('set-gdrive-secret').value = '';
  } else {
    showToast('Error', r.error || 'Could not save credentials.', 'error');
  }
});

// Add Game Modal
function openAddModal() {
  $('modal-add').classList.add('open');
  $('db-search-input').focus();
}
function closeAddModal() { $('modal-add').classList.remove('open'); }

$('btn-open-add').addEventListener('click', openAddModal);
$('sidebar-add-btn').addEventListener('click', openAddModal);
$('close-add').addEventListener('click', closeAddModal);
$('cancel-custom').addEventListener('click', closeAddModal);
$('modal-add').addEventListener('click', (e) => { if (e.target.id === 'modal-add') closeAddModal(); });

$('btn-browse-folder').addEventListener('click', async () => {
  if (!window.hydraApp || !window.hydraApp.pickFolder) return;
  const folder = await window.hydraApp.pickFolder();
  if (folder) $('custom-game-path').value = folder;
});

document.querySelectorAll('.tab-btn').forEach((btn) => {
  btn.addEventListener('click', () => {
    document.querySelectorAll('.tab-btn').forEach((b) => b.classList.remove('active'));
    btn.classList.add('active');
    const isCustom = btn.dataset.tab === 'custom';
    $('tab-db').style.display = isCustom ? 'none' : 'block';
    $('tab-custom').style.display = isCustom ? 'block' : 'none';
    $('add-modal-footer').style.display = isCustom ? 'flex' : 'none';
  });
});

let searchTimer = null;
$('db-search-input').addEventListener('input', (e) => {
  clearTimeout(searchTimer);
  const q = e.target.value.trim();
  const box = $('db-search-results');
  if (q.length < 2) {
    box.innerHTML = `<div style="color:var(--text-dim);font-size:12.5px;padding:12px 4px;">Type at least 2 characters to search...</div>`;
    return;
  }
  searchTimer = setTimeout(async () => {
    const res = await fetch(`/api/search?q=${encodeURIComponent(q)}`).then((r) => r.json());
    if (!res.results || res.results.length === 0) {
      box.innerHTML = `<div style="color:var(--text-dim);font-size:12.5px;padding:12px 4px;">No matches found. Try the <strong>Custom Save Folder</strong> tab!</div>`;
      return;
    }
    box.innerHTML = res.results.map((item) => `
      <div class="search-result-item" data-title="${escapeHtml(item.title)}">
        ${item.capsuleUrl ? `<img class="search-thumb" src="${escapeHtml(item.capsuleUrl)}" alt="" onerror="this.style.display='none'">` : ''}
        <span style="font-weight:600;font-size:13px;color:var(--text-bright);flex:1;">${escapeHtml(item.title)}</span>
        <span class="badge badge-pending">+ Track</span>
      </div>
    `).join('');
    box.querySelectorAll('.search-result-item').forEach((row) => {
      row.addEventListener('click', async () => {
        await apiPost('/api/games/add', { name: row.dataset.title });
        closeAddModal();
        $('db-search-input').value = '';
      });
    });
  }, 110);
});

$('save-custom').addEventListener('click', async () => {
  const name = $('custom-game-name').value.trim();
  const folder = $('custom-game-path').value.trim();
  if (!name || !folder) {
    showToast('Missing Info', 'Enter both a game title and its save folder path.', 'error');
    return;
  }
  const r = await apiPost('/api/games/add', { name, customPaths: [folder] });
  if (r.ok) {
    $('custom-game-name').value = '';
    $('custom-game-path').value = '';
    closeAddModal();
  } else {
    showToast('Error', r.error || 'Could not add game.', 'error');
  }
});

// Live SSE stream
function connectEvents() {
  const es = new EventSource('/api/events');
  es.addEventListener('state', (e) => {
    try { renderAll(JSON.parse(e.data)); } catch {}
  });
  es.addEventListener('toast', (e) => {
    try {
      const t = JSON.parse(e.data);
      showToast(t.title, t.body, t.type);
    } catch {}
  });
  es.onerror = () => {
    es.close();
    setTimeout(connectEvents, 2500);
  };
}

setInterval(() => { if (currentState) renderAll(currentState); }, 30000);
fetch('/api/state').then((r) => r.json()).then(renderAll).catch(() => {});
connectEvents();
