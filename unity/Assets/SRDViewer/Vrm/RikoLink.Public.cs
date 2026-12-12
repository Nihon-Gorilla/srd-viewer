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
    /// 話しかけるのは riko のブラウザの画面から（ブラウザ側の声は切っておく。二重に鳴るので）。マイクはこの口では使わない。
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
            PublicMode = true; _micOn = false;
            Debug.Log($"[RikoLink] 公開版の riko につながった（{pu}）。話しかけるのは riko のブラウザの画面から");
            var chars = new Dictionary<string, PubChar>();
            string active = null;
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
                    if (active == null && chars.Count > 0)
                    {
                        active = want != null && chars.ContainsKey(want) ? want : First(chars.Keys);
                        Show(pu, chars[active]);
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
                        if (active != c.id) { active = c.id; Show(pu, c); }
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
