using System;
using System.Collections.Generic;
using System.IO;
using GaussianSplatting.Runtime;
using UnityEngine;
using UnityEngine.Video;

namespace SRDViewer
{
    /// <summary>
    /// 「次元の窓」: SRD の画面を 2 次元の世界とつながる窓に見立てる。
    ///
    ///   奥   … 2D の部屋の動画（StreamingAssets/Window/&lt;名前&gt;.mp4 か .png）。待つ・考える・作業などは部屋の中の少女の 2D 動画で見せる
    ///   窓   … 箱の中の windowZ の面。青白く光る縁を描き、そこより奥の GS の粒は消す（体が窓から生えてくるように見える）
    ///   手前 … 話す時だけ、GS の上半身が窓から乗り出す（ModelRoot を奥から手前へ動かす）
    ///
    /// 状態（AvatarController）と声（AvatarVoice）を見て自動で切り替える。台本（ShotDirector）からは
    /// "send": "Window:out"（乗り出す）・"Window:in"（引っ込む）・"Window:clip:think"（奥の動画を替える）・"Window:auto"（自動に戻す）。
    /// 奥の動画が無い間は、背景の絵（bg.png）だけを出す。
    ///
    /// 演出（第 1 話「向こう側から叩かれる」用）:
    ///   "Window:black"          真っ暗にする（"black:1" なら 1 秒で暗く）。窓の縁も消える
    ///   "Window:knock:1"        向こう側から叩かれる: 箱の中身が揺れ、窓が青く光り、波紋が広がる（数は強さ）
    ///   "Window:reveal:2"       2 秒で明るくなって、向こうの部屋が見えてくる
    ///   "Window:pulse:0.8"      窓を一瞬だけ光らせる（2D から 3D へ切り替わる所を隠す）。"pulse:3:white" で白く強く（少しゆっくり引く）
    ///   "Window:head:0.02:2.4"  2.4 秒で、頭（顔の中心）が窓の面から箱の奥行きの 2% 奥に来るまで乗り出す（- で手前。0 で窓の面）
    ///   "Window:emerge:0.35:1.5" 1.5 秒で途中まで乗り出す（0 = 窓の奥、1 = 乗り出しきる）。手だけ・顔だけ出す時に
    ///   "Window:emerge:+0.1:1"   今の量から 0.1 だけ乗り出す（- で戻る）
    ///   "Window:poke:0.03:1.5"   1.5 秒で、いちばん手前の所（手など）が窓から箱の奥行きの 3% だけ出るまで乗り出す
    ///                            （GS の外箱で測るので、傾けた後（lean）に使うとずれる。lean の前に使う）
    ///   "Window:lean:20:1.5"     1.5 秒で前へ 20 度傾く（箱の底が支点。頭から先に窓を抜けるので、顔だけのぞかせる時に）
    ///   "Window:clip:empty:flash" 奥の絵を替える。:flash を付けると光らせながら替える
    ///   "Window:clip:keyB:once"  動画を一回だけ流して、最後のコマで止める（:flash と一緒にも書ける）
    ///   "Window:sfx:se_knock:0.8" Window フォルダの wav を鳴らす（数は音量）。収録中は timeline に残り、edit.py が動画に重ねる
    /// </summary>
    public class DimensionWindow : MonoBehaviour
    {
        public DisplayVolume volume;
        public AvatarController avatar;
        public AvatarVoice voice;
        [Tooltip("オンの時だけ働く（オフなら今までどおりの表示）")]
        public bool windowMode = true;

        [Header("窓")]
        [Tooltip("窓を SRD の画面（斜めの面）と平行にして、キャラを画面に垂直な向き（斜め上・手前）へ出す。" +
                 "キャラも画面の傾きの分だけ後ろへ倒すので、画面の正面から見る人には GS が学習した水平の角度で見える（俯瞰になりすぎない）")]
        public bool alignToScreen = true;
        [Tooltip("alignToScreen の時、キャラを画面の傾きの何割だけ後ろへ倒すか（1 = 画面に垂直に出る）")]
        [Range(0f, 1f)] public float modelTilt = 1f;
        [Tooltip("alignToScreen の時の窓の面の位置（画面からの奥行き、箱の奥行き比）。画面と平行な面は奥へずらすほど箱で切られて小さくなるので、画面のすぐ奥に固定し、" +
                 "代わりに頭を windowBehindHead だけ手前へ出す（25° の条件で収まる所まで）")]
        public float screenWindowAt = 0.03f;
        [Tooltip("窓の面の位置（箱の奥行きに対する割合。-0.5 = 手前の面、0 = 真ん中、0.5 = 奥の面）")]
        [Range(-0.5f, 0.5f)] public float windowAt = -0.25f;  // 手前寄り: 乗り出した体が、画面の上で窓の縁より外へ広がりすぎない
        public Color frameColor = new Color(0.55f, 0.85f, 1f, 1f);
        [Tooltip("縁の太さ（箱の幅に対する割合）")]
        public float frameWidth = 0.012f;

        [Header("乗り出す")]
        [Tooltip("引っ込んでいる時、キャラを窓の奥へ下げる距離（箱の奥行きに対する割合）")]
        public float hideDepth = 0.9f;
        [Tooltip("乗り出した時、窓より手前へ出す距離（箱の奥行きに対する割合）")]
        public float outDepth = 0.15f;
        [Header("乗り出しきった時の頭の位置（Live3D のリグがある時）")]
        [Tooltip("乗り出しきった時、頭を SRD の画面（箱の斜めの面）の近くに置き、斜めから見ても頭が描ける範囲に残る所へ自動で出す")]
        public bool fitHead = true;
        [Tooltip("見る人が正面からずれてよい角度（度）。この角度から見ても頭が画面の枠の中に残るようにする")]
        [Range(0f, 45f)] public float viewAngle = 25f;
        [Tooltip("頭を画面の面よりどれだけ手前へ飛び出させたいか（箱の奥行き 1 に対して）。枠に収まらない時は自動で減らす")]
        public float headPop = 0.2f;
        [Tooltip("窓の面を頭よりどれだけ奥に置くか（箱の奥行き 1 に対して）。前かがみの胸まで窓の外に出るくらい")]
        public float windowBehindHead = 0.6f;
        [Tooltip("乗り出す・引っ込む速さ [秒]")]
        public float moveSeconds = 0.8f;
        [Tooltip("話し終わってから引っ込むまで [秒]")]
        public float stayAfterTalk = 2.5f;

        [Header("叩く・光る")]
        [Tooltip("knock の揺れの大きさ（箱の幅に対する割合）")]
        public float shake = 0.07f;
        [Tooltip("knock の波紋が広がりきるまで [秒]")]
        public float rippleSeconds = 0.7f;

        [Header("奥（2D）")]
        [Tooltip("StreamingAssets/Window の中のファイル名（拡張子なし）。状態の名前（idle・think・work …）の動画があればそれを使う")]
        public string backgroundName = "bg";
        [Tooltip("乗り出している間に奥に流す動画（少女がいない部屋）。無ければ backgroundName")]
        public string emptyName = "empty";

        Transform _root;
        Transform _backdrop;
        VideoPlayer _video;
        Material _backMat;
        RenderTexture _videoRt;
        LineRenderer _frame;
        GaussianCutout _cut;
        GaussianSplatRenderer _gs;
        float _emerge, _emergeGoal;
        float _rootZ, _lean, _leanFrom, _leanTo, _leanT0 = -100f, _leanDur = 1f;
        Vector3 _shakeOff;
        float _tweenFrom, _tweenTo, _tweenT0 = -100f, _tweenDur;
        float _light = 1f, _lightFrom = 1f, _lightTo = 1f, _lightT0, _lightDur;
        float _knockT = -100f, _knockAmp, _flashT = -100f, _flashAmp;
        Vector3 _backdropBase, _frameBase;
        LineRenderer _ripple;
        Material _flashMat;
        Transform _flash;
        float _lastTalk = -100f;
        bool _manual;
        string _clip = "", _manualClip;

        public static string Folder => Path.Combine(Application.streamingAssetsPath, "Window");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            // Window フォルダがある時だけ自動で付ける（無いプロジェクトでは何もしない）
            if (!Directory.Exists(Folder)) return;
            var v = FindFirstObjectByType<DisplayVolume>();
            if (v != null && v.GetComponent<DimensionWindow>() == null) v.gameObject.AddComponent<DimensionWindow>();
        }

        void OnEnable()
        {
            if (volume == null) volume = GetComponent<DisplayVolume>();
            if (avatar == null) avatar = GetComponent<AvatarController>();
            if (voice == null) voice = GetComponent<AvatarVoice>();
            SplatModels.Created += OnCreated;
        }

        void OnDisable()
        {
            SplatModels.Created -= OnCreated;
            if (_root != null) _root.localPosition = Vector3.zero;
        }

        void OnDestroy()
        {
            if (_videoRt != null) _videoRt.Release();
        }

        void OnCreated(GaussianSplatRenderer r, string name) { _gs = r; _zOut = float.NaN; _fitT = Time.time; }

        Vector3 Size => volume != null ? volume.size : new Vector3(0.075f, 0.15f, 0.075f);
        // 画面（箱の手前下の辺 → 奥上の辺）が縦からどれだけ倒れているか（度）
        float ScreenAngle => Mathf.Atan2(Size.z, Size.y) * Mathf.Rad2Deg;
        // 窓の座標（_space）: alignToScreen なら画面と平行（z = 画面に垂直に奥へ、y = 画面に沿って上へ）、切っていれば箱のまま
        Quaternion SpaceRot => alignToScreen ? Quaternion.AngleAxis(ScreenAngle, Vector3.right) : Quaternion.identity;
        // 窓の座標での大きさ（y は画面の長さ）
        Vector3 WS
        {
            get
            {
                var s = Size;
                return alignToScreen ? new Vector3(s.x, Mathf.Sqrt(s.y * s.y + s.z * s.z), s.z) : s;
            }
        }
        Transform _space;
        Texture _tex; int _texW, _texH;

        // 窓の面の上下の範囲（窓の座標の y）。画面と平行な面を奥・手前へずらすと箱の外へ出る分を切る
        (float lo, float hi) Span()
        {
            var s = Size;
            if (!alignToScreen) return (-s.y / 2 * 0.98f, s.y / 2 * 0.98f);
            float h = s.y / 2, d = s.z / 2, L = Mathf.Sqrt(h * h + d * d), w = WindowZ;
            var lo = Mathf.Max(-L + d * w / h, -L - h * w / d);
            var hi = Mathf.Min(L - h * w / d, L + d * w / h);
            if (hi - lo < 0.1f * L) { var m = (lo + hi) / 2; lo = m - 0.05f * L; hi = m + 0.05f * L; }
            return (lo * 0.98f, hi * 0.98f);
        }
        float _zOut = float.NaN, _fitT;  // fitHead で決めた、乗り出しきった時の根元の位置
        float WindowZ => windowAt * Size.z;
        float ZHide => WindowZ + hideDepth * Size.z;
        float ZOut => float.IsNaN(_zOut) ? WindowZ - outDepth * Size.z : _zOut;

        void Start()
        {
            var lib = GetComponent<ModelLibrary>();
            _root = lib != null ? lib.modelRoot : null;
            _space = new GameObject("WindowSpace").transform;
            _space.SetParent(transform, false);
            _space.localRotation = SpaceRot;
            BuildBackdrop();
            BuildFrame();
            BuildFx();
            _emerge = _emergeGoal = 0f;
            ShowClip(backgroundName);
        }

        // ---- 台本・外からの合図 ----

        /// <summary>"out" / "in" / "auto" / "clip:名前" / "black" / "knock" / "reveal" / "pulse" / "emerge"（ShotDirector の "send": "Window:…"）。</summary>
        public void Window(string cmd)
        {
            var p = (cmd ?? "").Split(':');
            float N(int i, float d) =>
                i < p.Length && float.TryParse(p[i], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
            var now = Time.time;
            switch (p[0].Trim().ToLowerInvariant())
            {
                case "out": _manual = true; MoveTo(1f, moveSeconds); break;
                case "in": _manual = true; MoveTo(0f, moveSeconds); break;
                case "emerge":
                {
                    // "+0.1" / "-0.1" なら今の量から足し引き
                    _manual = true;
                    var rel = p.Length > 1 && (p[1].Trim().StartsWith("+") || p[1].Trim().StartsWith("-"));
                    var a = N(1, 1f);
                    MoveTo(rel ? _tweenTo + a : Mathf.Clamp01(a), N(2, moveSeconds));
                    break;
                }
                case "poke": _manual = true; MoveTo(PokeAmount(N(1, 0.03f)), N(2, moveSeconds)); break;
                case "lean":
                    _leanFrom = _lean; _leanTo = N(1, 0f); _leanT0 = now; _leanDur = Mathf.Max(0.01f, N(2, moveSeconds));
                    break;
                case "auto": _manual = false; _manualClip = null; _clipOnce = false; break;
                case "clip":
                {
                    _manualClip = p.Length > 1 ? p[1].Trim() : null;
                    var once = false;
                    for (var i = 2; i < p.Length; i++)
                    {
                        var f = p[i].Trim();
                        if (f == "flash") Flash(1f);
                        else if (f == "once") once = true;
                    }
                    _clipOnce = once;
                    if (once) _clip = null;  // 同じ動画でも頭から流す
                    break;
                }
                case "sfx": PlaySfx(p.Length > 1 ? p[1].Trim() : null, N(2, 1f)); break;
                case "black": Light(0f, N(1, 0f)); break;
                case "reveal": Light(1f, N(1, 2f)); Flash(0.8f); break;
                case "light": Light(Mathf.Clamp01(N(1, 1f)), N(2, 0f)); break;
                case "knock":
                    _knockT = now; _knockAmp = N(1, 1f);
                    Flash(_knockAmp);
                    break;
                case "pulse": Flash(N(1, 0.8f), p.Length > 2 && p[2].Trim() == "white"); break;
                case "head": _manual = true; MoveTo(HeadAmount(N(1, 0f)), N(2, moveSeconds)); break;
                case "at": windowAt = Mathf.Clamp(N(1, windowAt), -0.48f, 0.48f); fitHead = false; _zOut = float.NaN; break;
                case "fit": fitHead = true; FitHead(true); break;
                case "behind": windowBehindHead = Mathf.Max(0f, N(1, windowBehindHead)); if (fitHead) FitHead(true); break;
                case "on": windowMode = true; break;
                case "off": windowMode = false; break;
                default: Debug.LogWarning($"[SRDViewer] Window: 知らない合図 {cmd}"); break;
            }
        }

        void MoveTo(float goal, float seconds)
        {
            if (goal > 0.01f && fitHead && float.IsNaN(_zOut)) FitHead(false);
            _emergeGoal = goal;
            _tweenFrom = _emerge; _tweenTo = goal; _tweenT0 = Time.time;
            _tweenDur = Mathf.Max(0.01f, seconds);
        }

        // いちばん手前の粒（手や顔）が窓から depth だけ出る乗り出し量（0〜1 の外にもなる）
        float PokeAmount(float depth)
        {
            FindSplats();
            if (_gs == null || _gs.m_Asset == null || _root == null) return 0.3f;
            var min = _gs.m_Asset.boundsMin;
            var max = _gs.m_Asset.boundsMax;
            var front = float.PositiveInfinity;
            for (var i = 0; i < 8; i++)
            {
                var c = new Vector3((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y, (i & 4) == 0 ? min.z : max.z);
                var v = Quaternion.Inverse(SpaceRot) * transform.InverseTransformPoint(_gs.transform.TransformPoint(c));
                front = Mathf.Min(front, v.z);
            }
            var f = front - _rootZ;  // 根元（揺れ・傾きを除く）から見た、いちばん手前の位置
            var want = WindowZ - depth * Size.z - f;
            return (want - ZHide) / (ZOut - ZHide);
        }

        // 頭（顔の中心）が窓の面から behind（箱の奥行き比、+ で奥）の所に来る乗り出す量。頭から少しずつ出てくる時に
        float HeadAmount(float behind)
        {
            if (_root == null) return 0.5f;
            var a = _root.GetComponentInChildren<IHeadAnchor>();
            if (a == null || !(a is Behaviour b && b.isActiveAndEnabled) || !a.TryGetHead(out var hw, out _)) return 0.5f;
            if (fitHead && float.IsNaN(_zOut)) FitHead(false);
            var hz = (Quaternion.Inverse(SpaceRot) * transform.InverseTransformPoint(hw)).z;  // 窓の座標での頭の奥行き（根元は _rootZ）
            var want = _rootZ + (WindowZ + behind * Size.z - hz);
            return (want - ZHide) / (ZOut - ZHide);
        }

        // 乗り出しきった時（emerge 1）の頭の位置を決める。SRD の画面は箱の手前下の辺から奥上の辺への斜めの面で、
        // 画面から離れた物ほど斜めから見た時に枠の外へずれる。頭（球）を画面に映した点が、
        // 「頭の半径 + 画面からの距離 × tan(角度)」だけ枠の内側にある範囲で、いちばん手前（headPop まで）に置く。
        // 窓の面は頭より windowBehindHead だけ奥へ（前かがみの胸まで窓の外に出る）。
        void FitHead(bool log)
        {
            if (_root == null) return;
            var a = _root.GetComponentInChildren<IHeadAnchor>();
            if (a == null || !(a is Behaviour b && b.isActiveAndEnabled) || !a.TryGetHead(out var hw, out var rw)) { _zOut = float.NaN; return; }
            var s = Size;
            var hb = transform.InverseTransformPoint(hw);
            var r = rw / Mathf.Max(transform.lossyScale.y, 1e-6f);
            var dir = SpaceRot * Vector3.forward;  // 根元を動かす向き（窓の座標の z = 奥へ）
            float h = s.y / 2, d = s.z / 2;
            var len = Mathf.Sqrt(h * h + d * d);
            var v = new Vector3(0, h, d) / len;     // 画面の面に沿って上（奥）へ
            var n = new Vector3(0, d, -h) / len;    // 画面から見る人の方へ
            var tan = Mathf.Tan(viewAngle * Mathf.Deg2Rad);
            // 頭を画面からどれだけ手前に出したいか。画面に合わせる時は窓の面を固定するので、胸まで出すには頭を窓から windowBehindHead 手前へ
            var popGoal = alignToScreen ? (windowBehindHead - screenWindowAt) * s.z : headPop * s.z;
            float bestZ = _rootZ, bestScore = float.NegativeInfinity, bestT = 0, bestEdge = 0, bestNeed = 0;
            var bestP = hb;
            for (var i = 0; i <= 120; i++)
            {
                var z = _rootZ + Mathf.Lerp(3f * d, -3f * d, i / 120f);  // 根元の位置を奥から手前へ
                var p = hb + dir * (z - _rootZ);  // その時の頭
                var t = Vector3.Dot(p, n);
                var q = p - t * n;
                var edge = Mathf.Min(s.x / 2 - Mathf.Abs(q.x), len - Mathf.Abs(Vector3.Dot(q, v)));
                var need = r + Mathf.Abs(t) * tan;
                var ok = edge >= need;
                // 収まる所の中で headPop にいちばん近い所。収まる所が無ければ余裕がいちばん大きい所
                var score = ok ? 10f - Mathf.Abs(t - popGoal) : edge - need - 10f;
                if (score > bestScore) { bestScore = score; bestZ = z; bestP = p; bestT = t; bestEdge = edge; bestNeed = need; }
            }
            var headW = (Quaternion.Inverse(SpaceRot) * bestP).z;  // 窓の座標での頭の奥行き
            windowAt = alignToScreen ? screenWindowAt : Mathf.Clamp((headW + windowBehindHead * s.z) / s.z, -0.6f, 0.6f);
            _zOut = bestZ;
            RebuildFramePlane();
            // 再生時のカメラ（SRD の Prefab が無い時）は、画面の正面から（画面の傾きの分だけ見下ろして）頭を見る
            if (alignToScreen && volume != null && volume.UsesPreviewCamera)
                volume.PlacePreviewCamera(transform.TransformPoint(bestP), ScreenAngle);
            var msg = $"[SRDViewer] 窓: 頭を {bestP / s.z}（箱の奥行き比）に。画面から {bestT / s.z:F2} 手前、枠まで {bestEdge / s.z:F2}（{viewAngle:F0}° で要 {bestNeed / s.z:F2}）、窓の面 windowAt={windowAt:F2}";
            if (bestEdge < bestNeed) Debug.LogWarning(msg + " — 頭が大きすぎて収まらない。Live3DAvatar.bustFill を下げる");
            else if (log) Debug.Log(msg);
        }

        // windowAt を変えた時に、窓の縁・光の面を新しい位置へ
        void RebuildFramePlane()
        {
            var s = WS;
            var z = WindowZ;
            var (lo, hi) = Span();
            var hx = s.x / 2 * 0.98f;
            if (_frame != null)
                _frame.SetPositions(new[]
                {
                    new Vector3(-hx, lo, z), new Vector3(-hx, hi, z), new Vector3(hx, hi, z), new Vector3(hx, lo, z)
                });
            if (_flash != null) _flash.localScale = new Vector3(hx * 2, hi - lo, 1);
            if (_backdrop != null && alignToScreen) _backdrop.localScale = new Vector3(hx * 2, hi - lo, 1);
            if (_tex != null) SetTexture(_tex, _texW, _texH);
        }

        void Light(float goal, float seconds)
        {
            _lightFrom = _light; _lightTo = goal; _lightT0 = Time.time; _lightDur = seconds;
            if (seconds <= 0) _light = goal;
        }

        void Flash(float amp, bool white = false) { _flashT = Time.time; _flashAmp = amp; _flashWhite = white; }
        bool _flashWhite;

        static float Smooth(float u) { u = Mathf.Clamp01(u); return u * u * (3 - 2 * u); }

        // ---- 毎フレーム ----

        void Update()
        {
            var on = windowMode;
            if (_backdrop != null) _backdrop.gameObject.SetActive(on);
            if (_frame != null) _frame.enabled = on;
            if (!on)
            {
                if (_root != null) _root.localPosition = Vector3.zero;
                if (_cut != null) _cut.gameObject.SetActive(false);
                if (_flash != null) _flash.gameObject.SetActive(false);
                if (_ripple != null) _ripple.enabled = false;
                return;
            }

            var now = Time.time;
            if (_space != null) _space.localRotation = SpaceRot;
            // モデルが出て大きさが決まったら（少し待ってから）一度だけ頭の位置を決める。窓の縁が途中で跳ばないように
            if (fitHead && float.IsNaN(_zOut) && now - _fitT > 0.3f && _lean == 0f) FitHead(true);
            // 話している・呼んでいる間は乗り出す。話し終わってしばらくしたら引っ込む
            if (!_manual)
            {
                var talking = voice != null && voice.Busy;
                var st = avatar != null ? avatar.State : AvatarState.Idle;
                var calling = st == AvatarState.Call || st == AvatarState.Listen || st == AvatarState.Surprised
                              || st == AvatarState.Happy || st == AvatarState.Nod || st == AvatarState.Done;
                if (talking || calling) _lastTalk = now;
                var goal = now - _lastTalk < stayAfterTalk ? 1f : 0f;
                if (!Mathf.Approximately(goal, _tweenTo))
                    MoveTo(goal, moveSeconds * Mathf.Max(0.2f, Mathf.Abs(goal - _emerge)));
            }
            // 乗り出す量は動きごとに入り・抜きをなめらかに（途中で止める時も止まり際がゆっくり）
            _emerge = Mathf.Lerp(_tweenFrom, _tweenTo, Smooth((now - _tweenT0) / _tweenDur));
            var k = _emerge;

            // 明るさ（真っ暗 → 向こうが見えてくる）
            if (_lightDur > 0) _light = Mathf.Lerp(_lightFrom, _lightTo, Smooth((now - _lightT0) / _lightDur));
            var flash = _flashAmp * Mathf.Exp(-(now - _flashT) * (_flashWhite ? 2.5f : 5f));

            // 叩かれた揺れ（箱の中身ごと揺らす。速く減る）
            var s = Size;
            var kt = now - _knockT;
            var amp = _knockAmp * shake * s.x * Mathf.Exp(-kt * 6f);
            var off = kt < 1f
                ? new Vector3(Mathf.Sin(kt * 41f), Mathf.Sin(kt * 37f + 1.3f) * 0.7f, Mathf.Sin(kt * 29f + 0.7f) * 0.8f) * amp
                : Vector3.zero;

            // キャラを窓の奥（見えない所）から手前へ
            var depth = s.z;
            _rootZ = Mathf.LerpUnclamped(ZHide, ZOut, k);
            _shakeOff = off;
            _lean = Mathf.Lerp(_leanFrom, _leanTo, Smooth((now - _leanT0) / _leanDur));
            if (avatar != null) avatar.lookAtViewer = k > 0.5f;
            if (_backdrop != null) _backdrop.localPosition = BackdropPos + off * 0.5f;
            if (_frame != null) _frame.transform.localPosition = _frameBase + off;

            UpdateCut();

            // 奥の動画: 乗り出している間は少女のいない部屋、引っ込んでいる間は状態の動画
            string want;
            if (_manualClip != null) want = _manualClip;
            else if (k > 0.05f) want = Exists(emptyName) ? emptyName : backgroundName;
            else
            {
                var st = avatar != null ? avatar.State.ToString().ToLowerInvariant() : "idle";
                if (st == "read" || st == "write") st = Exists(st) ? st : "work";
                want = Exists(st) ? st : Exists("idle") ? "idle" : backgroundName;
            }
            if (want != _clip) ShowClip(want);

            // 奥の明るさ。光った瞬間は少し青白く
            var tint = Color.Lerp(Color.black, Color.white, _light) + new Color(0.25f, 0.45f, 0.6f) * (flash * 0.6f * Mathf.Max(_light, 0.3f));
            tint.a = 1f;
            _backMat.color = tint;
            if (_backMat.HasProperty("_BaseColor")) _backMat.SetColor("_BaseColor", tint);

            // 縁をゆっくり明滅させる（乗り出している時は明るく。叩かれると強く光る）
            if (_frame != null)
            {
                var glow = (0.6f + 0.25f * Mathf.Sin(now * 2.2f) + 0.5f * k) * _light + 2.2f * flash;
                var c = frameColor * glow;
                c.a = Mathf.Clamp01(_light + flash * 1.5f);
                _frame.startColor = _frame.endColor = c;
            }
            UpdateFx(now, flash, off);
        }

        // 奥の絵の位置: 画面に合わせる時は窓の面のすぐ奥（2D の部屋が画面の上に平らに見える）、切っていれば箱の奥の面
        Vector3 BackdropPos
        {
            get
            {
                if (!alignToScreen) return _backdropBase;
                var (lo, hi) = Span();
                return new Vector3(0, (lo + hi) / 2, WindowZ + Size.z * 0.01f);
            }
        }

        void FindSplats()
        {
            if (_gs != null && _gs.isActiveAndEnabled) return;
            _gs = null;
            if (_root != null)
                foreach (var r in _root.GetComponentsInChildren<GaussianSplatRenderer>())
                    if (r.isActiveAndEnabled) { _gs = r; break; }
        }

        // キャラの位置と前かがみ（TurntableController が Update で向きを決めた後に重ねる）
        void LateUpdate()
        {
            if (!windowMode || _root == null) return;
            // 箱の底を支点に前へ傾ける（頭から先に窓を抜ける。のぞき込む時に）
            // alignToScreen なら、キャラを画面の傾きの分だけ後ろへ倒し、画面に垂直な向き（窓の座標の z）に動かす
            var tilt = alignToScreen ? Quaternion.AngleAxis(ScreenAngle * modelTilt, Vector3.right) : Quaternion.identity;
            var q = tilt * Quaternion.Euler(-_lean, 0, 0);
            var h = Size.y / 2;
            _root.localPosition = new Vector3(0, -h, 0) + SpaceRot * new Vector3(0, 0, _rootZ) + q * new Vector3(0, h, 0) + _shakeOff;
            _root.localRotation = q * _root.localRotation;
        }

        // 窓の面より奥の粒を消す（切り抜きの箱 = 窓の面から手前だけを残す）
        void UpdateCut()
        {
            FindSplats();
            if (_gs == null) return;
            if (_cut == null)
            {
                var go = new GameObject("WindowCut");
                go.transform.SetParent(_space != null ? _space : transform, false);
                _cut = go.AddComponent<GaussianCutout>();
                _cut.m_Type = GaussianCutout.Type.Box;
            }
            _cut.gameObject.SetActive(true);
            var s = WS;
            var front = 2f * s.z;  // 窓から手前へ十分な長さ
            var (clo, chi) = Span();
            _cut.transform.localPosition = new Vector3(0, (clo + chi) / 2, WindowZ - front / 2);
            _cut.transform.localRotation = Quaternion.identity;
            // 窓の枠の外（箱の左右・下）にはみ出す粒も消す。箱は -1〜1 なので半分の大きさ
            _cut.transform.localScale = new Vector3(s.x / 2 * 0.98f, (chi - clo) / 2, front / 2);
            var list = _gs.m_Cutouts ?? new GaussianCutout[0];
            if (Array.IndexOf(list, _cut) < 0)
            {
                Array.Resize(ref list, list.Length + 1);
                list[list.Length - 1] = _cut;
                _gs.m_Cutouts = list;
            }
        }

        // ---- 奥の絵・動画 ----

        static string Find(string name)
        {
            foreach (var ext in new[] { ".mp4", ".webm", ".mov", ".png", ".jpg" })
            {
                var p = Path.Combine(Folder, name + ext);
                if (File.Exists(p)) return p;
            }
            return null;
        }

        static bool Exists(string name) => !string.IsNullOrEmpty(name) && Find(name) != null;

        void BuildBackdrop()
        {
            var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
            q.name = "WindowBackdrop";
            Destroy(q.GetComponent<Collider>());
            q.transform.SetParent(_space, false);
            var s = WS;
            q.transform.localPosition = new Vector3(0, 0, s.z / 2);  // 箱の奥の面
            _backdropBase = q.transform.localPosition;
            q.transform.localScale = new Vector3(s.x, s.y, 1);
            if (alignToScreen) { var (lo0, hi0) = Span(); q.transform.localScale = new Vector3(s.x * 0.98f, hi0 - lo0, 1); }
            var shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null) shader = Shader.Find("Unlit/Texture");
            _backMat = new Material(shader);
            q.GetComponent<MeshRenderer>().sharedMaterial = _backMat;
            _backdrop = q.transform;

            _video = q.AddComponent<VideoPlayer>();
            _video.playOnAwake = false;
            _video.isLooping = true;
            _video.audioOutputMode = VideoAudioOutputMode.None;
            _video.loopPointReached += vp => { if (!vp.isLooping) vp.Pause(); };  // once: 最後のコマのまま止める
            _video.renderMode = VideoRenderMode.RenderTexture;
            _video.timeUpdateMode = VideoTimeUpdateMode.GameTime;  // 収録（コマ送り）でも絵と合う
            _video.prepareCompleted += vp =>
            {
                var w = (int)vp.width;
                var h = (int)vp.height;
                if (_videoRt == null || _videoRt.width != w || _videoRt.height != h)
                {
                    if (_videoRt != null) _videoRt.Release();
                    _videoRt = new RenderTexture(Mathf.Max(w, 16), Mathf.Max(h, 16), 0);
                }
                vp.targetTexture = _videoRt;
                SetTexture(_videoRt, w, h);
                vp.Play();
            };
        }

        void ShowClip(string name)
        {
            _clip = name;
            var path = Find(name);
            if (path == null) return;
            if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
            {
                _video.Stop();
                var tex = new Texture2D(2, 2);
                tex.LoadImage(File.ReadAllBytes(path));
                SetTexture(tex, tex.width, tex.height);
                return;
            }
            _video.isLooping = !_clipOnce;
            _video.url = new Uri(path).AbsoluteUri;
            _video.Prepare();
        }

        // ---- 効果音 ----

        bool _clipOnce;
        AudioSource _sfx;
        readonly Dictionary<string, AudioClip> _sfxClips = new Dictionary<string, AudioClip>();

        // Window フォルダの <名前>.wav（16 bit PCM）を鳴らす。収録中なら ShotDirector が timeline に残す
        void PlaySfx(string name, float vol)
        {
            if (string.IsNullOrEmpty(name)) return;
            var path = Path.Combine(Folder, name + ".wav");
            if (!File.Exists(path)) { Debug.LogWarning($"[SRDViewer] Window: 効果音がありません {path}"); return; }
            if (!_sfxClips.TryGetValue(name, out var clip) || clip == null)
                _sfxClips[name] = clip = AvatarVoice.WavToClip(File.ReadAllBytes(path), name);
            if (clip == null) { Debug.LogWarning($"[SRDViewer] Window: 16 bit PCM の wav にしてください {path}"); return; }
            if (_sfx == null)
            {
                _sfx = gameObject.AddComponent<AudioSource>();
                _sfx.playOnAwake = false;
                _sfx.spatialBlend = 0f;
            }
            _sfx.PlayOneShot(clip, vol);
            ShotDirector.LogSfx(name, path, vol, clip.length);
        }

        // 絵を箱の奥の面いっぱいに（はみ出す分は切る = cover）
        void SetTexture(Texture tex, int w, int h)
        {
            _backMat.mainTexture = tex;
            if (_backMat.HasProperty("_BaseMap")) _backMat.SetTexture("_BaseMap", tex);
            _tex = tex; _texW = w; _texH = h;
            var bs = _backdrop != null ? _backdrop.localScale : WS;
            var boxAspect = bs.x / Mathf.Max(bs.y, 1e-6f);
            var texAspect = (float)w / Mathf.Max(h, 1);
            Vector2 scale = Vector2.one, offset = Vector2.zero;
            if (texAspect > boxAspect) { scale.x = boxAspect / texAspect; offset.x = (1 - scale.x) / 2; }
            else { scale.y = texAspect / boxAspect; offset.y = (1 - scale.y) / 2; }
            _backMat.mainTextureScale = scale;
            _backMat.mainTextureOffset = offset;
            if (_backMat.HasProperty("_BaseMap"))
            {
                _backMat.SetTextureScale("_BaseMap", scale);
                _backMat.SetTextureOffset("_BaseMap", offset);
            }
        }

        // ---- 窓の縁 ----

        void BuildFrame()
        {
            var go = new GameObject("WindowFrame");
            go.transform.SetParent(_space, false);
            _frame = go.AddComponent<LineRenderer>();
            _frame.useWorldSpace = false;
            _frame.loop = true;
            _frame.positionCount = 4;
            var s = WS;
            var z = WindowZ;
            var hx = s.x / 2 * 0.98f;
            var (lo, hi) = Span();
            _frame.SetPositions(new[]
            {
                new Vector3(-hx, lo, z), new Vector3(-hx, hi, z), new Vector3(hx, hi, z), new Vector3(hx, lo, z)
            });
            var lossy = transform.lossyScale.x;
            _frame.widthMultiplier = s.x * frameWidth * lossy;
            var shader = Shader.Find("Sprites/Default");
            _frame.material = new Material(shader);
            _frame.startColor = _frame.endColor = frameColor;
            _frameBase = go.transform.localPosition;
        }

        // ---- 叩かれた時の光と波紋 ----

        void BuildFx()
        {
            var s = WS;
            var shader = Shader.Find("Sprites/Default");

            // 窓いっぱいの青白い光（加算っぽく薄く重ねる）
            var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
            q.name = "WindowFlash";
            Destroy(q.GetComponent<Collider>());
            q.transform.SetParent(_space, false);
            q.transform.localPosition = new Vector3(0, 0, WindowZ + s.z * 0.002f);
            var (flo, fhi) = Span();
            q.transform.localScale = new Vector3(s.x * 0.98f, fhi - flo, 1);
            _flashMat = new Material(shader);
            q.GetComponent<MeshRenderer>().sharedMaterial = _flashMat;
            _flash = q.transform;

            // 叩かれた所から広がる輪
            var go = new GameObject("WindowRipple");
            go.transform.SetParent(_space, false);
            _ripple = go.AddComponent<LineRenderer>();
            _ripple.useWorldSpace = false;
            _ripple.loop = true;
            _ripple.positionCount = 64;
            _ripple.material = new Material(shader);
            _ripple.widthMultiplier = s.x * frameWidth * 0.8f * transform.lossyScale.x;
            _ripple.enabled = false;
        }

        void UpdateFx(float now, float flash, Vector3 off)
        {
            if (_flash != null)
            {
                var a = Mathf.Clamp01(flash) * (_flashWhite ? 0.95f : 0.45f);
                _flash.gameObject.SetActive(a > 0.004f);
                var c = _flashWhite ? Color.white : frameColor; c.a = a;
                _flashMat.color = c;
                var s0 = WS;
                var (flo, fhi) = Span();
                _flash.localPosition = new Vector3(0, (flo + fhi) / 2, WindowZ + s0.z * 0.002f) + off;
            }
            if (_ripple == null) return;
            var u = (now - _knockT) / Mathf.Max(0.1f, rippleSeconds);
            if (u < 0 || u >= 1 || _knockAmp <= 0) { _ripple.enabled = false; return; }
            _ripple.enabled = true;
            var s = WS;
            // 輪は窓の真ん中より少し上（顔の高さ）から。外へ行くほど速く薄く
            var r = Mathf.Lerp(0.04f, 0.48f, 1 - (1 - u) * (1 - u)) * s.x;
            var cy = s.y * 0.12f;
            var z = WindowZ - s.z * 0.003f;
            for (var i = 0; i < 64; i++)
            {
                var a = i / 64f * Mathf.PI * 2;
                _ripple.SetPosition(i, new Vector3(Mathf.Cos(a) * r, cy + Mathf.Sin(a) * r, z) + off);
            }
            var col = frameColor * 1.6f;
            col.a = (1 - u) * (1 - u) * Mathf.Clamp01(_knockAmp);
            _ripple.startColor = _ripple.endColor = col;
        }
    }
}
