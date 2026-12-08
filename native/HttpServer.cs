using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HydraCloud
{
    public class LocalHttpServer
    {
        private readonly CloudBackend _backend;
        private HttpListener _listener;
        private readonly List<StreamWriter> _sseClients = new List<StreamWriter>();
        private readonly object _sseLock = new object();
        private bool _running = false;

        private static readonly Dictionary<string, string> MimeTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".html", "text/html; charset=utf-8" },
            { ".css", "text/css; charset=utf-8" },
            { ".js", "application/javascript; charset=utf-8" },
            { ".svg", "image/svg+xml" },
            { ".png", "image/png" },
            { ".ico", "image/x-icon" },
            { ".json", "application/json; charset=utf-8" }
        };

        public LocalHttpServer(CloudBackend backend)
        {
            _backend = backend;
            _backend.OnStateBroadcast += delegate(Dictionary<string, object> st) { BroadcastSse("state", st); };
            _backend.OnToastBroadcast += delegate(Dictionary<string, object> t) { BroadcastSse("toast", t); };
            _backend.OnLogBroadcast += delegate(Dictionary<string, object> l) { BroadcastSse("log", l); };
        }

        public void Start()
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add("http://127.0.0.1:" + _backend.Port + "/");
            _listener.Start();
            _running = true;
            Task.Run(delegate { AcceptLoop(); });
        }

        public void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            lock (_sseLock)
            {
                foreach (var sw in _sseClients) { try { sw.Dispose(); } catch { } }
                _sseClients.Clear();
            }
        }

        private void BroadcastSse(string eventName, object data)
        {
            string payload = "event: " + eventName + "\ndata: " + _backend.ToJson(data) + "\n\n";
            List<StreamWriter> dead = null;
            lock (_sseLock)
            {
                foreach (var sw in _sseClients)
                {
                    try
                    {
                        sw.Write(payload);
                        sw.Flush();
                    }
                    catch
                    {
                        if (dead == null) dead = new List<StreamWriter>();
                        dead.Add(sw);
                    }
                }
                if (dead != null)
                {
                    foreach (var d in dead)
                    {
                        _sseClients.Remove(d);
                        try { d.Dispose(); } catch { }
                    }
                }
            }
        }

        private async void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var ctx = await _listener.GetContextAsync();
                    var ignored = Task.Run(delegate { HandleRequestAsync(ctx); });
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private void SendJson(HttpListenerResponse res, object obj, int code)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(_backend.ToJson(obj));
            res.StatusCode = code;
            res.ContentType = "application/json; charset=utf-8";
            res.Headers["Cache-Control"] = "no-store";
            res.ContentLength64 = bytes.Length;
            res.OutputStream.Write(bytes, 0, bytes.Length);
            res.Close();
        }

        private Dictionary<string, object> ReadJsonBody(HttpListenerRequest req)
        {
            using (var sr = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                return _backend.ParseJsonDict(sr.ReadToEnd());
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            string path = req.Url.AbsolutePath;
            string method = req.HttpMethod.ToUpperInvariant();

            try
            {
                if (path == "/api/state" && method == "GET")
                {
                    SendJson(res, _backend.BuildFullState(), 200);
                    return;
                }

                if (path == "/api/events" && method == "GET")
                {
                    res.StatusCode = 200;
                    res.ContentType = "text/event-stream";
                    res.Headers["Cache-Control"] = "no-cache";
                    res.SendChunked = true;
                    var sw = new StreamWriter(res.OutputStream, new UTF8Encoding(false));
                    sw.Write("event: state\ndata: " + _backend.ToJson(_backend.BuildFullState()) + "\n\n");
                    sw.Flush();
                    lock (_sseLock) { _sseClients.Add(sw); }
                    return;
                }

                if (path == "/api/search" && method == "GET")
                {
                    string q = req.QueryString["q"] ?? "";
                    SendJson(res, new Dictionary<string, object> { { "results", _backend.SearchManifest(q, 18) } }, 200);
                    return;
                }

                if (path == "/api/auth/signin" && method == "POST")
                {
                    var ignored = Task.Run(async delegate { await _backend.PerformGoogleSignInAsync(); });
                    SendJson(res, new Dictionary<string, object> { { "ok", true }, { "started", true } }, 200);
                    return;
                }

                if (path == "/api/auth/signout" && method == "POST")
                {
                    var r = await _backend.PerformGoogleSignOutAsync();
                    SendJson(res, r, 200);
                    return;
                }

                if (path == "/api/auth/reconnect" && method == "POST")
                {
                    var ignored = Task.Run(async delegate { await _backend.PerformReconnectOAuthAsync(); });
                    SendJson(res, new Dictionary<string, object> { { "ok", true }, { "started", true } }, 200);
                    return;
                }

                if (path == "/api/sync" && method == "POST")
                {
                    var body = ReadJsonBody(req);
                    object gObj;
                    string game = (body.TryGetValue("game", out gObj) && gObj != null && !string.IsNullOrWhiteSpace(gObj.ToString())) ? gObj.ToString() : null;
                    var ignored = Task.Run(async delegate { await _backend.PerformSyncAsync(game, null, null, game != null ? ("Manual sync (" + game + ")") : "Manual full sync"); });
                    SendJson(res, new Dictionary<string, object> { { "ok", true }, { "started", true } }, 200);
                    return;
                }

                if (path == "/api/pull" && method == "POST")
                {
                    var ignored = Task.Run(async delegate { await _backend.PerformPullAsync(); });
                    SendJson(res, new Dictionary<string, object> { { "ok", true }, { "started", true } }, 200);
                    return;
                }

                if (path == "/api/restore" && method == "POST")
                {
                    var body = ReadJsonBody(req);
                    object gObj, bObj;
                    string game = (body.TryGetValue("game", out gObj) && gObj != null) ? gObj.ToString() : null;
                    string backup = (body.TryGetValue("backup", out bObj) && bObj != null) ? bObj.ToString() : null;
                    var r = await _backend.PerformRestoreAsync(game, backup);
                    SendJson(res, r, (bool)r["ok"] ? 200 : 400);
                    return;
                }

                if (path == "/api/games/add" && method == "POST")
                {
                    var body = ReadJsonBody(req);
                    object nObj, pObj;
                    string name = (body.TryGetValue("name", out nObj) && nObj != null) ? nObj.ToString().Trim() : "";
                    if (string.IsNullOrEmpty(name))
                    {
                        SendJson(res, new Dictionary<string, object> { { "ok", false }, { "error", "Game name is required." } }, 400);
                        return;
                    }
                    var customPaths = new List<string>();
                    if (body.TryGetValue("customPaths", out pObj) && pObj is IEnumerable && !(pObj is string))
                    {
                        foreach (var item in (IEnumerable)pObj)
                            if (item != null && !string.IsNullOrWhiteSpace(item.ToString())) customPaths.Add(item.ToString().Trim());
                    }
                    _backend.AddGame(name, customPaths);
                    SendJson(res, new Dictionary<string, object> { { "ok", true }, { "name", name } }, 200);
                    return;
                }

                if (path == "/api/games/remove" && method == "POST")
                {
                    var body = ReadJsonBody(req);
                    object nObj;
                    string name = (body.TryGetValue("name", out nObj) && nObj != null) ? nObj.ToString().Trim() : "";
                    _backend.RemoveGame(name);
                    SendJson(res, new Dictionary<string, object> { { "ok", true } }, 200);
                    return;
                }

                if (path == "/api/games/open-folder" && method == "POST")
                {
                    var body = ReadJsonBody(req);
                    object pObj;
                    string p = (body.TryGetValue("path", out pObj) && pObj != null) ? pObj.ToString() : "";
                    bool ok = _backend.OpenSaveFolder(p);
                    SendJson(res, new Dictionary<string, object> { { "ok", ok } }, ok ? 200 : 404);
                    return;
                }

                if (path == "/api/settings" && method == "POST")
                {
                    var body = ReadJsonBody(req);
                    try
                    {
                        _backend.UpdateSettings(body);
                        SendJson(res, new Dictionary<string, object> { { "ok", true } }, 200);
                    }
                    catch (Exception ex)
                    {
                        SendJson(res, new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } }, 400);
                    }
                    return;
                }

                if (path == "/api/open-ludusavi" && method == "POST")
                {
                    _backend.OpenLudusavi();
                    SendJson(res, new Dictionary<string, object> { { "ok", true } }, 200);
                    return;
                }

                if (path == "/api/open-drive" && method == "POST")
                {
                    _backend.OpenDrive();
                    SendJson(res, new Dictionary<string, object> { { "ok", true } }, 200);
                    return;
                }

                if (path == "/api/open-hydra" && method == "POST")
                {
                    SendJson(res, new Dictionary<string, object> { { "ok", _backend.OpenHydraLauncher() } }, 200);
                    return;
                }

                if (path == "/api/hydra/refresh" && method == "POST")
                {
                    _backend.RefreshHydraLibrary(true);
                    SendJson(res, new Dictionary<string, object> { { "ok", true } }, 200);
                    return;
                }

                if (path == "/api/open-ui" && method == "POST")
                {
                    if (_backend.OnOpenUi != null) _backend.OnOpenUi();
                    SendJson(res, new Dictionary<string, object> { { "ok", true } }, 200);
                    return;
                }

                if (path == "/api/shutdown" && method == "POST")
                {
                    SendJson(res, new Dictionary<string, object> { { "ok", true } }, 200);
                    if (_backend.OnShutdown != null) Task.Delay(120).ContinueWith(delegate { _backend.OnShutdown(); });
                    return;
                }

                // Static UI files
                string rel = (path == "/" ? "index.html" : path.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar);
                if (rel.Contains("..")) { res.StatusCode = 403; res.Close(); return; }
                string full = Path.GetFullPath(Path.Combine(_backend.UiDir, rel));
                if (full.StartsWith(_backend.UiDir, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                {
                    string ext = Path.GetExtension(full);
                    string mime;
                    if (!MimeTypes.TryGetValue(ext, out mime)) mime = "application/octet-stream";
                    byte[] data = File.ReadAllBytes(full);
                    res.StatusCode = 200;
                    res.ContentType = mime;
                    res.Headers["Cache-Control"] = "no-cache";
                    res.ContentLength64 = data.Length;
                    res.OutputStream.Write(data, 0, data.Length);
                    res.Close();
                    return;
                }

                res.StatusCode = 404;
                res.Close();
            }
            catch
            {
                try { res.StatusCode = 500; res.Close(); } catch { }
            }
        }
    }
}
