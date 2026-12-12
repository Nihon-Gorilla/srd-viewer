using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// アバターを外から動かす口（ローカルの HTTP、既定 http://localhost:8096）。Claude Code のフックや MCP サーバーから叩く。
    ///
    ///   POST /state  {"state": "think", "say": "せりふ", "duration": 2.5, "speak": true}   （どれも省略可。speak で読み上げ）
    ///   GET  /state?state=happy&amp;say=やった                              （curl やブラウザから試す用）
    ///   GET  /state                                                       → 今の状態
    ///   GET  /states                                                      → 使える状態の一覧
    ///
    /// 受け取った指示は別スレッドで溜め、Update（メインスレッド）で AvatarController に渡す。
    /// WSL の NAT モード（localhost が Windows に届かない）では listenAll をオンにする（Windows のファイアウォールの許可が要る）。
    /// 起動引数 -avatar-port 8097 で番号を変えられる。
    /// </summary>
    public class AvatarServer : MonoBehaviour
    {
        public AvatarController avatar;
        [Tooltip("あれば speak: true のせりふを読み上げる")]
        public AvatarVoice voice;
        public int port = 8096;
        [Tooltip("localhost 以外（WSL の NAT・LAN）からも受ける")]
        public bool listenAll = false;
        [Tooltip("Unity が前面に無い時も動き続ける（ターミナルで Claude を使いながら見るため）")]
        public bool runInBackground = true;

        [Serializable]
        class Command
        {
            public string state;
            public string say;
            public float duration;
            public bool speak;  // true の時だけ声に出す（AvatarVoice）
        }

        readonly ConcurrentQueue<Command> _queue = new ConcurrentQueue<Command>();
        HttpListener _listener;
        Thread _thread;
        volatile string _snapshot = "{}";

        void OnEnable()
        {
            if (avatar == null) avatar = GetComponent<AvatarController>();
            if (voice == null) voice = GetComponent<AvatarVoice>();
            // ほかのウィンドウ（ターミナルなど）を使っている間も動き続ける（エディタの再生中も効く）
            if (runInBackground) Application.runInBackground = true;
            var args = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(args, "-avatar-port");
            if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) port = p;
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add(listenAll ? $"http://*:{port}/" : $"http://localhost:{port}/");
                _listener.Start();
                _thread = new Thread(Loop) { IsBackground = true, Name = "AvatarServer" };
                _thread.Start();
                Debug.Log($"[SRDViewer] アバターの操作口: http://localhost:{port}/state");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SRDViewer] アバターの操作口を開けません（{port}）: {e.Message}");
                _listener = null;
            }
            UpdateSnapshot();
        }

        void OnDisable()
        {
            try { _listener?.Stop(); _listener?.Close(); } catch (Exception) { }
            _listener = null;
        }

        void Update()
        {
            var changed = false;
            while (_queue.TryDequeue(out var c))
            {
                if (avatar != null) avatar.Apply(c.state, c.say, c.duration);
                if (c.speak && voice != null && !string.IsNullOrEmpty(c.say)) voice.Speak(c.say);
                changed = true;
            }
            if (changed || Time.frameCount % 30 == 0) UpdateSnapshot();
        }

        void UpdateSnapshot()
        {
            if (avatar == null) return;
            _snapshot = "{\"state\":\"" + avatar.State.ToString().ToLowerInvariant() + "\",\"say\":\"" + Escape(avatar.LastSay)
                        + "\",\"active\":" + (avatar.Active ? "true" : "false") + "}";
        }

        void Loop()
        {
            while (_listener != null && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); }
                catch (Exception) { break; }
                try { Handle(ctx); }
                catch (Exception e)
                {
                    try { Reply(ctx, 500, "{\"error\":\"" + Escape(e.Message) + "\"}"); } catch (Exception) { }
                }
            }
        }

        void Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var path = req.Url.AbsolutePath.TrimEnd('/');
            // ブラウザで開いた別のページから（Origin が付く）は受けない。CORS が無くても text/plain の POST は届くので。
            // この口が出すページ（/srd の設定画面）からは受ける
            var origin = req.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin) && origin != "http://" + req.Headers["Host"]) { Reply(ctx, 403, "{\"error\":\"ブラウザのページからは使えない\"}"); return; }
            // ほかのサイトのページが <img> などで GET を送ってきたもの（Origin は付かないが Sec-Fetch-Site が付く）も断る
            var site = req.Headers["Sec-Fetch-Site"];
            if (!string.IsNullOrEmpty(site) && site != "same-origin" && site != "none") { Reply(ctx, 403, "{\"error\":\"ブラウザのページからは使えない\"}"); return; }
            if (req.HttpMethod == "OPTIONS") { Reply(ctx, 204, ""); return; }
            if (Extra != null && Extra(ctx, path)) return;
            if (path == "/states")
            {
                Reply(ctx, 200, "[\"" + string.Join("\",\"", AvatarController.StateNames) + "\"]");
                return;
            }
            if (path != "/state" && path != "")
            {
                Reply(ctx, 404, "{\"error\":\"POST /state か GET /states\"}");
                return;
            }

            Command c = null;
            if (req.HttpMethod == "POST")
            {
                string body;
                using (var r = new StreamReader(req.InputStream, Encoding.UTF8)) body = r.ReadToEnd();
                try { c = JsonUtility.FromJson<Command>(body); }
                catch (Exception) { Reply(ctx, 400, "{\"error\":\"JSON が読めません\"}"); return; }
            }
            else if (req.QueryString["state"] != null || req.QueryString["say"] != null)
            {
                c = new Command { state = req.QueryString["state"], say = req.QueryString["say"],
                                  speak = req.QueryString["speak"] == "1" || req.QueryString["speak"] == "true" };
                float.TryParse(req.QueryString["duration"], System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out c.duration);
            }

            if (c != null)
            {
                if (!string.IsNullOrEmpty(c.state) && Array.IndexOf(AvatarController.StateNames, c.state.Trim().ToLowerInvariant()) < 0)
                {
                    Reply(ctx, 400, "{\"error\":\"知らない状態: " + Escape(c.state) + "\",\"states\":[\"" +
                                    string.Join("\",\"", AvatarController.StateNames) + "\"]}");
                    return;
                }
                // JSON で say を省くと空文字になるので、空は「言わない」とみなす
                if (c.say == "") c.say = null;
                _queue.Enqueue(c);
                Reply(ctx, 200, "{\"ok\":true}");
                return;
            }
            Reply(ctx, 200, _snapshot);
        }

        /// <summary>ほかの部品がこの口に道を足す（例: RikoLink の設定画面 /srd）。扱ったら true。AvatarServer のスレッドで呼ばれる。</summary>
        public static Func<HttpListenerContext, string, bool> Extra;

        public static void Reply(HttpListenerContext ctx, int code, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            var res = ctx.Response;
            res.StatusCode = code;
            res.ContentType = "application/json; charset=utf-8";
            // ブラウザの別のページから動かされないよう、CORS は付けない（curl・MCP・Unity からは要らない）
            res.ContentLength64 = bytes.Length;
            res.OutputStream.Write(bytes, 0, bytes.Length);
            res.OutputStream.Close();
        }

        static string Escape(string s) =>
            (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
    }
}
