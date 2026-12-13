using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// SRD のリコを、リコの本体（local-companion、http://127.0.0.1:8795）につなぐ。ブラウザの /vrm 画面と同じ口を使う。
    ///   /ws/vrm : 本体 → 声（PCM s16le 24kHz mono）・字幕・感情（表情）・動作・割り込み。ここで鳴らし、声の大きさで口を動かす
    ///   /ws/stt : マイクの声を 1 発話ずつ（PCM s16le 16kHz mono）送る。本体の faster-whisper が文字にし、LLM が返事をして声が返る
    /// 記憶・人格・LLM・読み上げは本体のもの（リコの記憶 data/memory/riko.db を使う）。
    /// 本体は音を鳴らす画面（owner）の声だけを聞くので、つないだら owner を取る（ブラウザの /vrm を開いていても声はこちらで鳴る）。
    /// マイクは発話の区切り（VAD）をブラウザと同じやり方でここで取る。リコが話している間は聞かない（スピーカーの声を拾わないため）。
    /// 公開版の riko（:8796）にもつなげる（RikoLink.Public.cs。文字のチャットに合わせて声・表情・キャラの着せ替え）。
    /// 起動引数: -riko-url http://127.0.0.1:8795（本体の場所）、-riko-public http://127.0.0.1:8796（公開版の riko だけを見る）、-char キャラの id（公開版で最初に出すキャラ）、-mic 名前の一部（使うマイク。既定は SR Display のマイク）、-mic-gain 倍率（既定 4）、-no-riko（つながない）
    /// </summary>
    public partial class RikoLink : MonoBehaviour
    {
        public string url = "http://127.0.0.1:8795";
        public AvatarController avatar;
        public VrmRig rig;

        ClientWebSocket _vrm, _stt;
        CancellationTokenSource _cts;
        readonly ConcurrentQueue<string> _inbox = new ConcurrentQueue<string>();
        // 送るもの: byte[] = 1 発話の音、string = その前に送る文字の指示（{"t":"route","to":"agent"} = 次の発話は文字にするだけでキャラに渡さない）
        readonly ConcurrentQueue<object> _sttOut = new ConcurrentQueue<object>();
        int _myId, _owner;
        volatile bool _vrmOpen, _sttOpen;

        // ── 声の再生（24kHz を出力のサンプルレートへ線形補間） ──
        const int InRate = 24000;
        readonly object _lock = new object();
        float[] _ring = new float[InRate * 120];
        int _rHead, _rCount;
        double _frac;
        bool _primed;
        volatile float _level;
        int _outRate;
        AudioSource _src;

        // ── マイク ──
        string _micDev;
        AudioClip _mic;
        int _micPos;
        const int MicRate = 16000, Frame = 320, FrameMs = 20;
        readonly float[] _frame = new float[Frame];
        int _frameFill;
        // VAD の設定（本体の hello の stt.vad で上書き）
        float _startMs = 120, _endMs = 700, _minMs = 350, _maxMs = 20000, _ratio = 3f, _minRms = 0.012f;
        bool _speaking; float _sp, _sil, _voiced, _floor = 0.004f;
        // 割り込み（本体の config.stt.barge_in=true で有効。ブラウザの /vrm と同じ考え方）。
        // キャラが話している間も聞き、こちらの声が barge_ms 続いたら声を止めて本体に /api/interrupt を送る。
        // ELF-MN1 はスピーカーとマイクが同じ箱なので、話している間はキャラの声の大きさ×echo_ratio より大きい音だけを人の声とみなす。
        bool _bargeOn, _barged; float _bargeMs = 450, _echoRatio = 3f, _holdMs = 400, _real;
        readonly float[] _lvHist = new float[50]; int _lvI;
        volatile float _micRms, _micPeakBusy, _micPeakIdle; float _dropUntil;
        readonly System.Collections.Generic.List<float[]> _pre = new System.Collections.Generic.List<float[]>();
        readonly System.Collections.Generic.List<float[]> _utter = new System.Collections.Generic.List<float[]>();

        // ── 字幕 ──
        TextMesh _cap;
        float _capUntil;
        float _actUntil;

        // 本体につなぐ時は、起動直後にほかの子を出さず、本体からキャラが届くのを 5 秒まで待つ
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void HoldFirstModel()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-no-riko") < 0) ModelLibrary.HoldStartSeconds = 5f;
        }

        static string Arg(string name)
        {
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }

        void Start()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-no-riko") >= 0) { enabled = false; return; }
            url = (Arg("-riko-url") ?? url).TrimEnd('/');
            if (avatar == null) avatar = GetComponent<AvatarController>();
            // 古い仕組み（tools/avatar の相棒サーバー :8097）の声・マイク・入力欄は、こちらとぶつかる（口・Enter・V）ので止める
            foreach (var mb in GetComponents<MonoBehaviour>())
            {
                var n = mb.GetType().Name;
                if (n == "AvatarVoice" || n == "AvatarMic" || n == "AvatarChatInput") mb.enabled = false;
            }

            _outRate = AudioSettings.outputSampleRate;
            var go = new GameObject("RikoVoice");
            go.transform.SetParent(transform, false);
            _src = go.AddComponent<AudioSource>();
            _src.clip = AudioClip.Create("silence", 1024, 1, _outRate, false);
            _src.loop = true; _src.spatialBlend = 0; _src.playOnAwake = false;
            go.AddComponent<RikoLinkTap>().link = this;
            _src.Play();

            StartMic();
            BuildCaption();
            StartPanel();
            StartAgents();
            _cts = new CancellationTokenSource();
            _ = Connect(_cts.Token);
        }

        /// <summary>
        /// つなぐ先を決める。local-companion（記憶・マイクつき。/ws/vrm）か、公開版の riko（https://github.com/Nihon-Gorilla/riko。
        /// HTTP だけ。RikoLink.Public.cs）。-riko-public URL なら公開版だけを見る。どちらも無ければ 3 秒ごとに探す。
        /// </summary>
        async Task Connect(CancellationToken ct)
        {
            var pub = Arg("-riko-public");
            var told = false;
            while (!ct.IsCancellationRequested)
            {
                if (pub == null && await Answers(url + "/api/live/status"))
                {
                    _ = VrmLoop(ct);
                    _ = SttLoop(ct);
                    return;
                }
                var pu = (pub ?? PublicUrl).TrimEnd('/');
                if (await Answers(pu + "/api/status", "\"version\""))
                {
                    _ = PublicLoop(pu, ct);
                    return;
                }
                if (!told) { Debug.Log($"[RikoLink] 本体（{url}）も公開版の riko（{pu}）も見つからない。3 秒ごとに探す"); told = true; }
                try { await Task.Delay(3000, ct); } catch { return; }
            }
        }

        static async Task<bool> Answers(string u, string mustContain = null)
        {
            try
            {
                var s = await Http.GetStringAsync(u);
                return mustContain == null || s.Contains(mustContain);
            }
            catch { return false; }
        }

        void OnDestroy()
        {
            _cts?.Cancel();
            if (_mic != null) Microphone.End(_micDev);
        }

        // ───────── 本体との WebSocket ─────────

        async Task VrmLoop(CancellationToken ct)
        {
            var wsUrl = url.Replace("http://", "ws://").Replace("https://", "wss://") + "/ws/vrm";
            var warned = false;
            while (!ct.IsCancellationRequested)
            {
                using (var ws = new ClientWebSocket())
                {
                    try
                    {
                        await ws.ConnectAsync(new Uri(wsUrl), ct);
                        _vrm = ws; _vrmOpen = true; warned = false;
                        _inbox.Enqueue("{\"t\":\"_open\"}");
                        await SendText(ws, "{\"t\":\"ready\",\"audio\":true,\"visible\":true}", ct);
                        var buf = new byte[1 << 16];
                        var acc = new System.IO.MemoryStream();
                        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                        {
                            var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                            if (r.MessageType == WebSocketMessageType.Close) break;
                            acc.Write(buf, 0, r.Count);
                            if (!r.EndOfMessage) continue;
                            var data = acc.ToArray(); acc.SetLength(0);
                            if (r.MessageType == WebSocketMessageType.Binary) PushPcm(data);
                            else _inbox.Enqueue(Encoding.UTF8.GetString(data));
                        }
                    }
                    catch (Exception e) when (!(e is OperationCanceledException))
                    {
                        if (!warned) { Debug.Log($"[RikoLink] 本体（{url}）につながらない。3 秒ごとに試す: {e.Message}"); warned = true; }
                    }
                    finally { _vrmOpen = false; _vrm = null; _inbox.Enqueue("{\"t\":\"_closed\"}"); }
                }
                try { await Task.Delay(3000, ct); } catch { }
            }
        }

        async Task SttLoop(CancellationToken ct)
        {
            var wsUrl = url.Replace("http://", "ws://").Replace("https://", "wss://") + "/ws/stt";
            while (!ct.IsCancellationRequested)
            {
                if (!_vrmOpen || _myId == 0) { try { await Task.Delay(500, ct); } catch { } continue; }
                using (var ws = new ClientWebSocket())
                {
                    try
                    {
                        await ws.ConnectAsync(new Uri(wsUrl), ct);
                        _stt = ws; _sttOpen = true;
                        await SendText(ws, "{\"t\":\"hello\",\"cid\":" + _myId + "}", ct);
                        var recv = SttRecv(ws, ct);
                        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested && _vrmOpen)
                        {
                            if (_sttOut.TryDequeue(out var item))
                            {
                                if (item is string ctl) await SendText(ws, ctl, ct);
                                else await ws.SendAsync(new ArraySegment<byte>((byte[])item), WebSocketMessageType.Binary, true, ct);
                            }
                            else await Task.Delay(30, ct);
                            if (recv.IsCompleted) break;
                        }
                    }
                    catch (Exception e) when (!(e is OperationCanceledException)) { Debug.Log($"[RikoLink] 聞き取りの口: {e.Message}"); }
                    finally { _sttOpen = false; _stt = null; }
                }
                try { await Task.Delay(1500, ct); } catch { }
            }
        }

        async Task SttRecv(ClientWebSocket ws, CancellationToken ct)
        {
            var buf = new byte[1 << 14];
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    _inbox.Enqueue("{\"_stt\":1," + Encoding.UTF8.GetString(buf, 0, r.Count).TrimStart('{'));
                }
            }
            catch { }
        }

        static Task SendText(ClientWebSocket ws, string s, CancellationToken ct) =>
            ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(s)), WebSocketMessageType.Text, true, ct);

        void SendVrm(string s)
        {
            var ws = _vrm;
            if (ws != null && ws.State == WebSocketState.Open) _ = SendText(ws, s, CancellationToken.None);
        }

        // ───────── キャラ（メインのキャラの VRM を着せる） ─────────

        static readonly System.Net.Http.HttpClient Http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        RikoCast _cast;

        async Task AskCast()
        {
            try { _inbox.Enqueue("{\"t\":\"cast\"," + (await Http.GetStringAsync(url + "/api/cast")).TrimStart().TrimStart('{')); }
            catch (Exception e) { Debug.Log($"[RikoLink] キャラの一覧を読めない: {e.Message}"); }
        }

        void OnCast(string m)
        {
            // members の中で main が true のもの（中に {} を持たない平らな形）
            var mm = Regex.Match(m, "\\{[^{}]*\"main\"\\s*:\\s*true[^{}]*\\}");
            if (!mm.Success) return;
            var o = mm.Value;
            if (_cast == null) _cast = GetComponent<RikoCast>() ?? gameObject.AddComponent<RikoCast>();
            _cast.Want(url, Str(o, "model"), Str(o, "model_name"), Str(o, "name"));
        }

        // ───────── PC の設定ウィンドウ（本体の /srd）からの指示 ─────────

        public bool Connected => _vrmOpen;
        public bool MicOn => _micOn && _mic != null;
        public string MicName => _micDev;
        bool _micOn = Array.IndexOf(Environment.GetCommandLineArgs(), "-mic-off") < 0;

        void OnSrd(string m)
        {
            var stage = GetComponent<RikoStage>();
            switch (Str(m, "op"))
            {
                case "mic":
                    _micOn = Regex.IsMatch(m, "\"on\"\\s*:\\s*true");
                    if (!_micOn) { _speaking = false; _utter.Clear(); _sp = 0; }
                    Debug.Log($"[RikoLink] マイク {(_micOn ? "オン" : "オフ")}");
                    break;
                case "stage": if (stage != null) stage.SetFromJson(m); break;
                case "save": if (stage != null) stage.Save(); break;
                case "reset": if (stage != null) stage.ResetValues(); break;
            }
            if (stage != null) stage.MarkDirty();
        }

        // ───────── 本体からのメッセージ ─────────

        void Update()
        {
            while (_inbox.TryDequeue(out var m)) Handle(m);
            UpdatePanel();
            UpdateAgents();

            // 口: 再生している声の大きさ
            if (avatar != null) avatar.Talk = Mathf.Clamp01(_rikoLevel * 6f);   // キャラ（AI の通知役）の声では口を動かさない
            if (rig == null) rig = GetComponentInChildren<VrmRig>();
            if (rig != null && Time.time > _actUntil && _actExpr != null) { foreach (var k in _actExpr) rig.moodExpr.Remove(k); _actExpr = null; ApplyMood(); }

            // 1 回の返事ごとに、受け取った声と鳴らした長さを記録（確かめる用）
            if (_rxSamples > 0 && !SpeakingNow)
            {
                Debug.Log($"[RikoLink] 声を受け取り {_rxSamples / (float)InRate:F1} 秒、鳴らした {_played / (float)_outRate:F1} 秒");
                Interlocked.Exchange(ref _rxSamples, 0); _played = 0;
            }
            PumpMic();
            if (_cap != null) _cap.gameObject.SetActive(Time.time < _capUntil);
        }

        System.Collections.Generic.Dictionary<string, float> _mood = new System.Collections.Generic.Dictionary<string, float>();
        System.Collections.Generic.List<string> _actExpr;

        void ApplyMood()
        {
            if (rig == null) return;
            foreach (var kv in _mood) if (_actExpr == null || !_actExpr.Contains(kv.Key)) rig.moodExpr[kv.Key] = kv.Value;
        }

        void Handle(string m)
        {
            if (m.StartsWith("{\"_stt\":1"))
            {
                var tt = Str(m, "t");
                if (tt == "stt")
                {
                    var text = Str(m, "text");
                    if (Str(m, "route") == "agent" || _agentRouted > 0)   // 通知役への返事（キャラには渡していない）
                    {
                        if (_agentRouted > 0) _agentRouted--;
                        OnAgentHeard(text, Str(m, "route") == "agent");
                        return;
                    }
                    if (!string.IsNullOrEmpty(text))
                    {
                        Caption("あなた: " + text, 3f); Debug.Log($"[RikoLink] 聞き取り「{text}」");
                        Log("you", "🎤 " + text);
                        var body = "{\"text\":\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}";   // 設定ウィンドウの履歴に出す
                        if (!PublicMode) _ = Http.PostAsync(url + "/api/srd/heard", new System.Net.Http.StringContent(body, Encoding.UTF8, "application/json"));
                    }
                    else Debug.Log($"[RikoLink] 聞き取れず（{Str(m, "reason")}）");
                }
                else if (tt == "stt_state" && m.Contains("\"ok\":false")) Debug.Log($"[RikoLink] 聞き取りが使えない: {Str(m, "error")}");
                return;
            }
            var t = Str(m, "t");
            switch (t)
            {
                case "_pub": ApplyPublic(); break;
                case "_panel": OnPanel(m); break;
                case "_agent_answer": OnAgentAnswerMsg(m); break;
                case "_agent_cancel": OnAgentCancelMsg(m); break;
                case "_agent_profile": OnProfileChanged(Str(m, "id")); break;
                case "_open": Debug.Log($"[RikoLink] 本体につながった（{url}）"); _ = AskCast(); break;
                case "cast": OnCast(m); break;
                case "srd": OnSrd(m); break;
                case "_closed": _myId = 0; break;
                case "hello":
                    _myId = Int(m, "client_id"); _owner = Int(m, "owner");
                    ReadVad(m);
                    if (_owner != _myId) SendVrm("{\"t\":\"claim\"}");
                    Debug.Log($"[RikoLink] 画面 #{_myId}（音の担当 #{_owner}）。マイク: {(_micDev ?? "無し")}");
                    break;
                case "owner":
                    _owner = Int(m, "id");
                    if (_owner != _myId) Debug.Log($"[RikoLink] 音の担当が別の画面 #{_owner} になった（この画面は声を鳴らさず、聞かない）");
                    break;
                case "caption":
                    var c = Str(m, "text");
                    if (Str(m, "kind") == "you") Log("you", c);
                    if (!string.IsNullOrEmpty(c) && Str(m, "kind") != "you")
                    {
                        Log("her", c, ActiveName());
                        Caption(c, Mathf.Clamp(c.Length * 0.18f, 3f, 12f));
                        if (avatar != null && avatar.State == AvatarState.Sleep) avatar.SetState(AvatarState.Idle);
                    }
                    break;
                case "emotion":
                    _mood = Expr(m);
                    if (rig != null) { foreach (var k in new[] { "happy", "angry", "sad", "relaxed", "surprised" }) if (!_mood.ContainsKey(k)) rig.moodExpr.Remove(k); }
                    ApplyMood();
                    break;
                case "action":
                {
                    var ex = Expr(m);
                    if (rig != null && ex.Count > 0)
                    {
                        _actExpr = new System.Collections.Generic.List<string>(ex.Keys);
                        foreach (var kv in ex) rig.moodExpr[kv.Key] = kv.Value;
                        _actUntil = Time.time + Mathf.Max(0.5f, Int(m, "hold_ms", 2500) / 1000f);
                    }
                    Gesture(Str(m, "id"));
                    break;
                }
                case "gesture": Gesture(Str(m, "g")); break;
                case "interrupt": ClearAudio(); break;
                case "state":
                    if (Str(m, "phase") == "idle" && avatar != null) avatar.SetState(AvatarState.Idle);
                    break;
            }
        }

        // 本体の動作名 → このビュアーの動き（骨の動き。VRMA の再生は無い）
        void Gesture(string id)
        {
            if (avatar == null || string.IsNullOrEmpty(id)) return;
            id = id.ToLowerInvariant();
            if (id.Contains("wave") || id.Contains("bye") || id.Contains("call")) avatar.SetState(AvatarState.Call, 2.5f);
            else if (id.Contains("nod")) avatar.SetState(AvatarState.Nod, 1.3f);
            else if (id.Contains("clap") || id.Contains("jump") || id.Contains("happy") || id.Contains("cheer")) avatar.SetState(AvatarState.Happy, 1.8f);
            else if (id.Contains("think")) avatar.SetState(AvatarState.Think, 3f);
            else if (id.Contains("surpr")) avatar.SetState(AvatarState.Surprised, 1.2f);
        }

        // ───────── 声の再生 ─────────

        void PushPcm(byte[] d)
        {
            if ((_speaking && _barged) || Now() < _dropUntil) return;   // 割り込んで聞いている間は、届いた声の残りを鳴らさない
            var n = d.Length / 2;
            Interlocked.Add(ref _rxSamples, n);
            lock (_lock)
            {
                for (var i = 0; i < n; i++)
                {
                    var v = (short)(d[2 * i] | (d[2 * i + 1] << 8)) / 32768f;
                    if (_rCount == _ring.Length) { _rHead = (_rHead + 1) % _ring.Length; _rCount--; }
                    _ring[(_rHead + _rCount) % _ring.Length] = v;
                    _rCount++;
                }
            }
        }

        void ClearAudio() { lock (_lock) { _rCount = 0; _primed = false; } }

        volatile float _lastAudioRt = -10f;
        int _rxSamples, _played;

        // オーディオのスレッドから呼ばれる
        internal void Fill(float[] data, int channels)
        {
            var step = (double)InRate / _outRate;
            float sum = 0, sumR = 0, sumA = 0; int got = 0;
            lock (_lock)
            {
                if (!_aPrimed && _aCount >= InRate * 12 / 100) _aPrimed = true;
                if (!_primed && _rCount >= InRate * 12 / 100) _primed = true;   // 120ms たまってから鳴らし始める（途切れ防止）
                for (var i = 0; i < data.Length; i += channels)
                {
                    float v = 0;
                    if (_primed && _rCount > 1)
                    {
                        var a = _ring[_rHead]; var b = _ring[(_rHead + 1) % _ring.Length];
                        v = a + (b - a) * (float)_frac;
                        _frac += step;
                        while (_frac >= 1 && _rCount > 1) { _frac -= 1; _rHead = (_rHead + 1) % _ring.Length; _rCount--; }
                        got++; _played++;
                    }
                    else if (_primed) { _primed = false; _rCount = 0; }
                    sumR += v * v;
                    // 通知役（AI ごとのミニキャラ）の声を重ねる
                    float va = 0;
                    if (_aPrimed && _aCount > 1)
                    {
                        var a = _aRing[_aHead]; var b = _aRing[(_aHead + 1) % _aRing.Length];
                        va = a + (b - a) * (float)_aFrac;
                        _aFrac += step * _aRate;
                        while (_aFrac >= 1 && _aCount > 1) { _aFrac -= 1; _aHead = (_aHead + 1) % _aRing.Length; _aCount--; }
                        got++;
                    }
                    else if (_aPrimed) { _aPrimed = false; _aCount = 0; }
                    sumA += va * va;
                    v += va;
                    for (var c = 0; c < channels; c++) data[i + c] = v;
                    sum += v * v;
                }
            }
            var nf = Mathf.Max(1, data.Length / channels);
            _level = got > 0 ? Mathf.Sqrt(sum / nf) : 0f;   // 割り込みの判定（回り込み）は両方の声を合わせた大きさで
            _rikoLevel = Mathf.Sqrt(sumR / nf);
            _agentLevel = Mathf.Sqrt(sumA / nf);
            if (got > 0) _lastAudioRt = Now();
        }

        static readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        static float Now() => (float)_sw.Elapsed.TotalSeconds;
        bool SpeakingNow => _rCount > 0 || _aCount > 0 || Now() - _lastAudioRt < 0.6f;

        // ───────── マイクと発話の区切り（ブラウザの /vrm と同じやり方） ─────────

        void StartMic()
        {
            var devs = Microphone.devices;
            if (devs.Length == 0) { Debug.Log("[RikoLink] マイクが無い（声で話しかけられない）"); return; }
            var want = Arg("-mic") ?? "SR Display";
            _micDev = Array.Find(devs, d => d.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0) ?? devs[0];
            _mic = Microphone.Start(_micDev, true, 4, MicRate);
            _micPos = 0;
            Debug.Log($"[RikoLink] マイク「{_micDev}」（候補: {string.Join(" / ", devs)}）");
        }

        float[] _micBuf = new float[MicRate * 4];
        // マイクの音を持ち上げる（Windows のマイクブーストの代わり）。-mic-gain で変える。既定 4 倍
        float _gain = -1;
        float Gain { get { if (_gain < 0) _gain = float.TryParse(Arg("-mic-gain"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var g) && g > 0 ? g : 4f; return _gain; } }
        void PumpMic()
        {
            if (_mic == null) return;
            var pos = Microphone.GetPosition(_micDev);
            if (pos < 0 || pos == _micPos) return;
            var len = _mic.samples;
            var n = (pos - _micPos + len) % len;
            if (n <= 0) return;
            var tmp = new float[n];
            if (_micPos + n <= len) _mic.GetData(tmp, _micPos);
            else
            {
                var a = new float[len - _micPos]; _mic.GetData(a, _micPos);
                var b = new float[n - a.Length]; _mic.GetData(b, 0);
                Array.Copy(a, tmp, a.Length); Array.Copy(b, 0, tmp, a.Length, b.Length);
            }
            _micPos = pos;
            foreach (var s in tmp)
            {
                _frame[_frameFill++] = s;
                if (_frameFill == Frame) { OnFrame((float[])_frame.Clone()); _frameFill = 0; }
            }
        }

        void OnFrame(float[] f)
        {
            if (!_micOn || !CanListen) return;
            float sum = 0; foreach (var v in f) sum += v * v;
            var rms = Mathf.Sqrt(sum / f.Length);
            var th = Mathf.Max(_minRms, _floor * _ratio);
            var voiced = rms > th;
            if (!voiced && !_speaking) _floor = Mathf.Max(0.001f, _floor * 0.995f + Mathf.Min(rms, 0.05f) * 0.005f);
            var busy = SpeakingNow;
            _micRms = rms;
            _tr[_trI] = (rms, _level, busy, voiced); _trI = (_trI + 1) % _tr.Length;
            if (busy) _micPeakBusy = Mathf.Max(_micPeakBusy * 0.999f, rms / Mathf.Max(0.002f, _level)); else _micPeakIdle = Mathf.Max(_micPeakIdle * 0.999f, rms);
            // キャラの声の大きさは「直近 hold_ms の最大」を使う（2026-12-13 実測）。
            // ここで測る大きさ（再生バッファに渡した時点）から、マイクに届くまで約 200ms 遅れる（スピーカー→マイクは約 60ms、残りは再生側のバッファ）。
            // その瞬間の大きさと比べると、単語の切れ目で 0 になった瞬間に遅れて届くキャラの声を人の声と取り違え、
            // そのコマが積もって割り込んでいた（12 秒の台詞で 66 コマ。直近の最大と比べると 1 コマ）。既定 400ms は 200ms の遅れに余裕を見たもの。
            // 直近の最大と比べると、話している間はマイクがほぼ効かず、文の隙間（hold_ms より長い無音）では元の感度に戻る。
            _lvHist[_lvI] = _level; _lvI = (_lvI + 1) % _lvHist.Length;
            float env = 0; var nh = Mathf.Clamp(Mathf.RoundToInt(_holdMs / FrameMs), 1, _lvHist.Length);
            for (var i = 1; i <= nh; i++) env = Mathf.Max(env, _lvHist[(_lvI - i + _lvHist.Length) % _lvHist.Length]);
            var real = voiced && (!busy || rms > env * _echoRatio);   // キャラの声の回り込みより大きい = 人の声
            _lt[_ltI] = (Now(), rms, _level, env, busy, real); _ltI = (_ltI + 1) % _lt.Length;
            if (!_speaking)
            {
                _pre.Add(f); if (_pre.Count > 15) _pre.RemoveAt(0);   // 300ms さかのぼって頭を切らない
                _sp = (busy && _bargeOn ? real : voiced) ? _sp + FrameMs : 0;
                if (_sp >= _startMs)
                {
                    if (busy && !_bargeOn) { _sp = 0; return; }   // リコの声を拾っているだけかもしれない
                    _speaking = true; _utter.Clear(); _utter.AddRange(_pre); _pre.Clear();
                    _sil = 0; _voiced = _sp; _real = _sp; _barged = false;
                    Caption("（聞いてる…）", 30f);
                }
                return;
            }
            if (busy && !_bargeOn) { _speaking = false; _sp = 0; _utter.Clear(); _capUntil = 0; return; }   // 途中でリコが話し出した → 自分の声が混ざるので捨てる
            _utter.Add(f);
            if (voiced) { _sil = 0; _voiced += FrameMs; } else _sil += FrameMs;
            if (real) _real += FrameMs;
            else if (voiced && busy) _real = Mathf.Max(0, _real - 2 * FrameMs);   // キャラの声が勝っているコマは差し引く（ばらばらの取り違えが積もらないように）
            if (busy && _bargeOn && !_barged && _real >= _bargeMs) Barge();
            if (_sil >= _endMs || _utter.Count * FrameMs >= _maxMs) Finish(busy);
        }

        // 調べもの: 直近 2 秒のマイクの大きさ・キャラの声の大きさ（20ms ごと）。割り込んだ時に記録へ出す
        readonly (float mic, float lv, bool busy, bool voiced)[] _tr = new (float, float, bool, bool)[100];
        int _trI;
        string TraceText()
        {
            var sb = new StringBuilder("[RikoLink] 割り込み直前 2 秒（20ms ごと、マイク/キャラの声、*=声あり、b=キャラ話し中）:");
            for (var i = 0; i < _tr.Length; i++)
            {
                var e = _tr[(_trI + i) % _tr.Length];
                sb.Append(i % 10 == 0 ? "\n " : " ").Append(e.mic.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append('/')
                  .Append(e.lv.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append(e.voiced ? "*" : "").Append(e.busy ? "b" : "");
            }
            return sb.ToString();
        }

        readonly (float t, float mic, float lv, float env, bool busy, bool real)[] _lt = new (float, float, float, float, bool, bool)[1500];
        int _ltI;
        void DumpLongTrace()
        {
            var sb = new StringBuilder("t,mic,level,env,busy,real\n");
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            for (var i = 0; i < _lt.Length; i++)
            {
                var e = _lt[(_ltI + i) % _lt.Length];
                if (e.t == 0) continue;
                sb.Append(e.t.ToString("F3", ci)).Append(',').Append(e.mic.ToString("F4", ci)).Append(',').Append(e.lv.ToString("F4", ci)).Append(',')
                  .Append(e.env.ToString("F4", ci)).Append(',').Append(e.busy ? 1 : 0).Append(',').Append(e.real ? 1 : 0).Append('\n');
            }
            var path = System.IO.Path.Combine(Application.persistentDataPath, "vad_trace.csv");
            System.IO.File.WriteAllText(path, sb.ToString());
            Debug.Log("[RikoLink] 記録を書いた: " + path);
        }

        void Barge()
        {
            Debug.Log(TraceText());
            _barged = true;
            var rikoTalking = _rCount > 0;
            if (_aCount > 0) { ClearAgentAudio(); _agentBarged = true; }   // 通知役の話の途中で答えた
            ClearAudio();
            if (!rikoTalking && _agentBarged) { Caption("（聞いてる…）", 30f); return; }
            Debug.Log($"[RikoLink] 割り込み（人の声 {_real:F0}ms、マイク {_micRms:F3}・キャラの声 {_level:F3}）");
            if (!PublicMode) _ = Http.PostAsync(url + "/api/interrupt", new System.Net.Http.StringContent("{}", Encoding.UTF8, "application/json"));
            Caption("（聞いてる…）", 30f);
        }

        void Finish(bool busy)
        {
            _speaking = false; _sp = 0;
            if (_barged) _dropUntil = Now() + 0.5f;           // 止める前に送られていた声の残りを捨てる
            var echo = busy && !_barged;                       // 途中からキャラが話し始めた → 拾った声かもしれない
            _barged = false;
            // 通知役への返事は「はい」「うん」のように短い（0.2〜0.4 秒）。いつもの 350ms だと送る前に捨ててしまう（12/13 の測定）
            var minMs = AgentWantsAnswer ? Mathf.Min(_minMs, 150f) : _minMs;
            if (_voiced < minMs || echo) { _capUntil = 0; _utter.Clear(); return; }
            var pcm = new byte[_utter.Count * Frame * 2];
            var o = 0;
            var gain = Gain;   // 持ち上げは聞き取りに送る音だけ（声の切れ目の判定は元の音で）
            float peak = 0; foreach (var fr in _utter) foreach (var v in fr) peak = Mathf.Max(peak, Mathf.Abs(v));
            var norm = peak > 0 ? Mathf.Clamp(0.6f / peak, 1f, gain * 2f) : 1f;
            foreach (var fr in _utter)
                foreach (var v in fr)
                {
                    var s = (short)Mathf.Clamp(v * norm * 32767f, -32768, 32767);
                    pcm[o++] = (byte)(s & 0xff); pcm[o++] = (byte)((s >> 8) & 0xff);
                }
            _utter.Clear();
            if (AgentWantsAnswer) { _sttOut.Enqueue("{\"t\":\"route\",\"to\":\"agent\"}"); _agentRouted++; }
            _agentBarged = false;
            _sttOut.Enqueue(pcm);
            Caption("（聞き取り中…）", 10f);
        }

        void ReadVad(string m)
        {
            var vm = Regex.Match(m, "\"vad\"\\s*:\\s*\\{([^}]*)\\}");
            if (!vm.Success) return;
            var s = vm.Groups[1].Value;
            float F(string k, float d) { var x = Regex.Match(s, "\"" + k + "\"\\s*:\\s*([-0-9.eE]+)"); return x.Success && float.TryParse(x.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : d; }
            _startMs = F("start_ms", _startMs); _endMs = F("end_ms", _endMs); _minMs = F("min_ms", _minMs);
            _maxMs = F("max_ms", _maxMs); _ratio = F("ratio", _ratio); _minRms = F("min_rms", _minRms);
            _bargeMs = F("barge_ms", _bargeMs); _echoRatio = F("echo_ratio", _echoRatio); _holdMs = F("hold_ms", _holdMs);
            _bargeOn = Regex.IsMatch(m, "\"barge_in\"\\s*:\\s*true");
            Debug.Log($"[RikoLink] 割り込み: {(_bargeOn ? "する" : "しない")}（{_bargeMs}ms、回り込み×{_echoRatio}、直近 {_holdMs}ms の最大と比べる）");
        }

        // ───────── 字幕（画面の下の方、画面の面の上 = 二重にならない） ─────────

        void BuildCaption()
        {
            const float PanelH = 0.1233f, PanelD = 0.0575f;
            var parent = transform.parent != null ? transform.parent : transform;
            var go = new GameObject("RikoCaption");
            go.transform.SetParent(parent, false);
            const float y = 0.018f;
            go.transform.localPosition = new Vector3(0, y, y * PanelD / PanelH - 0.0005f);
            go.transform.localRotation = Quaternion.Euler(Mathf.Atan2(PanelD, PanelH) * Mathf.Rad2Deg, 0, 0);
            _cap = go.AddComponent<TextMesh>();
            _cap.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            go.GetComponent<MeshRenderer>().sharedMaterial = _cap.font.material;
            _cap.fontSize = 48; _cap.characterSize = 0.0004f;
            _cap.anchor = TextAnchor.LowerCenter; _cap.alignment = TextAlignment.Center;
            _cap.color = new Color(1f, 1f, 1f);
            go.SetActive(false);
        }

        void Caption(string text, float seconds)
        {
            if (_cap == null) return;
            _cap.text = Wrap(text, 18);
            _cap.color = Color.white;
            _capUntil = Time.time + seconds;
        }

        static string Wrap(string s, int n)
        {
            var sb = new StringBuilder();
            var line = 0;
            foreach (var ch in s)
            {
                if (ch == '\n') { line = 0; sb.Append(ch); continue; }
                if (line >= n) { sb.Append('\n'); line = 0; }
                sb.Append(ch); line++;
            }
            return sb.ToString();
        }

        // ───────── 小さな JSON 読み ─────────

        static string Str(string json, string key)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            return m.Success ? Unescape(m.Groups[1].Value) : "";
        }

        static int Int(string json, string key, int d = 0)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(-?\\d+)");
            return m.Success ? int.Parse(m.Groups[1].Value) : d;
        }

        static System.Collections.Generic.Dictionary<string, float> Expr(string json)
        {
            var d = new System.Collections.Generic.Dictionary<string, float>();
            var m = Regex.Match(json, "\"expr\"\\s*:\\s*\\{([^}]*)\\}");
            if (!m.Success) return d;
            foreach (Match kv in Regex.Matches(m.Groups[1].Value, "\"(\\w+)\"\\s*:\\s*([-0-9.eE]+)"))
                if (float.TryParse(kv.Groups[2].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                    d[kv.Groups[1].Value.ToLowerInvariant()] = v;
            return d;
        }

        static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder();
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
                var e = s[++i];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u' when i + 4 < s.Length: sb.Append((char)Convert.ToInt32(s.Substring(i + 1, 4), 16)); i += 4; break;
                    default: sb.Append(e); break;
                }
            }
            return sb.ToString();
        }
    }
}
