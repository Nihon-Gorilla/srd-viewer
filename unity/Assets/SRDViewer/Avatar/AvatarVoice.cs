using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace SRDViewer
{
    /// <summary>
    /// せりふを VOICEVOX（ローカルの音声合成、既定 http://localhost:50021）で読み上げる。
    /// VOICEVOX が動いていなければ何もしない（吹き出しだけになる）。話している間は AvatarController.Talk に声の大きさを渡し、体を揺らす。
    ///
    /// 読み上げるのは "speak": true の付いた指示だけ（フックの道具のせりふ = ファイル名などは読まない）。
    /// 声は K / Shift+K で VOICEVOX に入っている声（キャラクター・スタイル）を順に切り替える。選んだ声は次の起動でも同じ（PlayerPrefs "voice.speaker"）。
    /// 声を使う時は、配布物・動画などに「VOICEVOX:（キャラクター名）」のクレジットが要る（各キャラクターの利用規約）。
    /// </summary>
    [RequireComponent(typeof(AudioSource))]
    public class AvatarVoice : MonoBehaviour
    {
        public AvatarController avatar;
        public string engineUrl = "http://localhost:50021";
        [Tooltip("話者の番号（VOICEVOX の /speakers。3 = ずんだもん ノーマル、2 = 四国めたん ノーマル、8 = 春日部つむぎ）")]
        public int speaker = 3;
        [Range(0.5f, 2f)] public float speed = 1.15f;
        [Range(-0.15f, 0.15f)] public float pitch = 0f;
        [Range(0f, 2f)] public float volume = 1f;
        public bool mute = false;
        [Tooltip("1 回に読む最大の文字数（長い返事は切る）")]
        public int maxChars = 80;
        [Tooltip("次の声 / Shift で前の声")]
        public KeyCode nextKey = KeyCode.K;

        [Serializable] class Style { public string name; public int id; }
        [Serializable] class Speaker { public string name; public Style[] styles; }
        [Serializable] class SpeakerList { public Speaker[] a; }
        readonly List<(int id, string label)> _voices = new List<(int, string)>();
        bool _loadingVoices;

        AudioSource _audio;
        readonly float[] _probe = new float[256];
        Coroutine _job;
        bool _engineDown;
        float _retryAt;

        void Awake()
        {
            _audio = GetComponent<AudioSource>();
            _audio.playOnAwake = false;
            _audio.spatialBlend = 0f;
            if (avatar == null) avatar = GetComponent<AvatarController>();
            speaker = PlayerPrefs.GetInt("voice.speaker", speaker);
        }

        /// <summary>今の声の名前（「ずんだもん（ノーマル）」など。一覧をまだ取れていなければ番号）。</summary>
        public string VoiceName
        {
            get
            {
                foreach (var v in _voices) if (v.id == speaker) return v.label;
                return $"話者 {speaker}";
            }
        }

        /// <summary>VOICEVOX の声の一覧を取り直す（VoiceName を名前にするため。収録の前など）。</summary>
        public void RefreshVoices()
        {
            if (!_loadingVoices && _voices.Count == 0) StartCoroutine(LoadVoices(0));
        }

        /// <summary>声を変えて覚える。sample が true なら新しい声で名乗る。</summary>
        public void SetSpeaker(int id, bool sample = true)
        {
            speaker = id;
            PlayerPrefs.SetInt("voice.speaker", id);
            PlayerPrefs.Save();
            if (!sample) return;
            var name = VoiceName;
            var bubble = GetComponentInChildren<AvatarBubble>();
            if (bubble == null) bubble = FindFirstObjectByType<AvatarBubble>();
            if (bubble != null) bubble.Show($"声: {name}");
            Speak($"{name}の声だよ");
        }

        void StepVoice(int dir)
        {
            if (_voices.Count == 0)
            {
                if (!_loadingVoices) StartCoroutine(LoadVoices(dir));
                return;
            }
            var i = _voices.FindIndex(v => v.id == speaker);
            i = i < 0 ? 0 : (i + dir + _voices.Count) % _voices.Count;
            SetSpeaker(_voices[i].id);
        }

        // VOICEVOX の /speakers（声の一覧）を取る。終わったら dir だけ進める（0 なら進めない）
        IEnumerator LoadVoices(int dir)
        {
            _loadingVoices = true;
            using (var r = UnityWebRequest.Get($"{engineUrl}/speakers"))
            {
                r.timeout = 5;
                yield return r.SendWebRequest();
                _loadingVoices = false;
                if (r.result != UnityWebRequest.Result.Success)
                {
                    Debug.Log($"[SRDViewer] VOICEVOX の声の一覧を取れません（{engineUrl}）: {r.error}");
                    yield break;
                }
                // JsonUtility は一番外の配列を読めないので包む
                var list = JsonUtility.FromJson<SpeakerList>("{\"a\":" + r.downloadHandler.text + "}");
                _voices.Clear();
                if (list != null && list.a != null)
                    foreach (var sp in list.a)
                        if (sp.styles != null)
                            foreach (var st in sp.styles) _voices.Add((st.id, $"{sp.name}（{st.name}）"));
            }
            if (dir != 0 && _voices.Count > 0) StepVoice(dir);
        }

        /// <summary>声を作っている・話している間 true。</summary>
        public bool Busy => _job != null || (_audio != null && _audio.isPlaying) || _offClip != null;
        /// <summary>声を作っている途中（まだ鳴り始めていない）なら true。</summary>
        public bool Pending => _job != null;

        /// <summary>
        /// 収録用（ShotDirector）: true の間は音を鳴らさず、ゲーム内の時間に合わせて声の大きさだけを口・体に渡す。
        /// 収録はコマ送り（Time.captureFramerate）なので、実際の音と絵がずれないようにするため。音は ClipStarted で受け取って別に保存する。
        /// </summary>
        public bool Offline { get; set; }
        /// <summary>声が鳴り始めた時（せりふ・AudioClip・WAV のバイト列）。</summary>
        public event Action<string, AudioClip, byte[]> ClipStarted;

        AudioClip _offClip;
        float[] _offData;
        float _offStart;

        public void Speak(string text)
        {
            if (mute || string.IsNullOrWhiteSpace(text)) return;
            if (_engineDown && Time.time < _retryAt) return;
            text = text.Trim();
            if (text.Length > maxChars) text = text.Substring(0, maxChars);
            if (_job != null) StopCoroutine(_job);
            _audio.Stop();
            _offClip = null;
            _job = StartCoroutine(Synthesize(text));
        }

        public void Stop()
        {
            if (_job != null) StopCoroutine(_job);
            _job = null;
            _audio.Stop();
            _offClip = null;
        }

        IEnumerator Synthesize(string text)
        {
            var q = $"{engineUrl}/audio_query?speaker={speaker}&text={UnityWebRequest.EscapeURL(text)}";
            string query;
            using (var r = new UnityWebRequest(q, "POST"))
            {
                r.downloadHandler = new DownloadHandlerBuffer();
                r.timeout = 5;
                yield return r.SendWebRequest();
                if (r.result != UnityWebRequest.Result.Success)
                {
                    EngineDown(r.error);
                    yield break;
                }
                query = r.downloadHandler.text;
            }
            query = SetNumber(query, "speedScale", speed);
            query = SetNumber(query, "pitchScale", pitch);
            query = SetNumber(query, "volumeScale", volume);

            using (var r = new UnityWebRequest($"{engineUrl}/synthesis?speaker={speaker}", "POST"))
            {
                r.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(query)) { contentType = "application/json" };
                r.downloadHandler = new DownloadHandlerBuffer();
                r.timeout = 20;
                yield return r.SendWebRequest();
                if (r.result != UnityWebRequest.Result.Success)
                {
                    EngineDown(r.error);
                    yield break;
                }
                var clip = WavToClip(r.downloadHandler.data, "say");
                if (clip == null) yield break;
                _engineDown = false;
                if (Offline)
                {
                    _offData = new float[clip.samples * clip.channels];
                    clip.GetData(_offData, 0);
                    _offClip = clip;
                    _offStart = Time.time;
                }
                else
                {
                    _audio.clip = clip;
                    _audio.Play();
                }
                ClipStarted?.Invoke(text, clip, r.downloadHandler.data);
            }
            _job = null;
        }

        void EngineDown(string error)
        {
            if (!_engineDown) Debug.Log($"[SRDViewer] VOICEVOX に届きません（{engineUrl}）: {error}。30 秒は読み上げを飛ばします");
            _engineDown = true;
            _retryAt = Time.time + 30f;
            _job = null;
        }

        void Update()
        {
            if (!ViewerInput.Blocked && Input.GetKeyDown(nextKey))
                StepVoice(Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift) ? -1 : 1);
            if (avatar == null) return;
            var level = 0f;
            if (_offClip != null)
            {
                // 収録中: 鳴らさずに、ゲーム内の時間の位置の波形から大きさを測る
                var ch = _offClip.channels;
                var at = (int)((Time.time - _offStart) * _offClip.frequency) * ch;
                if (at >= _offData.Length) _offClip = null;
                else
                {
                    var n = Mathf.Min(_probe.Length * ch, _offData.Length - at);
                    var sum = 0f;
                    for (var i = 0; i < n; i++) sum += _offData[at + i] * _offData[at + i];
                    level = Mathf.Clamp01(Mathf.Sqrt(sum / Mathf.Max(n, 1)) * 6f);
                }
            }
            else if (_audio.isPlaying)
            {
                _audio.GetOutputData(_probe, 0);
                var sum = 0f;
                foreach (var v in _probe) sum += v * v;
                level = Mathf.Clamp01(Mathf.Sqrt(sum / _probe.Length) * 6f);
            }
            avatar.Talk = level;
        }

        // audio_query の JSON の数値を書き換える（JsonUtility では入れ子の全体を扱えないので文字列で）
        static string SetNumber(string json, string key, float value)
        {
            var k = "\"" + key + "\":";
            var i = json.IndexOf(k, StringComparison.Ordinal);
            if (i < 0) return json;
            var s = i + k.Length;
            var e = s;
            while (e < json.Length && (char.IsWhiteSpace(json[e]) || char.IsDigit(json[e]) || json[e] == '.' || json[e] == '-' || json[e] == 'e' || json[e] == 'E' || json[e] == '+'))
                e++;
            return json.Substring(0, s) + value.ToString(System.Globalization.CultureInfo.InvariantCulture) + json.Substring(e);
        }

        /// <summary>16 bit PCM の WAV → AudioClip。</summary>
        public static AudioClip WavToClip(byte[] wav, string name)
        {
            if (wav == null || wav.Length < 44 || Encoding.ASCII.GetString(wav, 0, 4) != "RIFF") return null;
            int channels = 1, rate = 24000, bits = 16, pos = 12;
            while (pos + 8 <= wav.Length)
            {
                var id = Encoding.ASCII.GetString(wav, pos, 4);
                var size = BitConverter.ToInt32(wav, pos + 4);
                if (id == "fmt ")
                {
                    channels = BitConverter.ToInt16(wav, pos + 10);
                    rate = BitConverter.ToInt32(wav, pos + 12);
                    bits = BitConverter.ToInt16(wav, pos + 22);
                }
                else if (id == "data")
                {
                    if (bits != 16) return null;
                    var n = Math.Min(size, wav.Length - pos - 8) / 2;
                    var data = new float[n];
                    for (var i = 0; i < n; i++) data[i] = BitConverter.ToInt16(wav, pos + 8 + i * 2) / 32768f;
                    var clip = AudioClip.Create(name, n / channels, channels, rate, false);
                    clip.SetData(data, 0);
                    return clip;
                }
                pos += 8 + size + (size & 1);
            }
            return null;
        }

        /// <summary>AudioClip（の一部）→ 16 bit PCM の WAV（マイクの録音を送る用）。</summary>
        public static byte[] ClipToWav(AudioClip clip, int samples)
        {
            var ch = clip.channels;
            var data = new float[samples * ch];
            clip.GetData(data, 0);
            var bytes = new List<byte>(44 + data.Length * 2);
            void Str(string s) => bytes.AddRange(Encoding.ASCII.GetBytes(s));
            void I32(int v) => bytes.AddRange(BitConverter.GetBytes(v));
            void I16(short v) => bytes.AddRange(BitConverter.GetBytes(v));
            Str("RIFF"); I32(36 + data.Length * 2); Str("WAVE");
            Str("fmt "); I32(16); I16(1); I16((short)ch); I32(clip.frequency); I32(clip.frequency * ch * 2); I16((short)(ch * 2)); I16(16);
            Str("data"); I32(data.Length * 2);
            foreach (var f in data) I16((short)Mathf.Clamp(f * 32767f, -32768f, 32767f));
            return bytes.ToArray();
        }
    }
}
