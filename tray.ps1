# Lightweight Windows System Tray companion for Hydra Cloud Sync
# Connects to the local Node.js daemon (127.0.0.1:47821). Left-click opens the dashboard.

$ErrorActionPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$createdNew = $false
$mutex = New-Object System.Threading.Mutex($true, 'Local\HydraCloudSync_TrayUI_Mutex', [ref]$createdNew)
if (-not $createdNew) { exit 0 }

$BaseUrl = 'http://127.0.0.1:47821'

function New-CloudIcon {
    param([string]$State = 'idle')
    $bmp = New-Object System.Drawing.Bitmap(32, 32)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $bgColor = switch ($State) {
        'playing' { [System.Drawing.Color]::FromArgb(255, 16, 185, 129) }
        'syncing' { [System.Drawing.Color]::FromArgb(255, 245, 158, 11) }
        'error'   { [System.Drawing.Color]::FromArgb(255, 239, 68, 68) }
        default   { [System.Drawing.Color]::FromArgb(255, 14, 165, 233) }
    }
    $bgBrush = New-Object System.Drawing.SolidBrush($bgColor)
    $g.FillEllipse($bgBrush, 1, 1, 30, 30)

    $cloudBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.FillEllipse($cloudBrush, 6, 14, 10, 9)
    $g.FillEllipse($cloudBrush, 11, 9, 11, 12)
    $g.FillEllipse($cloudBrush, 17, 13, 9, 10)
    $g.FillRectangle($cloudBrush, 10, 17, 12, 6)

    $g.Dispose(); $bgBrush.Dispose(); $cloudBrush.Dispose()
    $icon = [System.Drawing.Icon]::FromHandle($bmp.GetHicon())
    $bmp.Dispose()
    return $icon
}

function Invoke-ApiPost {
    param([string]$Endpoint)
    try {
        Invoke-RestMethod -Uri "$BaseUrl$Endpoint" -Method Post -ContentType 'application/json' -Body '{}' -TimeoutSec 4 | Out-Null
    } catch {}
}

$icons = @{
    idle    = New-CloudIcon 'idle'
    playing = New-CloudIcon 'playing'
    syncing = New-CloudIcon 'syncing'
    error   = New-CloudIcon 'error'
}

$notify = New-Object System.Windows.Forms.NotifyIcon
$notify.Icon = $icons.idle
$notify.Text = 'Hydra Cloud Sync — Click to open dashboard'
$notify.Visible = $true

$menu = New-Object System.Windows.Forms.ContextMenuStrip

$miOpen = New-Object System.Windows.Forms.ToolStripMenuItem('Open Hydra Cloud Sync')
$miOpen.Font = New-Object System.Drawing.Font($miOpen.Font, [System.Drawing.FontStyle]::Bold)
$miStatus = New-Object System.Windows.Forms.ToolStripMenuItem('Status: Watching Hydra Launcher')
$miStatus.Enabled = $false
$miSync = New-Object System.Windows.Forms.ToolStripMenuItem('Sync All Now')
$miPull = New-Object System.Windows.Forms.ToolStripMenuItem('Pull from Google Drive')
$miDrive = New-Object System.Windows.Forms.ToolStripMenuItem('Open Google Drive Folder')
$miExit = New-Object System.Windows.Forms.ToolStripMenuItem('Exit')

[void]$menu.Items.Add($miOpen)
[void]$menu.Items.Add($miStatus)
[void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))
[void]$menu.Items.Add($miSync)
[void]$menu.Items.Add($miPull)
[void]$menu.Items.Add($miDrive)
[void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))
[void]$menu.Items.Add($miExit)
$notify.ContextMenuStrip = $menu

$miOpen.Add_Click({ Invoke-ApiPost '/api/open-ui' })
$miSync.Add_Click({ Invoke-ApiPost '/api/sync' })
$miPull.Add_Click({ Invoke-ApiPost '/api/pull' })
$miDrive.Add_Click({ Invoke-ApiPost '/api/open-drive' })
$miExit.Add_Click({
    $timer.Stop()
    Invoke-ApiPost '/api/shutdown'
    $notify.Visible = $false
    $notify.Dispose()
    [System.Windows.Forms.Application]::Exit()
})

# Left-click on tray icon immediately opens the dashboard
$notify.Add_MouseClick({
    param($s, $e)
    if ($e.Button -eq [System.Windows.Forms.MouseButtons]::Left) {
        Invoke-ApiPost '/api/open-ui'
    }
})

$script:lastStatus = 'idle'
$script:lastSyncAt = ''
$script:missCount = 0

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 3000
$timer.Add_Tick({
    try {
        $st = Invoke-RestMethod -Uri "$BaseUrl/api/state" -Method Get -TimeoutSec 2
        $script:missCount = 0
        $key = if ($icons.ContainsKey($st.status)) { $st.status } else { 'idle' }
        $notify.Icon = $icons[$key]
        $txt = if ($st.statusText) { $st.statusText } else { 'Watching Hydra Launcher' }
        $miStatus.Text = "Status: $txt"
        $tip = "Hydra Cloud Sync - $txt"
        $notify.Text = if ($tip.Length -gt 63) { $tip.Substring(0, 60) + '...' } else { $tip }

        # Native toast when a sync finishes while dashboard might be closed
        if ($script:lastStatus -eq 'syncing' -and $st.status -eq 'idle' -and $st.lastSyncAt -and $st.lastSyncAt -ne $script:lastSyncAt) {
            $notify.ShowBalloonTip(3500, 'Hydra Cloud Sync', 'Game saves synced to Google Drive.', [System.Windows.Forms.ToolTipIcon]::Info)
        } elseif ($script:lastStatus -eq 'syncing' -and $st.status -eq 'error') {
            $notify.ShowBalloonTip(4500, 'Hydra Cloud Sync', $txt, [System.Windows.Forms.ToolTipIcon]::Warning)
        }
        $script:lastStatus = $st.status
        if ($st.lastSyncAt) { $script:lastSyncAt = $st.lastSyncAt }
    } catch {
        $script:missCount++
        if ($script:missCount -ge 10) {
            # Daemon stopped cleanly; exit tray too
            $timer.Stop()
            $notify.Visible = $false
            $notify.Dispose()
            [System.Windows.Forms.Application]::Exit()
        }
    }
})

$timer.Start()
[System.Windows.Forms.Application]::Run()
$mutex.ReleaseMutex()
$mutex.Dispose()
