using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace SRDViewer
{
    /// <summary>
    /// 台本（JSON）どおりにアバターを動かし、コマ送りで連番画像に書き出す（X に載せる動画の素材づくり用）。
    ///
    /// 台本は StreamingAssets/Shots/&lt;名前&gt;.json。F9 で scriptName を収録、収録中の F9 で途中終了。
    /// 起動引数 -shot &lt;名前&gt; で起動後に自動で収録し、-shot-quit を付けると終わったら閉じる。
    ///
    /// 書き出し先は Recordings/&lt;名前&gt;_&lt;日時&gt;/（エディタはプロジェクトの隣、ビルドは exe の隣）:
    ///   frames/00000.jpg …   コマ（縦 1080×1920 など、台本の width・height）
    ///   voice/00.wav …       せりふの声（VOICEVOX）
    ///   timeline.json        fps・コマ数・せりふと字幕の時刻（tools/shots/edit.py が読む）
    ///
    /// 収録中は Time.captureFramerate で時間をコマ送りにし、声は鳴らさず（AvatarVoice.Offline）口の動きだけ時間に合わせる。
    /// 声ができるのを待つ間は時間を止め、その間のコマは書かない（出来上がりの動画に待ちは入らない）。
    /// カメラはプレビュー用の Main Camera を箱のまわりで回す（SRD の Prefab の下ではプラグインが視点を決めるので、実機の見え方は実機で撮る）。
    /// </summary>
    public class ShotDirector : MonoBehaviour
    {
        public AvatarController avatar;
        public AvatarVoice voice;
        public ModelLibrary library;
        public DisplayVolume volume;
        [Tooltip("F9 で収録する台本（StreamingAssets/Shots/<名前>.json の名前）")]
        public string scriptName = "ep0_call";
        public KeyCode key = KeyCode.F9;
        [Tooltip("台本を切り替える（Shots フォルダの次の台本。吹き出しに名前が出る）")]
        public KeyCode nextKey = KeyCode.F8;
        [Range(50, 100)] public int jpgQuality = 95;
        [Tooltip("声ができるのを待つ上限 [実時間の秒]。過ぎたら声なしで進める")]
        public float voiceTimeout = 20f;

        // ---- 台本 ----
        [Serializable]
        public class Shot
        {
            public string name = "";
            public int fps = 30;
            public int width = 1080;
            public int height = 1920;
            [Tooltip("長さ [秒]（0 = 最後の出来事 + 2 秒）")]
            public float length = 0f;
            [Tooltip("表示するモデル（ファイル名か名前。空なら今のまま）")]
            public string model = "";
            [Tooltip("箱の中の吹き出しも映す（字幕は edit.py で付けるので既定は消す）")]
            public bool bubble = false;
            [Tooltip("VOICEVOX の話者（-1 = 今の声のまま）")]
            public int speaker = -1;
            [Tooltip("背景色 [r,g,b]（0〜1。空なら今のカメラのまま）")]
            public float[] background;
            public Cue[] events = new Cue[0];
        }

        [Serializable]
        public class Cue
        {
            [Tooltip("始まる時刻 [秒]")]
            public float t;
            public string state;
            public string say;
            [Tooltip("say を声に出す（字幕にもなる）")]
            public bool speak;
            public float duration;
            [Tooltip("画面上のテロップ（声なし）")]
            public string caption;
            [Tooltip("テロップを出す長さ [秒]")]
            public float captionFor = 3f;
            [Tooltip("カメラ [yaw, pitch, 秒, 寄り]（度。0,0 が正面。寄りは 1 = そのまま、0.8 = 2 割寄る）")]
            public float[] cam;
            [Tooltip("ほかの部品へ送る合図（BroadcastMessage の名前。\"名前:引数\" で文字列を 1 つ渡せる）")]
            public string send;
            [Tooltip("モデルを変える（ファイル名か名前）")]
            public string model;
            [Tooltip("箱の中に 1 枚の絵を立てる（Shots フォルダの画像。箱の高さいっぱい、下を床に揃える）")]
            public string image;
            [Tooltip("絵を消す長さ [秒]（0 より大きい時だけ。少し膨らみながら薄くなる）")]
            public float imageOut;
            [Tooltip("絵の大きさの倍率（0 = 1）。立体の顔と大きさを揃える")]
            public float imageScale;
            [Tooltip("絵を上下にずらす（絵の高さに対する割合、+ で上）。立体の顔と位置を揃える")]
            public float imageShift;
            [Tooltip("キャラを回す [度, 秒]（360 で一回転。回っている間はこちらを向く動きを止める）")]
            public float[] spin;
            [Tooltip("手持ちのようにカメラを揺らす [yaw の幅, pitch の幅, 速さ, 移る秒]（度。[0,0] で止める。速さ 1 でゆっくり、移る秒の間に今の揺れから変わる）")]
            public float[] sway;
        }

        // ---- 収録の状態 ----
        public bool Recording { get; private set; }
        Shot _shot;
        string _dir;
        float _t0, _lastCapture = -1;
        int _next, _frame, _voiceCount, _sfxCount;
        bool _waitVoice, _loadingModel;
        float _waitUntil;
        RenderTexture _rt;
        Camera _cam;
        RenderTexture _camTarget;
        Vector3 _camPos;
        Quaternion _camRot;
        Color _camBg;
        CameraClearFlags _camClear;
        bool _bubbleWas;
        Vector3 _pivot, _offset;
        float[] _camFrom = { 0, 0, 1, 0 }, _camTo = { 0, 0, 1, 0 };  // yaw・pitch・寄り・注視点の高さ
        float _camStart, _camDur;
        Vector3 _swayFrom, _swayTo;  // yaw の幅・pitch の幅・速さ
        float _swayStart, _swayDur;
        readonly List<Task> _writes = new List<Task>();
        readonly StringBuilder _items = new StringBuilder();
        string _pendingText;
        float _pendingAt;
        int _inflight;
        bool _quitAfter, _finishing;
        SpriteRenderer _card;
        float _cardT0 = -1, _cardDur;
        TurntableController _turn;
        float _spinFrom, _spinTo, _spinT0 = -1, _spinDur;
        bool _lookWas;

        void OnEnable()
        {
            if (avatar == null) avatar = GetComponent<AvatarController>();
            if (voice == null) voice = GetComponent<AvatarVoice>();
            if (library == null) library = GetComponent<ModelLibrary>();
            if (volume == null) volume = GetComponent<DisplayVolume>();
            if (voice != null) voice.ClipStarted += OnClip;
            s_active = this;
        }

        void OnDisable()
        {
            if (voice != null) voice.ClipStarted -= OnClip;
            if (s_active == this) s_active = null;
            if (Recording || _finishing) { Recording = false; WriteOut(); }
        }

        IEnumerator Start()
        {
            var args = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(args, "-shot");
            if (i < 0 || i + 1 >= args.Length) yield break;
            _quitAfter = Array.IndexOf(args, "-shot-quit") >= 0;
            // 最初のモデルの読み込みを待つ
            var until = Time.realtimeSinceStartup + 60f;
            while (library != null && !library.Ready && Time.realtimeSinceStartup < until) yield return null;
            yield return new WaitForSecondsRealtime(1f);
            Begin(args[i + 1]);
        }

        public static string ShotsDir => Path.Combine(Application.streamingAssetsPath, "Shots");

        /// <summary>台本を読んで収録を始める。</summary>
        public bool Begin(string name)
        {
            if (Recording || _finishing) return false;
            var path = Path.Combine(ShotsDir, name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? name : name + ".json");
            if (!File.Exists(path))
            {
                Debug.LogWarning($"[SRDViewer] 台本がありません: {path}");
                return false;
            }
            try { _shot = JsonUtility.FromJson<Shot>(File.ReadAllText(path, Encoding.UTF8)); }
            catch (Exception e)
            {
                Debug.LogWarning($"[SRDViewer] 台本が読めません: {path}: {e.Message}");
                return false;
            }
            if (string.IsNullOrEmpty(_shot.name)) _shot.name = Path.GetFileNameWithoutExtension(path);
            _shot.events = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.OrderBy(_shot.events ?? new Cue[0], e => e.t));  // 同じ時刻は書いた順
            if (_shot.length <= 0)
                _shot.length = (_shot.events.Length > 0 ? _shot.events[_shot.events.Length - 1].t : 0f) + 2f;

            _cam = Camera.main != null ? Camera.main : FindFirstObjectByType<Camera>();
            if (_cam == null) { Debug.LogWarning("[SRDViewer] カメラがありません"); return false; }

            var root = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Recordings"));
            _dir = Path.Combine(root, $"{_shot.name}_{DateTime.Now:yyyyMMdd_HHmmss}");
            Directory.CreateDirectory(Path.Combine(_dir, "frames"));
            Directory.CreateDirectory(Path.Combine(_dir, "voice"));

            // カメラを収録用の絵に向ける
            _camTarget = _cam.targetTexture;
            _camPos = _cam.transform.position;
            _camRot = _cam.transform.rotation;
            _camBg = _cam.backgroundColor;
            _camClear = _cam.clearFlags;
            _rt = new RenderTexture(_shot.width, _shot.height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                { name = "ShotDirector", antiAliasing = 1 };
            _rt.Create();
            _cam.targetTexture = _rt;
            if (_shot.background != null && _shot.background.Length >= 3)
            {
                _cam.clearFlags = CameraClearFlags.SolidColor;
                _cam.backgroundColor = new Color(_shot.background[0], _shot.background[1], _shot.background[2]);
            }
            _pivot = volume != null ? volume.transform.position : Vector3.zero;
            // カメラは正面（水平）から。台本の pitch はそこからの見下ろす角度（プレビューの見下ろしは使わない）
            var front = volume != null ? volume.transform.rotation * Vector3.back : Vector3.back;
            _offset = front * (_cam.transform.position - _pivot).magnitude;
            _camFrom = new float[] { 0, 0, 1, 0 };
            _camTo = new float[] { 0, 0, 1, 0 };
            _camDur = 0;
            _swayFrom = _swayTo = Vector3.zero;
            _swayDur = 0;

            if (avatar != null && avatar.bubble != null)
            {
                _bubbleWas = avatar.bubble.enabled;
                if (!_shot.bubble) { avatar.bubble.Hide(); avatar.bubble.enabled = false; }
            }
            if (voice != null)
            {
                voice.Stop();
                voice.Offline = true;
                voice.RefreshVoices();  // クレジット（VOICEVOX:名前）用に声の名前を取っておく
                if (_shot.speaker >= 0) voice.speaker = _shot.speaker;  // 覚えている声は変えない
            }

            _items.Clear();
            _next = _frame = _voiceCount = _sfxCount = 0;
            _waitVoice = false;
            _pendingText = null;
            _lastCapture = -1;
            Time.captureFramerate = Mathf.Max(1, _shot.fps);
            Time.timeScale = 1f;
            _t0 = Time.time;
            Recording = true;
            StartCoroutine(Capture());
            if (!string.IsNullOrEmpty(_shot.model)) StartCoroutine(LoadModel(_shot.model));
            Debug.Log($"[SRDViewer] 収録を始めます: {_shot.name}（{_shot.length:0.#} 秒、{_shot.width}×{_shot.height}、{_shot.fps} fps）→ {_dir}");
            return true;
        }

        IEnumerator LoadModel(string name)
        {
            if (library == null) yield break;
            _loadingModel = true;
            Time.timeScale = 0f;  // 読み込みの間は時間を止める（コマも書かない）
            var task = library.Show(name);
            while (!task.IsCompleted) yield return null;
            _loadingModel = false;
            if (!_waitVoice) Time.timeScale = 1f;
        }

        float Now => Time.time - _t0;

        void Update()
        {
            if (Input.GetKeyDown(key) && !ViewerInput.Blocked)
            {
                if (Recording) Finish();
                else Begin(scriptName);
            }
            if (!Recording && Input.GetKeyDown(nextKey) && !ViewerInput.Blocked) NextScript();
            if (!Recording) return;

            if (_waitVoice)
            {
                if (voice == null || !voice.Pending || Time.realtimeSinceStartup > _waitUntil)
                {
                    if (voice != null && voice.Pending) { Debug.LogWarning("[SRDViewer] 声が間に合わないので声なしで進めます"); voice.Stop(); }
                    _waitVoice = false;
                    TextOnly();
                    if (!_loadingModel) Time.timeScale = 1f;
                }
                else return;
            }
            if (_loadingModel) return;

            while (_next < _shot.events.Length && _shot.events[_next].t <= Now)
            {
                Run(_shot.events[_next++]);
                if (_waitVoice || _loadingModel) break;
            }
            MoveCamera();
            Animate();
            if (Now >= _shot.length) Finish();
        }

        /// <summary>Shots フォルダの次の台本を選ぶ（F8）。</summary>
        public void NextScript()
        {
            if (!Directory.Exists(ShotsDir)) return;
            var names = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.OrderBy(
                System.Linq.Enumerable.Select(Directory.GetFiles(ShotsDir, "*.json"), f => Path.GetFileNameWithoutExtension(f)), n => n));
            if (names.Length == 0) return;
            var i = Array.IndexOf(names, scriptName);
            scriptName = names[(i + 1) % names.Length];
            Debug.Log($"[SRDViewer] 台本: {scriptName}（F9 で収録）");
            if (avatar != null) avatar.Say($"台本: {scriptName}（F9 で収録）");
        }

        void Run(Cue e)
        {
            if (!string.IsNullOrEmpty(e.model)) StartCoroutine(LoadModel(e.model));
            if (avatar != null && (!string.IsNullOrEmpty(e.state) || !string.IsNullOrEmpty(e.say)))
            {
                var say = string.IsNullOrEmpty(e.say) ? null : e.say;
                if (!avatar.Apply(e.state, say, e.duration)) Debug.LogWarning($"[SRDViewer] 知らない状態: {e.state}");
            }
            if (e.speak && !string.IsNullOrEmpty(e.say) && voice != null && !voice.mute)
            {
                _pendingText = e.say;
                _pendingAt = Now;
                voice.Speak(e.say);
                if (!voice.Pending) TextOnly();  // VOICEVOX が止まっている
                else
                {
                    // 声ができるまで時間を止める
                    _waitVoice = true;
                    _waitUntil = Time.realtimeSinceStartup + voiceTimeout;
                    Time.timeScale = 0f;
                }
            }
            else if (e.speak && !string.IsNullOrEmpty(e.say))
            {
                _pendingText = e.say;
                _pendingAt = Now;
                TextOnly();
            }
            if (!string.IsNullOrEmpty(e.caption)) AddItem("caption", Now, Now + Mathf.Max(0.5f, e.captionFor), e.caption, null);
            if (e.cam != null && e.cam.Length >= 2)
            {
                _camFrom = CurrentCam();
                _camTo = new[] { e.cam[0], e.cam[1], e.cam.Length >= 4 && e.cam[3] > 0 ? e.cam[3] : _camFrom[2], e.cam.Length >= 5 ? e.cam[4] : _camFrom[3] };
                _camDur = e.cam.Length >= 3 ? Mathf.Max(0f, e.cam[2]) : 0f;
                _camStart = Now;
            }
            if (e.sway != null && e.sway.Length >= 2)
            {
                _swayFrom = CurrentSway();
                _swayTo = new Vector3(e.sway[0], e.sway[1], e.sway.Length >= 3 && e.sway[2] > 0 ? e.sway[2] : 1f);
                _swayDur = e.sway.Length >= 4 ? Mathf.Max(0f, e.sway[3]) : 1f;
                _swayStart = Now;
            }
            if (!string.IsNullOrEmpty(e.image)) ShowCard(e.image, e.imageScale > 0 ? e.imageScale : 1f, e.imageShift);
            if (e.imageOut > 0 && _card != null) { _cardT0 = Now; _cardDur = e.imageOut; }
            if (e.spin != null && e.spin.Length >= 1) StartSpin(e.spin[0], e.spin.Length >= 2 ? e.spin[1] : 2f);
            if (!string.IsNullOrEmpty(e.send))
            {
                var c = e.send.IndexOf(':');
                if (c < 0) BroadcastMessage(e.send, SendMessageOptions.DontRequireReceiver);
                else BroadcastMessage(e.send.Substring(0, c), e.send.Substring(c + 1), SendMessageOptions.DontRequireReceiver);
            }
        }

        // ---- 1 枚の絵（カード） ----

        float _cardScale = 1f;

        void ShowCard(string file, float scale, float shift)
        {
            var path = Path.Combine(ShotsDir, file);
            if (!File.Exists(path)) { Debug.LogWarning($"[SRDViewer] 絵がありません: {path}"); return; }
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!tex.LoadImage(File.ReadAllBytes(path))) { Debug.LogWarning($"[SRDViewer] 絵が読めません: {path}"); return; }
            tex.wrapMode = TextureWrapMode.Clamp;
            HideCard();
            var go = new GameObject("ShotCard");
            go.transform.SetParent(volume != null ? volume.transform : transform, false);
            var size = volume != null ? volume.size : new Vector3(0.075f, 0.15f, 0.075f);
            var h = size.y * (volume != null ? volume.margin : 0.9f);
            var ppu = tex.height / h;
            if (tex.width / ppu > size.x * 1.4f) ppu = tex.width / (size.x * 1.4f);  // 横長の絵は幅で収める
            _card = go.AddComponent<SpriteRenderer>();
            _card.sprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0f), ppu);
            go.transform.localPosition = new Vector3(0, -size.y / 2 + shift * h, 0);
            go.transform.localScale = Vector3.one * scale;
            _cardScale = scale;
            _cardT0 = -1;
        }

        void HideCard()
        {
            if (_card == null) return;
            if (_card.sprite != null) { Destroy(_card.sprite.texture); Destroy(_card.sprite); }
            Destroy(_card.gameObject);
            _card = null;
            _cardT0 = -1;
        }

        void StartSpin(float degrees, float seconds)
        {
            if (_turn == null)
            {
                _turn = avatar != null ? avatar.turntable : null;
                if (_turn == null && library != null && library.modelRoot != null) _turn = library.modelRoot.GetComponent<TurntableController>();
            }
            if (_turn == null) { Debug.LogWarning("[SRDViewer] 回転台（TurntableController）がありません"); return; }
            if (_spinT0 < 0 && avatar != null) { _lookWas = avatar.lookAtViewer; avatar.lookAtViewer = false; }
            _turn.autoRotate = false;
            _spinFrom = _turn.Yaw;
            _spinTo = _spinFrom + degrees;
            _spinT0 = Now;
            _spinDur = Mathf.Max(0.01f, seconds);
        }

        void Animate()
        {
            if (_card != null && _cardT0 >= 0)
            {
                var k = Mathf.Clamp01((Now - _cardT0) / _cardDur);
                _card.color = new Color(1, 1, 1, 1 - k * k);
                _card.transform.localScale = Vector3.one * (_cardScale * (1f + 0.06f * k));
                if (k >= 1f) HideCard();
            }
            if (_spinT0 >= 0 && _turn != null)
            {
                var k = Mathf.Clamp01((Now - _spinT0) / _spinDur);
                _turn.Yaw = Mathf.Lerp(_spinFrom, _spinTo, k * k * (3 - 2 * k));
                if (k >= 1f)
                {
                    _spinT0 = -1;
                    _turn.Yaw = Mathf.Repeat(_spinTo, 360f);
                    if (avatar != null) avatar.lookAtViewer = _lookWas;
                }
            }
        }

        Vector3 CurrentSway()
        {
            var k = _swayDur <= 0 ? 1f : Mathf.Clamp01((Now - _swayStart) / _swayDur);
            return Vector3.Lerp(_swayFrom, _swayTo, k * k * (3 - 2 * k));
        }

        float[] CurrentCam()
        {
            var k = _camDur <= 0 ? 1f : Mathf.Clamp01((Now - _camStart) / _camDur);
            k = k * k * (3 - 2 * k);
            return new[]
            {
                Mathf.Lerp(_camFrom[0], _camTo[0], k),
                Mathf.Lerp(_camFrom[1], _camTo[1], k),
                Mathf.Lerp(_camFrom[2], _camTo[2], k),
                Mathf.Lerp(_camFrom[3], _camTo[3], k),
            };
        }

        void MoveCamera()
        {
            if (_cam == null) return;
            var c = CurrentCam();
            // 手持ちのような揺れ（ゆっくり変わるノイズ。幅は台本の sway）
            var sw = CurrentSway();
            if (sw.x != 0 || sw.y != 0)
            {
                var u = Now * 0.23f * sw.z;
                c[0] += sw.x * (Mathf.PerlinNoise(u, 1.7f) * 2 - 1 + 0.35f * Mathf.Sin(u * 2.9f));
                c[1] += sw.y * (Mathf.PerlinNoise(4.2f, u) * 2 - 1 + 0.35f * Mathf.Sin(u * 2.3f + 1f));
            }
            // 見ている人が頭を動かしたように、箱の中心のまわりを回る（SRD の運動視差のつもり）
            // 5 番目は注視点の高さ（箱の中心から、カメラまでの距離に対する割合。+ で上。顔に寄る時など）
            var up = volume != null ? volume.transform.up : Vector3.up;
            var at = _pivot + up * (c[3] * _offset.magnitude);
            _cam.transform.position = at + Quaternion.Euler(c[1], c[0], 0f) * _offset * c[2];
            _cam.transform.LookAt(at);
        }

        void OnClip(string text, AudioClip clip, byte[] wav)
        {
            if (!Recording) return;
            var file = $"voice/{_voiceCount++:00}.wav";
            var path = Path.Combine(_dir, file);
            var bytes = wav;
            _writes.Add(Task.Run(() => File.WriteAllBytes(path, bytes)));
            var at = Now;
            AddItem("say", at, at + clip.length, text, file);
            if (text == _pendingText) _pendingText = null;
        }

        // 声が無かったせりふも字幕だけは出す（長さは文字数から）
        void TextOnly()
        {
            if (_pendingText == null) return;
            AddItem("say", _pendingAt, _pendingAt + 0.6f + _pendingText.Length * 0.13f, _pendingText, null);
            _pendingText = null;
        }

        static ShotDirector s_active;

        /// <summary>効果音を収録に残す（DimensionWindow の "sfx"）。wav を写して timeline に kind "sfx" で書く。収録中でなければ何もしない。</summary>
        public static void LogSfx(string name, string wavPath, float vol, float length)
        {
            var d = s_active;
            if (d == null || !d.Recording) return;
            var file = $"sfx/{d._sfxCount++:00}_{name}.wav";
            var path = Path.Combine(d._dir, file);
            d._writes.Add(Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.Copy(wavPath, path, true);
            }));
            var at = d.Now;
            d.AddItem("sfx", at, at + length, "", file, vol);
        }

        void AddItem(string kind, float t, float end, string text, string wav, float vol = 1f)
        {
            if (_items.Length > 0) _items.Append(",\n");
            _items.Append("    {\"kind\":\"").Append(kind).Append("\",\"t\":").Append(F(t)).Append(",\"end\":").Append(F(end))
                  .Append(",\"text\":\"").Append(Escape(text)).Append('"');
            if (wav != null) _items.Append(",\"wav\":\"").Append(wav).Append('"');
            if (!Mathf.Approximately(vol, 1f)) _items.Append(",\"vol\":").Append(F(vol));
            _items.Append('}');
        }

        IEnumerator Capture()
        {
            var eof = new WaitForEndOfFrame();
            while (Recording)
            {
                yield return eof;
                if (!Recording || _waitVoice || _loadingModel || Time.timeScale <= 0f) continue;
                if (Time.time <= _lastCapture) continue;  // 止めていた時間の続き（同じ時刻のコマ）は書かない
                _lastCapture = Time.time;
                var index = _frame++;
                var w = _rt.width;
                var h = _rt.height;
                var path = Path.Combine(_dir, "frames", $"{index:00000}.jpg");
                var q = jpgQuality;
                _inflight++;
                AsyncGPUReadback.Request(_rt, 0, TextureFormat.RGBA32, req =>
                {
                    _inflight--;
                    if (req.hasError) { Debug.LogWarning($"[SRDViewer] コマ {index} を読めません"); return; }
                    var data = req.GetData<byte>().ToArray();
                    _writes.Add(Task.Run(() =>
                    {
                        var jpg = ImageConversion.EncodeArrayToJPG(data, GraphicsFormat.R8G8B8A8_SRGB, (uint)w, (uint)h, 0, q);
                        File.WriteAllBytes(path, jpg);
                    }));
                });
                // 書き込みが溜まりすぎないように待つ
                if (_writes.Count > 64)
                {
                    _writes.RemoveAll(t => t.IsCompleted);
                    while (_writes.Count > 32) { Task.WaitAny(_writes.ToArray()); _writes.RemoveAll(t => t.IsCompleted); }
                }
            }
        }

        /// <summary>収録を終える（読み出し中のコマを待ってから timeline.json を書く）。</summary>
        public void Finish()
        {
            if (!Recording) return;
            Recording = false;
            _finishing = true;
            StartCoroutine(FinishWhenDone());
        }

        IEnumerator FinishWhenDone()
        {
            var until = Time.realtimeSinceStartup + 10f;
            while (_inflight > 0 && Time.realtimeSinceStartup < until) yield return null;
            WriteOut();
        }

        void WriteOut()
        {
            if (!_finishing && _shot == null) return;
            _finishing = false;
            AsyncGPUReadback.WaitAllRequests();
            TextOnly();
            try { Task.WaitAll(_writes.ToArray()); }
            catch (Exception e) { Debug.LogWarning($"[SRDViewer] 書き込みに失敗: {e.Message}"); }
            _writes.Clear();

            var json = new StringBuilder();
            json.Append("{\n  \"name\":\"").Append(Escape(_shot.name)).Append("\",\n")
                .Append("  \"fps\":").Append(_shot.fps).Append(",\n")
                .Append("  \"width\":").Append(_shot.width).Append(",\n")
                .Append("  \"height\":").Append(_shot.height).Append(",\n")
                .Append("  \"frames\":").Append(_frame).Append(",\n")
                .Append("  \"voice\":\"").Append(voice != null ? Escape(voice.VoiceName) : "").Append("\",\n")
                .Append("  \"items\":[\n").Append(_items).Append("\n  ]\n}\n");
            File.WriteAllText(Path.Combine(_dir, "timeline.json"), json.ToString(), new UTF8Encoding(false));

            Time.captureFramerate = 0;
            Time.timeScale = 1f;
            if (_cam != null)
            {
                _cam.targetTexture = _camTarget;
                _cam.transform.SetPositionAndRotation(_camPos, _camRot);
                _cam.backgroundColor = _camBg;
                _cam.clearFlags = _camClear;
            }
            if (_rt != null) { _rt.Release(); Destroy(_rt); _rt = null; }
            HideCard();
            if (_spinT0 >= 0 && avatar != null) avatar.lookAtViewer = _lookWas;
            _spinT0 = -1;
            if (_turn != null) _turn.Yaw = 0f;
            if (avatar != null && avatar.bubble != null) avatar.bubble.enabled = _bubbleWas;
            if (voice != null) { voice.Offline = false; voice.speaker = PlayerPrefs.GetInt("voice.speaker", voice.speaker); }
            Debug.Log($"[SRDViewer] 収録しました: {_frame} コマ → {_dir}\n動画にする: python tools/shots/edit.py \"{_dir}\"");
            if (_quitAfter) Application.Quit();
        }

        static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        static string Escape(string s) =>
            (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
    }
}
