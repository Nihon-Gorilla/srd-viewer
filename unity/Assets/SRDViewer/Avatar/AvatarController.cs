using System;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>アバターの動きの語彙。外（HTTP・フック・MCP）からは小文字の名前で指定する。</summary>
    public enum AvatarState
    {
        Idle,       // 待機: ゆっくり揺れて、見ている人の方を向く
        Listen,     // 聞く: 少し前のめりでこちらを向く
        Think,      // 考える: 首をかしげて、きょろきょろ
        Work,       // 作業（コマンド実行）: うつむいて小刻みに動く
        Read,       // 読む: うつむいて左右に目を走らせる
        Write,      // 書く: うつむいて揺れる
        Nod,        // うなずく（一度だけ）
        Happy,      // 喜ぶ: 跳ねる（一度だけ）
        Surprised,  // 驚く: のけぞって跳ねる（一度だけ）
        Call,       // 呼ぶ: 揺れてこちらを向き、ときどき跳ねる（返事があるまで続く）
        Done,       // 終わった: 跳ねて一回転（一度だけ）
        Sleep,      // 眠る: 前に傾いてゆっくり上下
    }

    /// <summary>
    /// ModelLibrary が表示しているモデルを、状態（AvatarState）に合わせて動かす。
    ///
    /// 骨の無いモデル（Gaussian Splatting・普通の glb）は体ごと動かす（傾き・跳ね・向き）。
    /// Animator があり、状態と同じ名前のパラメーター（Trigger / Bool、大文字小文字は問わない）や
    /// Int の「State」を持っていれば、それも動かす（VRM などの体を入れた時用）。
    ///
    /// 状態は Apply("think", "せりふ", 秒) で変える。秒を省くと、一度だけの動き（nod・happy など）は
    /// 決まった長さで、続く動き（think・work など）は次の指示まで続く。
    /// </summary>
    public class AvatarController : MonoBehaviour
    {
        public ModelLibrary library;
        public DisplayVolume volume;
        [Tooltip("回転台（あれば、アバターの間は自動回転を止める）")]
        public TurntableController turntable;
        public AvatarBubble bubble;

        [Header("向き")]
        [Tooltip("モデルの正面を見ている人の方へ向ける補正 [度]（新しい prepare.py の GS は 0）")]
        public float frontYaw = 0f;
        [Tooltip("Y キー（180°）・Shift+, / Shift+.（15°）で向きを直すと、モデルごとに覚える")]
        public bool rememberFront = true;
        [Tooltip("見ている人（カメラ = 目の位置）の方を向く")]
        public bool lookAtViewer = true;
        [Tooltip("向く角度の上限 [度]")]
        public float lookLimit = 40f;

        [Header("時間")]
        [Tooltip("work / read / write の指示が途切れてから think に戻るまで [秒]")]
        public float workTimeout = 15f;
        [Tooltip("idle のまま眠るまで [秒]（0 で眠らない）")]
        public float sleepAfter = 180f;
        [Tooltip("動きの大きさ（全体の倍率）")]
        [Range(0f, 2f)] public float intensity = 1f;
        [Tooltip("A キーで動きのオン・オフ、1〜0 キーで状態を試す")]
        public bool debugKeys = true;

        public AvatarState State { get; private set; } = AvatarState.Idle;
        public string LastSay { get; private set; } = "";
        public bool Active { get; set; } = true;
        /// <summary>話している声の大きさ（0〜1、AvatarVoice が毎フレーム入れる）。体を小さく弾ませる。</summary>
        public float Talk { get; set; }
        /// <summary>体ごと傾ける動きの倍率（骨で動かせる体 = VRM の時は VrmRig が下げる）。跳ねる・回るはそのまま。</summary>
        public float BodyMotion { get; set; } = 1f;
        /// <summary>今の状態になってからの秒数。</summary>
        public float StateTime => Time.time - _stateStart;
        public event Action<AvatarState> StateChanged;

        public static readonly string[] StateNames = Array.ConvertAll(
            (AvatarState[])Enum.GetValues(typeof(AvatarState)), s => s.ToString().ToLowerInvariant());

        Transform _target;
        Vector3 _basePos, _baseScale;
        Quaternion _baseRot;
        Animator _animator;

        AvatarState _persistent = AvatarState.Idle;  // 一度だけの動きの後に戻る状態
        float _stateStart, _stateUntil = -1, _lastEvent;
        // なめらかに追いかける値
        float _lean, _roll, _look, _lift, _talk;
        float _front;
        string _frontKey = "";
        readonly System.Random _rng = new System.Random();
        float _wanderSeed;

        void OnEnable()
        {
            if (library == null) library = GetComponent<ModelLibrary>();
            if (volume == null) volume = GetComponent<DisplayVolume>();
            if (turntable == null && library != null && library.modelRoot != null)
                turntable = library.modelRoot.GetComponent<TurntableController>();
            if (library != null) library.ModelLoaded += OnModelLoaded;
            _lastEvent = Time.time;
            _wanderSeed = (float)_rng.NextDouble() * 100f;
        }

        void OnDisable()
        {
            if (library != null) library.ModelLoaded -= OnModelLoaded;
            RestorePose();
        }

        void Start()
        {
            if (turntable != null) { turntable.autoRotate = false; turntable.ResetView(); }
            if (_target == null && library != null && library.modelRoot != null && library.modelRoot.childCount > 0)
                OnModelLoaded(library.modelRoot.GetChild(0).gameObject);
        }

        void OnModelLoaded(GameObject go)
        {
            _target = go.transform;
            _frontKey = "avatar.front." + go.name;
            _front = rememberFront ? PlayerPrefs.GetFloat(_frontKey, frontYaw) : frontYaw;
            _basePos = _target.localPosition;
            _baseRot = _target.localRotation;
            _baseScale = _target.localScale;
            _animator = go.GetComponentInChildren<Animator>();
            SetAnimatorState(State);
        }

        /// <summary>
        /// モデルの基準の位置・大きさを置き換える（Live3D のバストアップなど、読み込んだ後に収め直す時）。
        /// </summary>
        public void Rebase(Vector3 localPosition, Vector3 localScale)
        {
            _basePos = localPosition;
            _baseScale = localScale;
            if (_target == null) return;
            _target.localPosition = localPosition;
            _target.localScale = localScale;
        }

        void RestorePose()
        {
            if (_target == null) return;
            _target.localPosition = _basePos;
            _target.localRotation = _baseRot;
            _target.localScale = _baseScale;
        }

        // ---- 外からの指示 ----

        public bool Apply(string state, string say = null, float duration = 0f)
        {
            var ok = true;
            if (!string.IsNullOrEmpty(state))
            {
                if (Enum.TryParse(state.Trim(), true, out AvatarState s)) SetState(s, duration);
                else ok = false;
            }
            if (say != null) Say(say);
            return ok;
        }

        public void Say(string text)
        {
            LastSay = text ?? "";
            if (bubble != null) bubble.Show(LastSay);
        }

        public void SetState(AvatarState s, float duration = 0f)
        {
            _lastEvent = Time.time;
            var oneShot = DefaultLength(s);
            if (s == AvatarState.Done) _persistent = AvatarState.Idle;  // 終わったら待機に戻る
            if (oneShot > 0 || duration > 0)
            {
                // 一度だけの動き（または長さを指定した動き）の後は、元の続く状態に戻る
                _stateUntil = Time.time + (duration > 0 ? duration : oneShot);
            }
            else
            {
                _persistent = s;
                _stateUntil = -1;
            }
            if (s == State && oneShot <= 0) return;  // 続く状態の繰り返しは始め直さない
            State = s;
            _stateStart = Time.time;
            SetAnimatorState(s);
            StateChanged?.Invoke(s);
        }

        static float DefaultLength(AvatarState s)
        {
            switch (s)
            {
                case AvatarState.Nod: return 1.3f;
                case AvatarState.Happy: return 1.8f;
                case AvatarState.Surprised: return 1.2f;
                case AvatarState.Done: return 2.2f;
                default: return 0f;
            }
        }

        void SetAnimatorState(AvatarState s)
        {
            if (_animator == null || _animator.runtimeAnimatorController == null) return;
            var name = s.ToString();
            foreach (var p in _animator.parameters)
            {
                if (p.type == AnimatorControllerParameterType.Int && p.name == "State")
                    _animator.SetInteger(p.nameHash, (int)s);
                else if (p.type == AnimatorControllerParameterType.Trigger && string.Equals(p.name, name, StringComparison.OrdinalIgnoreCase))
                    _animator.SetTrigger(p.nameHash);
                else if (p.type == AnimatorControllerParameterType.Bool && Enum.TryParse(p.name, true, out AvatarState _))
                    _animator.SetBool(p.nameHash, string.Equals(p.name, name, StringComparison.OrdinalIgnoreCase));
            }
        }

        // ---- 毎フレーム ----

        void Update()
        {
            if (debugKeys && !ViewerInput.Blocked) DebugKeys();
            var now = Time.time;
            if (_stateUntil > 0 && now >= _stateUntil)
            {
                _stateUntil = -1;
                var back = _persistent == State ? AvatarState.Idle : _persistent;
                State = back;
                _stateStart = now;
                SetAnimatorState(back);
                StateChanged?.Invoke(back);
            }
            if ((State == AvatarState.Work || State == AvatarState.Read || State == AvatarState.Write)
                && _stateUntil < 0 && now - _lastEvent > workTimeout)
            {
                _persistent = AvatarState.Think;
                SetState(AvatarState.Think);
            }
            if (State == AvatarState.Idle && sleepAfter > 0 && now - _lastEvent > sleepAfter)
            {
                SetState(AvatarState.Sleep);
            }
        }

        void DebugKeys()
        {
            // 正面の向きを直す（後ろを向いている時は Y）
            var shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            var turn = Input.GetKeyDown(KeyCode.Y) ? 180f
                : shift && Input.GetKeyDown(KeyCode.Comma) ? -15f
                : shift && Input.GetKeyDown(KeyCode.Period) ? 15f : 0f;
            if (turn != 0 && _target != null)
            {
                _front = Mathf.Repeat(_front + turn + 180f, 360f) - 180f;
                if (rememberFront) { PlayerPrefs.SetFloat(_frontKey, _front); PlayerPrefs.Save(); }
                Say($"正面 {_front:F0}°");
            }
            if (Input.GetKeyDown(KeyCode.A))
            {
                Active = !Active;
                if (!Active) RestorePose();
            }
            for (var i = 0; i < 10; i++)
            {
                if (!Input.GetKeyDown(KeyCode.Alpha1 + (i == 9 ? -1 : i))) continue;
                var s = (AvatarState)(i + 1);  // 1 = listen … 0 = done
                SetState(s);
                Say(s.ToString().ToLowerInvariant());
            }
        }

        void LateUpdate()
        {
            if (!Active || _target == null || volume == null) return;
            var t = Time.time - _stateStart;
            var time = Time.time;
            var height = volume.size.y * volume.margin;  // モデルの高さ（箱の座標）
            var k = intensity;

            // 状態ごとの「構え」（なめらかに追いかける）と、時間で決まる「動き」（すぐ足す）
            float lean = 0, roll = 0, lookW = 1, wander = 0, bobAmp = 0.004f, bobHz = 0.25f;
            float hop = 0, spin = 0, pitchKick = 0, rollKick = 0, pop = 0;
            switch (State)
            {
                case AvatarState.Idle:
                    roll = 1.5f * Mathf.Sin(time * 2 * Mathf.PI * 0.12f);
                    break;
                case AvatarState.Listen:
                    lean = 5; bobAmp = 0.003f;
                    break;
                case AvatarState.Think:
                    roll = 7; lean = -3; lookW = 0.3f; wander = 15; bobAmp = 0.003f; bobHz = 0.2f;
                    break;
                case AvatarState.Work:
                    lean = 7; lookW = 0; bobAmp = 0.0025f; bobHz = 3.2f;
                    rollKick = 1.2f * Mathf.Sin(time * 2 * Mathf.PI * 1.6f);
                    break;
                case AvatarState.Read:
                    lean = 9; lookW = 0; bobAmp = 0.002f;
                    wander = 0;
                    rollKick = 0;
                    spin = 9 * Mathf.Sin(time * 2 * Mathf.PI * 0.45f);  // 左右に目を走らせる
                    break;
                case AvatarState.Write:
                    lean = 7; lookW = 0; bobAmp = 0.002f; bobHz = 2f;
                    rollKick = 2.5f * Mathf.Sin(time * 2 * Mathf.PI * 1.1f);
                    break;
                case AvatarState.Nod:
                    lean = 2;
                    pitchKick = 12 * Mathf.Pow(Mathf.Max(0, Mathf.Sin(t * 2 * Mathf.PI * 1.5f)), 2) * Fade(t, 1.3f);
                    break;
                case AvatarState.Happy:
                    hop = 0.07f * Mathf.Abs(Mathf.Sin(t * Mathf.PI * 2.4f)) * Fade(t, 1.8f);
                    rollKick = 6 * Mathf.Sin(t * 2 * Mathf.PI * 1.2f) * Fade(t, 1.8f);
                    break;
                case AvatarState.Surprised:
                    lean = -6;
                    hop = 0.05f * Mathf.Max(0, Mathf.Sin(Mathf.Min(t, 0.4f) / 0.4f * Mathf.PI));
                    pop = 0.05f * Mathf.Exp(-t * 4) ;
                    pitchKick = -6 * Mathf.Exp(-t * 3);
                    break;
                case AvatarState.Call:
                    rollKick = 8 * Mathf.Sin(time * 2 * Mathf.PI * 1.2f);
                    hop = 0.03f * Mathf.Max(0, Mathf.Sin(time * 2 * Mathf.PI * 0.5f)) * Mathf.Max(0, Mathf.Sin(time * 2 * Mathf.PI * 2.5f));
                    break;
                case AvatarState.Done:
                    hop = 0.08f * Mathf.Max(0, Mathf.Sin(Mathf.Clamp01(t / 0.9f) * Mathf.PI));
                    spin = 360f * Smooth(Mathf.Clamp01(t / 0.9f));
                    rollKick = t > 0.9f ? 5 * Mathf.Sin((t - 0.9f) * 2 * Mathf.PI * 1.2f) * Fade(t - 0.9f, 1.3f) : 0;
                    break;
                case AvatarState.Sleep:
                    lean = 12; roll = 4; lookW = 0; bobAmp = 0.006f; bobHz = 0.15f;
                    break;
            }

            // 見ている人の方の角度（箱の床の中心から）
            var pivot = volume.sitOnFloor ? new Vector3(0, -volume.size.y / 2, 0) : Vector3.zero;
            var lookYaw = 0f;
            var cam = Camera.main;
            if (lookAtViewer && cam != null && _target.parent != null)
            {
                var d = _target.parent.InverseTransformPoint(cam.transform.position) - pivot;
                lookYaw = Mathf.Clamp(Mathf.Atan2(-d.x, -d.z) * Mathf.Rad2Deg, -lookLimit, lookLimit);
            }
            if (wander > 0)
                lookYaw = lookYaw * lookW + wander * (Mathf.PerlinNoise(_wanderSeed, time * 0.35f) * 2 - 1);
            else
                lookYaw *= lookW;

            var a = 1 - Mathf.Exp(-Time.deltaTime * 5f);
            _lean = Mathf.Lerp(_lean, lean, a);
            _roll = Mathf.Lerp(_roll, roll, a);
            _look = Mathf.Lerp(_look, lookYaw, a);
            var bob = bobAmp * (0.5f + 0.5f * Mathf.Sin(time * 2 * Mathf.PI * bobHz));
            _lift = Mathf.Lerp(_lift, bob, a);

            // 話している間: 声に合わせて小さく弾み、少しこちらへ乗り出す
            _talk = Mathf.Lerp(_talk, Talk, 1 - Mathf.Exp(-Time.deltaTime * 18f));
            hop += 0.012f * _talk;
            pitchKick += 3f * _talk;

            var yaw = _look + spin;
            var r = Quaternion.AngleAxis(yaw, Vector3.up)
                    * Quaternion.Euler(-(_lean + pitchKick) * k * BodyMotion, 0, (_roll + rollKick) * k * BodyMotion)
                    * Quaternion.AngleAxis(_front, Vector3.up);
            var lift = (_lift + hop) * k * height;
            _target.localPosition = pivot + r * (_basePos - pivot) + Vector3.up * lift;
            _target.localRotation = r * _baseRot;
            _target.localScale = _baseScale * (1 + pop * k);
        }

        static float Fade(float t, float len) => Mathf.Clamp01((len - t) / (len * 0.3f));
        static float Smooth(float x) => x * x * (3 - 2 * x);
    }
}
