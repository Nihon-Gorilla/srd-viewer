using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// 公開版の riko（https://github.com/Nihon-Gorilla/riko、既定 http://127.0.0.1:8796）につなぐ口。
    /// riko 側は変えずに、HTTP だけで動く:
    ///   GET  /api/characters      キャラの一覧（VRM の有無・ファイル名）
    ///   GET  /api/chat/{id}       会話の履歴。1 秒ごとに見て、新しい返事が増えたら、そのキャラを今話している相手にする
    ///   GET  /api/vrm/{id}        そのキャラの VRM（RikoCast が落として着せる）
    ///   POST /api/tts             返事の声（VOICEVOX の WAV）。ここで鳴らして口を動かす
    ///   GET/POST /api/stt         聞き取り（riko に faster-whisper を入れているときだけ）。SRD のマイクで区切った 1 発話を WAV で送って文字にし、
    ///                             POST /api/chat/{id} で今の相手に話しかける
    /// riko のブラウザの画面からも話しかけられる（ブラウザ側の声は切っておく。二重に鳴るので）。
    /// 返事の頭の [嬉しい] などは表情に、[動作:手を振る] などは動きに使い、字幕と声からは外す。
    /// </summary>
    public partial class RikoLink
    {
        public const string PublicUrl = "http://127.0.0.1:8796";
        public bool PublicMode { get; private set; }

        // riko の感情タグ → 表情（riko/web/static/avatar.js の EMOTIONS と同じ）
        static readonly Dictionary<string, (string, float)[]> Emotions = new Dictionary<string, (string, float)[]>
        {
            { "普通", new (string, float)[0] }, { "ツッコミ", new[] { ("angry", 0.35f) } }, { "呆れ", new[] { ("relaxed", 0.55f) } },
            { "嬉しい", new[] { ("happy", 0.8f) } }, { "照れ", new[] { ("happy", 0.45f) } }, { "心配", new[] { ("sad", 0.6f) } },
            { "驚き", new[] { ("surprised", 0.8f) } }, { "怒り", new[] { ("angry", 0.8f) } }, { "悲しい", new[] { ("sad", 0.8f) } },
        };
        static readonly Dictionary<string, string> Actions = new Dictionary<string, string>
        {
            { "手を振る", "wave" }, { "拍手", "clap" }, { "ジャンプ", "jump" }, { "考える", "think" }, { "見回す", "look" }, { "伸び", "stretch" }, { "眠い", "sleepy" },
        };

        class PubChar { public string id, name, vrm; public int seen = -1; }

        async Task PublicLoop(string pu, CancellationToken ct)
        {
            PublicMode = true;
            _pubUrl = pu;
            _pubStt = await Answers(pu + "/api/stt", "\"available\":true");
            Debug.Log(_pubStt ? $"[RikoLink] 公開版の riko につながった（{pu}）。SRD のマイクでも、riko の画面からも話しかけられる"
                              : $"[RikoLink] 公開版の riko につながった（{pu}）。riko に聞き取りが入っていないので、話しかけるのは riko の画面から（pip install -e \".[stt]\"）");
            if (_pubStt) _ = PublicSttLoop(pu, ct);
            var chars = _pubChars;
            var want = Arg("-char");
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // キャラの一覧（VRM のあるキャラだけ）
                    var list = await Http.GetStringAsync(pu + "/api/characters");
                    foreach (Match m in Regex.Matches(list, "\\{[^{}]*\"has_vrm\"\\s*:\\s*true[^{}]*\\}"))
                    {
                        var id = Str(m.Value, "id");
                        if (string.IsNullOrEmpty(id) || chars.ContainsKey(id)) continue;
                        var vrm = Str(m.Value, "vrm");
                        chars[id] = new PubChar { id = id, name = Str(m.Value, "name"), vrm = string.IsNullOrEmpty(vrm) ? id + ".vrm" : vrm };
                    }
                    if (_pubActive == null && chars.Count > 0)
                    {
                        _pubActive = want != null && chars.ContainsKey(want) ? want : First(chars.Keys);
                        Show(pu, chars[_pubActive]);
                    }
                    // 履歴を見て、返事が増えたキャラを今の相手にし、増えた返事を読む
                    foreach (var c in chars.Values)
                    {
                        var h = await Http.GetStringAsync(pu + "/api/chat/" + Uri.EscapeDataString(c.id));
                        var replies = new List<string>();
                        foreach (Match m in Regex.Matches(h, "\"role\"\\s*:\\s*\"assistant\"\\s*,\\s*\"content\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\""))
                            replies.Add(Unescape(m.Groups[1].Value));
                        if (c.seen < 0) { c.seen = replies.Count; continue; }   // つないだ時にあった分は読まない
                        if (replies.Count < c.seen) c.seen = replies.Count;     // 履歴を消した
                        if (replies.Count == c.seen) continue;
                        if (_pubActive != c.id) { _pubActive = c.id; Show(pu, c); }
                        for (var i = c.seen; i < replies.Count; i++) await Say(pu, c, replies[i], ct);
                        c.seen = replies.Count;
                    }
                }
                catch (Exception e) when (!(e is OperationCanceledException)) { Debug.Log($"[RikoLink] 公開版の riko: {e.Message}"); }
                try { await Task.Delay(1000, ct); } catch { return; }
            }
        }

        static string First(IEnumerable<string> keys) { foreach (var k in keys) return k; return null; }

        void Show(string pu, PubChar c)
        {
            if (_cast == null) _cast = GetComponent<RikoCast>() ?? gameObject.AddComponent<RikoCast>();
            _cast.Want(pu, "/api/vrm/" + Uri.EscapeDataString(c.id), c.vrm, c.name);
        }

        /// <summary>返事 1 つを、表情・動き・字幕・声にする。</summary>
        async Task Say(string pu, PubChar c, string text, CancellationToken ct)
        {
            var mood = new Dictionary<string, float>();
            string gesture = null;
            foreach (Match m in Regex.Matches(text, "\\[([^\\[\\]:]+)(?::([^\\[\\]]+))?\\]"))
            {
                var k = m.Groups[1].Value.Trim();
                if (m.Groups[2].Success) { if (k == "動作" && Actions.TryGetValue(m.Groups[2].Value.Trim(), out var g)) gesture = g; }
                else if (Emotions.TryGetValue(k, out var ex)) { mood.Clear(); foreach (var (n, v) in ex) mood[n] = v; }
            }
            var plain = Regex.Replace(text, "\\[[^\\[\\]]*\\]", "").Trim();
            if (plain.Length == 0) return;
            Log("her", plain, c.name);
            _inbox.Enqueue("{\"t\":\"_pub\"}");   // 下の値はメインのスレッドで当てる
            lock (_pubLock) { _pubMood = mood; _pubGesture = gesture; _pubCaption = plain; }
            try
            {
                var body = "{\"cid\":\"" + c.id + "\",\"text\":\"" + plain.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ") + "\"}";
                var r = await Http.PostAsync(pu + "/api/tts", new System.Net.Http.StringContent(body, Encoding.UTF8, "application/json"), ct);
                if (!r.IsSuccessStatusCode) { Debug.Log($"[RikoLink] 声が無い（{(int)r.StatusCode}。VOICEVOX が起動していないか、キャラに声が無い）"); return; }
                var pcm = Wav24k(await r.Content.ReadAsByteArrayAsync());
                if (pcm == null) return;
                PushPcm(pcm);
                // 鳴り終わるまで待つ（次の返事を重ねない）
                var sec = pcm.Length / 2f / InRate;
                await Task.Delay(TimeSpan.FromSeconds(sec + 0.3f), ct);
            }
            catch (Exception e) when (!(e is OperationCanceledException)) { Debug.Log($"[RikoLink] 声を作れない: {e.Message}"); }
        }

        bool _pubStt, _pubRouteAgent;
        readonly Dictionary<string, PubChar> _pubChars = new Dictionary<string, PubChar>();
        string _pubUrl;
        volatile string _pubActive;
        /// <summary>マイクで聞いてよいか。本体なら /ws/stt の口が開いていて自分が持ち主の時、公開版なら riko に聞き取りがある時。</summary>
        bool CanListen => PublicMode ? _pubStt && _pubActive != null : (_sttOpen && _myId != 0 && _owner == _myId);

        /// <summary>SRD のマイクの 1 発話 → riko の /api/stt で文字 → 今の相手に /api/chat で話しかける。返事は PublicLoop が拾って鳴らす。</summary>
        async Task PublicSttLoop(string pu, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                if (!_sttOut.TryDequeue(out var item)) { try { await Task.Delay(50, ct); } catch { return; } continue; }
                if (item is string ctl) { if (ctl.Contains("\"agent\"")) _pubRouteAgent = true; continue; }
                var pcm = (byte[])item;
                var toAgent = _pubRouteAgent; _pubRouteAgent = false;
                try
                {
                    var wav = new System.Net.Http.ByteArrayContent(Wav16k(pcm));
                    wav.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
                    var r = await Http.PostAsync(pu + "/api/stt", wav, ct);
                    var js = await r.Content.ReadAsStringAsync();
                    if (!r.IsSuccessStatusCode) { Debug.Log($"[RikoLink] 聞き取りに失敗（{(int)r.StatusCode}）: {js}"); _inbox.Enqueue("{\"_stt\":1,\"t\":\"stt\",\"text\":\"\",\"reason\":\"error\"}"); continue; }
                    var text = Str(js, "text").Trim();
                    _inbox.Enqueue("{\"_stt\":1,\"t\":\"stt\",\"text\":\"" + Esc(text) + "\",\"reason\":\"empty\"" + (toAgent ? ",\"route\":\"agent\"" : "") + "}");
                    if (toAgent) continue;   // 通知役への返事。キャラには話しかけない
                    var cid = _pubActive;
                    if (text.Length == 0 || cid == null) continue;
                    var body = new System.Net.Http.StringContent("{\"text\":\"" + Esc(text) + "\"}", Encoding.UTF8, "application/json");
                    var cr = await Http.PostAsync(pu + "/api/chat/" + Uri.EscapeDataString(cid), body, ct);   // 返事は流れてくる。最後まで読むと履歴に残る
                    await cr.Content.ReadAsStringAsync();
                }
                catch (Exception e) when (!(e is OperationCanceledException)) { Debug.Log($"[RikoLink] 聞き取り・話しかけ: {e.Message}"); }
            }
        }

        static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", "");

        /// <summary>16kHz mono s16le → WAV。</summary>
        static byte[] Wav16k(byte[] pcm)
        {
            var o = new byte[44 + pcm.Length];
            void S(int at, string v) => Encoding.ASCII.GetBytes(v).CopyTo(o, at);
            void I(int at, int v) => BitConverter.GetBytes(v).CopyTo(o, at);
            void H(int at, short v) => BitConverter.GetBytes(v).CopyTo(o, at);
            S(0, "RIFF"); I(4, 36 + pcm.Length); S(8, "WAVE"); S(12, "fmt "); I(16, 16); H(20, 1); H(22, 1);
            I(24, MicRate); I(28, MicRate * 2); H(32, 2); H(34, 16); S(36, "data"); I(40, pcm.Length);
            pcm.CopyTo(o, 44);
            return o;
        }

        readonly object _pubLock = new object();
        Dictionary<string, float> _pubMood; string _pubGesture, _pubCaption;

        void ApplyPublic()
        {
            Dictionary<string, float> mood; string g, cap;
            lock (_pubLock) { mood = _pubMood; g = _pubGesture; cap = _pubCaption; _pubMood = null; _pubGesture = null; _pubCaption = null; }
            if (cap != null)
            {
                Caption(cap, Mathf.Clamp(cap.Length * 0.18f, 3f, 12f));
                if (avatar != null && avatar.State == AvatarState.Sleep) avatar.SetState(AvatarState.Idle);
            }
            if (mood != null)
            {
                _mood = mood;
                if (rig != null) foreach (var k in new[] { "happy", "angry", "sad", "relaxed", "surprised" }) if (!_mood.ContainsKey(k)) rig.moodExpr.Remove(k);
                ApplyMood();
            }
            if (g != null) Gesture(g);
        }

        /// <summary>WAV（PCM 16bit）を 24kHz mono の s16le にする。</summary>
        static byte[] Wav24k(byte[] w)
        {
            if (w.Length < 44 || Encoding.ASCII.GetString(w, 0, 4) != "RIFF") return null;
            int ch = 1, rate = 24000, bits = 16, p = 12;
            byte[] data = null;
            while (p + 8 <= w.Length)
            {
                var id = Encoding.ASCII.GetString(w, p, 4);
                var n = BitConverter.ToInt32(w, p + 4);
                if (id == "fmt ") { ch = BitConverter.ToInt16(w, p + 10); rate = BitConverter.ToInt32(w, p + 12); bits = BitConverter.ToInt16(w, p + 22); }
                else if (id == "data") { n = Math.Min(n, w.Length - p - 8); data = new byte[n]; Array.Copy(w, p + 8, data, 0, n); break; }
                p += 8 + n + (n & 1);
            }
            if (data == null || bits != 16) return null;
            var frames = data.Length / 2 / ch;
            var mono = new float[frames];
            for (var i = 0; i < frames; i++)
            {
                float s = 0; for (var c = 0; c < ch; c++) s += BitConverter.ToInt16(data, (i * ch + c) * 2);
                mono[i] = s / ch;
            }
            var outN = (int)((long)frames * InRate / rate);
            var o = new byte[outN * 2];
            for (var i = 0; i < outN; i++)
            {
                var x = (double)i * rate / InRate; var a = (int)x; var f = (float)(x - a);
                var v = a + 1 < frames ? mono[a] * (1 - f) + mono[a + 1] * f : mono[Math.Min(a, frames - 1)];
                var sv = (short)Mathf.Clamp(v, -32768, 32767);
                o[i * 2] = (byte)(sv & 0xff); o[i * 2 + 1] = (byte)((sv >> 8) & 0xff);
            }
            return o;
        }
    }
}
