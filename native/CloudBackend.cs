using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Management;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace HydraCloud
{
    public class ProcResult
    {
        public int ExitCode;
        public string StdOut;
        public string StdErr;
    }

    public class ActiveGameProc
    {
        public int Pid;
        public string Name;
        public string ExePath;
        public string WindowTitle;
        public string DisplayName;
        public bool ExactTitleKnown;
    }

    public class CloudBackend
    {
        public readonly string AppDir;
        public readonly string UiDir;
        public readonly string AssetsDir;
        public readonly string DataDir;
        public readonly string BinDir;
        public readonly string ConfigPath;
        public readonly string IconCachePath;
        public readonly string LogPath;
        public readonly string LudusaviDir;
        public readonly string LudusaviConfigPath;
        public readonly string LudusaviManifestPath;
        public readonly string RcloneConfigPath;

        public int Port = 47821;
        public Dictionary<string, object> Config = new Dictionary<string, object>();
        public string LudusaviPath;
        public string RclonePath;
        public string BackupPath;

        public string Status = "idle";
        public string StatusText = "Watching Hydra Launcher";
        public bool HydraRunning = false;
        public Dictionary<string, object> ActiveGame = null;
        public bool SyncActive = false;
        public string SyncLabel = "";
        public string SyncTarget = null;
        public string SyncStartedAt = null;
        public string LastSyncAt = null;
        public int ManifestCount = 0;

        public bool AuthSignedIn = false;
        public bool AuthSigningIn = false;
        public string AuthRemoteId = null;
        public Dictionary<string, object> AuthUser = null;
        public Dictionary<string, object> AuthQuota = null;

        public readonly List<Dictionary<string, object>> Logs = new List<Dictionary<string, object>>();
        private readonly object _logLock = new object();
        private readonly object _iconLock = new object();
        private readonly object _syncLock = new object();

        private Dictionary<string, string> _iconCache = new Dictionary<string, string>();
        private readonly HashSet<string> _pendingIcons = new HashSet<string>();

        private List<string> _manifestTitles = new List<string>();
        private Dictionary<string, string> _manifestSteamIds = new Dictionary<string, string>();
        private Dictionary<string, string> _steamIdToTitle = new Dictionary<string, string>();
        private List<HydraGameRecord> _hydraGames = new List<HydraGameRecord>();
        private DateTime _lastHydraRefresh = DateTime.MinValue;
        private DateTime _lastHydraDbWrite = DateTime.MinValue;
        private readonly object _hydraLock = new object();

        private readonly Dictionary<int, ActiveGameProc> _activePids = new Dictionary<int, ActiveGameProc>();
        private readonly List<string> _sessionCandidates = new List<string>();
        private readonly List<string> _sessionExePaths = new List<string>();
        private Timer _pollTimer;
        private Timer _exitSyncTimer;
        private int _pollInFlight = 0;
        private readonly object _sm2SyncLock = new object();
        private DateTime _lastSm2SaveWriteUtc = DateTime.MinValue;
        private DateTime _lastSm2AchWriteUtc = DateTime.MinValue;
        private readonly Dictionary<string, string> _sm2UnlockTimeCache = new Dictionary<string, string>();

        public Action<Dictionary<string, object>> OnStateBroadcast;
        public Action<Dictionary<string, object>> OnToastBroadcast;
        public Action<Dictionary<string, object>> OnLogBroadcast;
        public Action OnOpenUi;
        public Action OnShutdown;

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly string RunRegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private static readonly string RunRegName = "HydraCloud";

        private static readonly string[] DefaultBuckets = new string[]
        {
            "Hydra - Goldberg UplayEmu Saves",
            "Hydra - Goldberg SteamEmu Saves",
            "Hydra - RUNE & CODEX Saves",
            "Hydra - OnlineFix Saves",
            "Hydra - EMPRESS & Other Emu Saves"
        };

        private static readonly string[] DefaultIgnored = new string[]
        {
            "hydra.exe", "hydra neo.exe", "7z.exe", "conhost.exe", "cmd.exe", "powershell.exe", "pwsh.exe",
            "wscript.exe", "cscript.exe", "crashpad_handler.exe", "aria2c.exe",
            "ludusavi.exe", "rclone.exe", "python.exe", "pythonw.exe", "node.exe",
            "msedge.exe", "msedgewebview2.exe", "elevation_service.exe", "identity_helper.exe",
            "chrome.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe", "explorer.exe", "werfault.exe",
            "setup.exe", "unins000.exe", "dxsetup.exe", "vcredist_x64.exe",
            "vcredist_x86.exe", "vc_redist.x64.exe", "vc_redist.x86.exe",
            "unitycrashhandler64.exe", "unitycrashhandler32.exe", "crashreportclient.exe",
            "ue4prereqsetup_x64.exe", "easyanticheat_eos.exe", "battleye.exe",
            "hydracloud.exe", "hydra cloud.exe", "electron.exe"
        };

        private static readonly Dictionary<string, string[]> EmulatorMeta = new Dictionary<string, string[]>
        {
            { "Hydra - Goldberg UplayEmu Saves", new string[] { "Goldberg UplayEmu", "Ubisoft / Uplay emulator save folder", "/logos/emu-uplay.svg", "/logos/banner-uplay.svg" } },
            { "Hydra - Goldberg SteamEmu Saves", new string[] { "Goldberg SteamEmu", "Goldberg & GSE Steam emulator save folder", "/logos/emu-goldberg.svg", "/logos/banner-goldberg.svg" } },
            { "Hydra - RUNE & CODEX Saves", new string[] { "RUNE & CODEX", "RUNE and CODEX Steam emulator save folders", "/logos/emu-rune.svg", "/logos/banner-rune.svg" } },
            { "Hydra - OnlineFix Saves", new string[] { "OnlineFix", "OnlineFix multiplayer & co-op save folders", "/logos/emu-onlinefix.svg", "/logos/banner-onlinefix.svg" } },
            { "Hydra - EMPRESS & Other Emu Saves", new string[] { "EMPRESS & Other Emus", "EMPRESS, RLD!, and uPlay emulator save folders", "/logos/emu-empress.svg", "/logos/banner-empress.svg" } }
        };

        public CloudBackend(string appDir)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;

            AppDir = appDir;
            UiDir = Path.Combine(appDir, "ui");
            AssetsDir = Path.Combine(appDir, "assets");

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            DataDir = Path.Combine(appData, "HydraCloud");
            BinDir = Path.Combine(DataDir, "bin");
            Directory.CreateDirectory(BinDir);

            ConfigPath = Path.Combine(DataDir, "config.json");
            IconCachePath = Path.Combine(DataDir, "icon-cache.json");
            LogPath = Path.Combine(DataDir, "sync.log");

            LudusaviDir = Path.Combine(appData, "ludusavi");
            LudusaviConfigPath = Path.Combine(LudusaviDir, "config.yaml");
            LudusaviManifestPath = Path.Combine(LudusaviDir, "manifest.yaml");
            RcloneConfigPath = Path.Combine(appData, "rclone", "rclone.conf");

            InitUserData();
            LoadConfig();
        }

        private JavaScriptSerializer NewJson()
        {
            var js = new JavaScriptSerializer();
            js.MaxJsonLength = 32 * 1024 * 1024;
            return js;
        }

        public string ToJson(object obj)
        {
            return NewJson().Serialize(obj);
        }

        public Dictionary<string, object> ParseJsonDict(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object>();
            try
            {
                var d = NewJson().DeserializeObject(json) as Dictionary<string, object>;
                return d ?? new Dictionary<string, object>();
            }
            catch { return new Dictionary<string, object>(); }
        }

        private void InitUserData()
        {
            if (!File.Exists(ConfigPath))
            {
                var def = new Dictionary<string, object>
                {
                    { "port", 47821 },
                    { "ludusaviPath", "auto" },
                    { "rclonePath", "auto" },
                    { "backupPath", "auto" },
                    { "cloudFolder", "HydraCloudSaves" },
                    { "autoSyncOnExit", true },
                    { "pollIntervalMs", 4000 },
                    { "postExitDelaySeconds", 3 },
                    { "emulatorSaveBuckets", DefaultBuckets },
                    { "trackedGames", new string[0] },
                    { "hiddenGames", new string[0] },
                    { "ignoredProcessNames", DefaultIgnored }
                };
                File.WriteAllText(ConfigPath, ToJson(def), Utf8NoBom);
            }

            if (!File.Exists(IconCachePath))
            {
                string seed = Path.Combine(AppDir, "icon-cache.json");
                if (File.Exists(seed))
                {
                    try { File.Copy(seed, IconCachePath, false); } catch { }
                }
            }

            if (File.Exists(IconCachePath))
            {
                try
                {
                    var d = ParseJsonDict(File.ReadAllText(IconCachePath, Encoding.UTF8));
                    foreach (var kv in d)
                    {
                        if (kv.Value != null) _iconCache[kv.Key] = kv.Value.ToString();
                    }
                }
                catch { }
            }
        }

        private string GetCfgStr(string key, string fallback)
        {
            object val;
            if (Config.TryGetValue(key, out val) && val != null) return val.ToString();
            return fallback;
        }

        private bool GetCfgBool(string key, bool fallback)
        {
            object val;
            if (Config.TryGetValue(key, out val) && val != null)
            {
                if (val is bool) return (bool)val;
                bool b;
                if (bool.TryParse(val.ToString(), out b)) return b;
            }
            return fallback;
        }

        private int GetCfgInt(string key, int fallback)
        {
            object val;
            if (Config.TryGetValue(key, out val) && val != null)
            {
                int n;
                if (int.TryParse(val.ToString(), out n)) return n;
            }
            return fallback;
        }

        private List<string> GetCfgStringList(string key, string[] fallback)
        {
            var list = new List<string>();
            object val;
            if (Config.TryGetValue(key, out val) && val != null)
            {
                var arr = val as IEnumerable;
                if (arr != null && !(val is string))
                {
                    foreach (var item in arr)
                    {
                        if (item != null && !string.IsNullOrWhiteSpace(item.ToString()))
                            list.Add(item.ToString());
                    }
                    return list;
                }
            }
            if (fallback != null) list.AddRange(fallback);
            return list;
        }

        private void LoadConfig()
        {
            try { Config = ParseJsonDict(File.ReadAllText(ConfigPath, Encoding.UTF8)); }
            catch { Config = new Dictionary<string, object>(); }

            Port = GetCfgInt("port", 47821);
            LudusaviPath = FindBinary(GetCfgStr("ludusaviPath", "auto"), "ludusavi.exe", "mtkennerly.ludusavi");
            RclonePath = FindBinary(GetCfgStr("rclonePath", "auto"), "rclone.exe", "Rclone.Rclone");
            BackupPath = ResolveBackupPath(GetCfgStr("backupPath", "auto"));
        }

        public void SaveConfig()
        {
            try { File.WriteAllText(ConfigPath, ToJson(Config), Utf8NoBom); } catch { }
        }

        private string FindBinary(string configured, string exeName, string wingetPrefix)
        {
            string appBin = Path.Combine(BinDir, exeName);
            if (File.Exists(appBin)) return appBin;

            string bundled = Path.Combine(AppDir, "bin", exeName);
            if (File.Exists(bundled)) return bundled;

            if (!string.IsNullOrWhiteSpace(configured) && configured != "auto" && File.Exists(configured))
                return configured;

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string wingetRoot = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetRoot))
            {
                try
                {
                    foreach (string dir in Directory.GetDirectories(wingetRoot))
                    {
                        string name = Path.GetFileName(dir);
                        if (!name.StartsWith(wingetPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        string direct = Path.Combine(dir, exeName);
                        if (File.Exists(direct)) return direct;
                        foreach (string sub in Directory.GetDirectories(dir))
                        {
                            string nested = Path.Combine(sub, exeName);
                            if (File.Exists(nested)) return nested;
                        }
                    }
                }
                catch { }
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string p in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                try
                {
                    string cand = Path.Combine(p.Trim(), exeName);
                    if (File.Exists(cand)) return cand;
                }
                catch { }
            }
            return null;
        }

        private string ResolveBackupPath(string configured)
        {
            if (!string.IsNullOrWhiteSpace(configured) && configured != "auto" && Directory.Exists(configured))
                return configured;
            try
            {
                if (File.Exists(LudusaviConfigPath))
                {
                    string yaml = File.ReadAllText(LudusaviConfigPath, Encoding.UTF8);
                    var m = Regex.Match(yaml, @"backup:\s*\r?\n\s+path:\s*""?([^\r\n""]+)""?");
                    if (m.Success) return m.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar);
                }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ludusavi-backup");
        }

        public void AddLog(string message, string level)
        {
            if (string.IsNullOrEmpty(level)) level = "INFO";
            string ts = DateTime.UtcNow.ToString("o");
            var entry = new Dictionary<string, object>
            {
                { "ts", ts },
                { "level", level },
                { "message", message }
            };
            lock (_logLock)
            {
                Logs.Insert(0, entry);
                if (Logs.Count > 100) Logs.RemoveRange(100, Logs.Count - 100);
                try
                {
                    string line = string.Format("[{0}] [{1}] {2}{3}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), level, message, Environment.NewLine);
                    File.AppendAllText(LogPath, line, Utf8NoBom);
                }
                catch { }
            }
            if (OnLogBroadcast != null) { try { OnLogBroadcast(entry); } catch { } }
        }

        public void BroadcastState()
        {
            if (OnStateBroadcast != null) { try { OnStateBroadcast(BuildFullState()); } catch { } }
        }

        public void SendToast(string title, string body, string type)
        {
            var t = new Dictionary<string, object>
            {
                { "title", title },
                { "body", body },
                { "type", type ?? "info" },
                { "ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
            };
            if (OnToastBroadcast != null) { try { OnToastBroadcast(t); } catch { } }
        }

        private string QuoteArgs(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            bool first = true;
            foreach (string a in args)
            {
                if (!first) sb.Append(' ');
                first = false;
                if (string.IsNullOrEmpty(a)) { sb.Append("\"\""); continue; }
                bool needQuote = false;
                for (int i = 0; i < a.Length; i++)
                {
                    if (char.IsWhiteSpace(a[i]) || a[i] == '"') { needQuote = true; break; }
                }
                if (!needQuote) sb.Append(a);
                else sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
            }
            return sb.ToString();
        }

        public Task<ProcResult> RunCommandAsync(string exe, IEnumerable<string> args, int timeoutMs, string stdinText)
        {
            return Task.Run(delegate
            {
                try
                {
                    var psi = new ProcessStartInfo();
                    psi.FileName = exe;
                    psi.Arguments = QuoteArgs(args);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.StandardOutputEncoding = Encoding.UTF8;
                    psi.StandardErrorEncoding = Encoding.UTF8;
                    if (stdinText != null) psi.RedirectStandardInput = true;

                    if (!string.IsNullOrEmpty(RclonePath))
                    {
                        string rDir = Path.GetDirectoryName(RclonePath);
                        string cur = psi.EnvironmentVariables["PATH"] ?? "";
                        if (!string.IsNullOrEmpty(rDir) && cur.IndexOf(rDir, StringComparison.OrdinalIgnoreCase) < 0)
                            psi.EnvironmentVariables["PATH"] = rDir + ";" + cur;
                    }

                    using (var proc = new Process())
                    {
                        proc.StartInfo = psi;
                        proc.Start();
                        if (stdinText != null)
                        {
                            try { proc.StandardInput.Write(stdinText); proc.StandardInput.Close(); } catch { }
                        }
                        var outTask = proc.StandardOutput.ReadToEndAsync();
                        var errTask = proc.StandardError.ReadToEndAsync();
                        if (!proc.WaitForExit(timeoutMs))
                        {
                            try { proc.Kill(); } catch { }
                        }
                        outTask.Wait(3000);
                        errTask.Wait(3000);
                        return new ProcResult
                        {
                            ExitCode = proc.HasExited ? proc.ExitCode : -1,
                            StdOut = (outTask.IsCompleted ? outTask.Result : "").Trim(),
                            StdErr = (errTask.IsCompleted ? errTask.Result : "").Trim()
                        };
                    }
                }
                catch (Exception ex)
                {
                    return new ProcResult { ExitCode = -1, StdOut = "", StdErr = ex.Message };
                }
            });
        }

        private async Task DownloadFileAsync(string url, string destPath)
        {
            await Task.Run(delegate
            {
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "HydraCloud/2.0");
                    wc.DownloadFile(url, destPath);
                }
            });
        }

        public async Task<bool> EnsureRequiredBinariesAsync()
        {
            bool changed = false;

            if (string.IsNullOrEmpty(LudusaviPath) || !File.Exists(LudusaviPath))
            {
                Status = "syncing";
                StatusText = "First-time setup: downloading Ludusavi save engine...";
                BroadcastState();
                AddLog("Downloading Ludusavi v0.31.0 (first-time setup)...", "INFO");
                string zipPath = Path.Combine(BinDir, "ludusavi.zip");
                string tmpDir = Path.Combine(BinDir, "lud-tmp");
                try
                {
                    if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
                    await DownloadFileAsync("https://github.com/mtkennerly/ludusavi/releases/download/v0.31.0/ludusavi-v0.31.0-win64.zip", zipPath);
                    ZipFile.ExtractToDirectory(zipPath, tmpDir);
                    string found = Directory.GetFiles(tmpDir, "ludusavi.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (found != null)
                    {
                        string dest = Path.Combine(BinDir, "ludusavi.exe");
                        File.Copy(found, dest, true);
                        LudusaviPath = dest;
                        changed = true;
                        AddLog("Ludusavi ready.", "SUCCESS");
                    }
                }
                catch (Exception ex) { AddLog("Failed to download Ludusavi: " + ex.Message, "ERROR"); }
                finally
                {
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                    try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
                }
            }

            if (string.IsNullOrEmpty(RclonePath) || !File.Exists(RclonePath))
            {
                Status = "syncing";
                StatusText = "First-time setup: downloading Rclone Google Drive engine...";
                BroadcastState();
                AddLog("Downloading Rclone v1.76.0 (first-time setup)...", "INFO");
                string zipPath = Path.Combine(BinDir, "rclone.zip");
                string tmpDir = Path.Combine(BinDir, "rclone-tmp");
                try
                {
                    if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
                    await DownloadFileAsync("https://github.com/rclone/rclone/releases/download/v1.76.0/rclone-v1.76.0-windows-amd64.zip", zipPath);
                    ZipFile.ExtractToDirectory(zipPath, tmpDir);
                    string found = Directory.GetFiles(tmpDir, "rclone.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (found != null)
                    {
                        string dest = Path.Combine(BinDir, "rclone.exe");
                        File.Copy(found, dest, true);
                        RclonePath = dest;
                        changed = true;
                        AddLog("Rclone ready.", "SUCCESS");
                    }
                }
                catch (Exception ex) { AddLog("Failed to download Rclone: " + ex.Message, "ERROR"); }
                finally
                {
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                    try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
                }
            }

            if (changed)
            {
                EnsureLudusaviConfigured(ReadActiveRemoteId());
                Status = "idle";
                StatusText = AuthSignedIn ? "Watching Hydra Launcher" : "Sign in with Google to enable cloud sync";
                BroadcastState();
            }

            return !string.IsNullOrEmpty(LudusaviPath) && File.Exists(LudusaviPath) &&
                   !string.IsNullOrEmpty(RclonePath) && File.Exists(RclonePath);
        }

        public void RefreshHydraLibrary(bool broadcast)
        {
            try
            {
                DateTime dbWrite = HydraDbReader.GetHydraDbLastWriteUtc();
                var list = HydraDbReader.ReadHydraLibrary();
                lock (_hydraLock)
                {
                    _hydraGames = list;
                    _lastHydraRefresh = DateTime.UtcNow;
                    _lastHydraDbWrite = dbWrite;
                }
                if (broadcast) BroadcastState();
            }
            catch { }
        }

        public void StartBackgroundServices()
        {
            AddLog("Hydra Cloud ready on port " + Port, "INFO");
            RefreshHydraLibrary(false);
            Task.Run(async delegate
            {
                bool ok = await EnsureRequiredBinariesAsync();
                if (!ok) return;
                if (!File.Exists(LudusaviConfigPath)) EnsureLudusaviConfigured(ReadActiveRemoteId());
                var authTask = RefreshGoogleAccountAsync();
                if (File.Exists(LudusaviManifestPath))
                {
                    LoadManifestIndex();
                    try
                    {
                        DateTime lastWrite = File.GetLastWriteTimeUtc(LudusaviManifestPath);
                        if ((DateTime.UtcNow - lastWrite).TotalDays >= 7.0)
                        {
                            var _ = Task.Run(async delegate
                            {
                                try
                                {
                                    var upd = await RunCommandAsync(LudusaviPath, new string[] { "manifest", "update" }, 90000, null);
                                    if (upd.ExitCode == 0)
                                    {
                                        LoadManifestIndex();
                                        RefreshHydraLibrary(true);
                                        AddLog("Auto-updated game save manifest (" + ManifestCount.ToString("N0") + " games).", "INFO");
                                    }
                                }
                                catch { }
                            });
                        }
                    }
                    catch { }
                }
                else
                {
                    await RunCommandAsync(LudusaviPath, new string[] { "manifest", "update" }, 90000, null);
                    LoadManifestIndex();
                }
                RefreshHydraLibrary(true);
                await authTask;
                SyncSpiderMan2AchievementsFromSave(false);
            });

            int pollMs = Math.Max(2000, GetCfgInt("pollIntervalMs", 4000));
            _pollTimer = new Timer(delegate { PollHydraProcesses(); }, null, 1500, pollMs);
        }

        public void StopBackgroundServices()
        {
            try { if (_pollTimer != null) _pollTimer.Dispose(); } catch { }
            try { if (_exitSyncTimer != null) _exitSyncTimer.Dispose(); } catch { }
        }

        public string ReadActiveRemoteId()
        {
            try
            {
                if (!File.Exists(LudusaviConfigPath)) return null;
                string yaml = File.ReadAllText(LudusaviConfigPath, Encoding.UTF8);
                var m = Regex.Match(yaml, @"GoogleDrive:\s*\r?\n\s+id:\s*(\S+)");
                return m.Success ? m.Groups[1].Value.Trim() : null;
            }
            catch { return null; }
        }

        private string ReadRcloneAccessToken(string remoteId)
        {
            if (string.IsNullOrEmpty(remoteId) || !File.Exists(RcloneConfigPath)) return null;
            try
            {
                string conf = File.ReadAllText(RcloneConfigPath, Encoding.UTF8);
                string pat = @"\[" + Regex.Escape(remoteId) + @"\]([\s\S]*?)(?=\r?\n\[|$)";
                var sec = Regex.Match(conf, pat);
                if (!sec.Success) return null;
                var tok = Regex.Match(sec.Groups[1].Value, @"""access_token""\s*:\s*""([^""]+)""");
                return tok.Success ? tok.Groups[1].Value : null;
            }
            catch { return null; }
        }

        public void EnsureLudusaviConfigured(string remoteId)
        {
            Directory.CreateDirectory(LudusaviDir);
            string backupSlash = (BackupPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ludusavi-backup")).Replace('\\', '/');
            string rcloneSlash = (RclonePath ?? "").Replace('\\', '/');
            string cloudFolder = GetCfgStr("cloudFolder", "HydraCloudSaves");

            int retentionFull = 3;
            string existingCustom = null;
            try
            {
                if (File.Exists(LudusaviConfigPath))
                {
                    string existing = File.ReadAllText(LudusaviConfigPath, Encoding.UTF8);
                    var mRet = Regex.Match(existing, @"retention:\s*\r?\n\s+full:\s*(\d+)");
                    if (mRet.Success) int.TryParse(mRet.Groups[1].Value, out retentionFull);
                    var mCust = Regex.Match(existing, @"^customGames:\r?\n([\s\S]*)$", RegexOptions.Multiline);
                    if (mCust.Success && mCust.Groups[1].Value.Contains("Hydra - Goldberg UplayEmu Saves"))
                        existingCustom = "customGames:\n" + mCust.Groups[1].Value.TrimEnd();
                }
            }
            catch { }

            string defaultCustom =
                "customGames:\n" +
                "  - name: \"Hydra - Goldberg UplayEmu Saves\"\n" +
                "    files:\n" +
                "      - \"<winAppData>/Goldberg UplayEmu Saves\"\n" +
                "    registry: []\n" +
                "  - name: \"Hydra - Goldberg SteamEmu Saves\"\n" +
                "    files:\n" +
                "      - \"<winAppData>/Goldberg SteamEmu Saves\"\n" +
                "      - \"<winAppData>/GSE Saves\"\n" +
                "    registry: []\n" +
                "  - name: \"Hydra - RUNE & CODEX Saves\"\n" +
                "    files:\n" +
                "      - \"<winPublic>/Documents/Steam/RUNE\"\n" +
                "      - \"<winPublic>/Documents/Steam/CODEX\"\n" +
                "      - \"<winAppData>/Steam/CODEX\"\n" +
                "    registry: []\n" +
                "  - name: \"Hydra - OnlineFix Saves\"\n" +
                "    files:\n" +
                "      - \"<winPublic>/Documents/OnlineFix\"\n" +
                "    registry: []\n" +
                "  - name: \"Hydra - EMPRESS & Other Emu Saves\"\n" +
                "    files:\n" +
                "      - \"<winPublic>/Documents/EMPRESS\"\n" +
                "      - \"<winAppData>/EMPRESS\"\n" +
                "      - \"<winProgramData>/RLD!\"\n" +
                "      - \"<winPublic>/Documents/uPlay\"\n" +
                "      - \"<winAppData>/uplay_emu\"\n" +
                "    registry: []";

            string remoteBlock = !string.IsNullOrEmpty(remoteId)
                ? ("  remote:\n    GoogleDrive:\n      id: " + remoteId)
                : "  remote: ~";

            string yaml =
                "---\n" +
                "runtime:\n  threads: ~\n  networkSecurity: safe\n" +
                "release:\n  check: true\n" +
                "manifest:\n  enable: true\n" +
                "language: en-US\n" +
                "theme: dark\n" +
                "roots: []\n" +
                "redirects: []\n" +
                "backup:\n" +
                "  path: \"" + backupSlash + "\"\n" +
                "  ignoredGames: []\n" +
                "  filter:\n" +
                "    excludeStoreScreenshots: false\n" +
                "    cloud:\n      exclude: false\n      epic: false\n      gog: false\n      origin: false\n      steam: false\n      uplay: false\n" +
                "    ignoredPaths: []\n    ignoredRegistry: []\n" +
                "  toggledPaths: {}\n  toggledRegistry: {}\n" +
                "  sort:\n    key: status\n    reversed: false\n" +
                "  retention:\n    full: " + retentionFull + "\n    differential: 0\n" +
                "  format:\n    chosen: zip\n    zip:\n      compression: deflate\n    compression:\n      deflate:\n        level: 6\n      bzip2:\n        level: 6\n      zstd:\n        level: 10\n" +
                "  onlyConstructive: false\n" +
                "restore:\n" +
                "  path: \"" + backupSlash + "\"\n" +
                "  ignoredGames: []\n  toggledPaths: {}\n  toggledRegistry: {}\n  sort:\n    key: status\n    reversed: false\n  reverseRedirects: false\n" +
                "scan:\n  showDeselectedGames: true\n  showUnchangedGames: true\n  showUnscannedGames: true\n" +
                "cloud:\n" + remoteBlock + "\n" +
                "  path: " + cloudFolder + "\n" +
                "  synchronize: " + (!string.IsNullOrEmpty(remoteId) ? "true" : "false") + "\n" +
                "apps:\n  rclone:\n    path: \"" + rcloneSlash + "\"\n    arguments: \"--fast-list --ignore-checksum\"\n" +
                (existingCustom ?? defaultCustom) + "\n";

            File.WriteAllText(LudusaviConfigPath, yaml, Utf8NoBom);
        }

        private bool TryFetchGoogleAboutWithToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            try
            {
                using (var wc = new WebClient())
                {
                    wc.Encoding = Encoding.UTF8;
                    wc.Headers.Add("User-Agent", "HydraCloud/2.0");
                    wc.Headers.Add("Authorization", "Bearer " + token);
                    string json = wc.DownloadString("https://www.googleapis.com/drive/v3/about?fields=user(displayName,emailAddress,photoLink),storageQuota(limit,usage)");
                    var d = ParseJsonDict(json);
                    object uObj, sqObj;
                    if (d.TryGetValue("user", out uObj) && uObj is Dictionary<string, object>)
                    {
                        var u = (Dictionary<string, object>)uObj;
                        AuthUser = new Dictionary<string, object>
                        {
                            { "displayName", u.ContainsKey("displayName") ? u["displayName"] : "Google Account" },
                            { "emailAddress", u.ContainsKey("emailAddress") ? u["emailAddress"] : "" },
                            { "photoLink", u.ContainsKey("photoLink") ? u["photoLink"] : null }
                        };
                    }
                    if (d.TryGetValue("storageQuota", out sqObj) && sqObj is Dictionary<string, object>)
                    {
                        var sq = (Dictionary<string, object>)sqObj;
                        long uVal = 0, lVal = 0;
                        if (sq.ContainsKey("usage") && sq["usage"] != null) long.TryParse(sq["usage"].ToString(), out uVal);
                        if (sq.ContainsKey("limit") && sq["limit"] != null) long.TryParse(sq["limit"].ToString(), out lVal);
                        AuthQuota = new Dictionary<string, object> { { "usage", uVal }, { "limit", lVal } };
                    }
                    return AuthUser != null;
                }
            }
            catch { return false; }
        }

        public async Task RefreshGoogleAccountAsync()
        {
            string remoteId = ReadActiveRemoteId();
            if (string.IsNullOrEmpty(remoteId))
            {
                AuthSignedIn = false;
                AuthSigningIn = false;
                AuthRemoteId = null;
                AuthUser = null;
                AuthQuota = null;
                if (Status == "idle") StatusText = "Sign in with Google to enable cloud sync";
                BroadcastState();
                return;
            }

            AuthSignedIn = true;
            AuthRemoteId = remoteId;
            if (Status == "idle" && StatusText.StartsWith("Sign in"))
                StatusText = "Watching Hydra Launcher";
            BroadcastState();

            // Fast path (~150ms): query Google Drive API directly with cached access_token
            string token = ReadRcloneAccessToken(remoteId);
            bool fetched = await Task.Run(delegate { return TryFetchGoogleAboutWithToken(token); });
            if (fetched)
            {
                BroadcastState();
                return;
            }

            // Fallback: token expired — let rclone refresh it, then query Google Drive API again
            Dictionary<string, object> fallbackQuota = null;
            if (!string.IsNullOrEmpty(RclonePath) && File.Exists(RclonePath))
            {
                var aboutRes = await RunCommandAsync(RclonePath, new string[] { "about", remoteId + ":", "--json" }, 25000, null);
                if (aboutRes.ExitCode == 0 && !string.IsNullOrEmpty(aboutRes.StdOut))
                {
                    var q = ParseJsonDict(aboutRes.StdOut);
                    object totalObj, usedObj;
                    if (q.TryGetValue("total", out totalObj) && totalObj != null)
                    {
                        q.TryGetValue("used", out usedObj);
                        fallbackQuota = new Dictionary<string, object>
                        {
                            { "usage", Convert.ToInt64(usedObj ?? 0) },
                            { "limit", Convert.ToInt64(totalObj) }
                        };
                    }
                }
            }

            string freshToken = ReadRcloneAccessToken(remoteId);
            await Task.Run(delegate { TryFetchGoogleAboutWithToken(freshToken); });
            if (AuthQuota == null && fallbackQuota != null) AuthQuota = fallbackQuota;
            BroadcastState();
        }

        public async Task<Dictionary<string, object>> PerformGoogleSignInAsync()
        {
            if (AuthSigningIn) return new Dictionary<string, object> { { "ok", false }, { "error", "Sign-in already in progress." } };
            AuthSigningIn = true;
            Status = "syncing";
            StatusText = "Preparing Google Sign-In...";
            BroadcastState();

            bool ready = await EnsureRequiredBinariesAsync();
            if (!ready)
            {
                AuthSigningIn = false;
                Status = "error";
                StatusText = "Could not download Ludusavi/Rclone. Check internet connection.";
                BroadcastState();
                return new Dictionary<string, object> { { "ok", false }, { "error", "Could not download sync engines." } };
            }

            StatusText = "Waiting for Google Sign-In in your browser...";
            BroadcastState();
            AddLog("Opening browser for Google Drive sign-in...", "INFO");
            if (!File.Exists(LudusaviConfigPath)) EnsureLudusaviConfigured(null);

            var res = await RunCommandAsync(LudusaviPath, new string[] { "--no-manifest-update", "cloud", "set", "google-drive" }, 240000, null);
            AuthSigningIn = false;

            if (res.ExitCode != 0)
            {
                Status = "idle";
                StatusText = AuthSignedIn ? "Watching Hydra Launcher" : "Sign in with Google to enable cloud sync";
                string err = !string.IsNullOrEmpty(res.StdErr) ? res.StdErr : (!string.IsNullOrEmpty(res.StdOut) ? res.StdOut : "Google sign-in was cancelled.");
                if (err.Length > 220) err = err.Substring(0, 220);
                AddLog("Google sign-in did not complete: " + err, "ERROR");
                SendToast("Sign-In Cancelled", err, "error");
                BroadcastState();
                return new Dictionary<string, object> { { "ok", false }, { "error", err } };
            }

            string remoteId = ReadActiveRemoteId();
            if (string.IsNullOrEmpty(remoteId))
            {
                Status = "error";
                StatusText = "Could not read Google Drive remote";
                BroadcastState();
                return new Dictionary<string, object> { { "ok", false }, { "error", "Remote not found after sign-in." } };
            }

            EnsureLudusaviConfigured(remoteId);
            AddLog("Connected Google Drive (remote: " + remoteId + ").", "SUCCESS");

            if (!File.Exists(LudusaviManifestPath))
            {
                StatusText = "Downloading game save database (53,000+ games)...";
                BroadcastState();
                await RunCommandAsync(LudusaviPath, new string[] { "manifest", "update" }, 90000, null);
                LoadManifestIndex();
            }

            await RefreshGoogleAccountAsync();

            StatusText = "Checking Google Drive for existing cloud saves...";
            BroadcastState();
            var pull = await RunCommandAsync(LudusaviPath, new string[] { "--no-manifest-update", "cloud", "download", "--force" }, 180000, null);
            if (pull.ExitCode == 0) AddLog("Synced existing saves from Google Drive.", "SUCCESS");

            Status = "idle";
            StatusText = "Watching Hydra Launcher";
            string dispName = (AuthUser != null && AuthUser.ContainsKey("displayName") && AuthUser["displayName"] != null)
                ? AuthUser["displayName"].ToString() : "Google Drive";
            SendToast("Signed In", "Connected to " + dispName + ". Saves sync to My Drive / " + GetCfgStr("cloudFolder", "HydraCloudSaves") + ".", "success");
            BroadcastState();
            return new Dictionary<string, object> { { "ok", true } };
        }

        public async Task<Dictionary<string, object>> PerformGoogleSignOutAsync()
        {
            string remoteId = ReadActiveRemoteId();
            if (!string.IsNullOrEmpty(LudusaviPath))
                await RunCommandAsync(LudusaviPath, new string[] { "--no-manifest-update", "cloud", "set", "none" }, 20000, null);
            if (!string.IsNullOrEmpty(remoteId) && !string.IsNullOrEmpty(RclonePath))
                await RunCommandAsync(RclonePath, new string[] { "config", "delete", remoteId }, 15000, null);

            EnsureLudusaviConfigured(null);
            AuthSignedIn = false;
            AuthSigningIn = false;
            AuthRemoteId = null;
            AuthUser = null;
            AuthQuota = null;
            Status = "idle";
            StatusText = "Sign in with Google to enable cloud sync";
            AddLog("Signed out of Google Drive.", "INFO");
            SendToast("Signed Out", "Disconnected Google Drive. Local saves were kept safe.", "info");
            BroadcastState();
            return new Dictionary<string, object> { { "ok", true } };
        }

        public async Task<Dictionary<string, object>> PerformReconnectOAuthAsync()
        {
            string remoteId = ReadActiveRemoteId();
            if (string.IsNullOrEmpty(remoteId)) return await PerformGoogleSignInAsync();
            AuthSigningIn = true;
            Status = "syncing";
            StatusText = "Re-authorizing Google Drive in your browser...";
            BroadcastState();

            var res = await RunCommandAsync(RclonePath, new string[] { "config", "reconnect", remoteId + ":" }, 240000, "y\ny\nn\n");
            AuthSigningIn = false;
            Status = "idle";
            StatusText = "Watching Hydra Launcher";
            if (res.ExitCode == 0)
            {
                await RefreshGoogleAccountAsync();
                AddLog("Re-authorized Google Drive with personal OAuth credentials.", "SUCCESS");
                SendToast("Google Drive Connected", "Personal fast API credentials are now active!", "success");
                BroadcastState();
                return new Dictionary<string, object> { { "ok", true } };
            }
            string msg = !string.IsNullOrEmpty(res.StdErr) ? res.StdErr : "Re-authorization failed.";
            if (msg.Length > 220) msg = msg.Substring(0, 220);
            AddLog("Reconnect failed: " + msg, "ERROR");
            SendToast("Reconnect Failed", msg, "error");
            BroadcastState();
            return new Dictionary<string, object> { { "ok", false }, { "error", msg } };
        }

        private void FetchSteamSquareIconAsync(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            lock (_iconLock)
            {
                if (_iconCache.ContainsKey(steamId) || _pendingIcons.Contains(steamId)) return;
                _pendingIcons.Add(steamId);
            }
            Task.Run(delegate
            {
                try
                {
                    using (var wc = new WebClient())
                    {
                        wc.Encoding = Encoding.UTF8;
                        wc.Headers.Add("User-Agent", "HydraCloud/2.0");
                        string json = wc.DownloadString("https://api.steamcmd.net/v1/info/" + steamId);
                        var m = Regex.Match(json, @"""icon""\s*:\s*""([a-fA-F0-9]{32,64})""");
                        if (m.Success)
                        {
                            string url = "https://cdn.fastly.steamstatic.com/steamcommunity/public/images/apps/" + steamId + "/" + m.Groups[1].Value + ".jpg";
                            lock (_iconLock)
                            {
                                _iconCache[steamId] = url;
                                try { File.WriteAllText(IconCachePath, ToJson(_iconCache), Utf8NoBom); } catch { }
                            }
                            BroadcastState();
                        }
                    }
                }
                catch { }
                finally { lock (_iconLock) { _pendingIcons.Remove(steamId); } }
            });
        }

        private Dictionary<string, object> GetSteamArt(string steamId, bool fetchIcon)
        {
            if (string.IsNullOrEmpty(steamId))
            {
                return new Dictionary<string, object>
                {
                    { "steamId", null }, { "iconUrl", null }, { "coverUrl", null }, { "heroUrl", null }, { "capsuleUrl", null }
                };
            }
            string iconUrl = null;
            lock (_iconLock) { _iconCache.TryGetValue(steamId, out iconUrl); }
            if (fetchIcon && iconUrl == null) FetchSteamSquareIconAsync(steamId);
            string baseUrl = "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/" + steamId;
            return new Dictionary<string, object>
            {
                { "steamId", steamId },
                { "iconUrl", iconUrl },
                { "coverUrl", baseUrl + "/header.jpg" },
                { "heroUrl", baseUrl + "/library_hero.jpg" },
                { "capsuleUrl", baseUrl + "/capsule_231x87.jpg" }
            };
        }

        public void LoadManifestIndex()
        {
            if (!File.Exists(LudusaviManifestPath)) return;
            try
            {
                var titles = new List<string>(55000);
                var steamIds = new Dictionary<string, string>(StringComparer.Ordinal);
                var idToTitle = new Dictionary<string, string>(StringComparer.Ordinal);
                string currentTitle = null;
                bool inSteam = false;

                using (var sr = new StreamReader(LudusaviManifestPath, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (line.Length == 0) continue;
                        char c0 = line[0];
                        if (c0 != ' ' && c0 != '-' && c0 != '#')
                        {
                            inSteam = false;
                            if (line.EndsWith(":"))
                            {
                                string t = line.Substring(0, line.Length - 1).Trim();
                                if (t.Length >= 2 && t[0] == '"' && t[t.Length - 1] == '"')
                                {
                                    t = t.Substring(1, t.Length - 2).Replace("\\\"", "\"");
                                }
                                if (t.Length >= 2)
                                {
                                    titles.Add(t);
                                    currentTitle = t;
                                }
                                else currentTitle = null;
                            }
                            continue;
                        }
                        if (currentTitle == null) continue;
                        if (line == "  steam:") inSteam = true;
                        else if (inSteam)
                        {
                            if (line.StartsWith("    id:"))
                            {
                                string id = line.Substring(7).Trim();
                                if (Regex.IsMatch(id, @"^\d+$"))
                                {
                                    steamIds[currentTitle] = id;
                                    if (!idToTitle.ContainsKey(id)) idToTitle[id] = currentTitle;
                                }
                                inSteam = false;
                            }
                            else if (!line.StartsWith("    ")) inSteam = false;
                        }
                    }
                }
                _manifestSteamIds = steamIds;
                _steamIdToTitle = idToTitle;
                _manifestTitles = titles;
                ManifestCount = titles.Count;
                AddLog("Indexed " + titles.Count.ToString("N0") + " games & Steam cover art.", "INFO");
                BroadcastState();
            }
            catch { }
        }

        public List<Dictionary<string, object>> SearchManifest(string query, int limit)
        {
            var results = new List<Dictionary<string, object>>();
            if (string.IsNullOrWhiteSpace(query)) return results;
            string q = query.Trim().ToLowerInvariant();
            if (q.Length < 2) return results;

            var exact = new List<string>();
            var starts = new List<string>();
            var contains = new List<string>();
            var snap = _manifestTitles;
            for (int i = 0; i < snap.Count; i++)
            {
                string t = snap[i];
                string tl = t.ToLowerInvariant();
                if (tl == q) exact.Add(t);
                else if (tl.StartsWith(q)) starts.Add(t);
                else if (tl.Contains(q)) contains.Add(t);
                if (exact.Count + starts.Count >= limit * 2 && contains.Count >= limit) break;
            }
            var combined = exact.Concat(starts).Concat(contains).Take(limit);
            foreach (string t in combined)
            {
                string sid;
                _manifestSteamIds.TryGetValue(t, out sid);
                var art = GetSteamArt(sid, false);
                art["title"] = t;
                results.Add(art);
            }
            return results;
        }

        private class ParsedBackup
        {
            public string CanonicalName;
            public List<Dictionary<string, object>> Snapshots = new List<Dictionary<string, object>>();
            public List<Dictionary<string, object>> Files = new List<Dictionary<string, object>>();
            public long TotalSize;
            public long LatestSize;
            public string LastBackupAt;
        }

        private ParsedBackup ParseMappingYaml(string mappingPath, string gameDir)
        {
            var pb = new ParsedBackup();
            if (!File.Exists(mappingPath)) return pb;

            string[] lines = File.ReadAllLines(mappingPath, Encoding.UTF8);
            var rawSnaps = new List<Tuple<string, string, List<Dictionary<string, object>>, long, bool>>();
            string curName = null, curWhen = null;
            List<Dictionary<string, object>> curFiles = null;
            long curRawSize = 0;
            bool curReg = false;
            bool inFiles = false;

            foreach (string rawLine in lines)
            {
                if (pb.CanonicalName == null && rawLine.StartsWith("name:"))
                {
                    string n = rawLine.Substring(5).Trim();
                    if (n.Length >= 2 && n[0] == '"' && n[n.Length - 1] == '"')
                        n = n.Substring(1, n.Length - 2).Replace("\\\"", "\"");
                    if (!string.IsNullOrEmpty(n)) pb.CanonicalName = n;
                    continue;
                }
                var mName = Regex.Match(rawLine, @"^\s{2}-\s+name:\s+""?([^""]+)""?\s*$");
                if (mName.Success)
                {
                    if (curName != null) rawSnaps.Add(Tuple.Create(curName, curWhen, curFiles, curRawSize, curReg));
                    curName = mName.Groups[1].Value.Trim();
                    curWhen = null;
                    curFiles = new List<Dictionary<string, object>>();
                    curRawSize = 0;
                    curReg = false;
                    inFiles = false;
                    continue;
                }
                if (curName == null) continue;
                var mWhen = Regex.Match(rawLine, @"^\s{4}when:\s+""?([^""]+)""?\s*$");
                if (mWhen.Success) { curWhen = mWhen.Groups[1].Value.Trim(); continue; }
                if (Regex.IsMatch(rawLine, @"^\s{4}files:\s*$")) { inFiles = true; continue; }
                if (Regex.IsMatch(rawLine, @"^\s{4}registry:\s*$")) { inFiles = false; continue; }
                if (!inFiles && Regex.IsMatch(rawLine, @"^\s{6}hash:\s+(?!~)\S+")) { curReg = true; continue; }
                if (inFiles)
                {
                    var mFile = Regex.Match(rawLine, @"^\s{6}""?(.+?)""?:\s*$");
                    if (mFile.Success)
                    {
                        curFiles.Add(new Dictionary<string, object> { { "path", mFile.Groups[1].Value }, { "size", 0L } });
                        continue;
                    }
                    var mSize = Regex.Match(rawLine, @"^\s{8}size:\s+(\d+)");
                    if (mSize.Success && curFiles.Count > 0)
                    {
                        long sz;
                        long.TryParse(mSize.Groups[1].Value, out sz);
                        curFiles[curFiles.Count - 1]["size"] = sz;
                        curRawSize += sz;
                    }
                }
            }
            if (curName != null) rawSnaps.Add(Tuple.Create(curName, curWhen, curFiles, curRawSize, curReg));

            rawSnaps.Sort(delegate(Tuple<string, string, List<Dictionary<string, object>>, long, bool> a, Tuple<string, string, List<Dictionary<string, object>>, long, bool> b)
            {
                return string.CompareOrdinal(b.Item2 ?? "", a.Item2 ?? "");
            });

            long totalArchive = 0;
            for (int i = 0; i < rawSnaps.Count; i++)
            {
                var s = rawSnaps[i];
                long archSize = s.Item4;
                try
                {
                    var fi = new FileInfo(Path.Combine(gameDir, s.Item1));
                    if (fi.Exists) archSize = fi.Length;
                }
                catch { }
                totalArchive += archSize;
                pb.Snapshots.Add(new Dictionary<string, object>
                {
                    { "name", s.Item1 },
                    { "when", s.Item2 },
                    { "rawSize", s.Item4 },
                    { "archiveSize", archSize },
                    { "filesCount", s.Item3.Count },
                    { "hasRegistry", s.Item5 }
                });
                if (i == 0)
                {
                    pb.Files = s.Item3;
                    pb.LatestSize = archSize;
                    pb.LastBackupAt = s.Item2;
                }
            }
            pb.TotalSize = totalArchive;
            return pb;
        }

        private void ReadLudusaviSettings(out int retentionFull, out string cloudPath)
        {
            retentionFull = 3;
            cloudPath = GetCfgStr("cloudFolder", "HydraCloudSaves");
            try
            {
                if (File.Exists(LudusaviConfigPath))
                {
                    string yaml = File.ReadAllText(LudusaviConfigPath, Encoding.UTF8);
                    var mRet = Regex.Match(yaml, @"retention:\s*\r?\n\s+full:\s*(\d+)");
                    if (mRet.Success) int.TryParse(mRet.Groups[1].Value, out retentionFull);
                    var mCloud = Regex.Match(yaml, @"^cloud:\r?\n(?:  [^\r\n]*\r?\n)*?  path:\s*""?([^\r\n""]+)""?", RegexOptions.Multiline);
                    if (mCloud.Success) cloudPath = mCloud.Groups[1].Value.Trim();
                }
            }
            catch { }
        }

        private bool HasCustomClientId()
        {
            try
            {
                if (!File.Exists(RcloneConfigPath)) return false;
                string conf = File.ReadAllText(RcloneConfigPath, Encoding.UTF8);
                string remoteId = ReadActiveRemoteId();
                if (!string.IsNullOrEmpty(remoteId))
                {
                    var m = Regex.Match(conf, @"\[" + Regex.Escape(remoteId) + @"\]([\s\S]*?)(?=\r?\n\[|$)");
                    return m.Success && Regex.IsMatch(m.Groups[1].Value, @"^\s*client_id\s*=\s*\S+", RegexOptions.Multiline);
                }
                return Regex.IsMatch(conf, @"^\s*client_id\s*=\s*\S+", RegexOptions.Multiline);
            }
            catch { return false; }
        }

        public bool GetStartupEnabled()
        {
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(RunRegKey, false))
                {
                    return rk != null && rk.GetValue(RunRegName) != null;
                }
            }
            catch { return false; }
        }

        public void SetStartupEnabled(bool enable)
        {
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(RunRegKey, true))
                {
                    if (rk == null) return;
                    if (enable)
                    {
                        string exe = Process.GetCurrentProcess().MainModule.FileName;
                        rk.SetValue(RunRegName, "\"" + exe + "\" --silent");
                    }
                    else
                    {
                        if (rk.GetValue(RunRegName) != null) rk.DeleteValue(RunRegName, false);
                    }
                }
            }
            catch { }
        }

        private string ResolveHydraCanonicalName(HydraGameRecord rec)
        {
            if (rec == null) return null;
            if (!string.IsNullOrEmpty(rec.ObjectId) && string.Equals(rec.Shop, "steam", StringComparison.OrdinalIgnoreCase))
            {
                string mapped;
                if (_steamIdToTitle.TryGetValue(rec.ObjectId, out mapped) && !string.IsNullOrEmpty(mapped))
                    return mapped;
            }
            // Strip trademark symbols and common edition suffixes when matching manifest
            string cleaned = Regex.Replace(rec.Title ?? "", @"[\u2122\u00AE\u00A9]", "").Trim();
            cleaned = Regex.Replace(cleaned, @"\s*[-–:]\s*(GOTY|Game of the Year|Definitive|Ultimate|Complete|Enhanced|Remastered)\s*Edition\s*$", "", RegexOptions.IgnoreCase).Trim();
            if (!string.IsNullOrEmpty(cleaned))
            {
                var cands = FindManifestCandidates(cleaned, 1);
                if (cands.Count > 0 && string.Equals(cands[0], cleaned, StringComparison.OrdinalIgnoreCase))
                    return cands[0];
            }
            return !string.IsNullOrEmpty(cleaned) ? cleaned : rec.Title;
        }

        public Dictionary<string, object> BuildFullState()
        {
            var emuList = GetCfgStringList("emulatorSaveBuckets", DefaultBuckets);
            var emuSet = new HashSet<string>(emuList);
            var trackedSet = new HashSet<string>(GetCfgStringList("trackedGames", new string[0]));
            var hiddenSet = new HashSet<string>(GetCfgStringList("hiddenGames", new string[0]));

            var backupByCanonical = new Dictionary<string, ParsedBackup>(StringComparer.OrdinalIgnoreCase);
            var canonicalCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(BackupPath) && Directory.Exists(BackupPath))
            {
                try
                {
                    foreach (string dir in Directory.GetDirectories(BackupPath))
                    {
                        string folder = Path.GetFileName(dir);
                        if (folder.StartsWith(".")) continue;
                        var parsed = ParseMappingYaml(Path.Combine(dir, "mapping.yaml"), dir);
                        string canonical = !string.IsNullOrEmpty(parsed.CanonicalName) ? parsed.CanonicalName : folder;
                        backupByCanonical[canonical] = parsed;
                        canonicalCase[canonical] = canonical;
                    }
                }
                catch { }
            }

            // Refresh Hydra library periodically if stale (> 30s)
            List<HydraGameRecord> hydraList;
            lock (_hydraLock)
            {
                hydraList = new List<HydraGameRecord>(_hydraGames);
            }

            var hydraByCanonical = new Dictionary<string, HydraGameRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var rec in hydraList)
            {
                string canonical = ResolveHydraCanonicalName(rec);
                if (string.IsNullOrWhiteSpace(canonical)) continue;
                HydraGameRecord existing;
                if (!hydraByCanonical.TryGetValue(canonical, out existing) || (rec.Installed && !existing.Installed))
                {
                    hydraByCanonical[canonical] = rec;
                    if (!canonicalCase.ContainsKey(canonical)) canonicalCase[canonical] = canonical;
                }
            }

            var allNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in trackedSet) { allNames.Add(n); if (!canonicalCase.ContainsKey(n)) canonicalCase[n] = n; }
            foreach (var n in emuSet) { allNames.Add(n); canonicalCase[n] = n; }
            foreach (var n in backupByCanonical.Keys) allNames.Add(n);
            foreach (var n in hydraByCanonical.Keys) allNames.Add(n);

            var games = new List<Dictionary<string, object>>();
            long totalCloudBytes = 0;
            string newestBackup = null;
            int protectedCount = 0;
            int installedCount = 0;
            int uninstalledCount = 0;

            foreach (string rawName in allNames)
            {
                string name = canonicalCase.ContainsKey(rawName) ? canonicalCase[rawName] : rawName;
                bool isEmu = emuSet.Contains(name);
                if (hiddenSet.Contains(name) && !isEmu && !hydraByCanonical.ContainsKey(name)) continue;

                ParsedBackup pb;
                if (!backupByCanonical.TryGetValue(name, out pb)) pb = new ParsedBackup();
                totalCloudBytes += pb.TotalSize;
                if (pb.LastBackupAt != null && (newestBackup == null || string.CompareOrdinal(pb.LastBackupAt, newestBackup) > 0))
                    newestBackup = pb.LastBackupAt;

                if (isEmu && pb.Snapshots.Count == 0) continue;
                if (pb.Snapshots.Count > 0) protectedCount++;

                HydraGameRecord hydraRec;
                hydraByCanonical.TryGetValue(name, out hydraRec);
                bool inHydra = (hydraRec != null);
                bool installed = (hydraRec != null && hydraRec.Installed);
                double playHours = (hydraRec != null && hydraRec.PlayTimeMs > 0) ? Math.Round(hydraRec.PlayTimeMs / 3600000.0, 1) : 0.0;

                if (!isEmu)
                {
                    if (installed) installedCount++;
                    else uninstalledCount++;
                }

                string[] emuInfo;
                EmulatorMeta.TryGetValue(name, out emuInfo);
                string displayName = emuInfo != null ? emuInfo[0] : name;
                string subtitle;
                if (emuInfo != null) subtitle = emuInfo[1];
                else if (pb.Files.Count > 0) subtitle = pb.Files.Count + " save file" + (pb.Files.Count == 1 ? "" : "s") + " protected";
                else if (installed) subtitle = playHours > 0 ? ("Installed • " + playHours + "h played") : "Installed on this PC";
                else subtitle = playHours > 0 ? ("Not installed • " + playHours + "h played") : "In Hydra account (not installed)";

                Dictionary<string, object> art;
                if (isEmu && emuInfo != null)
                {
                    art = new Dictionary<string, object>
                    {
                        { "steamId", null }, { "iconUrl", emuInfo[2] }, { "coverUrl", emuInfo[3] },
                        { "heroUrl", emuInfo[3] }, { "capsuleUrl", emuInfo[2] }
                    };
                }
                else
                {
                    string sid = (hydraRec != null && !string.IsNullOrEmpty(hydraRec.ObjectId) && string.Equals(hydraRec.Shop, "steam", StringComparison.OrdinalIgnoreCase))
                        ? hydraRec.ObjectId : null;
                    if (string.IsNullOrEmpty(sid)) _manifestSteamIds.TryGetValue(name, out sid);
                    // Only lazy-fetch steamcmd icons when Hydra didn't already give us an iconUrl
                    bool needIconFetch = (hydraRec == null || string.IsNullOrEmpty(hydraRec.IconUrl)) && (installed || pb.Snapshots.Count > 0 || trackedSet.Contains(name));
                    art = GetSteamArt(sid, needIconFetch);
                    if (hydraRec != null && !string.IsNullOrEmpty(hydraRec.IconUrl)) art["iconUrl"] = hydraRec.IconUrl;
                    if (art["coverUrl"] == null && hydraRec != null && !string.IsNullOrEmpty(hydraRec.LibraryImageUrl)) art["coverUrl"] = hydraRec.LibraryImageUrl;
                    if (art["heroUrl"] == null && hydraRec != null && !string.IsNullOrEmpty(hydraRec.HeroUrl)) art["heroUrl"] = hydraRec.HeroUrl;
                }

                var item = new Dictionary<string, object>
                {
                    { "name", name },
                    { "displayName", displayName },
                    { "subtitle", subtitle },
                    { "isEmulatorBucket", isEmu },
                    { "inHydra", inHydra },
                    { "installed", installed },
                    { "playTimeHours", playHours },
                    { "executablePath", hydraRec != null ? hydraRec.ExecutablePath : null },
                    { "tracked", trackedSet.Contains(name) || isEmu },
                    { "hasBackup", pb.Snapshots.Count > 0 },
                    { "totalSize", pb.TotalSize },
                    { "latestSize", pb.LatestSize },
                    { "lastBackupAt", pb.LastBackupAt },
                    { "snapshots", pb.Snapshots },
                    { "files", pb.Files.Take(80).ToList() },
                    { "totalFilesCount", pb.Files.Count },
                    { "steamId", art["steamId"] },
                    { "iconUrl", art["iconUrl"] },
                    { "coverUrl", art["coverUrl"] },
                    { "heroUrl", art["heroUrl"] },
                    { "capsuleUrl", art["capsuleUrl"] }
                };
                games.Add(item);
            }

            games.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                bool ae = (bool)a["isEmulatorBucket"], be = (bool)b["isEmulatorBucket"];
                if (ae != be) return ae ? 1 : -1;
                bool ai = (bool)a["installed"], bi = (bool)b["installed"];
                if (ai != bi) return ai ? -1 : 1;
                bool ah = (bool)a["hasBackup"], bh = (bool)b["hasBackup"];
                if (ah != bh) return ah ? -1 : 1;
                double ap = Convert.ToDouble(a["playTimeHours"]), bp = Convert.ToDouble(b["playTimeHours"]);
                if (ap != bp) return bp.CompareTo(ap);
                return string.Compare(a["displayName"].ToString(), b["displayName"].ToString(), StringComparison.OrdinalIgnoreCase);
            });

            int retFull;
            string cloudFolder;
            ReadLudusaviSettings(out retFull, out cloudFolder);

            List<Dictionary<string, object>> logSnap;
            lock (_logLock) { logSnap = Logs.Take(50).ToList(); }

            return new Dictionary<string, object>
            {
                { "status", Status },
                { "statusText", StatusText },
                { "hydraRunning", HydraRunning },
                { "activeGame", ActiveGame },
                { "syncProgress", new Dictionary<string, object>
                    {
                        { "active", SyncActive }, { "label", SyncLabel }, { "target", SyncTarget }, { "startedAt", SyncStartedAt }
                    }
                },
                { "lastSyncAt", LastSyncAt ?? newestBackup },
                { "totalCloudBytes", totalCloudBytes },
                { "protectedCount", protectedCount },
                { "installedCount", installedCount },
                { "uninstalledCount", uninstalledCount },
                { "hydraLibraryCount", hydraList.Count },
                { "manifestCount", ManifestCount },
                { "username", Environment.UserName },
                { "auth", new Dictionary<string, object>
                    {
                        { "signedIn", AuthSignedIn },
                        { "signingIn", AuthSigningIn },
                        { "remoteId", AuthRemoteId },
                        { "user", AuthUser },
                        { "quota", AuthQuota }
                    }
                },
                { "config", new Dictionary<string, object>
                    {
                        { "cloudFolder", cloudFolder },
                        { "autoSyncOnExit", GetCfgBool("autoSyncOnExit", true) },
                        { "postExitDelaySeconds", GetCfgInt("postExitDelaySeconds", 3) },
                        { "retentionFull", retFull },
                        { "startWithWindows", GetStartupEnabled() },
                        { "hasCustomClientId", HasCustomClientId() },
                        { "backupPath", BackupPath }
                    }
                },
                { "games", games },
                { "logs", logSnap }
            };
        }

        // --- Accurate 3-stage game matching ---
        private string DetectSteamAppIdFromExe(string exePath)
        {
            if (string.IsNullOrEmpty(exePath)) return null;
            string dir = Path.GetDirectoryName(exePath);
            string[] iniNames = new string[] { "steam_emu.ini", "codex.ini", "rune.ini", "tenoke.ini", "flt.ini", "OnlineFix.ini", "steam_api.ini", "steam_api64.ini", "valve.ini" };

            for (int i = 0; i < 3 && !string.IsNullOrEmpty(dir); i++)
            {
                string[] txtPaths = new string[] { Path.Combine(dir, "steam_appid.txt"), Path.Combine(dir, "steam_settings", "steam_appid.txt") };
                foreach (string p in txtPaths)
                {
                    try
                    {
                        if (File.Exists(p))
                        {
                            var m = Regex.Match(File.ReadAllText(p, Encoding.UTF8), @"\b(\d{4,8})\b");
                            if (m.Success) return m.Groups[1].Value;
                        }
                    }
                    catch { }
                }
                foreach (string ini in iniNames)
                {
                    try
                    {
                        string p = Path.Combine(dir, ini);
                        if (File.Exists(p))
                        {
                            var m = Regex.Match(File.ReadAllText(p, Encoding.UTF8), @"^\s*(?:AppId|RealAppId|SteamAppId)\s*=\s*(\d{4,8})\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                            if (m.Success) return m.Groups[1].Value;
                        }
                    }
                    catch { }
                }
                var parent = Directory.GetParent(dir);
                dir = parent != null ? parent.FullName : null;
            }
            return null;
        }

        private List<string> FindManifestCandidates(string rawQuery, int limit)
        {
            var res = new List<string>();
            if (string.IsNullOrWhiteSpace(rawQuery)) return res;
            string q = rawQuery.Trim().ToLowerInvariant();
            if (q.Length < 2) return res;

            var exact = new List<string>();
            var colon = new List<string>();
            var prefix = new List<string>();
            var word = new List<string>();
            var wordRe = new Regex(@"\b" + Regex.Escape(q) + @"\b", RegexOptions.IgnoreCase);

            var snap = _manifestTitles;
            for (int i = 0; i < snap.Count; i++)
            {
                string t = snap[i];
                string tl = t.ToLowerInvariant();
                if (tl == q) exact.Add(t);
                else if (tl.StartsWith(q + ":") || tl.StartsWith(q + " -") || tl.StartsWith(q + " \u2013")) colon.Add(t);
                else if (tl.StartsWith(q + " ")) prefix.Add(t);
                else if (q.Length >= 4 && wordRe.IsMatch(t)) word.Add(t);
            }

            Comparison<string> byLen = delegate(string a, string b) { return a.Length.CompareTo(b.Length); };
            colon.Sort(byLen);
            prefix.Sort(byLen);
            word.Sort(byLen);
            return exact.Concat(colon).Concat(prefix).Concat(word).Take(limit).ToList();
        }

        private static string NormalizeExePath(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return "";
            try { return Path.GetFullPath(p.Trim().Trim('"')).TrimEnd('\\', '/').ToLowerInvariant(); }
            catch { return p.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\').ToLowerInvariant(); }
        }

        private async Task<string> ResolveLudusaviTitleAsync(List<string> candidates, List<string> exePaths)
        {
            if (exePaths != null)
            {
                // Stage 0: Exact match against known installed Hydra library executable paths
                List<HydraGameRecord> hydraSnap;
                lock (_hydraLock) { hydraSnap = new List<HydraGameRecord>(_hydraGames); }
                foreach (string exe in exePaths)
                {
                    string normExe = NormalizeExePath(exe);
                    if (string.IsNullOrEmpty(normExe)) continue;
                    foreach (var rec in hydraSnap)
                    {
                        if (!rec.Installed || string.IsNullOrWhiteSpace(rec.ExecutablePath)) continue;
                        if (string.Equals(NormalizeExePath(rec.ExecutablePath), normExe, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrEmpty(rec.ObjectId) && string.Equals(rec.Shop, "steam", StringComparison.OrdinalIgnoreCase))
                            {
                                string mapped;
                                if (_steamIdToTitle.TryGetValue(rec.ObjectId, out mapped) && !string.IsNullOrEmpty(mapped))
                                {
                                    AddLog("Matched Hydra library game (AppID " + rec.ObjectId + ") -> \"" + mapped + "\"", "INFO");
                                    return mapped;
                                }
                            }
                            string canon = ResolveHydraCanonicalName(rec);
                            if (!string.IsNullOrEmpty(canon) && _manifestSteamIds.ContainsKey(canon))
                            {
                                AddLog("Matched Hydra library game -> \"" + canon + "\"", "INFO");
                                return canon;
                            }
                        }
                    }
                }

                foreach (string exe in exePaths)
                {
                    string appId = DetectSteamAppIdFromExe(exe);
                    if (!string.IsNullOrEmpty(appId))
                    {
                        string title;
                        if (_steamIdToTitle.TryGetValue(appId, out title))
                        {
                            AddLog("Identified Steam AppID " + appId + " -> \"" + title + "\"", "INFO");
                            return title;
                        }
                        var r = await RunCommandAsync(LudusaviPath, new string[] { "--no-manifest-update", "find", "--backup", "--steam-id", appId }, 15000, null);
                        if (r.ExitCode == 0 && !string.IsNullOrWhiteSpace(r.StdOut))
                        {
                            string first = r.StdOut.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                            if (!string.IsNullOrEmpty(first)) return first.Trim();
                        }
                    }
                }
            }

            var clean = (candidates ?? new List<string>()).Select(delegate(string s) { return (s ?? "").Trim(); }).Where(delegate(string s) { return s.Length >= 2; }).Distinct().ToList();
            var pool = new List<string>();
            foreach (string c in clean)
            {
                foreach (string m in FindManifestCandidates(c, 6))
                    if (!pool.Contains(m)) pool.Add(m);
            }
            foreach (string c in clean)
            {
                var r = await RunCommandAsync(LudusaviPath, new string[] { "--no-manifest-update", "find", "--backup", "--normalized", c }, 15000, null);
                if (r.ExitCode == 0 && !string.IsNullOrWhiteSpace(r.StdOut))
                {
                    foreach (string line in r.StdOut.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        if (!pool.Contains(line.Trim())) pool.Add(line.Trim());
                }
            }
            if (pool.Count == 0) return null;

            var checkList = pool.Take(12).ToList();
            var args = new List<string> { "--no-manifest-update", "backup", "--preview", "--no-cloud-sync", "--api" };
            args.AddRange(checkList);
            var prev = await RunCommandAsync(LudusaviPath, args, 20000, null);
            if (prev.ExitCode == 0 && !string.IsNullOrWhiteSpace(prev.StdOut))
            {
                var json = ParseJsonDict(prev.StdOut);
                object gObj;
                if (json.TryGetValue("games", out gObj) && gObj is Dictionary<string, object>)
                {
                    var found = (Dictionary<string, object>)gObj;
                    foreach (string p in checkList)
                        if (found.ContainsKey(p)) return p;
                    if (found.Count > 0) return found.Keys.First();
                }
            }

            if (clean.Count > 0)
            {
                var strong = FindManifestCandidates(clean[0], 1);
                if (strong.Count > 0) return strong[0];
            }
            return null;
        }

        private string LookupSteamAppIdForGame(string gameName)
        {
            if (string.IsNullOrWhiteSpace(gameName)) return null;
            string sid;
            if (_manifestSteamIds.TryGetValue(gameName, out sid) && !string.IsNullOrEmpty(sid)) return sid;
            lock (_hydraLock)
            {
                foreach (var rec in _hydraGames)
                {
                    if (string.Equals(rec.Shop, "steam", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(rec.ObjectId))
                    {
                        string canon = ResolveHydraCanonicalName(rec);
                        if (string.Equals(canon, gameName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(rec.Title, gameName, StringComparison.OrdinalIgnoreCase))
                            return rec.ObjectId;
                    }
                }
            }
            return null;
        }

        public void EnsurePerGameEmulatorExtension(string gameName)
        {
            if (string.IsNullOrWhiteSpace(gameName)) return;
            if (EmulatorMeta.ContainsKey(gameName)) return;

            string appId = LookupSteamAppIdForGame(gameName);
            if (string.IsNullOrEmpty(appId) || !Regex.IsMatch(appId, @"^\d+$")) return;

            try
            {
                if (!File.Exists(LudusaviConfigPath)) EnsureLudusaviConfigured(ReadActiveRemoteId());
                string yaml = File.ReadAllText(LudusaviConfigPath, Encoding.UTF8);

                // Skip if a customGames entry for this game already exists
                string quotedName = ToJson(gameName);
                if (yaml.IndexOf("- name: " + quotedName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    yaml.IndexOf("- name: " + gameName + "\r", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    yaml.IndexOf("- name: " + gameName + "\n", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return;
                }

                string[] emuPaths = new string[]
                {
                    "<winPublic>/Documents/Steam/RUNE/" + appId,
                    "<winPublic>/Documents/Steam/CODEX/" + appId,
                    "<winAppData>/Steam/CODEX/" + appId,
                    "<winAppData>/Goldberg SteamEmu Saves/" + appId,
                    "<winAppData>/GSE Saves/" + appId,
                    "<winPublic>/Documents/OnlineFix/" + appId,
                    "<winPublic>/Documents/EMPRESS/" + appId,
                    "<winAppData>/EMPRESS/" + appId,
                    "<winProgramData>/RLD!/" + appId,
                    "<winAppData>/FLT/" + appId,
                    "<winAppData>/SmartSteamEmu/" + appId
                };

                var sb = new StringBuilder();
                sb.AppendLine("  - name: " + quotedName);
                sb.AppendLine("    integration: extend");
                sb.AppendLine("    files:");
                foreach (string p in emuPaths) sb.AppendLine("      - \"" + p + "\"");
                sb.Append("    registry: []");

                if (Regex.IsMatch(yaml, @"^customGames:\s*\[\]\s*$", RegexOptions.Multiline))
                    yaml = Regex.Replace(yaml, @"^customGames:\s*\[\]\s*$", "customGames:\n" + sb.ToString(), RegexOptions.Multiline);
                else if (Regex.IsMatch(yaml, @"^customGames:\s*$", RegexOptions.Multiline))
                    yaml = yaml.TrimEnd() + "\n" + sb.ToString() + "\n";
                else
                    yaml = yaml.TrimEnd() + "\ncustomGames:\n" + sb.ToString() + "\n";

                File.WriteAllText(LudusaviConfigPath, yaml, Utf8NoBom);
                AddLog("Linked per-game achievement & emulator folders (AppID " + appId + ") for \"" + gameName + "\".", "INFO");
            }
            catch { }
        }

        // --- Sync, Pull, Restore ---
        public async Task<Dictionary<string, object>> PerformSyncAsync(string singleGame, List<string> candidates, List<string> exePaths, string reason)
        {
            if (!AuthSignedIn)
            {
                SendToast("Sign In Required", "Click \"Sign in\" at the top-left first to connect Google Drive.", "info");
                return new Dictionary<string, object> { { "ok", false }, { "error", "Not signed in." } };
            }
            lock (_syncLock)
            {
                if (SyncActive) return new Dictionary<string, object> { { "ok", false }, { "error", "Sync already running." } };
                SyncActive = true;
            }

            Status = "syncing";
            SyncTarget = singleGame ?? "all";
            SyncStartedAt = DateTime.UtcNow.ToString("o");
            SyncLabel = singleGame != null ? ("Syncing " + singleGame + " to Google Drive...") : "Syncing cloud saves to Google Drive...";
            StatusText = SyncLabel;
            BroadcastState();

            try
            {
                var targets = new List<string>();
                Action<string> addTarget = delegate(string t) { if (!string.IsNullOrWhiteSpace(t) && !targets.Contains(t)) targets.Add(t); };
                string matchedTitle = singleGame;

                if (singleGame == null && ((candidates != null && candidates.Count > 0) || (exePaths != null && exePaths.Count > 0)))
                {
                    matchedTitle = await ResolveLudusaviTitleAsync(candidates, exePaths);
                    if (!string.IsNullOrEmpty(matchedTitle))
                    {
                        AddLog("Matched exited Hydra game to \"" + matchedTitle + "\"", "INFO");
                        addTarget(matchedTitle);
                        var tracked = GetCfgStringList("trackedGames", new string[0]);
                        if (!tracked.Contains(matchedTitle)) { tracked.Add(matchedTitle); Config["trackedGames"] = tracked.ToArray(); }
                        var hidden = GetCfgStringList("hiddenGames", new string[0]);
                        if (hidden.Remove(matchedTitle)) Config["hiddenGames"] = hidden.ToArray();
                        SaveConfig();
                    }
                }

                if (singleGame != null)
                {
                    addTarget(singleGame);
                }
                else if (!string.IsNullOrEmpty(matchedTitle))
                {
                    // Per-game AppID extension already includes this game's own Steam emulator achievements;
                    // only include UplayEmu bucket when auto-syncing to avoid cross-PC conflicts on shared Steam buckets.
                    addTarget("Hydra - Goldberg UplayEmu Saves");
                }
                else
                {
                    foreach (string g in GetCfgStringList("trackedGames", new string[0])) addTarget(g);
                    foreach (string b in GetCfgStringList("emulatorSaveBuckets", DefaultBuckets)) addTarget(b);
                }

                // Ensure every Steam game being backed up includes its own per-AppID achievement/emulator folder
                foreach (string t in targets) EnsurePerGameEmulatorExtension(t);

                if (singleGame == null ||
                    (!string.IsNullOrEmpty(matchedTitle) && matchedTitle.IndexOf("Spider-Man 2", StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (singleGame != null && (singleGame.IndexOf("Spider-Man 2", StringComparison.OrdinalIgnoreCase) >= 0 || singleGame.IndexOf("RUNE", StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    SyncSpiderMan2AchievementsFromSave(true);
                }

                AddLog((reason ?? "Sync") + ": backing up " + targets.Count + " target(s)...", "INFO");
                SyncLabel = !string.IsNullOrEmpty(matchedTitle)
                    ? ("Uploading \"" + matchedTitle + "\" to Google Drive...")
                    : ("Uploading " + targets.Count + " save sets to Google Drive...");
                StatusText = SyncLabel;
                BroadcastState();

                var args = new List<string> { "--no-manifest-update", "backup", "--force" };
                args.AddRange(targets);
                var res = await RunCommandAsync(LudusaviPath, args, 600000, null);
                string combined = (res.StdOut + "\n" + res.StdErr).Trim();

                lock (_syncLock) { SyncActive = false; }
                SyncLabel = "";
                SyncTarget = null;
                SyncStartedAt = null;

                if (res.ExitCode == 0)
                {
                    LastSyncAt = DateTime.UtcNow.ToString("o");
                    Status = _activePids.Count > 0 ? "playing" : "idle";
                    StatusText = (_activePids.Count > 0 && ActiveGame != null) ? ("Playing: " + ActiveGame["displayName"]) : "Watching Hydra Launcher";
                    var gm = Regex.Match(res.StdOut, @"Games:\s*([^\r\n]+)");
                    var sm = Regex.Match(res.StdOut, @"Size:\s*([^\r\n]+)");
                    bool foundZero = gm.Success && Regex.IsMatch(gm.Groups[1].Value.Trim(), @"^0\b");
                    if (singleGame != null && foundZero)
                    {
                        AddLog("No local save files found on this PC for \"" + singleGame + "\".", "INFO");
                        SendToast("No Local Saves Found", "No save files were found on this PC for \"" + singleGame + "\".", "info");
                    }
                    else
                    {
                        if (singleGame != null)
                        {
                            var trk = GetCfgStringList("trackedGames", new string[0]);
                            if (!trk.Contains(singleGame)) { trk.Add(singleGame); Config["trackedGames"] = trk.ToArray(); SaveConfig(); }
                        }
                        string detail = (gm.Success && sm.Success) ? (gm.Groups[1].Value.Trim() + " (" + sm.Groups[1].Value.Trim() + ")") : "Up to date";
                        AddLog("Synced to Google Drive — " + detail, "SUCCESS");
                        SendToast("Cloud Saves Synced", !string.IsNullOrEmpty(matchedTitle) ? ("\"" + matchedTitle + "\" is backed up to Google Drive.") : ("Synced to Google Drive: " + detail), "success");
                    }
                    BroadcastState();
                    return new Dictionary<string, object> { { "ok", true }, { "foundZero", foundZero } };
                }
                else
                {
                    bool isConflict = Regex.IsMatch(combined, "conflict|Cloud changes|differ", RegexOptions.IgnoreCase);
                    Status = "error";
                    StatusText = isConflict ? "Cloud conflict — Pull from Drive to resolve" : "Last sync failed — check Activity";
                    string msg = isConflict ? "Google Drive has newer saves. Click \"Pull from Drive\" first." : (!string.IsNullOrEmpty(res.StdErr) ? res.StdErr : res.StdOut);
                    if (msg.Length > 260) msg = msg.Substring(0, 260);
                    AddLog("Sync error: " + msg, "ERROR");
                    SendToast(isConflict ? "Cloud Conflict Detected" : "Sync Failed", msg, "error");
                    BroadcastState();
                    return new Dictionary<string, object> { { "ok", false }, { "error", msg }, { "conflict", isConflict } };
                }
            }
            catch (Exception ex)
            {
                lock (_syncLock) { SyncActive = false; }
                Status = "error";
                StatusText = "Sync failed";
                AddLog("Unexpected sync error: " + ex.Message, "ERROR");
                BroadcastState();
                return new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } };
            }
        }

        public async Task<Dictionary<string, object>> PerformPullAsync()
        {
            if (!AuthSignedIn)
            {
                SendToast("Sign In Required", "Sign in with Google first to pull saves.", "info");
                return new Dictionary<string, object> { { "ok", false }, { "error", "Not signed in." } };
            }
            lock (_syncLock)
            {
                if (SyncActive) return new Dictionary<string, object> { { "ok", false }, { "error", "Sync already running." } };
                SyncActive = true;
            }
            Status = "syncing";
            SyncLabel = "Pulling latest saves from Google Drive...";
            SyncTarget = "pull";
            StatusText = SyncLabel;
            BroadcastState();

            AddLog("Pulling latest save backups from Google Drive...", "INFO");
            var res = await RunCommandAsync(LudusaviPath, new string[] { "--no-manifest-update", "cloud", "download", "--force" }, 600000, null);
            lock (_syncLock) { SyncActive = false; }
            SyncLabel = ""; SyncTarget = null;

            if (res.ExitCode == 0)
            {
                Status = "idle";
                StatusText = "Watching Hydra Launcher";
                LastSyncAt = DateTime.UtcNow.ToString("o");
                AddLog("Downloaded latest save backups from Google Drive.", "SUCCESS");
                SendToast("Pulled from Google Drive", "All snapshots are up to date with Google Drive.", "success");
                BroadcastState();
                return new Dictionary<string, object> { { "ok", true } };
            }
            string msg = !string.IsNullOrEmpty(res.StdErr) ? res.StdErr : res.StdOut;
            if (msg.Length > 240) msg = msg.Substring(0, 240);
            Status = "error";
            StatusText = "Pull from Drive failed";
            AddLog("Pull failed: " + msg, "ERROR");
            SendToast("Pull Failed", msg, "error");
            BroadcastState();
            return new Dictionary<string, object> { { "ok", false }, { "error", msg } };
        }

        public async Task<Dictionary<string, object>> PerformRestoreAsync(string gameName, string backupId)
        {
            if (string.IsNullOrWhiteSpace(gameName))
                return new Dictionary<string, object> { { "ok", false }, { "error", "Missing game name." } };
            lock (_syncLock)
            {
                if (SyncActive) return new Dictionary<string, object> { { "ok", false }, { "error", "Wait for current sync to finish." } };
                SyncActive = true;
            }
            Status = "syncing";
            SyncLabel = "Restoring " + gameName + "...";
            SyncTarget = gameName;
            StatusText = SyncLabel;
            BroadcastState();

            var args = new List<string> { "--no-manifest-update", "restore", "--force", "--no-cloud-sync" };
            if (!string.IsNullOrEmpty(backupId)) { args.Add("--backup"); args.Add(backupId); }
            args.Add(gameName);

            AddLog("Restoring \"" + gameName + "\"...", "INFO");
            var res = await RunCommandAsync(LudusaviPath, args, 120000, null);
            lock (_syncLock) { SyncActive = false; }
            SyncLabel = ""; SyncTarget = null;

            if (res.ExitCode == 0)
            {
                Status = "idle";
                StatusText = AuthSignedIn ? "Watching Hydra Launcher" : "Sign in with Google to enable cloud sync";
                AddLog("Restored save files for \"" + gameName + "\".", "SUCCESS");
                SendToast("Save Restored", "Successfully restored \"" + gameName + "\" to your PC.", "success");
                BroadcastState();
                return new Dictionary<string, object> { { "ok", true } };
            }
            string msg = !string.IsNullOrEmpty(res.StdErr) ? res.StdErr : res.StdOut;
            if (msg.Length > 240) msg = msg.Substring(0, 240);
            Status = "error";
            StatusText = "Restore failed";
            AddLog("Restore failed: " + msg, "ERROR");
            SendToast("Restore Failed", msg, "error");
            BroadcastState();
            return new Dictionary<string, object> { { "ok", false }, { "error", msg } };
        }

        public void AddGame(string name, List<string> customPaths)
        {
            if (customPaths != null && customPaths.Count > 0)
            {
                if (!File.Exists(LudusaviConfigPath)) EnsureLudusaviConfigured(ReadActiveRemoteId());
                string yaml = File.ReadAllText(LudusaviConfigPath, Encoding.UTF8);
                var sb = new StringBuilder();
                sb.AppendLine("  - name: " + ToJson(name));
                sb.AppendLine("    files:");
                foreach (string p in customPaths)
                    sb.AppendLine("      - " + ToJson(p.Replace('\\', '/').Trim()));
                sb.Append("    registry: []");
                if (Regex.IsMatch(yaml, @"^customGames:\s*\[\]\s*$", RegexOptions.Multiline))
                    yaml = Regex.Replace(yaml, @"^customGames:\s*\[\]\s*$", "customGames:\n" + sb.ToString(), RegexOptions.Multiline);
                else
                    yaml = yaml.TrimEnd() + "\n" + sb.ToString() + "\n";
                File.WriteAllText(LudusaviConfigPath, yaml, Utf8NoBom);
            }
            var tracked = GetCfgStringList("trackedGames", new string[0]);
            if (!tracked.Contains(name)) { tracked.Add(name); Config["trackedGames"] = tracked.ToArray(); }
            var hidden = GetCfgStringList("hiddenGames", new string[0]);
            if (hidden.Remove(name)) Config["hiddenGames"] = hidden.ToArray();
            SaveConfig();
            AddLog("Added \"" + name + "\" to cloud library.", "SUCCESS");
            SendToast("Game Added", "\"" + name + "\" is now tracked for Google Drive cloud saves.", "success");
            BroadcastState();
        }

        public void RemoveGame(string name)
        {
            var tracked = GetCfgStringList("trackedGames", new string[0]);
            tracked.Remove(name);
            Config["trackedGames"] = tracked.ToArray();
            var hidden = GetCfgStringList("hiddenGames", new string[0]);
            if (!hidden.Contains(name)) hidden.Add(name);
            Config["hiddenGames"] = hidden.ToArray();
            SaveConfig();
            AddLog("Removed \"" + name + "\" from cloud library.", "INFO");
            BroadcastState();
        }

        public void UpdateSettings(Dictionary<string, object> body)
        {
            object v;
            if (body.TryGetValue("autoSyncOnExit", out v) && v is bool) Config["autoSyncOnExit"] = (bool)v;
            if (body.TryGetValue("postExitDelaySeconds", out v) && v != null)
            {
                int n;
                if (int.TryParse(v.ToString(), out n)) Config["postExitDelaySeconds"] = Math.Max(1, Math.Min(30, n));
            }
            SaveConfig();

            if (body.TryGetValue("retentionFull", out v) && v != null)
            {
                int r;
                if (int.TryParse(v.ToString(), out r))
                {
                    r = Math.Max(1, Math.Min(20, r));
                    if (!File.Exists(LudusaviConfigPath)) EnsureLudusaviConfigured(ReadActiveRemoteId());
                    string yaml = File.ReadAllText(LudusaviConfigPath, Encoding.UTF8);
                    yaml = Regex.Replace(yaml, @"(retention:\s*\r?\n\s+full:\s*)\d+", "${1}" + r);
                    File.WriteAllText(LudusaviConfigPath, yaml, Utf8NoBom);
                }
            }
            if (body.TryGetValue("startWithWindows", out v) && v is bool) SetStartupEnabled((bool)v);

            object idObj, secObj;
            if (body.TryGetValue("gdriveClientId", out idObj) && body.TryGetValue("gdriveClientSecret", out secObj) &&
                idObj != null && secObj != null && !string.IsNullOrWhiteSpace(idObj.ToString()) && !string.IsNullOrWhiteSpace(secObj.ToString()))
            {
                if (!File.Exists(RcloneConfigPath)) throw new Exception("Sign in with Google first before adding custom OAuth credentials.");
                string conf = File.ReadAllText(RcloneConfigPath, Encoding.UTF8);
                string remoteId = ReadActiveRemoteId();
                Func<string, string, string, string> setKey = delegate(string text, string key, string val)
                {
                    var re = new Regex("^" + key + @"\s*=.*$", RegexOptions.Multiline);
                    if (re.IsMatch(text)) return re.Replace(text, key + " = " + val);
                    var hdr = !string.IsNullOrEmpty(remoteId)
                        ? new Regex(@"(\[" + Regex.Escape(remoteId) + @"\][^\r\n]*\r?\n)")
                        : new Regex(@"(\[ludusavi[^\]]*\][^\r\n]*\r?\n)");
                    return hdr.Replace(text, "$1" + key + " = " + val + "\n", 1);
                };
                conf = setKey(conf, "client_id", idObj.ToString().Trim());
                conf = setKey(conf, "client_secret", secObj.ToString().Trim());
                File.WriteAllText(RcloneConfigPath, conf, Utf8NoBom);
                AddLog("Saved personal Google Drive OAuth Client ID.", "SUCCESS");

                object recObj;
                if (body.TryGetValue("reconnect", out recObj) && recObj is bool && (bool)recObj)
                    Task.Run(async delegate { await PerformReconnectOAuthAsync(); });
                else
                    SendToast("Credentials Saved", "Personal Google Drive API credentials saved.", "success");
            }
            BroadcastState();
        }

        public void OpenDrive()
        {
            string url = "https://drive.google.com/drive/search?q=" + Uri.EscapeDataString(GetCfgStr("cloudFolder", "HydraCloudSaves"));
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        public void OpenLudusavi()
        {
            if (!string.IsNullOrEmpty(LudusaviPath) && File.Exists(LudusaviPath))
            {
                try { Process.Start(new ProcessStartInfo(LudusaviPath) { UseShellExecute = true }); } catch { }
            }
        }

        public bool OpenHydraLauncher()
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] candidates = new string[]
            {
                Path.Combine(localApp, "Programs", "Hydra Neo", "Hydra Neo.exe"),
                Path.Combine(localApp, "Programs", "hydra", "Hydra.exe")
            };
            foreach (string exe in candidates)
            {
                if (File.Exists(exe))
                {
                    try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); return true; } catch { }
                }
            }
            return false;
        }

        public bool OpenSaveFolder(string targetPath)
        {
            if (string.IsNullOrWhiteSpace(targetPath)) return false;
            string norm = targetPath.Replace('/', '\\');
            string dir = Directory.Exists(norm) ? norm : (File.Exists(norm) ? Path.GetDirectoryName(norm) : null);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                try { Process.Start("explorer.exe", dir); return true; } catch { }
            }
            return false;
        }

        // --- Native WMI Process Watcher (zero PowerShell overhead!) ---
        private List<string> ExtractCandidates(string exePath, string winTitle)
        {
            var cands = new List<string>();
            if (!string.IsNullOrWhiteSpace(winTitle) && winTitle.Trim().Length >= 2)
            {
                string clean = Regex.Replace(winTitle, @"\s*\((DX11|DX12|Vulkan|64-bit|32-bit)\)\s*$", "", RegexOptions.IgnoreCase).Trim();
                if (clean.Length >= 2) cands.Add(clean);
            }
            if (!string.IsNullOrEmpty(exePath))
            {
                var generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bin", "binaries", "win64", "win32", "x64", "x86", "release", "shipping", "game", "games", "engine", "retail", "program files", "program files (x86)", "steamapps", "common", "downloads", "hydra", "desktop" };
                string dir = Path.GetDirectoryName(exePath);
                for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
                {
                    string leaf = Path.GetFileName(dir);
                    if (!string.IsNullOrEmpty(leaf) && !generic.Contains(leaf))
                    {
                        string cleaned = Regex.Replace(Regex.Replace(leaf, @"\s*[\[\(].*?[\]\)]\s*", " "), @"\s+", " ").Trim();
                        if (cleaned.Length >= 2 && !cands.Contains(cleaned)) cands.Add(cleaned);
                    }
                    var parent = Directory.GetParent(dir);
                    dir = parent != null ? parent.FullName : null;
                }
                string baseName = Path.GetFileNameWithoutExtension(exePath);
                string cleanExe = Regex.Replace(Regex.Replace(baseName, @"(-Win64-Shipping|-Win32-Shipping|_x64|_dx12|_dx11|_plus|_shipping)$", "", RegexOptions.IgnoreCase), @"[_-]+", " ").Trim();
                if (cleanExe.Length >= 2 && !cands.Contains(cleanExe)) cands.Add(cleanExe);
            }
            return cands;
        }

        private void PollHydraProcesses()
        {
            if (Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0) return;
            try
            {
                PollSpiderMan2LiveAchievements();

                var hydraProcs = Process.GetProcessesByName("Hydra");
                var hydraNeoProcs = Process.GetProcessesByName("Hydra Neo");
                bool hydraOpen = hydraProcs.Length > 0 || hydraNeoProcs.Length > 0;
                foreach (var hp in hydraProcs) hp.Dispose();
                foreach (var hp in hydraNeoProcs) hp.Dispose();

                if (hydraOpen != HydraRunning) { HydraRunning = hydraOpen; BroadcastState(); }
                DateTime latestDbWrite = HydraDbReader.GetHydraDbLastWriteUtc();
                if (latestDbWrite > _lastHydraDbWrite) RefreshHydraLibrary(true);
                else if ((DateTime.UtcNow - _lastHydraRefresh).TotalSeconds >= 30) RefreshHydraLibrary(false);

                // Build lookup of known installed Hydra game executables (for tracking detached & direct launches too)
                var hiddenSet = new HashSet<string>(GetCfgStringList("hiddenGames", new string[0]), StringComparer.OrdinalIgnoreCase);
                var knownExeToHydra = new Dictionary<string, HydraGameRecord>(StringComparer.OrdinalIgnoreCase);
                var knownProcNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lock (_hydraLock)
                {
                    foreach (var rec in _hydraGames)
                    {
                        if (!rec.Installed || string.IsNullOrWhiteSpace(rec.ExecutablePath)) continue;
                        string canon = ResolveHydraCanonicalName(rec);
                        if ((!string.IsNullOrEmpty(canon) && hiddenSet.Contains(canon)) ||
                            (!string.IsNullOrEmpty(rec.Title) && hiddenSet.Contains(rec.Title)))
                            continue;
                        string norm = NormalizeExePath(rec.ExecutablePath);
                        if (!string.IsNullOrEmpty(norm) && !knownExeToHydra.ContainsKey(norm))
                        {
                            knownExeToHydra[norm] = rec;
                            try
                            {
                                string baseName = Path.GetFileNameWithoutExtension(rec.ExecutablePath);
                                if (!string.IsNullOrWhiteSpace(baseName)) knownProcNames.Add(baseName);
                            }
                            catch { }
                        }
                    }
                }

                if (!hydraOpen && _activePids.Count == 0)
                {
                    if (knownProcNames.Count == 0) return;
                    bool anyKnownRunning = false;
                    foreach (string pn in knownProcNames)
                    {
                        try
                        {
                            var procs = Process.GetProcessesByName(pn);
                            if (procs.Length > 0) anyKnownRunning = true;
                            foreach (var p in procs) p.Dispose();
                            if (anyKnownRunning) break;
                        }
                        catch { }
                    }
                    if (!anyKnownRunning) return;
                }

                var byPid = new Dictionary<int, Tuple<int, string, string>>();
                var hydraPids = new HashSet<int>();
                using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, Name, ExecutablePath FROM Win32_Process"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject mo in results)
                    {
                        try
                        {
                            int pid = Convert.ToInt32(mo["ProcessId"]);
                            int ppid = Convert.ToInt32(mo["ParentProcessId"]);
                            string name = (mo["Name"] ?? "").ToString();
                            string exe = mo["ExecutablePath"] != null ? mo["ExecutablePath"].ToString() : "";
                            byPid[pid] = Tuple.Create(ppid, name, exe);
                            if (name.Equals("hydra.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("hydra neo.exe", StringComparison.OrdinalIgnoreCase)) hydraPids.Add(pid);
                        }
                        catch { }
                    }
                }

                var ignored = new HashSet<string>(DefaultIgnored, StringComparer.OrdinalIgnoreCase);
                foreach (string ig in GetCfgStringList("ignoredProcessNames", null)) ignored.Add(ig);
                string localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
                string hydraDir = Path.Combine(localPrograms, "hydra");
                string hydraNeoDir = Path.Combine(localPrograms, "Hydra Neo");
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

                foreach (var kv in byPid)
                {
                    int pid = kv.Key;
                    int ppid = kv.Value.Item1;
                    string name = kv.Value.Item2;
                    string exe = kv.Value.Item3;
                    if (_activePids.ContainsKey(pid)) continue;

                    string normExe = NormalizeExePath(exe);
                    HydraGameRecord matchedHydra = null;
                    if (!string.IsNullOrEmpty(normExe)) knownExeToHydra.TryGetValue(normExe, out matchedHydra);
                    bool isHydraChild = hydraPids.Contains(ppid) || _activePids.ContainsKey(ppid);

                    if (matchedHydra == null && !isHydraChild) continue;
                    if (ignored.Contains(name)) continue;
                    if (matchedHydra == null && !string.IsNullOrEmpty(exe) &&
                        (exe.StartsWith(hydraDir, StringComparison.OrdinalIgnoreCase) ||
                         exe.StartsWith(hydraNeoDir, StringComparison.OrdinalIgnoreCase) ||
                         exe.StartsWith(winDir, StringComparison.OrdinalIgnoreCase) ||
                         exe.IndexOf(@"\Microsoft\EdgeWebView\", StringComparison.OrdinalIgnoreCase) >= 0))
                        continue;

                    string winTitle = "";
                    try { using (var p = Process.GetProcessById(pid)) winTitle = p.MainWindowTitle ?? ""; } catch { }

                    var cands = ExtractCandidates(exe, winTitle);
                    string immediateTitle = null;
                    if (matchedHydra != null)
                    {
                        string hydraCanon = ResolveHydraCanonicalName(matchedHydra);
                        immediateTitle = !string.IsNullOrEmpty(hydraCanon) ? hydraCanon : matchedHydra.Title;
                        if (!string.IsNullOrWhiteSpace(matchedHydra.Title) && !_sessionCandidates.Contains(matchedHydra.Title))
                            _sessionCandidates.Insert(0, matchedHydra.Title);
                        if (!string.IsNullOrWhiteSpace(immediateTitle) && !_sessionCandidates.Contains(immediateTitle))
                            _sessionCandidates.Insert(0, immediateTitle);
                    }
                    else
                    {
                        string appId = DetectSteamAppIdFromExe(exe);
                        if (!string.IsNullOrEmpty(appId)) _steamIdToTitle.TryGetValue(appId, out immediateTitle);
                    }

                    foreach (string c in cands) if (!_sessionCandidates.Contains(c)) _sessionCandidates.Add(c);
                    if (!string.IsNullOrEmpty(exe) && !_sessionExePaths.Contains(exe)) _sessionExePaths.Add(exe);

                    bool exactKnown = !string.IsNullOrEmpty(immediateTitle);
                    string display = exactKnown ? immediateTitle : (cands.Count > 0 ? cands[0] : name);

                    _activePids[pid] = new ActiveGameProc { Pid = pid, Name = name, ExePath = exe, WindowTitle = winTitle, DisplayName = display, ExactTitleKnown = exactKnown };
                    if (_exitSyncTimer != null) { _exitSyncTimer.Dispose(); _exitSyncTimer = null; }

                    ActiveGame = new Dictionary<string, object> { { "displayName", display }, { "exePath", exe }, { "startedAt", DateTime.UtcNow.ToString("o") } };
                    if (!SyncActive) { Status = "playing"; StatusText = "Playing: " + display; }
                    AddLog((matchedHydra != null && !isHydraChild ? "Detected installed game launched: " : "Detected Hydra game launched: ") + display, "INFO");
                    BroadcastState();
                }

                bool exitedAny = false;
                foreach (int pid in _activePids.Keys.ToList())
                {
                    if (!byPid.ContainsKey(pid))
                    {
                        var info = _activePids[pid];
                        _activePids.Remove(pid);
                        exitedAny = true;
                        AddLog("Game exited: " + info.DisplayName, "INFO");
                    }
                    else
                    {
                        var info = _activePids[pid];
                        if (string.IsNullOrEmpty(info.WindowTitle))
                        {
                            try
                            {
                                using (var p = Process.GetProcessById(pid))
                                {
                                    if (!string.IsNullOrWhiteSpace(p.MainWindowTitle))
                                    {
                                        info.WindowTitle = p.MainWindowTitle;
                                        var cands = ExtractCandidates(info.ExePath, info.WindowTitle);
                                        if (!info.ExactTitleKnown)
                                        {
                                            for (int i = cands.Count - 1; i >= 0; i--)
                                                if (!_sessionCandidates.Contains(cands[i])) _sessionCandidates.Insert(0, cands[i]);
                                            if (cands.Count > 0)
                                            {
                                                info.DisplayName = cands[0];
                                                if (ActiveGame != null) ActiveGame["displayName"] = info.DisplayName;
                                                if (!SyncActive) StatusText = "Playing: " + info.DisplayName;
                                                BroadcastState();
                                            }
                                        }
                                        else
                                        {
                                            foreach (string c in cands)
                                                if (!_sessionCandidates.Contains(c)) _sessionCandidates.Add(c);
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }

                if (exitedAny && _activePids.Count == 0)
                {
                    string lastDisp = (ActiveGame != null && ActiveGame.ContainsKey("displayName")) ? ActiveGame["displayName"].ToString() : "Game";
                    ActiveGame = null;
                    if (GetCfgBool("autoSyncOnExit", true) && AuthSignedIn)
                    {
                        int delaySec = GetCfgInt("postExitDelaySeconds", 3);
                        Status = "syncing";
                        StatusText = lastDisp + " closed \u2014 syncing in " + delaySec + "s...";
                        BroadcastState();
                        var candsCopy = new List<string>(_sessionCandidates);
                        var exesCopy = new List<string>(_sessionExePaths);
                        _sessionCandidates.Clear();
                        _sessionExePaths.Clear();
                        _exitSyncTimer = new Timer(delegate
                        {
                            if (_exitSyncTimer != null) { _exitSyncTimer.Dispose(); _exitSyncTimer = null; }
                            Task.Run(async delegate { await PerformSyncAsync(null, candsCopy, exesCopy, "Auto-sync after " + lastDisp); });
                        }, null, delaySec * 1000, Timeout.Infinite);
                    }
                    else
                    {
                        bool wasSm2 = (lastDisp.IndexOf("Spider-Man 2", StringComparison.OrdinalIgnoreCase) >= 0) ||
                            _sessionExePaths.Any(delegate(string ep) { return ep != null && ep.IndexOf("Spider-Man2", StringComparison.OrdinalIgnoreCase) >= 0; });
                        _sessionCandidates.Clear();
                        _sessionExePaths.Clear();
                        if (wasSm2)
                        {
                            int delaySec = GetCfgInt("postExitDelaySeconds", 3);
                            _exitSyncTimer = new Timer(delegate
                            {
                                if (_exitSyncTimer != null) { _exitSyncTimer.Dispose(); _exitSyncTimer = null; }
                                Task.Run(delegate { SyncSpiderMan2AchievementsFromSave(true); });
                            }, null, delaySec * 1000, Timeout.Infinite);
                        }
                        Status = "idle";
                        StatusText = AuthSignedIn ? "Watching Hydra Launcher" : "Sign in with Google to enable cloud sync";
                        BroadcastState();
                    }
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _pollInFlight, 0); }
        }

        // --- Read-only Marvel's Spider-Man 2 (.save DAT1 Awards) -> achievements.ini sync ---
        private static int FindBytes(byte[] haystack, byte[] needle, int start, int end)
        {
            if (end < 0 || end > haystack.Length) end = haystack.Length;
            int limit = end - needle.Length;
            byte first = needle[0];
            for (int i = start; i <= limit; i++)
            {
                if (haystack[i] == first)
                {
                    bool match = true;
                    for (int j = 1; j < needle.Length; j++)
                    {
                        if (haystack[i + j] != needle[j]) { match = false; break; }
                    }
                    if (match) return i;
                }
            }
            return -1;
        }

        private static string ReadCStr(byte[] data, int offset)
        {
            int end = offset;
            while (end < data.Length && data[end] != 0) end++;
            return Encoding.ASCII.GetString(data, offset, end - offset);
        }

        private static Dictionary<string, object> ParseDat1Object(byte[] fullData, byte[] buf, ref int pos)
        {
            int p = (pos + 3) & ~3;
            while (p + 4 <= buf.Length && buf[p] == 0 && buf[p + 1] == 0 && buf[p + 2] == 0 && buf[p + 3] == 0)
                p += 4;
            if (p + 12 > buf.Length || buf[p] != 0x44 || buf[p + 1] != 0x00 || buf[p + 2] != 0x15 || buf[p + 3] != 0x03)
                throw new InvalidDataException("Invalid DAT1 object header at 0x" + p.ToString("X"));

            uint count = BitConverter.ToUInt32(buf, p + 4);
            uint totalSize = BitConverter.ToUInt32(buf, p + 8);
            int cur = p + 12;

            uint[] types = new uint[count];
            for (int i = 0; i < count; i++)
            {
                types[i] = BitConverter.ToUInt32(buf, cur + 4);
                cur += 8;
            }

            string[] names = new string[count];
            for (int i = 0; i < count; i++)
            {
                int nameOff = (int)BitConverter.ToUInt32(buf, cur);
                names[i] = ReadCStr(fullData, nameOff);
                cur += 4;
            }

            var result = new Dictionary<string, object>();
            for (int i = 0; i < count; i++)
            {
                uint t = (types[i] >> 24) & 0xFF;
                switch (t)
                {
                    case 0x0f:
                        result[names[i]] = (buf[cur] != 0);
                        cur += 1;
                        break;
                    case 0x00:
                        result[names[i]] = (int)buf[cur];
                        cur += 1;
                        break;
                    case 0x01:
                        cur = (cur + 1) & ~1;
                        result[names[i]] = (int)BitConverter.ToUInt16(buf, cur);
                        cur += 2;
                        break;
                    case 0x02:
                        cur = (cur + 3) & ~3;
                        result[names[i]] = BitConverter.ToUInt32(buf, cur);
                        cur += 4;
                        break;
                    case 0x04:
                        cur = (cur + 3) & ~3;
                        result[names[i]] = BitConverter.ToSingle(buf, cur);
                        cur += 4;
                        break;
                    case 0x05:
                        cur = (cur + 3) & ~3;
                        result[names[i]] = BitConverter.ToInt32(buf, cur);
                        cur += 4;
                        break;
                    case 0x06:
                        cur = (cur + 7) & ~7;
                        result[names[i]] = BitConverter.ToUInt64(buf, cur);
                        cur += 8;
                        break;
                    case 0x0a:
                        cur = (cur + 3) & ~3;
                        int slen = (int)BitConverter.ToUInt32(buf, cur);
                        result[names[i]] = Encoding.ASCII.GetString(buf, cur + 16, slen).TrimEnd('\0');
                        cur += 16 + slen;
                        break;
                    case 0x0d:
                        cur = (cur + 3) & ~3;
                        result[names[i]] = ParseDat1Object(fullData, buf, ref cur);
                        break;
                    default:
                        throw new InvalidDataException("Unsupported DAT1 field type 0x" + t.ToString("X2"));
                }
            }

            int minEnd = p + 4 + (int)totalSize;
            pos = Math.Max(cur, minEnd);
            return result;
        }

        private static Dictionary<string, bool> ReadSpiderMan2SaveAwards(string savePath)
        {
            byte[] data;
            using (var fs = File.Open(savePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                data = new byte[fs.Length];
                int read = 0;
                while (read < data.Length)
                {
                    int n = fs.Read(data, read, data.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
            }

            if (data.Length < 28 || data[0] != 0x31 || data[1] != 0x54 || data[2] != 0x41 || data[3] != 0x44)
                return null;

            int nsec = (int)BitConverter.ToUInt32(data, 12);
            int off = 16;
            int sec1Off = -1, sec1Size = 0, strEnd = int.MaxValue;
            for (int i = 0; i < nsec; i++)
            {
                uint tag = BitConverter.ToUInt32(data, off);
                int soff = (int)BitConverter.ToUInt32(data, off + 4);
                int ssize = (int)BitConverter.ToUInt32(data, off + 8);
                if (soff < strEnd) strEnd = soff;
                if (tag == 0x65f6fa6e) { sec1Off = soff; sec1Size = ssize; }
                off += 12;
            }
            if (sec1Off < 0) return null;

            byte[] needleStr = new byte[] { 0x00, 0x41, 0x77, 0x61, 0x72, 0x64, 0x73, 0x00 };
            int strIdx = FindBytes(data, needleStr, off, strEnd);
            if (strIdx < 0) return null;
            uint awardsAbsOff = (uint)(strIdx + 1);

            byte[] sec1 = new byte[sec1Size];
            Buffer.BlockCopy(data, sec1Off, sec1, 0, sec1Size);

            byte[] ob = BitConverter.GetBytes(awardsAbsOff);
            byte[] pat = new byte[] { 0x99, 0xad, 0x92, 0x1b, 0x10, 0x00, 0x00, 0x0d, ob[0], ob[1], ob[2], ob[3] };
            int hit = FindBytes(sec1, pat, 0, sec1.Length);
            if (hit < 0) return null;

            int parsePos = hit + 12;
            var awardsDict = ParseDat1Object(data, sec1, ref parsePos);
            var unlocked = new Dictionary<string, bool>();
            foreach (var kv in awardsDict)
            {
                var entry = kv.Value as Dictionary<string, object>;
                if (entry == null) continue;
                object codeObj, awardSaveObj;
                if (!entry.TryGetValue("CodeName", out codeObj) || !entry.TryGetValue("AwardSave", out awardSaveObj)) continue;
                var awardSave = awardSaveObj as Dictionary<string, object>;
                if (awardSave == null) continue;
                object objVal;
                if (!awardSave.TryGetValue("Obj", out objVal)) continue;
                var obj = objVal as Dictionary<string, object>;
                if (obj == null) continue;
                object givenObj;
                if (obj.TryGetValue("PrizeGiven", out givenObj) && givenObj is bool)
                {
                    string code = codeObj.ToString();
                    if (!unlocked.ContainsKey(code) || (bool)givenObj)
                        unlocked[code] = (bool)givenObj;
                }
            }
            return unlocked;
        }

        private void PollSpiderMan2LiveAchievements()
        {
            try
            {
                var sm2Procs = Process.GetProcessesByName("Spider-Man2");
                bool sm2Running = sm2Procs.Length > 0;
                foreach (var p in sm2Procs) p.Dispose();
                if (!sm2Running) return;

                string runeDir = @"C:\Users\Public\Documents\Steam\RUNE\2651280";
                string achPath = Path.Combine(runeDir, "achievements.ini");
                string docsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Marvel's Spider-Man 2");
                if (!Directory.Exists(runeDir) || !Directory.Exists(docsDir)) return;

                DateTime newestSaveUtc = DateTime.MinValue;
                foreach (string sub in Directory.GetDirectories(docsDir))
                {
                    try
                    {
                        foreach (string sf in Directory.GetFiles(sub, "slot*.save"))
                        {
                            DateTime wt = File.GetLastWriteTimeUtc(sf);
                            if (wt > newestSaveUtc) newestSaveUtc = wt;
                        }
                    }
                    catch { }
                }

                DateTime achWriteUtc = File.Exists(achPath) ? File.GetLastWriteTimeUtc(achPath) : DateTime.MinValue;
                DateTime nowUtc = DateTime.UtcNow;

                bool saveChanged = newestSaveUtc > _lastSm2SaveWriteUtc && (nowUtc - newestSaveUtc).TotalMilliseconds >= 1200;
                bool achChanged = achWriteUtc > _lastSm2AchWriteUtc && (nowUtc - achWriteUtc).TotalMilliseconds >= 1200;

                if (saveChanged || achChanged)
                {
                    _lastSm2SaveWriteUtc = newestSaveUtc;
                    SyncSpiderMan2AchievementsFromSave(false, true);
                    if (File.Exists(achPath)) _lastSm2AchWriteUtc = File.GetLastWriteTimeUtc(achPath);
                }
            }
            catch { }
        }

        public int SyncSpiderMan2AchievementsFromSave(bool notifyToast)
        {
            return SyncSpiderMan2AchievementsFromSave(notifyToast, false);
        }

        public int SyncSpiderMan2AchievementsFromSave(bool notifyToast, bool allowWhileRunning)
        {
            lock (_sm2SyncLock)
            {
                try
                {
                    if (!allowWhileRunning)
                    {
                        var sm2Procs = Process.GetProcessesByName("Spider-Man2");
                        bool sm2Running = sm2Procs.Length > 0;
                        foreach (var p in sm2Procs) p.Dispose();
                        if (sm2Running) return 0;
                    }

                    string runeDir = @"C:\Users\Public\Documents\Steam\RUNE\2651280";
                    string achPath = Path.Combine(runeDir, "achievements.ini");
                    string docsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Marvel's Spider-Man 2");
                    if (!Directory.Exists(runeDir) || !Directory.Exists(docsDir)) return 0;

                    var saveFiles = new List<string>();
                    foreach (string sub in Directory.GetDirectories(docsDir))
                    {
                        try { saveFiles.AddRange(Directory.GetFiles(sub, "slot*.save")); } catch { }
                    }
                    if (saveFiles.Count == 0) return 0;

                    var earned = new HashSet<string>();
                    foreach (string sf in saveFiles)
                    {
                        try
                        {
                            var parsed = ReadSpiderMan2SaveAwards(sf);
                            if (parsed == null) continue;
                            foreach (var kv in parsed)
                            {
                                if (kv.Value) earned.Add(kv.Key);
                            }
                        }
                        catch { }
                    }
                    if (earned.Count == 0) return 0;

                    var entries = new Dictionary<string, Dictionary<string, string>>();
                    var order = new List<string>();
                    if (File.Exists(achPath))
                    {
                        string curSec = null;
                        foreach (string rawLine in File.ReadAllLines(achPath, Encoding.UTF8))
                        {
                            string line = rawLine.Trim();
                            if (line.StartsWith("[") && line.EndsWith("]") && line.Length > 2)
                            {
                                curSec = line.Substring(1, line.Length - 2);
                                if (curSec != "SteamAchievements" && !entries.ContainsKey(curSec))
                                {
                                    entries[curSec] = new Dictionary<string, string>();
                                    order.Add(curSec);
                                }
                            }
                            else if (curSec != null && curSec != "SteamAchievements")
                            {
                                int eq = line.IndexOf('=');
                                if (eq > 0)
                                {
                                    string k = line.Substring(0, eq).Trim();
                                    string v = line.Substring(eq + 1).Trim();
                                    entries[curSec][k] = v;
                                }
                            }
                        }
                    }

                    // Preserve existing unlock timestamps in memory in case the game overwrites achievements.ini
                    foreach (var kv in entries)
                    {
                        string ut;
                        if (kv.Value.TryGetValue("UnlockTime", out ut) && !string.IsNullOrEmpty(ut) && !_sm2UnlockTimeCache.ContainsKey(kv.Key))
                        {
                            _sm2UnlockTimeCache[kv.Key] = ut;
                        }
                    }

                    long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var added = new List<string>();
                    var sortedEarned = earned.ToList();
                    sortedEarned.Sort(StringComparer.Ordinal);

                    foreach (string code in sortedEarned)
                    {
                        bool already = entries.ContainsKey(code) && entries[code].ContainsKey("Achieved") && entries[code]["Achieved"] == "1";
                        if (!already)
                        {
                            string unlockTime;
                            if (!_sm2UnlockTimeCache.TryGetValue(code, out unlockTime))
                            {
                                unlockTime = nowUnix.ToString();
                                _sm2UnlockTimeCache[code] = unlockTime;
                            }
                            entries[code] = new Dictionary<string, string>
                            {
                                { "Achieved", "1" },
                                { "CurProgress", "0" },
                                { "MaxProgress", "0" },
                                { "UnlockTime", unlockTime }
                            };
                            if (!order.Contains(code)) order.Add(code);
                            added.Add(code);
                        }
                    }

                    if (added.Count == 0) return 0;

                    if (File.Exists(achPath))
                    {
                        try { File.Copy(achPath, achPath + ".bak", true); } catch { }
                    }

                    var sb = new StringBuilder();
                    foreach (string id in order)
                    {
                        sb.Append("[").Append(id).Append("]\r\n");
                        var d = entries[id];
                        string[] keyOrder = new string[] { "Achieved", "CurProgress", "MaxProgress", "UnlockTime" };
                        var written = new HashSet<string>();
                        foreach (string k in keyOrder)
                        {
                            if (d.ContainsKey(k)) { sb.Append(k).Append("=").Append(d[k]).Append("\r\n"); written.Add(k); }
                        }
                        foreach (var kv in d)
                        {
                            if (!written.Contains(kv.Key)) sb.Append(kv.Key).Append("=").Append(kv.Value).Append("\r\n");
                        }
                        sb.Append("\r\n");
                    }
                    sb.Append("[SteamAchievements]\r\n");
                    for (int i = 0; i < order.Count; i++)
                    {
                        sb.Append(i.ToString("D5")).Append("=").Append(order[i]).Append("\r\n");
                    }
                    sb.Append("Count=").Append(order.Count).Append("\r\n");

                    File.WriteAllText(achPath, sb.ToString(), Utf8NoBom);
                    _lastSm2AchWriteUtc = File.GetLastWriteTimeUtc(achPath);
                    AddLog("Spider-Man 2: synced " + added.Count + " new achievement(s) from save file (" + string.Join(", ", added.ToArray()) + ").", "SUCCESS");
                    if (notifyToast)
                    {
                        SendToast("Achievements Synced", "Unlocked " + added.Count + " Spider-Man 2 achievement(s) from your save.", "success");
                    }
                    return added.Count;
                }
                catch (Exception ex)
                {
                    AddLog("Spider-Man 2 achievement sync warning: " + ex.Message, "WARN");
                    return 0;
                }
            }
        }
    }
}
