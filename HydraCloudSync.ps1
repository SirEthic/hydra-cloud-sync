# Hydra Cloud Sync - Free Google Drive Cloud Saves Companion for Hydra Launcher
# Uses Ludusavi + Rclone to automatically back up and sync saves to Google Drive when games exit.

param(
    [switch]$SyncNow,
    [switch]$Restore
)

$ErrorActionPreference = 'Continue'
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ConfigPath = Join-Path $ScriptDir 'config.json'
$LogPath = Join-Path $ScriptDir 'sync.log'

function Write-SyncLog {
    param([string]$Message, [string]$Level = 'INFO')
    $ts = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    $line = "[$ts] [$Level] $Message"
    try { Add-Content -Path $LogPath -Value $line -Encoding UTF8 } catch {}
    if ($SyncNow -or $Restore) { Write-Host $line }
}

function Resolve-PortableBinary($configured, $exeName, $wingetPrefix) {
    if ($configured -and $configured -ne 'auto' -and (Test-Path $configured)) { return $configured }
    $pkgRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages'
    if (Test-Path $pkgRoot) {
        $dirs = Get-ChildItem -Path $pkgRoot -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like "$wingetPrefix*" }
        foreach ($d in $dirs) {
            $found = Get-ChildItem -Path $d.FullName -Filter $exeName -Recurse -Depth 2 -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($found) { return $found.FullName }
        }
    }
    $cmd = Get-Command $exeName -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $exeName
}

function Load-Config {
    if (-not (Test-Path $ConfigPath)) {
        throw "Config file not found: $ConfigPath"
    }
    $c = Get-Content -Path $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $c.ludusaviPath = Resolve-PortableBinary $c.ludusaviPath 'ludusavi.exe' 'mtkennerly.ludusavi'
    $c.rclonePath = Resolve-PortableBinary $c.rclonePath 'rclone.exe' 'Rclone.Rclone'
    return $c
}

function Save-Config {
    param($Cfg)
    $json = $Cfg | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($ConfigPath, $json, [System.Text.UTF8Encoding]::new($false))
}

function Ensure-RcloneOnPath {
    param($Cfg)
    $rcloneDir = Split-Path -Parent $Cfg.rclonePath
    if ($rcloneDir -and ($env:PATH -notlike "*$rcloneDir*")) {
        $env:PATH = "$rcloneDir;$env:PATH"
    }
}

function Invoke-ProcessCapture {
    param(
        [string]$FilePath,
        [string[]]$Arguments
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $quoted = $Arguments | ForEach-Object {
        if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
    }
    $psi.Arguments = ($quoted -join ' ')
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    [void]$proc.Start()
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()
    $stdout = $outTask.GetAwaiter().GetResult()
    $stderr = $errTask.GetAwaiter().GetResult()
    return [PSCustomObject]@{
        ExitCode = $proc.ExitCode
        StdOut   = $stdout.Trim()
        StdErr   = $stderr.Trim()
    }
}

function Resolve-LudusaviTitle {
    param(
        $Cfg,
        [string[]]$Candidates
    )
    $clean = @()
    foreach ($c in $Candidates) {
        if ([string]::IsNullOrWhiteSpace($c)) { continue }
        $v = $c.Trim()
        if ($v.Length -lt 2) { continue }
        if ($clean -notcontains $v) { $clean += $v }
    }

    # Pass 1: normalized match (high accuracy)
    foreach ($cand in $clean) {
        $res = Invoke-ProcessCapture -FilePath $Cfg.ludusaviPath -Arguments @('--no-manifest-update', 'find', '--backup', '--normalized', $cand)
        if ($res.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($res.StdOut)) {
            $match = ($res.StdOut -split "`r?`n" | Where-Object { $_.Trim() -ne '' } | Select-Object -First 1).Trim()
            if ($match) {
                Write-SyncLog "Matched game '$cand' -> '$match' (normalized)"
                return $match
            }
        }
    }

    # Pass 2: fuzzy match fallback
    foreach ($cand in $clean) {
        $res = Invoke-ProcessCapture -FilePath $Cfg.ludusaviPath -Arguments @('--no-manifest-update', 'find', '--backup', '--fuzzy', $cand)
        if ($res.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($res.StdOut)) {
            $match = ($res.StdOut -split "`r?`n" | Where-Object { $_.Trim() -ne '' } | Select-Object -First 1).Trim()
            if ($match) {
                Write-SyncLog "Matched game '$cand' -> '$match' (fuzzy)"
                return $match
            }
        }
    }

    return $null
}

function Invoke-CloudBackup {
    param(
        $Cfg,
        [string[]]$GameNames
    )
    Ensure-RcloneOnPath $Cfg
    $targets = New-Object System.Collections.Generic.List[string]
    foreach ($g in $GameNames) {
        if (-not [string]::IsNullOrWhiteSpace($g) -and -not $targets.Contains($g)) {
            $targets.Add($g)
        }
    }
    foreach ($b in $Cfg.emulatorSaveBuckets) {
        if (-not [string]::IsNullOrWhiteSpace($b) -and -not $targets.Contains($b)) {
            $targets.Add($b)
        }
    }

    if ($targets.Count -eq 0) {
        return [PSCustomObject]@{ Success = $false; Conflict = $false; Summary = 'No games configured to sync.' }
    }

    Write-SyncLog ("Starting Ludusavi backup + Google Drive sync for: " + ($targets -join ', '))
    $args = @('--no-manifest-update', 'backup', '--force') + $targets.ToArray()
    $res = Invoke-ProcessCapture -FilePath $Cfg.ludusaviPath -Arguments $args

    $combined = ($res.StdOut + "`n" + $res.StdErr).Trim()
    if ($combined) {
        foreach ($line in ($combined -split "`r?`n")) {
            if ($line.Trim()) { Write-SyncLog "  $line" }
        }
    }

    if ($res.ExitCode -eq 0) {
        $gamesLine = ($res.StdOut -split "`r?`n" | Where-Object { $_ -match '^\s*Games:' } | Select-Object -Last 1)
        $sizeLine = ($res.StdOut -split "`r?`n" | Where-Object { $_ -match '^\s*Size:' } | Select-Object -Last 1)
        $summary = if ($gamesLine -or $sizeLine) {
            ("Synced to Google Drive (" + ($gamesLine.Trim()) + ", " + ($sizeLine.Trim()) + ")")
        } else {
            "Saves synced to Google Drive ($($Cfg.cloudFolder))."
        }
        Write-SyncLog $summary
        return [PSCustomObject]@{ Success = $true; Conflict = $false; Summary = $summary }
    } else {
        $isConflict = $combined -match 'conflict|Cloud changes|differ'
        $errSummary = if ($isConflict) {
            "Cloud conflict detected! Open Ludusavi or Restore from Google Drive to choose which save to keep."
        } else {
            "Sync failed (exit $($res.ExitCode)). Check sync.log for details."
        }
        Write-SyncLog $errSummary 'ERROR'
        return [PSCustomObject]@{ Success = $false; Conflict = $isConflict; Summary = $errSummary }
    }
}

function Invoke-CloudDownload {
    param($Cfg)
    Ensure-RcloneOnPath $Cfg
    Write-SyncLog "Downloading latest backups from Google Drive ($($Cfg.cloudFolder))..."
    $res = Invoke-ProcessCapture -FilePath $Cfg.ludusaviPath -Arguments @('--no-manifest-update', 'cloud', 'download', '--force')
    $combined = ($res.StdOut + "`n" + $res.StdErr).Trim()
    if ($combined) { Write-SyncLog $combined }
    if ($res.ExitCode -eq 0) {
        Write-SyncLog "Cloud download complete."
        return [PSCustomObject]@{ Success = $true; Summary = "Downloaded latest saves from Google Drive. Use Ludusavi's Restore tab to apply them." }
    } else {
        Write-SyncLog "Cloud download failed (exit $($res.ExitCode))." 'ERROR'
        return [PSCustomObject]@{ Success = $false; Summary = "Download failed (exit $($res.ExitCode)). Check sync.log." }
    }
}

# Handle CLI one-shot modes (used by Sync-Now.bat and Restore-From-GDrive.bat)
$cfg = Load-Config
if ($SyncNow) {
    $allGames = @($cfg.trackedGames)
    $result = Invoke-CloudBackup -Cfg $cfg -GameNames $allGames
    if (-not $result.Success) { exit 1 }
    exit 0
}
if ($Restore) {
    $dl = Invoke-CloudDownload -Cfg $cfg
    if ($dl.Success) {
        Start-Process -FilePath $cfg.ludusaviPath
        exit 0
    }
    exit 1
}

# --- Windows System Tray Companion Mode ---
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName Microsoft.VisualBasic

# Single-instance mutex
$createdNew = $false
$mutex = New-Object System.Threading.Mutex($true, 'Local\HydraCloudSync_Tray_Mutex', [ref]$createdNew)
if (-not $createdNew) {
    [System.Windows.Forms.MessageBox]::Show(
        "Hydra Cloud Sync is already running in your system tray (bottom-right near the clock).",
        "Hydra Cloud Sync",
        [System.Windows.Forms.MessageBoxButtons]::OK,
        [System.Windows.Forms.MessageBoxIcon]::Information
    ) | Out-Null
    exit 0
}

function New-TrayIcon {
    param([string]$State = 'Idle')
    $bmp = New-Object System.Drawing.Bitmap(32, 32)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $bgColor = switch ($State) {
        'Playing' { [System.Drawing.Color]::FromArgb(255, 34, 139, 94) }   # Emerald green
        'Syncing' { [System.Drawing.Color]::FromArgb(255, 234, 138, 0) }   # Amber orange
        'Error'   { [System.Drawing.Color]::FromArgb(255, 200, 45, 45) }   # Red
        default   { [System.Drawing.Color]::FromArgb(255, 37, 99, 235) }   # Cloud blue
    }
    $bgBrush = New-Object System.Drawing.SolidBrush($bgColor)
    $g.FillEllipse($bgBrush, 1, 1, 30, 30)

    # Draw a crisp white cloud shape
    $cloudBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.FillEllipse($cloudBrush, 6, 14, 10, 9)
    $g.FillEllipse($cloudBrush, 11, 9, 11, 12)
    $g.FillEllipse($cloudBrush, 17, 13, 9, 10)
    $g.FillRectangle($cloudBrush, 10, 17, 12, 6)

    $g.Dispose()
    $bgBrush.Dispose()
    $cloudBrush.Dispose()

    $hIcon = $bmp.GetHicon()
    $icon = [System.Drawing.Icon]::FromHandle($hIcon)
    $bmp.Dispose()
    return $icon
}

function Get-GameCandidatesFromExe {
    param([string]$ExePath, [string]$WindowTitle)
    $cands = New-Object System.Collections.Generic.List[string]

    if (-not [string]::IsNullOrWhiteSpace($WindowTitle)) {
        $wt = ($WindowTitle -replace '\s*\((DX11|DX12|Vulkan|64-bit|32-bit)\)\s*$', '').Trim()
        if ($wt.Length -ge 2) { $cands.Add($wt) }
    }

    if (-not [string]::IsNullOrWhiteSpace($ExePath)) {
        $genericFolders = @('bin', 'binaries', 'win64', 'win32', 'x64', 'x86', 'release', 'shipping', 'game', 'games', 'engine', 'retail', 'program files', 'program files (x86)', 'steamapps', 'common', 'downloads', 'hydra', 'desktop')
        $dir = Split-Path -Parent $ExePath
        for ($i = 0; $i -lt 4 -and $dir; $i++) {
            $leaf = Split-Path -Leaf $dir
            if ($leaf -and ($genericFolders -notcontains $leaf.ToLowerInvariant())) {
                $cleanFolder = ($leaf -replace '\s*[\[\(].*?[\]\)]\s*', ' ' -replace '\s+', ' ').Trim()
                if ($cleanFolder.Length -ge 2 -and -not $cands.Contains($cleanFolder)) {
                    $cands.Add($cleanFolder)
                }
            }
            $parent = Split-Path -Parent $dir
            if ($parent -eq $dir) { break }
            $dir = $parent
        }

        $exeBase = [System.IO.Path]::GetFileNameWithoutExtension($ExePath)
        $cleanExe = ($exeBase -replace '(-Win64-Shipping|-Win32-Shipping|_x64|_dx12|_dx11|_plus|_shipping)$', '' -replace '[_-]+', ' ').Trim()
        if ($cleanExe.Length -ge 2 -and -not $cands.Contains($cleanExe)) {
            $cands.Add($cleanExe)
        }
    }

    return $cands.ToArray()
}

function Get-StartupShortcutPath {
    return (Join-Path ([Environment]::GetFolderPath('Startup')) 'HydraCloudSync.lnk')
}

function Set-StartupEnabled {
    param([bool]$Enable)
    $lnk = Get-StartupShortcutPath
    if ($Enable) {
        $ws = New-Object -ComObject WScript.Shell
        $sc = $ws.CreateShortcut($lnk)
        $sc.TargetPath = 'wscript.exe'
        $sc.Arguments = '"' + (Join-Path $ScriptDir 'Start-HydraCloudSync.vbs') + '"'
        $sc.WorkingDirectory = $ScriptDir
        $sc.Description = 'Hydra Cloud Sync (Google Drive Save Backup)'
        $sc.Save()
    } else {
        if (Test-Path $lnk) { Remove-Item $lnk -Force }
    }
}

# Icons
$icons = @{
    Idle    = New-TrayIcon 'Idle'
    Playing = New-TrayIcon 'Playing'
    Syncing = New-TrayIcon 'Syncing'
    Error   = New-TrayIcon 'Error'
}

# Tray UI
$notifyIcon = New-Object System.Windows.Forms.NotifyIcon
$notifyIcon.Icon = $icons.Idle
$notifyIcon.Text = "Hydra Cloud Sync - Watching Hydra Launcher"
$notifyIcon.Visible = $true

$menu = New-Object System.Windows.Forms.ContextMenuStrip

$miStatus = New-Object System.Windows.Forms.ToolStripMenuItem("Status: Watching Hydra Launcher")
$miStatus.Enabled = $false

$miSyncNow = New-Object System.Windows.Forms.ToolStripMenuItem("Sync Now to Google Drive")
$miRestore = New-Object System.Windows.Forms.ToolStripMenuItem("Restore Saves from Google Drive...")
$miOpenLudusavi = New-Object System.Windows.Forms.ToolStripMenuItem("Open Ludusavi (Manage Games & Versions)")
$miOpenDrive = New-Object System.Windows.Forms.ToolStripMenuItem("Open Google Drive Saves Folder")
$miAddGame = New-Object System.Windows.Forms.ToolStripMenuItem("Add / Track a Game Title...")
$miOpenLog = New-Object System.Windows.Forms.ToolStripMenuItem("View Sync Log")

$miStartup = New-Object System.Windows.Forms.ToolStripMenuItem("Start with Windows")
$miStartup.CheckOnClick = $true
$miStartup.Checked = (Test-Path (Get-StartupShortcutPath))

$miExit = New-Object System.Windows.Forms.ToolStripMenuItem("Exit")

[void]$menu.Items.Add($miStatus)
[void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))
[void]$menu.Items.Add($miSyncNow)
[void]$menu.Items.Add($miRestore)
[void]$menu.Items.Add($miOpenLudusavi)
[void]$menu.Items.Add($miOpenDrive)
[void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))
[void]$menu.Items.Add($miAddGame)
[void]$menu.Items.Add($miStartup)
[void]$menu.Items.Add($miOpenLog)
[void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))
[void]$menu.Items.Add($miExit)

$notifyIcon.ContextMenuStrip = $menu

# Shared state
$script:ActiveGames = @{}     # PID -> @{ Name; ExePath; WindowTitle; FirstSeen }
$script:SessionCandidates = New-Object System.Collections.Generic.List[string]
$script:IsSyncing = $false
$script:PendingSyncJob = $null
$script:PendingExitTime = $null

function Show-Toast {
    param([string]$Title, [string]$Body, [string]$IconType = 'Info')
    $tip = switch ($IconType) {
        'Warning' { [System.Windows.Forms.ToolTipIcon]::Warning }
        'Error'   { [System.Windows.Forms.ToolTipIcon]::Error }
        default   { [System.Windows.Forms.ToolTipIcon]::Info }
    }
    $notifyIcon.ShowBalloonTip(4000, $Title, $Body, $tip)
}

function Set-TrayState {
    param([string]$State, [string]$StatusText)
    $notifyIcon.Icon = $icons[$State]
    $safeTooltip = if ($StatusText.Length -gt 63) { $StatusText.Substring(0, 60) + '...' } else { $StatusText }
    $notifyIcon.Text = $safeTooltip
    $miStatus.Text = "Status: $StatusText"
}

function Start-AsyncSync {
    param([string[]]$CandidateNames, [bool]$IncludeAllTracked = $false)
    if ($script:IsSyncing) { return }
    $script:IsSyncing = $true
    Set-TrayState 'Syncing' 'Syncing saves to Google Drive...'

    $job = Start-Job -ScriptBlock {
        param($ScriptDir, $CandidateNames, $IncludeAllTracked)
        $cfgPath = Join-Path $ScriptDir 'config.json'
        $logPath = Join-Path $ScriptDir 'sync.log'
        $cfg = Get-Content -Path $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json

        $rcloneDir = Split-Path -Parent $cfg.rclonePath
        if ($rcloneDir -and ($env:PATH -notlike "*$rcloneDir*")) { $env:PATH = "$rcloneDir;$env:PATH" }

        function Run-Proc($exe, $argList) {
            $psi = New-Object System.Diagnostics.ProcessStartInfo
            $psi.FileName = $exe
            $q = $argList | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }
            $psi.Arguments = ($q -join ' ')
            $psi.UseShellExecute = $false
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true
            $psi.CreateNoWindow = $true
            $p = [System.Diagnostics.Process]::Start($psi)
            $outTask = $p.StandardOutput.ReadToEndAsync()
            $errTask = $p.StandardError.ReadToEndAsync()
            $p.WaitForExit()
            $out = $outTask.GetAwaiter().GetResult()
            $err = $errTask.GetAwaiter().GetResult()
            return [PSCustomObject]@{ ExitCode = $p.ExitCode; StdOut = $out.Trim(); StdErr = $err.Trim() }
        }

        function Log-Line($msg) {
            $ts = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
            try { Add-Content -Path $logPath -Value "[$ts] [INFO] $msg" -Encoding UTF8 } catch {}
        }

        $targets = New-Object System.Collections.Generic.List[string]
        $matchedTitle = $null

        if ($CandidateNames -and $CandidateNames.Count -gt 0) {
            foreach ($cand in $CandidateNames) {
                if ([string]::IsNullOrWhiteSpace($cand)) { continue }
                $r = Run-Proc $cfg.ludusaviPath @('--no-manifest-update', 'find', '--backup', '--normalized', $cand)
                if ($r.ExitCode -eq 0 -and $r.StdOut) {
                    $matchedTitle = ($r.StdOut -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 1).Trim()
                    break
                }
            }
            if (-not $matchedTitle) {
                foreach ($cand in $CandidateNames) {
                    if ([string]::IsNullOrWhiteSpace($cand)) { continue }
                    $r = Run-Proc $cfg.ludusaviPath @('--no-manifest-update', 'find', '--backup', '--fuzzy', $cand)
                    if ($r.ExitCode -eq 0 -and $r.StdOut) {
                        $matchedTitle = ($r.StdOut -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 1).Trim()
                        break
                    }
                }
            }
            if ($matchedTitle) {
                Log-Line "Resolved exited game to Ludusavi title: '$matchedTitle'"
                $targets.Add($matchedTitle)
                # Persist newly discovered game in trackedGames
                $list = @($cfg.trackedGames)
                if ($list -notcontains $matchedTitle) {
                    $cfg.trackedGames = @($list + $matchedTitle)
                    [System.IO.File]::WriteAllText($cfgPath, ($cfg | ConvertTo-Json -Depth 6), [System.Text.UTF8Encoding]::new($false))
                }
            }
        }

        if ($IncludeAllTracked -or -not $matchedTitle) {
            foreach ($g in $cfg.trackedGames) {
                if ($g -and -not $targets.Contains($g)) { $targets.Add($g) }
            }
        }
        foreach ($b in $cfg.emulatorSaveBuckets) {
            if ($b -and -not $targets.Contains($b)) { $targets.Add($b) }
        }

        Log-Line ("Syncing to Google Drive: " + ($targets -join ', '))
        $res = Run-Proc $cfg.ludusaviPath (@('--no-manifest-update', 'backup', '--force') + $targets.ToArray())
        $combined = ($res.StdOut + "`n" + $res.StdErr).Trim()
        if ($combined) { Log-Line $combined }

        $isConflict = $combined -match 'conflict|Cloud changes|differ'
        $gamesLine = ($res.StdOut -split "`r?`n" | Where-Object { $_ -match '^\s*Games:' } | Select-Object -Last 1)
        $sizeLine = ($res.StdOut -split "`r?`n" | Where-Object { $_ -match '^\s*Size:' } | Select-Object -Last 1)
        return [PSCustomObject]@{
            Success      = ($res.ExitCode -eq 0)
            Conflict     = $isConflict
            MatchedTitle = $matchedTitle
            Detail       = if ($gamesLine -or $sizeLine) { ($gamesLine.Trim() + ', ' + $sizeLine.Trim()) } else { $combined }
            ExitCode     = $res.ExitCode
        }
    } -ArgumentList $ScriptDir, $CandidateNames, $IncludeAllTracked

    $script:PendingSyncJob = $job
}

# Menu event handlers
$miSyncNow.Add_Click({
    Start-AsyncSync -CandidateNames @() -IncludeAllTracked $true
})

$miRestore.Add_Click({
    if ($script:IsSyncing) {
        Show-Toast "Hydra Cloud Sync" "A sync is currently in progress. Please wait a moment." "Warning"
        return
    }
    Set-TrayState 'Syncing' 'Downloading saves from Google Drive...'
    $c = Load-Config
    $dl = Invoke-CloudDownload -Cfg $c
    Set-TrayState 'Idle' 'Watching Hydra Launcher'
    if ($dl.Success) {
        Show-Toast "Google Drive Download Complete" "Opening Ludusavi so you can preview & restore your saves." "Info"
        Start-Process -FilePath $c.ludusaviPath
    } else {
        Show-Toast "Download Failed" $dl.Summary "Error"
    }
})

$miOpenLudusavi.Add_Click({
    $c = Load-Config
    Start-Process -FilePath $c.ludusaviPath
})

$miOpenDrive.Add_Click({
    $c = Load-Config
    Start-Process ("https://drive.google.com/drive/search?q=" + [Uri]::EscapeDataString($c.cloudFolder))
})

$miAddGame.Add_Click({
    $c = Load-Config
    $input = [Microsoft.VisualBasic.Interaction]::InputBox(
        "Enter the game title to track for automatic Google Drive saves (e.g., Elden Ring, Cyberpunk 2077):",
        "Add Tracked Game",
        ""
    )
    if ([string]::IsNullOrWhiteSpace($input)) { return }
    $resolved = Resolve-LudusaviTitle -Cfg $c -Candidates @($input)
    $finalName = if ($resolved) { $resolved } else { $input.Trim() }
    $list = @($c.trackedGames)
    if ($list -notcontains $finalName) {
        $c.trackedGames = @($list + $finalName)
        Save-Config $c
        Show-Toast "Game Added" "Now tracking '$finalName' for Google Drive cloud saves." "Info"
    } else {
        Show-Toast "Already Tracked" "'$finalName' is already in your tracked games list." "Info"
    }
})

$miStartup.Add_Click({
    try {
        Set-StartupEnabled -Enable $miStartup.Checked
        $msg = if ($miStartup.Checked) { "Hydra Cloud Sync will now start automatically with Windows." } else { "Removed from Windows Startup." }
        Show-Toast "Startup Setting Updated" $msg "Info"
    } catch {
        Show-Toast "Startup Setting Failed" $_.Exception.Message "Error"
    }
})

$miOpenLog.Add_Click({
    if (-not (Test-Path $LogPath)) { Set-Content -Path $LogPath -Value "Hydra Cloud Sync Log" }
    Start-Process notepad.exe $LogPath
})

$miExit.Add_Click({
    $timer.Stop()
    $notifyIcon.Visible = $false
    $notifyIcon.Dispose()
    [System.Windows.Forms.Application]::Exit()
})

$notifyIcon.Add_DoubleClick({
    $c = Load-Config
    Start-Process -FilePath $c.ludusaviPath
})

# Main polling timer
$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = [int]$cfg.pollIntervalMs

$timer.Add_Tick({
    # 1. Check completion of background sync job
    if ($script:PendingSyncJob) {
        if ($script:PendingSyncJob.State -in @('Completed', 'Failed', 'Stopped')) {
            $res = Receive-Job -Job $script:PendingSyncJob -ErrorAction SilentlyContinue
            Remove-Job -Job $script:PendingSyncJob -Force -ErrorAction SilentlyContinue
            $script:PendingSyncJob = $null
            $script:IsSyncing = $false

            if ($res -and $res.Success) {
                Set-TrayState 'Idle' 'Watching Hydra Launcher'
                $label = if ($res.MatchedTitle) { "'$($res.MatchedTitle)' & saves" } else { "Saves" }
                Show-Toast "Cloud Saves Synced" "$label backed up to Google Drive. ($($res.Detail))" "Info"
            } elseif ($res -and $res.Conflict) {
                Set-TrayState 'Error' 'Cloud conflict - click to resolve'
                Show-Toast "Cloud Save Conflict" "Google Drive has different saves. Right-click tray -> Open Ludusavi or Restore." "Warning"
            } else {
                Set-TrayState 'Error' 'Last sync failed - see log'
                Show-Toast "Cloud Sync Failed" "Check View Sync Log for details." "Error"
            }
        }
        return
    }

    # 2. Check if waiting post-exit grace period before syncing
    if ($script:PendingExitTime) {
        if ((Get-Date) -ge $script:PendingExitTime) {
            $script:PendingExitTime = $null
            $cands = $script:SessionCandidates.ToArray()
            $script:SessionCandidates.Clear()
            Start-AsyncSync -CandidateNames $cands -IncludeAllTracked $false
        }
        return
    }

    # 3. Poll running processes to watch Hydra Launcher children
    try {
        $procs = Get-CimInstance -ClassName Win32_Process -Property ProcessId, ParentProcessId, Name, ExecutablePath -ErrorAction Stop
        $byPid = @{}
        $hydraPids = New-Object System.Collections.Generic.HashSet[int]
        foreach ($p in $procs) {
            $byPid[[int]$p.ProcessId] = $p
            if ($p.Name -and $p.Name.ToLowerInvariant() -eq 'hydra.exe') {
                [void]$hydraPids.Add([int]$p.ProcessId)
            }
        }

        $ignored = $cfg.ignoredProcessNames
        $hydraInstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\hydra').ToLowerInvariant()
        $winDir = $env:SystemRoot.ToLowerInvariant()

        # Detect newly launched child processes of Hydra.exe or of already-tracked game processes
        if ($hydraPids.Count -gt 0 -or $script:ActiveGames.Count -gt 0) {
            foreach ($p in $procs) {
                $pidInt = [int]$p.ProcessId
                $ppidInt = [int]$p.ParentProcessId
                if ($script:ActiveGames.ContainsKey($pidInt)) { continue }
                if (-not ($hydraPids.Contains($ppidInt) -or $script:ActiveGames.ContainsKey($ppidInt))) { continue }

                $nameLower = if ($p.Name) { $p.Name.ToLowerInvariant() } else { '' }
                if ($ignored -contains $nameLower) { continue }

                $exePath = $p.ExecutablePath
                if ($exePath) {
                    $exeLower = $exePath.ToLowerInvariant()
                    if ($exeLower.StartsWith($hydraInstallDir) -or $exeLower.StartsWith($winDir)) { continue }
                }

                $winTitle = ''
                try {
                    $gp = Get-Process -Id $pidInt -ErrorAction SilentlyContinue
                    if ($gp -and $gp.MainWindowTitle) { $winTitle = $gp.MainWindowTitle }
                } catch {}

                $script:ActiveGames[$pidInt] = @{
                    Name        = $p.Name
                    ExePath     = $exePath
                    WindowTitle = $winTitle
                    FirstSeen   = Get-Date
                }
                $cands = Get-GameCandidatesFromExe -ExePath $exePath -WindowTitle $winTitle
                foreach ($cn in $cands) {
                    if (-not $script:SessionCandidates.Contains($cn)) { $script:SessionCandidates.Add($cn) }
                }
                $display = if ($cands.Count -gt 0) { $cands[0] } else { $p.Name }
                Write-SyncLog "Detected Hydra game started: $display (PID $pidInt, Exe: $exePath)"
                Set-TrayState 'Playing' "Playing: $display"
            }
        }

        # Update window titles and detect exits
        if ($script:ActiveGames.Count -gt 0) {
            $exitedPids = @()
            foreach ($pidKey in @($script:ActiveGames.Keys)) {
                if (-not $byPid.ContainsKey($pidKey)) {
                    $exitedPids += $pidKey
                } else {
                    # Capture MainWindowTitle once the game finishes initializing its window
                    if ([string]::IsNullOrWhiteSpace($script:ActiveGames[$pidKey].WindowTitle)) {
                        try {
                            $gp = Get-Process -Id $pidKey -ErrorAction SilentlyContinue
                            if ($gp -and -not [string]::IsNullOrWhiteSpace($gp.MainWindowTitle)) {
                                $script:ActiveGames[$pidKey].WindowTitle = $gp.MainWindowTitle
                                $cands = Get-GameCandidatesFromExe -ExePath $script:ActiveGames[$pidKey].ExePath -WindowTitle $gp.MainWindowTitle
                                foreach ($cn in $cands) {
                                    if (-not $script:SessionCandidates.Contains($cn)) { $script:SessionCandidates.Insert(0, $cn) }
                                }
                                Set-TrayState 'Playing' "Playing: $($cands[0])"
                            }
                        } catch {}
                    }
                }
            }

            foreach ($ep in $exitedPids) {
                $info = $script:ActiveGames[$ep]
                Write-SyncLog "Detected game exited: $($info.Name) (PID $ep)"
                $script:ActiveGames.Remove($ep)
            }

            if ($exitedPids.Count -gt 0 -and $script:ActiveGames.Count -eq 0) {
                $delay = [int]$cfg.postExitDelaySeconds
                Write-SyncLog "All game processes exited. Waiting ${delay}s before syncing to Google Drive..."
                Set-TrayState 'Syncing' 'Game closed - preparing sync...'
                $script:PendingExitTime = (Get-Date).AddSeconds($delay)
            }
        }
    } catch {
        Write-SyncLog "Process watcher error: $($_.Exception.Message)" 'ERROR'
    }
})

Write-SyncLog "Hydra Cloud Sync started in system tray."
Show-Toast "Hydra Cloud Sync Active" "Watching Hydra Launcher. Saves will auto-sync to Google Drive ($($cfg.cloudFolder)) when you exit a game." "Info"
$timer.Start()
[System.Windows.Forms.Application]::Run()
$mutex.ReleaseMutex()
$mutex.Dispose()
