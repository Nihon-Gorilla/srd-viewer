using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace SRDMaps
{
    /// <summary>
    /// 場所の指定を受けて移る: Google マップの URL（短縮リンクはたどる）・緯度経度・地名（Geocoding API）。
    /// 外からの口: http://127.0.0.1:8097/api/maps/goto?q=…（&amp;width=m &amp;heading=度）、/api/maps/state、/api/maps/view?tilt=&amp;depth=&amp;exaggeration=
    /// </summary>
    public partial class MapsViewer
    {
        static readonly HttpClient Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(10) };
        readonly ConcurrentQueue<Action> _main = new ConcurrentQueue<Action>();

        /// <summary>何かで場所を指定された（URL・緯度経度・地名）。</summary>
        public void Request(string q, double? width = null, double? heading = null)
        {
            q = q.Trim();
            if (MapsLink.TryParse(q, out var t))
            {
                if (width.HasValue) t.widthMeters = width;
                if (heading.HasValue) t.heading = heading;
                GoTo(t);
                return;
            }
            if (MapsLink.IsShortLink(q))
            {
                Say("リンクを開いています…", 10f);
                _ = ResolveShortLink(q, width, heading);
                return;
            }
            var name = MapsLink.LooksLikeMapsUrl(q) ? MapsLink.PlaceNameIn(q) : q;
            if (string.IsNullOrEmpty(name)) { Say("この URL からは場所が分かりません"); return; }
            if (UsePlateau || string.IsNullOrEmpty(_cfg.Key)) FreeSearch(name, width, heading);   // キー不要の検索（Google の Geocoding はキーがあって Google 表示の時だけ）
            else StartCoroutine(Geocode(name, width, heading));
        }

        async Task ResolveShortLink(string url, double? width, double? heading)
        {
            try
            {
                using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
                {
                    var final = resp.RequestMessage.RequestUri.ToString();
                    Debug.Log("[Maps] 短縮リンク → " + final);
                    _main.Enqueue(() =>
                    {
                        if (MapsLink.TryParse(final, out _) || MapsLink.PlaceNameIn(final) != null) Request(final, width, heading);
                        else Say("リンクの先に場所がありません");
                    });
                }
            }
            catch (Exception e)
            {
                _main.Enqueue(() => Say("リンクを開けません: " + e.Message));
            }
        }

        [Serializable] class GeoLatLng { public double lat, lng; }
        [Serializable] class GeoViewport { public GeoLatLng northeast, southwest; }
        [Serializable] class GeoGeometry { public GeoLatLng location; public GeoViewport viewport; }
        [Serializable] class GeoResult { public string formatted_address; public GeoGeometry geometry; }
        [Serializable] class GeoResponse { public string status; public string error_message; public GeoResult[] results; }

        /// <summary>地名・住所 → 緯度経度（Google Geocoding API。同じキーで Geocoding API を有効にしておく）。</summary>
        System.Collections.IEnumerator Geocode(string name, double? width, double? heading)
        {
            if (string.IsNullOrEmpty(_cfg.Key)) { Say("地名で探すには API キーが要ります"); yield break; }
            Say($"「{name}」を探しています…", 10f);
            var url = "https://maps.googleapis.com/maps/api/geocode/json?language=ja&region=jp&address=" + Uri.EscapeDataString(name) + "&key=" + Uri.EscapeDataString(_cfg.Key);
            using (var req = UnityWebRequest.Get(url))
            {
                req.timeout = 10;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success && string.IsNullOrEmpty(req.downloadHandler?.text))
                {
                    Say("住所検索に失敗: " + req.error); yield break;
                }
                GeoResponse r = null;
                try { r = JsonUtility.FromJson<GeoResponse>(req.downloadHandler.text); } catch { }
                if (r == null) { Say("住所検索の返事が読めません"); yield break; }
                if (r.status == "REQUEST_DENIED") { Say("住所検索が使えません（Geocoding API を有効に）: " + r.error_message, 12f); yield break; }
                if (r.status != "OK" || r.results == null || r.results.Length == 0) { Say($"「{name}」は見つかりません（{r.status}）"); yield break; }
                var g = r.results[0].geometry;
                var t = new MapsTarget { lat = g.location.lat, lon = g.location.lng, label = name };
                if (g.viewport?.northeast != null && g.viewport.southwest != null)
                {
                    var dLat = (g.viewport.northeast.lat - g.viewport.southwest.lat) * 111320;
                    var dLon = (g.viewport.northeast.lng - g.viewport.southwest.lng) * 111320 * Math.Cos(t.lat * Math.PI / 180);
                    t.widthMeters = Math.Max(250, Math.Max(dLat, dLon));
                }
                if (width.HasValue) t.widthMeters = width;
                if (heading.HasValue) t.heading = heading;
                Debug.Log($"[Maps] Geocoding: {name} → {r.results[0].formatted_address} {t}");
                GoTo(t, name);
            }
        }

        // ---- 外からの口（localhost のみ）----

        TcpListener _server;
        Thread _serverThread;
        volatile string _stateJson = "{}";

        void StartServer()
        {
            if (_cfg.port <= 0) return;
            try
            {
                _server = new TcpListener(IPAddress.Loopback, _cfg.port);
                _server.Start();
                _serverThread = new Thread(ServeLoop) { IsBackground = true, Name = "MapsServer" };
                _serverThread.Start();
                Debug.Log($"[Maps] 操作口: http://127.0.0.1:{_cfg.port}/api/maps/state");
            }
            catch (Exception e) { Debug.LogWarning($"[Maps] 操作口を開けません（{_cfg.port}）: {e.Message}"); _server = null; }
        }

        void StopServer()
        {
            try { _server?.Stop(); } catch { }
            _server = null;
        }

        void PumpServer()
        {
            while (_main.TryDequeue(out var a))
            {
                try { a(); } catch (Exception e) { Debug.LogException(e); }
            }
            _stateJson = StateJson();
        }

        void ServeLoop()
        {
            while (_server != null)
            {
                TcpClient c;
                try { c = _server.AcceptTcpClient(); } catch { return; }
                ThreadPool.QueueUserWorkItem(_ => Serve(c));
            }
        }

        void Serve(TcpClient c)
        {
            using (c)
            {
                try
                {
                    c.ReceiveTimeout = 3000;
                    var s = c.GetStream();
                    var reader = new StreamReader(s, Encoding.UTF8);
                    var line = reader.ReadLine() ?? "";
                    while (!string.IsNullOrEmpty(reader.ReadLine())) { }
                    var parts = line.Split(' ');
                    var target = parts.Length > 1 ? parts[1] : "/";
                    var path = target.Split('?')[0];
                    var query = target.Contains("?") ? target.Substring(target.IndexOf('?') + 1) : "";
                    var p = ParseQuery(query);
                    string body; var code = 200;
                    if (path == "/api/maps/state") body = _stateJson;
                    else if (path == "/api/maps/goto" && p.TryGetValue("q", out var q) && q.Length > 0)
                    {
                        double? w = p.TryGetValue("width", out var ws) && double.TryParse(ws, NumberStyles.Float, CultureInfo.InvariantCulture, out var wv) ? wv : (double?)null;
                        double? h = p.TryGetValue("heading", out var hs) && double.TryParse(hs, NumberStyles.Float, CultureInfo.InvariantCulture, out var hv) ? hv : (double?)null;
                        _main.Enqueue(() => Request(q, w, h));
                        body = "{\"ok\":true}";
                    }
                    else if (path == "/api/maps/view")
                    {
                        _main.Enqueue(() => SetView(p));
                        body = "{\"ok\":true}";
                    }
                    else { code = 404; body = "{\"error\":\"/api/maps/goto?q=… | /api/maps/state | /api/maps/view\"}"; }
                    var bytes = Encoding.UTF8.GetBytes(body);
                    var head = $"HTTP/1.1 {code} {(code == 200 ? "OK" : "Not Found")}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    var hb = Encoding.ASCII.GetBytes(head);
                    s.Write(hb, 0, hb.Length);
                    s.Write(bytes, 0, bytes.Length);
                }
                catch { }
            }
        }

        static System.Collections.Generic.Dictionary<string, string> ParseQuery(string q)
        {
            var d = new System.Collections.Generic.Dictionary<string, string>();
            foreach (var kv in q.Split('&'))
            {
                if (kv.Length == 0) continue;
                var i = kv.IndexOf('=');
                var k = i < 0 ? kv : kv.Substring(0, i);
                var v = i < 0 ? "" : kv.Substring(i + 1);
                d[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' '));
            }
            return d;
        }

        void SetView(System.Collections.Generic.Dictionary<string, string> p)
        {
            float F(string k, float cur) => p.TryGetValue(k, out var s) && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : cur;
            _cfg.tilt = Mathf.Clamp(F("tilt", _cfg.tilt), MinTilt, 65);
            _cfg.depth = Mathf.Clamp(F("depth", _cfg.depth), -0.02f, 0.05f);
            if (p.ContainsKey("exaggeration")) { _cfg.exaggeration = Mathf.Clamp(F("exaggeration", _cfg.exaggeration), 0.05f, 3f); _cfg.autoHeight = false; }
            if (p.ContainsKey("auto")) { _cfg.autoHeight = true; Fit(); }
            _cfg.contrast = Mathf.Clamp(F("contrast", _cfg.contrast), 0.4f, 1f);
            _cfg.heading = F("heading", (float)_cfg.heading);
            var w0 = _cfg.width;
            _cfg.width = Math.Max(30, Math.Min(60000, F("width", (float)_cfg.width)));
            if (Math.Abs(_cfg.width - w0) > 0.5) _fitAt = Time.unscaledTime + 0.6f;   // ホイールで寄った時と同じく、止まったら測り直す
            _cfg.sse = Mathf.Clamp(F("sse", _cfg.sse), 2, 64);
            if (p.TryGetValue("clip", out var cl)) _cfg.clip = cl != "0";
            if (p.TryGetValue("source", out var src) && src != _cfg.source) { _cfg.source = src; CreateSource(); Fit(); }
            if (p.TryGetValue("drag", out var dg) && float.TryParse(dg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dsec)) _testDragUntil = Time.unscaledTime + dsec;   // 確認用: マウスで動かし続けるのと同じ
                        if (p.TryGetValue("help", out var hp)) { _showHelp = hp != "0"; _helpUntil = _showHelp ? Time.unscaledTime + 1e6f : 0; }
            ApplyAll();
            MarkDirty();
            _settleAt = Time.unscaledTime + 0.3f;
        }
    }
}
