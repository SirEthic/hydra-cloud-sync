using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace HydraCloud
{
    public class MainForm : Form
    {
        private readonly CloudBackend _backend;
        private readonly LocalHttpServer _server;
        private readonly bool _startSilent;
        private WebView2 _webView;
        private NotifyIcon _tray;
        private ToolStripMenuItem _miStatus;
        private ToolStripMenuItem _miSync;
        private ToolStripMenuItem _miPull;
        private ToolStripMenuItem _miDrive;
        private Dictionary<string, Icon> _trayIcons = new Dictionary<string, Icon>();
        private bool _isQuitting = false;

        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int WM_NCCALCSIZE = 0x0083;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTCAPTION = 2;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        public MainForm(CloudBackend backend, LocalHttpServer server, bool startSilent)
        {
            _backend = backend;
            _server = server;
            _startSilent = startSilent;

            Text = "Hydra Cloud";
            BackColor = Color.FromArgb(255, 21, 21, 21);
            ClientSize = new Size(1200, 760);
            MinimumSize = new Size(920, 600);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.None;
            DoubleBuffered = true;

            string icoPath = Path.Combine(_backend.AssetsDir, "icon.ico");
            if (File.Exists(icoPath))
            {
                try { Icon = new Icon(icoPath); } catch { }
            }

            // Enable dark mode & Windows 11 rounded corners
            try
            {
                int dark = 1;
                DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
                int cornerPref = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33, ref cornerPref, sizeof(int));
            }
            catch { }

            InitTray();
            InitWebView();

            _backend.OnStateBroadcast += delegate(Dictionary<string, object> st)
            {
                if (IsDisposed) return;
                try { BeginInvoke(new Action(delegate { UpdateTrayFromState(st); })); } catch { }
            };
            _backend.OnToastBroadcast += delegate(Dictionary<string, object> t)
            {
                if (IsDisposed) return;
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (!Visible || WindowState == FormWindowState.Minimized)
                        {
                            string title = t.ContainsKey("title") && t["title"] != null ? t["title"].ToString() : "Hydra Cloud";
                            string body = t.ContainsKey("body") && t["body"] != null ? t["body"].ToString() : "";
                            string type = t.ContainsKey("type") && t["type"] != null ? t["type"].ToString() : "info";
                            var tipIcon = type == "error" ? ToolTipIcon.Error : ToolTipIcon.Info;
                            _tray.ShowBalloonTip(3500, title, body, tipIcon);
                        }
                    }));
                }
                catch { }
            };
            _backend.OnOpenUi = delegate
            {
                if (IsDisposed) return;
                try { BeginInvoke(new Action(ShowAndFocus)); } catch { }
            };
            _backend.OnShutdown = delegate
            {
                if (IsDisposed) return;
                try { BeginInvoke(new Action(QuitCompletely)); } catch { }
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= 0x00020000; // WS_MINIMIZEBOX
                cp.Style |= 0x00010000; // WS_MAXIMIZEBOX
                cp.Style |= 0x00040000; // WS_THICKFRAME (enables native resize + Aero snap)
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCCALCSIZE && m.WParam.ToInt32() == 1)
            {
                // Remove standard Windows titlebar while preserving native resize & Aero Snap
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_NCHITTEST)
            {
                base.WndProc(ref m);
                if (WindowState == FormWindowState.Normal)
                {
                    Point pt = PointToClient(new Point(m.LParam.ToInt32() & 0xFFFF, m.LParam.ToInt32() >> 16));
                    int grip = 6;
                    if (pt.X <= grip && pt.Y <= grip) { m.Result = (IntPtr)HTTOPLEFT; return; }
                    if (pt.X >= ClientSize.Width - grip && pt.Y <= grip) { m.Result = (IntPtr)HTTOPRIGHT; return; }
                    if (pt.X <= grip && pt.Y >= ClientSize.Height - grip) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
                    if (pt.X >= ClientSize.Width - grip && pt.Y >= ClientSize.Height - grip) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
                    if (pt.X <= grip) { m.Result = (IntPtr)HTLEFT; return; }
                    if (pt.X >= ClientSize.Width - grip) { m.Result = (IntPtr)HTRIGHT; return; }
                    if (pt.Y <= grip) { m.Result = (IntPtr)HTTOP; return; }
                    if (pt.Y >= ClientSize.Height - grip) { m.Result = (IntPtr)HTBOTTOM; return; }
                }
                return;
            }
            base.WndProc(ref m);
        }

        protected override void SetVisibleCore(bool value)
        {
            if (_startSilent && !IsHandleCreated)
            {
                CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        private Icon LoadPngAsIcon(string filename)
        {
            string full = Path.Combine(_backend.AssetsDir, filename);
            if (!File.Exists(full)) return Icon;
            try
            {
                using (var bmp = new Bitmap(full))
                {
                    IntPtr hIcon = bmp.GetHicon();
                    Icon cloned = (Icon)Icon.FromHandle(hIcon).Clone();
                    DestroyIcon(hIcon);
                    return cloned;
                }
            }
            catch { return Icon; }
        }

        private void InitTray()
        {
            _trayIcons["idle"] = LoadPngAsIcon("tray-idle.png");
            _trayIcons["playing"] = LoadPngAsIcon("tray-playing.png");
            _trayIcons["syncing"] = LoadPngAsIcon("tray-syncing.png");
            _trayIcons["error"] = LoadPngAsIcon("tray-error.png");

            _tray = new NotifyIcon();
            _tray.Icon = _trayIcons["idle"] ?? Icon;
            _tray.Text = "Hydra Cloud — Watching Hydra Launcher";
            _tray.Visible = true;

            var menu = new ContextMenuStrip();
            var miOpen = new ToolStripMenuItem("Open Hydra Cloud");
            miOpen.Font = new Font(miOpen.Font, FontStyle.Bold);
            miOpen.Click += delegate { ShowAndFocus(); };

            _miStatus = new ToolStripMenuItem("Status: Watching Hydra Launcher");
            _miStatus.Enabled = false;

            _miSync = new ToolStripMenuItem("Sync All to Google Drive");
            _miSync.Click += delegate { Task.Run(async delegate { await _backend.PerformSyncAsync(null, null, null, "Tray sync"); }); };

            _miPull = new ToolStripMenuItem("Pull Latest from Google Drive");
            _miPull.Click += delegate { Task.Run(async delegate { await _backend.PerformPullAsync(); }); };

            _miDrive = new ToolStripMenuItem("Open Google Drive Folder");
            _miDrive.Click += delegate { _backend.OpenDrive(); };

            var miQuit = new ToolStripMenuItem("Quit Hydra Cloud");
            miQuit.Click += delegate { QuitCompletely(); };

            menu.Items.Add(miOpen);
            menu.Items.Add(_miStatus);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_miSync);
            menu.Items.Add(_miPull);
            menu.Items.Add(_miDrive);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miQuit);
            _tray.ContextMenuStrip = menu;

            _tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ShowAndFocus();
            };
        }

        private void UpdateTrayFromState(Dictionary<string, object> st)
        {
            if (_tray == null || st == null) return;
            string status = st.ContainsKey("status") && st["status"] != null ? st["status"].ToString() : "idle";
            string text = st.ContainsKey("statusText") && st["statusText"] != null ? st["statusText"].ToString() : "Watching Hydra Launcher";

            Icon ic;
            if (_trayIcons.TryGetValue(status, out ic) && ic != null) _tray.Icon = ic;
            _miStatus.Text = "Status: " + text;
            string tip = "Hydra Cloud - " + text;
            _tray.Text = tip.Length > 63 ? tip.Substring(0, 60) + "..." : tip;

            bool signedIn = false;
            object authObj;
            if (st.TryGetValue("auth", out authObj) && authObj is Dictionary<string, object>)
            {
                var auth = (Dictionary<string, object>)authObj;
                if (auth.ContainsKey("signedIn") && auth["signedIn"] is bool) signedIn = (bool)auth["signedIn"];
            }
            _miSync.Enabled = signedIn;
            _miPull.Enabled = signedIn;
            _miDrive.Enabled = signedIn;
        }

        private async void InitWebView()
        {
            _webView = new WebView2();
            _webView.Dock = DockStyle.Fill;
            _webView.DefaultBackgroundColor = Color.FromArgb(255, 21, 21, 21);
            Controls.Add(_webView);

            try
            {
                string userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HydraCloud", "WebView2");
                Directory.CreateDirectory(userData);
                var env = await CoreWebView2Environment.CreateAsync(null, userData);
                await _webView.EnsureCoreWebView2Async(env);

                var core = _webView.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;

                // Inject window.hydraApp bridge (exact API match for ui/app.js) + native titlebar drag
                string bridgeScript =
                    "(function(){" +
                    "  var pendingPick = null;" +
                    "  window.chrome.webview.addEventListener('message', function(e){" +
                    "    var d = e.data || {};" +
                    "    if (d.type === 'folderPicked' && pendingPick) { var fn = pendingPick; pendingPick = null; fn(d.path || null); }" +
                    "  });" +
                    "  window.hydraApp = {" +
                    "    isElectron: true," +
                    "    minimize: function(){ window.chrome.webview.postMessage({ type: 'minimize' }); }," +
                    "    toggleMaximize: function(){ window.chrome.webview.postMessage({ type: 'maximize' }); }," +
                    "    closeToTray: function(){ window.chrome.webview.postMessage({ type: 'close' }); }," +
                    "    quitApp: function(){ window.chrome.webview.postMessage({ type: 'quit' }); }," +
                    "    pickFolder: function(){ return new Promise(function(resolve){ pendingPick = resolve; window.chrome.webview.postMessage({ type: 'pickFolder' }); }); }" +
                    "  };" +
                    "  window.addEventListener('DOMContentLoaded', function(){" +
                    "    var tb = document.querySelector('.titlebar');" +
                    "    if (!tb) return;" +
                    "    tb.addEventListener('mousedown', function(e){" +
                    "      if (e.button !== 0 || e.target.closest('.titlebar-controls') || e.target.closest('button')) return;" +
                    "      window.chrome.webview.postMessage({ type: 'drag' });" +
                    "    });" +
                    "    tb.addEventListener('dblclick', function(e){" +
                    "      if (e.target.closest('.titlebar-controls') || e.target.closest('button')) return;" +
                    "      window.chrome.webview.postMessage({ type: 'maximize' });" +
                    "    });" +
                    "  });" +
                    "})();";

                await core.AddScriptToExecuteOnDocumentCreatedAsync(bridgeScript);

                core.WebMessageReceived += delegate(object sender, CoreWebView2WebMessageReceivedEventArgs args)
                {
                    var msg = _backend.ParseJsonDict(args.WebMessageAsJson);
                    object typeObj;
                    string type = (msg.TryGetValue("type", out typeObj) && typeObj != null) ? typeObj.ToString() : "";
                    if (type == "minimize") WindowState = FormWindowState.Minimized;
                    else if (type == "maximize") WindowState = (WindowState == FormWindowState.Maximized) ? FormWindowState.Normal : FormWindowState.Maximized;
                    else if (type == "close") Hide();
                    else if (type == "quit") QuitCompletely();
                    else if (type == "drag") { ReleaseCapture(); SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0); }
                    else if (type == "pickFolder")
                    {
                        string chosen = null;
                        using (var dlg = new FolderBrowserDialog())
                        {
                            dlg.Description = "Select Game Save Folder";
                            if (dlg.ShowDialog(this) == DialogResult.OK) chosen = dlg.SelectedPath;
                        }
                        core.PostWebMessageAsJson(_backend.ToJson(new Dictionary<string, object> { { "type", "folderPicked" }, { "path", chosen } }));
                    }
                };

                core.Navigate("http://127.0.0.1:" + _backend.Port + "/");
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Hydra Cloud requires Microsoft Edge WebView2 Runtime (built into Windows 10/11).\n\nDetails: " + ex.Message,
                    "Hydra Cloud",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
            }
        }

        public void ShowAndFocus()
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_isQuitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        private void QuitCompletely()
        {
            _isQuitting = true;
            try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); } } catch { }
            try { _backend.StopBackgroundServices(); } catch { }
            try { _server.Stop(); } catch { }
            Application.Exit();
        }
    }

    static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }

            bool startSilent = false;
            foreach (string a in args)
                if (string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase)) startSilent = true;

            bool createdNew = false;
            using (var mutex = new Mutex(true, @"Local\HydraCloud_Native_V2_Mutex", out createdNew))
            {
                if (!createdNew)
                {
                    // Already running: wake up existing window
                    if (!startSilent)
                    {
                        try
                        {
                            using (var wc = new WebClient())
                            {
                                wc.Headers[HttpRequestHeader.ContentType] = "application/json";
                                wc.UploadString("http://127.0.0.1:47821/api/open-ui", "POST", "{}");
                            }
                        }
                        catch { }
                    }
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                string appDir = AppDomain.CurrentDomain.BaseDirectory;
                var backend = new CloudBackend(appDir);
                var server = new LocalHttpServer(backend);
                server.Start();
                backend.StartBackgroundServices();

                var form = new MainForm(backend, server, startSilent);
                Application.Run(form);
            }
        }
    }
}
