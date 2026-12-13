using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// 設定画面（http://localhost:8096/srd）。Riko.exe 自身が出すので、つないでいるのが本体（local-companion）でも
    /// 公開版の riko でも同じ画面で、キャラを呼ぶ・文字で話す・マイクのオン/オフ・SRD の表示（立ち位置・背景）を変えられる。
    /// キャラを作る・声や性格を決めるのは、つないでいる先（本体・riko）の画面で。
    ///   GET  /srd                 画面（StreamingAssets/Panel/srd.html）
    ///   GET  /api/panel?since=N   今の状態と、N より新しい会話のログ
    ///   POST /api/panel           {"op":"char","id"} / {"op":"say","text"} / {"op":"mic","on"} / {"op":"stage",...値} / {"op":"save"} / {"op":"reset"}
    /// 口は AvatarServer（localhost だけで待ち受け、ほかのサイトのページからの要求は断る）に相乗りする。起動引数 -panel で起動時に開く。
    /// </summary>
    public partial class RikoLink
    {
        class PanelChar { public string id, name, tagline, color; }

        string _panelHtmlPath;
        volatile string _panelSnap = "{}";
        float _nextSnap, _nextChars;
        List<PanelChar> _mainChars = new List<PanelChar>();
        string _mainActive;
        readonly object _logLock = new object();
        readonly List<(int seq, string kind, string text, string who)> _log = new List<(int, string, string, string)>();
        int _logSeq;
        string _lastYou;

        void StartPanel()
        {
            _panelHtmlPath = Path.Combine(Application.streamingAssetsPath, "Panel", "srd.html");
            AvatarServer.Extra = PanelRoute;
            var port = GetComponent<AvatarServer>()?.port ?? 8096;
            Debug.Log($"[RikoLink] 設定画面: http://localhost:{port}/srd");
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-panel") >= 0) Application.OpenURL($"http://localhost:{port}/srd");
        }

        /// <summary>会話のログに足す（設定画面が読む）。kind: you / her / sys</summary>
        void Log(string kind, string text, string who = "")
        {
            if (string.IsNullOrEmpty(text)) return;
            lock (_logLock)
            {
                if (kind == "you")
                {
                    var bare = text.StartsWith("🎤 ") ? text.Substring(3) : text;
                    if (bare == _lastYou) return;   // 聞き取りと本体の字幕で同じ言葉が 2 回来る
                    _lastYou = bare;
                }
                _log.Add((++_logSeq, kind, text, who ?? ""));
                if (_log.Count > 200) _log.RemoveAt(0);
            }
        }

        // ───────── HTTP（AvatarServer のスレッド） ─────────

        bool PanelRoute(HttpListenerContext ctx, string path)
        {
            var req = ctx.Request;
            if (path == "/srd")
            {
                var html = File.Exists(_panelHtmlPath) ? File.ReadAllBytes(_panelHtmlPath) : Encoding.UTF8.GetBytes("srd.html が無い");
                var res = ctx.Response;
                res.StatusCode = 200; res.ContentType = "text/html; charset=utf-8";
                res.AddHeader("Cache-Control", "no-store");
                res.ContentLength64 = html.Length;
                res.OutputStream.Write(html, 0, html.Length);
                res.OutputStream.Close();
                return true;
            }
            if (path == "/api/llm" || path == "/api/llm/key" || path == "/api/llm/models") { ProxyLlm(ctx, path); return true; }
            if (path != "/api/panel") return false;
            if (req.HttpMethod == "POST")
            {
                if (!(req.ContentType ?? "").StartsWith("application/json")) { AvatarServer.Reply(ctx, 415, "{\"error\":\"application/json だけ\"}"); return true; }
                string body;
                using (var r = new StreamReader(req.InputStream, Encoding.UTF8)) body = r.ReadToEnd().Trim();
                if (!body.StartsWith("{") || body.Length > 4000) { AvatarServer.Reply(ctx, 400, "{\"error\":\"JSON のオブジェクトを送る\"}"); return true; }
                _inbox.Enqueue("{\"t\":\"_panel\"," + body.Substring(1));   // 当てるのはメインのスレッドで
                AvatarServer.Reply(ctx, 200, "{\"ok\":true}");
                return true;
            }
            int.TryParse(req.QueryString["since"], out var since);
            var sb = new StringBuilder();
            var snap = _panelSnap;
            sb.Append(snap, 0, snap.Length - 1).Append(",\"log\":[");
            lock (_logLock)
            {
                var first = true;
                foreach (var e in _log)
                {
                    if (e.seq <= since) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"seq\":").Append(e.seq).Append(",\"kind\":\"").Append(e.kind).Append("\",\"text\":\"").Append(Esc(e.text))
                      .Append("\",\"who\":\"").Append(Esc(e.who)).Append("\"}");
                }
                sb.Append("],\"seq\":").Append(_logSeq).Append('}');
            }
            AvatarServer.Reply(ctx, 200, sb.ToString());
            return true;
        }

        /// <summary>LLM のつなぎ先の設定は本体（/api/srd/llm…）に渡す。キーは中継するだけで、ここには残さない。公開版の riko は riko の画面で。</summary>
        void ProxyLlm(HttpListenerContext ctx, string path)
        {
            if (PublicMode || !_vrmOpen) { AvatarServer.Reply(ctx, 409, "{\"ok\":false,\"error\":\"本体につないでいる時だけ\"}"); return; }
            var req = ctx.Request;
            var target = url + "/api/srd" + path.Substring(4) + req.Url.Query;
            try
            {
                var msg = new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod(req.HttpMethod), target);
                if (req.HttpMethod == "POST")
                {
                    if (!(req.ContentType ?? "").StartsWith("application/json")) { AvatarServer.Reply(ctx, 415, "{\"ok\":false}"); return; }
                    string body;
                    using (var r = new StreamReader(req.InputStream, Encoding.UTF8)) body = r.ReadToEnd();
                    if (body.Length > 2000) { AvatarServer.Reply(ctx, 400, "{\"ok\":false}"); return; }
                    msg.Content = Json(body);
                }
                var res = Http.SendAsync(msg).Result;
                AvatarServer.Reply(ctx, (int)res.StatusCode, res.Content.ReadAsStringAsync().Result);
            }
            catch (Exception e) { AvatarServer.Reply(ctx, 502, "{\"ok\":false,\"error\":\"" + Esc(e.GetBaseException().Message) + "\"}"); }
        }

        // ───────── メインのスレッド ─────────

        void UpdatePanel()
        {
            if (!PublicMode && _vrmOpen && Time.time > _nextChars) { _nextChars = Time.time + 5f; _ = LoadMainChars(); }
            if (Time.time < _nextSnap) return;
            _nextSnap = Time.time + 0.4f;
            var stage = GetComponent<RikoStage>();
            var sb = new StringBuilder("{");
            sb.Append("\"backend\":\"").Append(PublicMode ? "public" : _vrmOpen ? "main" : "").Append("\",");
            sb.Append("\"backendUrl\":\"").Append(Esc(PublicMode ? _pubUrl ?? "" : url)).Append("\",");
            sb.Append("\"listen\":").Append(PublicMode ? (_pubStt ? "true" : "false") : (_sttOpen ? "true" : "false")).Append(',');
            // 聞く・聞かないの判定を外から測る用（テンポの調べもの）
            sb.Append("\"dbg\":{\"busy\":").Append(SpeakingNow ? "true" : "false").Append(",\"ring\":").Append(_rCount)
              .Append(",\"primed\":").Append(_primed ? "true" : "false").Append(",\"sinceAudio\":").Append((Now() - _lastAudioRt).ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"utter\":").Append(_speaking ? "true" : "false")
              .Append(",\"mic\":").Append(_micRms.ToString("F4", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"level\":").Append(_level.ToString("F4", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"echoPeak\":").Append(_micPeakBusy.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"barge\":").Append(_bargeOn ? "true" : "false").Append("},");
            sb.Append("\"here\":").Append(PublicMode || (_myId != 0 && _owner == _myId) ? "true" : "false").Append(',');
            sb.Append("\"mic\":").Append(MicOn ? "true" : "false").Append(",\"micName\":\"").Append(Esc(_micDev ?? "")).Append("\",");
            string active;
            sb.Append("\"chars\":[");
            var first = true;
            if (PublicMode)
            {
                active = _pubActive;
                foreach (var c in _pubChars.Values)
                {
                    if (!first) sb.Append(','); first = false;
                    sb.Append("{\"id\":\"").Append(Esc(c.id)).Append("\",\"name\":\"").Append(Esc(c.name)).Append("\",\"tagline\":\"\",\"color\":\"\"}");
                }
            }
            else
            {
                active = _mainActive;
                foreach (var c in _mainChars)
                {
                    if (!first) sb.Append(','); first = false;
                    sb.Append("{\"id\":\"").Append(Esc(c.id)).Append("\",\"name\":\"").Append(Esc(c.name)).Append("\",\"tagline\":\"").Append(Esc(c.tagline))
                      .Append("\",\"color\":\"").Append(Esc(c.color)).Append("\"}");
                }
            }
            sb.Append("],\"active\":\"").Append(Esc(active ?? "")).Append("\"");
            sb.Append(",\"agent\":").Append(_agentSnap);   // ほかの AI からの確認・質問（返事待ち）
            if (stage != null)
                sb.Append(",\"values\":").Append(JsonUtility.ToJson(stage.v)).Append(",\"kinds\":[\"").Append(string.Join("\",\"", RikoBackdrop.Names)).Append("\"]");
            sb.Append('}');
            _panelSnap = sb.ToString();
        }

        async Task LoadMainChars()
        {
            try
            {
                var j = await Http.GetStringAsync(url + "/api/srd/chars");
                var list = new List<PanelChar>();
                foreach (Match m in Regex.Matches(j, "\\{[^{}]*\"id\"[^{}]*\\}"))
                    list.Add(new PanelChar { id = Str(m.Value, "id"), name = Str(m.Value, "name"), tagline = Str(m.Value, "tagline"), color = Str(m.Value, "color") });
                _mainChars = list;
                _mainActive = Str(j, "active");
            }
            catch (Exception) { }   // 古い本体には /api/srd/chars が無い
        }

        string ActiveName()
        {
            if (PublicMode) return _pubActive != null && _pubChars.TryGetValue(_pubActive, out var p) ? p.name : "";
            foreach (var c in _mainChars) if (c.id == _mainActive) return c.name;
            return "";
        }

        void OnPanel(string m)
        {
            // 設定画面で操作した = SRD で話したい。ブラウザの画面に移っていた「音の担当」（声を鳴らす・マイクで聞く）を取り戻す
            if (!PublicMode && _myId != 0 && _owner != _myId) SendVrm("{\"t\":\"claim\"}");
            switch (Str(m, "op"))
            {
                case "claim": break;
                case "trace": DumpLongTrace(); break;   // 調べもの: 直近 30 秒のマイクとキャラの声の大きさをファイルへ
                case "char": _ = PanelChar_(Str(m, "id")); break;
                case "say": _ = PanelSay(Str(m, "text").Trim()); break;
                case "agent_answer": OnAgentAnswerMsg(m); break;   // {"op":"agent_answer","id","index"}
                default: OnSrd(m); break;   // mic / stage / save / reset
            }
        }

        async Task PanelChar_(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            try
            {
                if (PublicMode)
                {
                    if (!_pubChars.TryGetValue(id, out var c)) return;
                    _pubActive = id; Show(_pubUrl, c);
                    Log("sys", $"{c.name} を呼びました");
                }
                else
                {
                    var r = await Http.PostAsync(url + "/api/cast/main", Json("{\"id\":\"" + Esc(id) + "\"}"));
                    _nextChars = 0;
                    Log("sys", r.IsSuccessStatusCode ? "呼びました" : $"呼べませんでした（{(int)r.StatusCode}）");
                }
            }
            catch (Exception e) { Log("sys", "呼べませんでした: " + e.Message); }
        }

        async Task PanelSay(string text)
        {
            if (text.Length == 0) return;
            Log("you", text);
            try
            {
                if (PublicMode)
                {
                    if (_pubActive == null) return;
                    var r = await Http.PostAsync(_pubUrl + "/api/chat/" + Uri.EscapeDataString(_pubActive), Json("{\"text\":\"" + Esc(text) + "\"}"));
                    await r.Content.ReadAsStringAsync();   // 返事は PublicLoop が履歴から拾って鳴らす
                }
                else
                {
                    var body = "{\"content\":\"" + Esc(text) + "\"}";
                    var r = await Http.PostAsync(url + "/api/chat", Json(body));
                    if (!r.IsSuccessStatusCode)   // 会話が始まっていない
                    {
                        await Http.PostAsync(url + "/api/live/start", Json("{}"));
                        r = await Http.PostAsync(url + "/api/chat", Json(body));
                    }
                    if (!r.IsSuccessStatusCode) Log("sys", $"送れませんでした（{(int)r.StatusCode}）");
                }
            }
            catch (Exception e) { Log("sys", "送れませんでした: " + e.Message); }
        }

        static System.Net.Http.StringContent Json(string s) => new System.Net.Http.StringContent(s, Encoding.UTF8, "application/json");
    }
}
