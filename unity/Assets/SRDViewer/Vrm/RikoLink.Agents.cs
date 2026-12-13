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
    /// AI ⇔ 人の窓口。Claude や muse などほかの AI からの「お知らせ」「確認（はい/いいえ）」「質問」を受けて、
    /// AI ごとのミニキャラ（AgentMini）がリコの足元まで歩いてきて話し、人の返事を声（SRD のマイク）か設定画面のボタンで受け取って返す。
    /// リコはそのまま常駐し、ミニキャラが話している間はミニキャラの方を見る。
    ///
    ///   POST /api/agent/notify  {"from":"claude","kind":"info|confirm|ask","text":"…","options":["はい","いいえ"],"timeout":90}
    ///                           → {"id":"n3"}。kind: info = 言うだけ、confirm = はい/いいえ、ask = options から選ぶ（無ければ自由な返事）
    ///   GET  /api/agent/notes/ID?wait=60   → 返事が来るか wait 秒たつまで待って {"id","status":"queued|speaking|listening|answered|timeout|cancelled","choice","index","heard"}
    ///   POST /api/agent/answer  {"id":"n3","index":0} か {"id":"n3","text":"…"}   （設定画面のボタン・ほかの道具から答える）
    ///   POST /api/agent/cancel  {"id":"n3"}   （ほかの所で答えが済んだ時。ミニキャラは帰る）
    ///   GET  /api/agent         → AI ごとの設定と、今の通知
    ///
    /// AI ごとの名前・色・形・声は persistentDataPath/agents.json（無ければ既定。下の Defaults）。声は VOICEVOX（:50021。動いていなければ vv-engine を起動する）。
    /// 返事の聞き取り: 確認・質問のあとの 1 発話は「文字にするだけ」の印（{"t":"route","to":"agent"}）を付けて送り、リコには渡さない。
    /// 起動引数 -voicevox URL（既定 http://127.0.0.1:50021）、-no-agents（使わない）
    /// </summary>
    public partial class RikoLink
    {
        // ── 通知役の声（RikoLink.Fill でリコの声に重ねる） ──
        readonly float[] _aRing = new float[InRate * 90];
        int _aHead, _aCount;
        double _aFrac;
        bool _aPrimed;
        float _aRate = 1f;
        volatile float _rikoLevel, _agentLevel;
        int _agentRouted;
        bool _agentBarged;

        [Serializable]
        public class AgentProfile
        {
            public string id = "";
            public string name = "";
            public string color = "#888888";
            public string shape = "tako";   // tako（たこ）/ slime（しずく）
            public int speaker = 3;          // VOICEVOX の話者（スタイル）id
            public float speed = 1.1f, pitch = 0.03f;
            public string side = "right";    // 出てくる側
            public string model = "";        // 姿を VRM にする時のファイル（.vrm の絶対パス）。空なら shape の自作の形
            public float height = 0.024f;    // VRM の時の背の高さ（m、0.012〜0.035。高いと頭が画面より手前に出て二重に見える）
        }

        [Serializable] class AgentProfiles { public AgentProfile[] agents; }

        [Serializable]
        class NotifyReq { public string from, kind, text, id; public string[] options; public float timeout; public int index = -1; }

        class Note
        {
            public string id, from, kind, text, status = "queued", choice = "", heard = "";
            public string[] options;
            public float timeout;
            public int index = -1, tries;
            public DateTime done;
            public bool Final => status == "answered" || status == "timeout" || status == "cancelled";
        }

        static AgentProfile[] Defaults => new[]
        {
            // Claude: 赤みのある橙のたこ。ずんだもん（ノーマル）の声
            new AgentProfile { id = "claude", name = "Claude", color = "#D9775A", shape = "tako", speaker = 3, speed = 1.12f, pitch = 0.02f, side = "right" },
            // muse: 紫のしずく。四国めたん（ノーマル）の声
            new AgentProfile { id = "muse", name = "ミューズ", color = "#9A7FD6", shape = "slime", speaker = 2, speed = 1.08f, pitch = 0.02f, side = "left" },
        };

        AgentProfile[] _profiles;
        readonly object _noteLock = new object();
        readonly List<Note> _notes = new List<Note>();
        readonly Queue<Note> _noteQueue = new Queue<Note>();
        int _noteSeq;
        bool _agentsOn = true;
        string _vvUrl = "http://127.0.0.1:50021";
        static readonly System.Net.Http.HttpClient VvHttp = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        // 今の通知（メインのスレッドだけで触る）
        enum APhase { None, WalkIn, Speak, Listen, Ack, WalkOut }
        Note _cur;
        AgentProfile _curP;
        APhase _aPhase;
        float _phaseT, _listenUntil;
        Task<byte[]> _synth;
        AgentMini _mini;
        readonly Dictionary<string, AgentMini> _minis = new Dictionary<string, AgentMini>();
        Transform _savedLook;
        bool _lookSwapped;
        volatile string _agentSnap = "null";

        void StartAgents()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-no-agents") >= 0) { _agentsOn = false; return; }
            _vvUrl = (Arg("-voicevox") ?? _vvUrl).TrimEnd('/');
            LoadProfiles();
            var prev = AvatarServer.Extra;
            AvatarServer.Extra = (ctx, path) => AgentRoute(ctx, path) || (prev != null && prev(ctx, path));
            var port = GetComponent<AvatarServer>()?.port ?? 8096;
            Debug.Log($"[Agents] AI の通知の口: http://localhost:{port}/api/agent/notify（{_profiles.Length} 人: {string.Join(", ", Array.ConvertAll(_profiles, p => p.id))}）");
            var test = Arg("-agent-test");   // 検証用: 起動 12 秒後にこの文で通知（"from:kind:text"）
            if (test != null) StartCoroutine(TestNotify(test));
        }

        System.Collections.IEnumerator TestNotify(string spec)
        {
            yield return new WaitForSeconds(12f);
            var p = spec.Split(new[] { ':' }, 3);
            Enqueue(new NotifyReq { from = p.Length > 0 ? p[0] : "claude", kind = p.Length > 1 ? p[1] : "info", text = p.Length > 2 ? p[2] : "テストだよ" });
        }

        string ProfilesPath => Path.Combine(Application.persistentDataPath, "agents.json");

        void LoadProfiles()
        {
            var list = new List<AgentProfile>(Defaults);
            try
            {
                if (File.Exists(ProfilesPath))
                {
                    var f = JsonUtility.FromJson<AgentProfiles>(File.ReadAllText(ProfilesPath));
                    if (f?.agents != null)
                        foreach (var a in f.agents)
                        {
                            if (string.IsNullOrEmpty(a.id)) continue;
                            list.RemoveAll(x => x.id == a.id);
                            list.Add(a);
                        }
                    Debug.Log("[Agents] 読み込み " + ProfilesPath);
                }
                else File.WriteAllText(ProfilesPath, JsonUtility.ToJson(new AgentProfiles { agents = Defaults }, true));   // 書き換えの見本
            }
            catch (Exception e) { Debug.LogWarning("[Agents] agents.json を読めない: " + e.Message); }
            _profiles = list.ToArray();
        }

        AgentProfile Profile(string from)
        {
            from = (from ?? "").Trim().ToLowerInvariant();
            foreach (var p in _profiles) if (p.id == from) return p;
            // 知らない AI: 名前から色を決めたたこ
            var h = (uint)from.GetHashCode();
            var c = Color.HSVToRGB((h % 360) / 360f, 0.45f, 0.85f);
            return new AgentProfile { id = from.Length > 0 ? from : "ai", name = from.Length > 0 ? from : "AI", color = "#" + ColorUtility.ToHtmlStringRGB(c), shape = "tako", speaker = 11, side = "right" };
        }

        // ───────── HTTP（AvatarServer のスレッド） ─────────

        bool AgentRoute(HttpListenerContext ctx, string path)
        {
            if (!path.StartsWith("/api/agent")) return false;
            var req = ctx.Request;
            if (path == "/api/agent" && req.HttpMethod == "GET")
            {
                var sb = new StringBuilder("{\"agents\":[");
                for (var i = 0; i < _profiles.Length; i++) { if (i > 0) sb.Append(','); sb.Append(JsonUtility.ToJson(_profiles[i])); }
                sb.Append("],\"notes\":[");
                lock (_noteLock) { var first = true; foreach (var n in _notes) { if (!first) sb.Append(','); first = false; sb.Append(NoteJson(n)); } }
                sb.Append("]}");
                AvatarServer.Reply(ctx, 200, sb.ToString());
                return true;
            }
            if (path.StartsWith("/api/agent/notes/") && req.HttpMethod == "GET")
            {
                var id = path.Substring("/api/agent/notes/".Length);
                float.TryParse(req.QueryString["wait"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var wait);
                wait = Mathf.Clamp(wait, 0, 600);
                Note n;
                lock (_noteLock) n = _notes.Find(x => x.id == id);
                if (n == null) { AvatarServer.Reply(ctx, 404, "{\"error\":\"その id は無い\"}"); return true; }
                if (n.Final || wait <= 0) { AvatarServer.Reply(ctx, 200, NoteJson(n)); return true; }
                // 返事を待つ（ほかの要求を止めないよう別のスレッドで）
                Task.Run(async () =>
                {
                    var until = DateTime.UtcNow.AddSeconds(wait);
                    while (!n.Final && DateTime.UtcNow < until) await Task.Delay(100);
                    try { AvatarServer.Reply(ctx, 200, NoteJson(n)); } catch (Exception) { }
                });
                return true;
            }
            if (path == "/api/agent/voices" && req.HttpMethod == "GET")
            {
                Task.Run(async () =>
                {
                    string js;
                    try { js = await Voices(); }
                    catch (Exception e) { js = "{\"error\":\"" + Esc(e.GetBaseException().Message) + "\"}"; }
                    try { AvatarServer.Reply(ctx, js.StartsWith("{\"error") ? 502 : 200, js); } catch (Exception) { }
                });
                return true;
            }
            if (req.HttpMethod != "POST") { AvatarServer.Reply(ctx, 405, "{\"error\":\"POST で\"}"); return true; }
            string body;
            using (var r = new StreamReader(req.InputStream, Encoding.UTF8)) body = r.ReadToEnd().Trim();
            NotifyReq q;
            try { q = JsonUtility.FromJson<NotifyReq>(body); }
            catch (Exception) { AvatarServer.Reply(ctx, 400, "{\"error\":\"JSON が読めない\"}"); return true; }
            if (q == null) { AvatarServer.Reply(ctx, 400, "{\"error\":\"JSON のオブジェクトを送る\"}"); return true; }
            switch (path)
            {
                case "/api/agent/notify":
                    if (string.IsNullOrWhiteSpace(q.text)) { AvatarServer.Reply(ctx, 400, "{\"error\":\"text が空\"}"); return true; }
                    if (!_agentsOn) { AvatarServer.Reply(ctx, 503, "{\"error\":\"-no-agents で止めてある\"}"); return true; }
                    var n = Enqueue(q);
                    AvatarServer.Reply(ctx, 200, NoteJson(n));
                    return true;
                case "/api/agent/answer":
                    _inbox.Enqueue("{\"t\":\"_agent_answer\",\"id\":\"" + Esc(q.id ?? "") + "\",\"index\":" + q.index + ",\"text\":\"" + Esc(q.text ?? "") + "\"}");
                    AvatarServer.Reply(ctx, 200, "{\"ok\":true}");
                    return true;
                case "/api/agent/profile":
                    SetProfile(ctx, body);
                    return true;
                case "/api/agent/cancel":
                    _inbox.Enqueue("{\"t\":\"_agent_cancel\",\"id\":\"" + Esc(q.id ?? "") + "\"}");
                    AvatarServer.Reply(ctx, 200, "{\"ok\":true}");
                    return true;
            }
            AvatarServer.Reply(ctx, 404, "{\"error\":\"notify / answer / cancel / notes/ID\"}");
            return true;
        }

        static readonly string[] Shapes = { "tako", "slime" };

        /// <summary>POST /api/agent/profile {"id":"muse", 変える項目だけ}。無い項目はそのまま。agents.json に保存する。</summary>
        void SetProfile(HttpListenerContext ctx, string body)
        {
            var id = Str(body, "id").Trim().ToLowerInvariant();
            if (id.Length == 0 || !Regex.IsMatch(id, "^[a-z0-9_-]{1,32}$")) { AvatarServer.Reply(ctx, 400, "{\"error\":\"id（英数字）が要る\"}"); return; }
            AgentProfile p;
            lock (_noteLock)
            {
                var cur = Array.Find(_profiles, x => x.id == id) ?? Profile(id);
                p = JsonUtility.FromJson<AgentProfile>(JsonUtility.ToJson(cur));
            }
            try { JsonUtility.FromJsonOverwrite(body, p); }
            catch (Exception) { AvatarServer.Reply(ctx, 400, "{\"error\":\"JSON が読めない\"}"); return; }
            p.id = id;
            string err = null;
            if (string.IsNullOrWhiteSpace(p.name)) p.name = id;
            if (!ColorUtility.TryParseHtmlString(p.color, out _)) err = "color は #RRGGBB";
            else if (Array.IndexOf(Shapes, p.shape) < 0) err = "shape は " + string.Join(" / ", Shapes);
            else if (p.side != "left" && p.side != "right") err = "side は left / right";
            else if (!string.IsNullOrEmpty(p.model) && (!p.model.EndsWith(".vrm", StringComparison.OrdinalIgnoreCase) || !File.Exists(p.model))) err = "model は X3 にある .vrm ファイルの絶対パス（空で自作の形に戻る）";
            if (err != null) { AvatarServer.Reply(ctx, 400, "{\"error\":\"" + Esc(err) + "\"}"); return; }
            p.speed = Mathf.Clamp(p.speed, 0.5f, 2f);
            p.pitch = Mathf.Clamp(p.pitch, -0.15f, 0.15f);
            p.height = Mathf.Clamp(p.height, 0.012f, 0.035f);
            lock (_noteLock)
            {
                var list = new List<AgentProfile>(_profiles);
                list.RemoveAll(x => x.id == id);
                list.Add(p);
                _profiles = list.ToArray();
                try { File.WriteAllText(ProfilesPath, JsonUtility.ToJson(new AgentProfiles { agents = _profiles }, true)); }
                catch (Exception e) { Debug.LogWarning("[Agents] agents.json に書けない: " + e.Message); }
            }
            _inbox.Enqueue("{\"t\":\"_agent_profile\",\"id\":\"" + id + "\"}");
            Debug.Log("[Agents] 姿・声を変えた: " + JsonUtility.ToJson(p));
            AvatarServer.Reply(ctx, 200, JsonUtility.ToJson(p));
        }

        /// <summary>VOICEVOX の声（スタイル）の一覧 [{"id":3,"name":"ずんだもん（ノーマル）"},…]。</summary>
        async Task<string> Voices()
        {
            if (!await VvUp()) return "{\"error\":\"VOICEVOX が動いていない\"}";
            var js = await VvHttp.GetStringAsync(_vvUrl + "/speakers");
            var sb = new StringBuilder("[");
            var first = true;
            // [{"name":"四国めたん",...,"styles":[{"name":"ノーマル","id":2,...},...]},...]
            foreach (Match sp in Regex.Matches(js, "\"name\"\\s*:\\s*\"([^\"]*)\"\\s*,\\s*\"speaker_uuid\"[^\\[]*\"styles\"\\s*:\\s*\\[(.*?)\\]\\s*,\\s*\"version\""))
                foreach (Match st in Regex.Matches(sp.Groups[2].Value, "\\{[^{}]*\\}"))
                {
                    if (!first) sb.Append(','); first = false;
                    sb.Append("{\"id\":").Append(Int(st.Value, "id")).Append(",\"name\":\"").Append(Esc(sp.Groups[1].Value + "（" + Str(st.Value, "name") + "）")).Append("\"}");
                }
            return sb.Append(']').ToString();
        }

        Note Enqueue(NotifyReq q)
        {
            var kind = (q.kind ?? "info").Trim().ToLowerInvariant();
            if (kind != "confirm" && kind != "ask") kind = "info";
            var opts = q.options != null && q.options.Length > 0 ? q.options : kind == "confirm" ? new[] { "はい", "いいえ" } : new string[0];
            var text = q.text.Trim();
            if (text.Length > 160) text = text.Substring(0, 159) + "…";
            Note n;
            lock (_noteLock)
            {
                n = new Note { id = "n" + (++_noteSeq), from = string.IsNullOrEmpty(q.from) ? "ai" : q.from.Trim().ToLowerInvariant(), kind = kind, text = text, options = opts,
                               timeout = q.timeout > 0 ? Mathf.Clamp(q.timeout, 5, 600) : 90 };
                _notes.Add(n);
                _noteQueue.Enqueue(n);
                // 古い済んだ通知は捨てる
                _notes.RemoveAll(x => x.Final && (DateTime.UtcNow - x.done).TotalMinutes > 15);
            }
            Debug.Log($"[Agents] 通知 {n.id} {n.from}/{n.kind}「{n.text}」");
            return n;
        }

        static string NoteJson(Note n)
        {
            var sb = new StringBuilder("{");
            sb.Append("\"id\":\"").Append(n.id).Append("\",\"from\":\"").Append(Esc(n.from)).Append("\",\"kind\":\"").Append(n.kind)
              .Append("\",\"text\":\"").Append(Esc(n.text)).Append("\",\"status\":\"").Append(n.status)
              .Append("\",\"choice\":\"").Append(Esc(n.choice)).Append("\",\"index\":").Append(n.index)
              .Append(",\"heard\":\"").Append(Esc(n.heard)).Append("\",\"options\":[");
            for (var i = 0; i < n.options.Length; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(Esc(n.options[i])).Append('"'); }
            return sb.Append("]}").ToString();
        }

        // ───────── メインのスレッド ─────────

        /// <summary>確認・質問を言い終えて返事を待っている（次の発話はリコでなく通知役へ）。言っている途中に答えた時も。</summary>
        bool AgentWantsAnswer => _cur != null && _cur.kind != "info" && (_aPhase == APhase.Listen || (_aPhase == APhase.Speak && _agentBarged));

        void ClearAgentAudio() { lock (_lock) { _aCount = 0; _aPrimed = false; } }

        void PushAgentPcm(byte[] d)
        {
            var n = d.Length / 2;
            lock (_lock)
            {
                for (var i = 0; i < n; i++)
                {
                    var v = (short)(d[2 * i] | (d[2 * i + 1] << 8)) / 32768f;
                    if (_aCount == _aRing.Length) break;
                    _aRing[(_aHead + _aCount) % _aRing.Length] = v;
                    _aCount++;
                }
            }
        }

        void UpdateAgents()
        {
            if (!_agentsOn) return;
            if (_mini != null) _mini.Talk = Mathf.Clamp01(_agentLevel * 7f);
            var agentAudio = _aCount > 0 || _aPrimed;
            switch (_aPhase)
            {
                case APhase.None:
                {
                    // リコが話している間・人が話している間は待つ
                    if (_rCount > 0 || _speaking) break;
                    Note n = null;
                    lock (_noteLock) while (_noteQueue.Count > 0 && n == null) { var x = _noteQueue.Dequeue(); if (!x.Final) n = x; }
                    if (n == null) break;
                    Begin(n);
                    break;
                }
                case APhase.WalkIn:
                    if (_mini.Arrived && (_synth == null || _synth.IsCompleted))
                    {
                        if (_synth != null && _synth.Status == TaskStatus.RanToCompletion && _synth.Result != null) PushAgentPcm(_synth.Result);
                        var secs = _synth != null && _synth.Status == TaskStatus.RanToCompletion && _synth.Result != null ? _synth.Result.Length / 2f / InRate : _cur.text.Length * 0.15f;
                        _synth = null;
                        SetStatus(_cur, "speaking");
                        CaptionAgent(_curP, _cur.text, Mathf.Max(4f, secs + (_cur.kind == "info" ? 3f : _cur.timeout)));
                        Log("ai", _cur.text, _curP.name);
                        _mini.Hop();
                        _phaseT = Time.time + secs + 0.3f;
                        _aPhase = APhase.Speak;
                    }
                    break;
                case APhase.Speak:
                    if (Time.time < _phaseT || agentAudio) break;
                    if (_cur.kind == "info") { _phaseT = Time.time + 2.5f; _aPhase = APhase.Ack; SetStatus(_cur, "answered"); break; }
                    SetStatus(_cur, "listening");
                    _listenUntil = Time.time + _cur.timeout;
                    _aPhase = APhase.Listen;
                    break;
                case APhase.Listen:
                    if (Time.time > _listenUntil && !_speaking)
                    {
                        Finalize_(_cur, "timeout");
                        Say(_curP, "あとで見てね。", 2.5f);
                    }
                    break;
                case APhase.Ack:
                    if (Time.time < _phaseT || agentAudio) break;
                    _capUntil = Mathf.Min(_capUntil, Time.time + 0.5f);
                    _mini.Leave();
                    RestoreLook();
                    _aPhase = APhase.WalkOut;
                    break;
                case APhase.WalkOut:
                    if (!_mini.Gone) break;
                    if (_staleMinis.Remove(_curP.id)) { Destroy(_mini.gameObject); _minis.Remove(_curP.id); }   // 歩いている間に姿が変わった
                    _cur = null; _mini = null; _aPhase = APhase.None;
                    break;
            }
            // 取り消し（ほかの所で答えた）
            if (_cur != null && _cur.status == "cancelled" && (_aPhase == APhase.Listen || _aPhase == APhase.Speak || _aPhase == APhase.WalkIn))
            {
                ClearAgentAudio();
                if (_mini != null && !_mini.Arrived) { _mini.Leave(); RestoreLook(); _aPhase = APhase.WalkOut; }
                else { _phaseT = Time.time + 0.5f; _aPhase = APhase.Ack; }
            }
            UpdateAgentSnap();
        }

        void Begin(Note n)
        {
            _cur = n; _curP = Profile(n.from);
            _mini = MiniFor(_curP);
            if (_mini == null) { Finalize_(n, "cancelled"); _cur = null; return; }
            _synth = Synth(n.text, _curP);
            _mini.Enter();
            SetStatus(n, "speaking");
            _aPhase = APhase.WalkIn;
            // リコはミニキャラの方を見る
            if (rig == null) rig = GetComponentInChildren<VrmRig>();
            if (rig != null && !_lookSwapped) { _savedLook = rig.lookTarget; rig.lookTarget = _mini.LookPoint; _lookSwapped = true; }
        }

        void RestoreLook()
        {
            if (!_lookSwapped) return;
            if (rig != null) rig.lookTarget = _savedLook;
            _lookSwapped = false;
        }

        readonly HashSet<string> _staleMinis = new HashSet<string>();

        /// <summary>姿・声を変えた（POST /api/agent/profile）。作り直すのは次に呼ばれた時。今出ている子は帰ってから。</summary>
        void OnProfileChanged(string id)
        {
            if (!_minis.TryGetValue(id, out var m)) return;
            if (_cur != null && _curP != null && _curP.id == id) { _staleMinis.Add(id); return; }
            if (m != null) Destroy(m.gameObject);
            _minis.Remove(id);
        }

        AgentMini MiniFor(AgentProfile p)
        {
            if (_minis.TryGetValue(p.id, out var m) && m != null) return m;
            var stage = GetComponent<RikoStage>();
            var parent = stage != null && stage.volume != null ? stage.volume.transform.parent : transform.parent;
            if (parent == null) return null;
            var go = new GameObject("AgentMini_" + p.id);
            go.transform.SetParent(parent, false);
            m = go.AddComponent<AgentMini>();
            ColorUtility.TryParseHtmlString(p.color, out var c);
            m.Build(c, p.shape, p.side == "left" ? -1 : 1, stage != null ? stage.v.feetZ : 0.017f, p.model, p.height);
            _minis[p.id] = m;
            return m;
        }

        void SetStatus(Note n, string s) { if (!n.Final) n.status = s; }

        void Finalize_(Note n, string status)
        {
            if (n.Final) return;
            n.status = status; n.done = DateTime.UtcNow;
            Debug.Log($"[Agents] {n.id} → {status}{(n.choice.Length > 0 ? "「" + n.choice + "」" : "")}{(n.heard.Length > 0 ? "（聞こえた「" + n.heard + "」）" : "")}");
        }

        /// <summary>ミニキャラに一言言わせてから帰らせる。</summary>
        void Say(AgentProfile p, string text, float after)
        {
            var t = Synth(text, p);
            CaptionAgent(p, text, 3f);
            _ = t.ContinueWith(x => { if (x.Status == TaskStatus.RanToCompletion && x.Result != null) PushAgentPcm(x.Result); });
            _phaseT = Time.time + after;
            _aPhase = APhase.Ack;
        }

        /// <summary>返事が聞こえた（_stt で route=agent の文字）。</summary>
        void OnAgentHeard(string text, bool routed)
        {
            if (_cur == null || _cur.kind == "info" || _cur.Final) return;
            text = (text ?? "").Trim();
            if (text.Length == 0) { Debug.Log("[Agents] 返事を聞き取れず"); return; }   // そのまま待つ
            Log("you", "🎤 " + text);
            _cur.heard = text;
            var idx = Classify(text, _cur.options, _cur.kind);
            if (idx >= 0) Answer(_cur, idx, text);
            else if (_cur.options.Length == 0) Answer(_cur, -1, text);   // 自由な返事
            else if (++_cur.tries < 2)
            {
                var ask = _cur.kind == "confirm" ? "ごめん、「はい」か「いいえ」で答えてね。" : "ごめん、" + string.Join("か", Array.ConvertAll(_cur.options, o => "「" + o + "」")) + "で答えてね。";
                var t = Synth(ask, _curP);
                CaptionAgent(_curP, ask, _cur.timeout);
                _ = t.ContinueWith(x => { if (x.Status == TaskStatus.RanToCompletion && x.Result != null) PushAgentPcm(x.Result); });
                _listenUntil = Time.time + _cur.timeout;
            }
            else { _cur.choice = ""; Finalize_(_cur, "answered"); Say(_curP, "わからなかったから、画面で答えてね。", 3f); }
        }

        void Answer(Note n, int idx, string heard)
        {
            n.index = idx;
            n.choice = idx >= 0 && idx < n.options.Length ? n.options[idx] : heard;
            if (heard != null) n.heard = heard;
            Finalize_(n, "answered");
            if (n != _cur) return;
            var yes = n.kind == "confirm" ? idx == 0 : true;
            var ack = n.kind == "confirm" ? (yes ? "わかった、伝えるね！" : "了解、やめておくね。") : "「" + Short(n.choice, 12) + "」だね、伝えるね！";
            if (yes) _mini.Hop();
            Say(_curP, ack, 2.5f);
        }

        static string Short(string s, int n) => s.Length <= n ? s : s.Substring(0, n - 1) + "…";

        void OnAgentAnswerMsg(string m)
        {
            var id = Str(m, "id");
            Note n; lock (_noteLock) n = _notes.Find(x => x.id == id);
            if (n == null || n.Final) return;
            var idx = Int(m, "index", -1);
            var text = Str(m, "text");
            if (idx < 0 && text.Length > 0) idx = Classify(text, n.options, n.kind);
            if (idx < 0 && n.options.Length > 0 && text.Length == 0) return;
            Answer(n, idx, text.Length > 0 ? text : null);
        }

        void OnAgentCancelMsg(string m)
        {
            var id = Str(m, "id");
            Note n; lock (_noteLock) n = _notes.Find(x => x.id == id);
            if (n != null) Finalize_(n, "cancelled");
        }

        static readonly string[] NoWords = { "いいえ", "いや", "だめ", "駄目", "やめ", "止め", "拒否", "すとっぷ", "まって", "待って", "しないで", "no", "きゃんせる", "却下", "やらない", "いらない", "不要", "あかん" };
        static readonly string[] YesWords = { "はい", "いいよ", "いいです", "いいね", "ok", "おっけ", "おけ", "うん", "ええ", "許可", "どうぞ", "やって", "お願い", "おねがい", "進めて", "すすめて", "いえす", "yes", "了解", "りょうかい", "承認", "大丈夫", "だいじょうぶ", "いい" };

        /// <summary>聞こえた言葉 → 選択肢の番号（わからなければ -1）。確認は 0 = はい、1 = いいえ。</summary>
        static int Classify(string text, string[] options, string kind)
        {
            var t = Regex.Replace(Hira(text.ToLowerInvariant()), "[\\s、。！!？?・…,.ー〜~]", "");
            if (t.Length == 0) return -1;
            // 選択肢の言葉そのもの（長い方から）
            var order = new List<int>();
            for (var i = 0; i < options.Length; i++) order.Add(i);
            order.Sort((a, b) => options[b].Length.CompareTo(options[a].Length));
            var hits = new List<int>();
            foreach (var i in order)
            {
                var o = Regex.Replace(Hira(options[i].ToLowerInvariant()), "[\\s、。！!？?・…,.ー〜~]", "");
                if (o.Length > 0 && t.Contains(o) && !hits.Contains(i)) hits.Add(i);
            }
            if (kind != "confirm") return hits.Count == 1 ? hits[0] : -1;
            var no = false; var rest = t;
            foreach (var w in NoWords) if (rest.Contains(w)) { no = true; rest = rest.Replace(w, ""); }
            var yes = false;
            foreach (var w in YesWords) if (rest.Contains(w)) yes = true;
            if (yes && no) return -1;
            if (yes) return 0;
            if (no) return 1;
            return hits.Count == 1 ? hits[0] : -1;
        }

        /// <summary>カタカナ → ひらがな（聞き取りは「ハイ」「ダメ」のようにカタカナで返ることがある）。</summary>
        static string Hira(string s)
        {
            var c = s.ToCharArray();
            for (var i = 0; i < c.Length; i++) if (c[i] >= 'ァ' && c[i] <= 'ヶ') c[i] = (char)(c[i] - 0x60);
            return new string(c);
        }

        // ───────── 字幕・設定画面 ─────────

        void CaptionAgent(AgentProfile p, string text, float seconds)
        {
            Caption(p.name + ": " + text, seconds);
            if (_cap != null && ColorUtility.TryParseHtmlString(p.color, out var c)) _cap.color = Color.Lerp(c, Color.white, 0.45f);
        }

        void UpdateAgentSnap()
        {
            if (_cur == null || _cur.Final) { _agentSnap = "null"; return; }
            _agentSnap = "{\"note\":" + NoteJson(_cur) + ",\"name\":\"" + Esc(_curP.name) + "\",\"color\":\"" + Esc(_curP.color) + "\"}";
        }

        // ───────── 声（VOICEVOX） ─────────

        bool _vvLaunched;

        async Task<byte[]> Synth(string text, AgentProfile p)
        {
            try
            {
                if (!await VvUp()) return null;
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                var q = await VvHttp.PostAsync($"{_vvUrl}/audio_query?text={Uri.EscapeDataString(text)}&speaker={p.speaker}", new System.Net.Http.StringContent(""));
                if (!q.IsSuccessStatusCode) { Debug.Log($"[Agents] VOICEVOX audio_query {(int)q.StatusCode}"); return null; }
                var js = await q.Content.ReadAsStringAsync();
                js = Regex.Replace(js, "\"speedScale\"\\s*:\\s*[-0-9.eE]+", "\"speedScale\":" + p.speed.ToString(ci));
                js = Regex.Replace(js, "\"pitchScale\"\\s*:\\s*[-0-9.eE]+", "\"pitchScale\":" + p.pitch.ToString(ci));
                js = Regex.Replace(js, "\"outputSamplingRate\"\\s*:\\s*[0-9]+", "\"outputSamplingRate\":24000");
                var r = await VvHttp.PostAsync($"{_vvUrl}/synthesis?speaker={p.speaker}", Json(js));
                if (!r.IsSuccessStatusCode) { Debug.Log($"[Agents] VOICEVOX synthesis {(int)r.StatusCode}"); return null; }
                return Wav24k(await r.Content.ReadAsByteArrayAsync());
            }
            catch (Exception e) { Debug.Log("[Agents] 声を作れない: " + e.GetBaseException().Message); return null; }
        }

        async Task<bool> VvUp()
        {
            if (await Answers(_vvUrl + "/version")) return true;
            if (!_vvLaunched)
            {
                _vvLaunched = true;
                var exe = FindVoicevoxEngine();
                if (exe == null) { Debug.Log("[Agents] VOICEVOX（:50021）が動いていない・見つからない。声なしで字幕だけ出す"); return false; }
                try
                {
                    var uri = new Uri(_vvUrl);
                    var psi = new System.Diagnostics.ProcessStartInfo(exe, $"--host 127.0.0.1 --port {uri.Port}")
                    { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe) };
                    System.Diagnostics.Process.Start(psi);
                    Debug.Log("[Agents] VOICEVOX のエンジンを起動: " + exe);
                }
                catch (Exception e) { Debug.Log("[Agents] VOICEVOX を起動できない: " + e.Message); return false; }
            }
            for (var i = 0; i < 60; i++)
            {
                await Task.Delay(1000);
                if (await Answers(_vvUrl + "/version")) return true;
            }
            return false;
        }

        static string FindVoicevoxEngine()
        {
            var la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var cands = new List<string>
            {
                Path.Combine(la, "Programs", "VOICEVOX", "vv-engine", "run.exe"),
                @"C:\Program Files\VOICEVOX\vv-engine\run.exe",
            };
            try
            {
                var wg = Path.Combine(la, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(wg))
                    foreach (var d in Directory.GetDirectories(wg, "HiroshibaKazuyuki.VOICEVOX*"))
                        cands.Add(Path.Combine(d, "VOICEVOX", "vv-engine", "run.exe"));
            }
            catch (Exception) { }
            return cands.Find(File.Exists);
        }
    }
}
