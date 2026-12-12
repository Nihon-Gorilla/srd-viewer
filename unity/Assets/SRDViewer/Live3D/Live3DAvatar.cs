using System.IO;
using GaussianSplatting.Runtime;
using Live3D;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// GS のキャラを Live3D（live3d-gs）で動かし、AvatarController の状態に合わせる。
    ///
    /// GS を表示した時、StreamingAssets/Live3D/&lt;asset の名前&gt;.l3d.json があればリグを付ける。
    /// リグは live3d-gs の tools/live3d_rig.py で作る。首振り・まばたき・口パク・髪の揺れを付け、
    /// 体ごと傾ける動き（AvatarController）は弱める。
    /// 待っている間・聞いている間は、よそ見・首かしげ・うなずき・ウインク・にっこりなどの小さな仕草を
    /// ときどき混ぜ、いつも同じ動きの繰り返しに見えないようにする。
    /// リグに上半身・腕の骨（live3d-gs の chest / arm_*）があれば、状態ごとの体の姿勢（前のめり・おじぎ・
    /// 手を振る・ばんざい・寝落ち など）と、伸び・手を振る・肩をすくめる などの体の仕草も付ける。
    /// 既定ではバストアップ（腰から上を箱いっぱい）で映す。U キーで全身と切り替え。
    ///
    /// 台本（ShotDirector の "send": "Live3D:…"）から、状態とは別に足せる動き:
    ///   "Live3D:reach:1"      右手をこちらへそっと伸ばす（0 で戻す。"reach:1:l" なら左手）。指先で空気を確かめるように少し揺れる
    ///   "Live3D:wave:2.5"     2.5 秒こちらへ手を振る
    ///   "Live3D:look:3"       3 秒かけてきょろきょろ見回す（左 → 右 → 正面）
    ///   "Live3D:peek:1"       窓からおそるおそるのぞく（少し下を向き、上目づかい。0 で戻す）
    ///   "Live3D:arms:0"       腕を動かさない（1 で戻す。0.5 なら半分）。腕が崩れやすい GS を撮る時に
    ///   "Live3D:stop"         全部やめる
    /// </summary>
    public class Live3DAvatar : MonoBehaviour, IHeadAnchor
    {
        [Range(0f, 1f)] public float bodyMotion = 0.5f;
        [Tooltip("しゃべっていない時の口の開き（1 = 元の形）")]
        [Range(0f, 1f)] public float restMouth = 0.55f;
        [Tooltip("首の角度の倍率。GS は写っていない所が無いので、大きく動かすと崩れやすい")]
        [Range(0f, 1f)] public float angleScale = 0.6f;
        [Tooltip("首の角度の上限（度）")]
        public float maxAngle = 12f;
        [Tooltip("待機中の仕草の間隔（秒、最小と最大）")]
        public Vector2 gestureInterval = new Vector2(3.5f, 9f);
        [Tooltip("いつも少しだけ揺らぐ首の動きの大きさ（度）")]
        public float microMotion = 2.5f;

        [Tooltip("体（上半身・腕）の動きの倍率。GS は脇の下など写っていない所があるので、大きくすると崩れやすい")]
        [Range(0f, 1.5f)] public float bodyScale = 1f;
        [Tooltip("腕を横・上へ大きく上げる動き（ばんざい・伸び・大きく手を振る）。垂れた髪が腕にかかるキャラでは、" +
                 "腕だけが髪から抜けて崩れるので切っておく")]
        public bool bigArmMotions;
        [Tooltip("bigArmMotions が切れている時の、腕を横へ開く・前腕を上げる角度の上限（度）")]
        public float armLimit = 20f;
        float _armScale = 1f;  // 台本の "Live3D:arms:…"

        [Header("見せ方")]
        [Tooltip("バストアップ: 腰から上を箱の高さいっぱいに映す（腰より下は箱の下に出て、SRD の枠で切れる）。U キーで切り替え")]
        public bool bustUp = true;
        [Tooltip("バストアップの下端を腰（上半身の骨の支点）からどれだけ下にするか（キャラの高さ 1 に対して）")]
        public float bustBelowWaist = 0.08f;
        [Tooltip("上半身の骨が無いリグの時の、バストアップの下端の高さ（キャラの高さ 1 に対して）")]
        public float bustBottomFallback = 0.5f;
        [Tooltip("再生時のカメラが見る顔の中心を、首の支点からどれだけ上にするか（キャラの高さ 1 に対して）")]
        public float faceAboveNeck = 0.08f;
        [Tooltip("バストアップで、左右は頭を箱の真ん中に合わせる。切ると上半身（腰〜首）の真ん中に合わせる")]
        public bool centerOnHead = false;
        [Tooltip("バストアップで、横に傾いた上半身（腰→首の線）を、奥行きの軸のまわりに回してまっすぐ立てる割合。顔の傾きは首の骨で戻す。GS を見る角度は変わらないので画質は落ちない")]
        [Range(0f, 1f)] public float uprightBody = 0f;
        [Tooltip("バストアップで、前かがみの向き（腰→首の線の水平の向き）を見る人の方へ縦の軸のまわりに回す割合。正面の角度がずれた周回動画で、斜めから見えてしまう時に。GS の学習した水平の角度のままなので画質は落ちない")]
        [Range(0f, 1.5f)] public float alignLean = 1f;
        [Tooltip("首を左右へ回して、正面から見た顔をまっすぐこちらへ向ける角度（度、リグの首の yaw に足す）。元の絵の顔が横を向いている時に。body.json の headYaw で決められる")]
        [Range(-60f, 60f)] public float headYaw = 0f;
        [Tooltip("奥行きも頭に寄せる割合（0 = 体の中心、1 = 頭）。窓から乗り出す時、頭が窓の面に来やすくなる")]
        [Range(0f, 1f)] public float headDepthCenter = 0.5f;
        [Tooltip("バストアップで、腰から上を箱の高さの何割にするか。1 未満で頭の上に余白ができ、斜めから見ても頭が箱に収まる")]
        [Range(0.4f, 1f)] public float bustFill = 0.7f;
        [Tooltip("腰より cutDepth だけ下の高さから下の粒を消す（胸の下から垂れる筋のゴミ）。切り抜きはモデルに付くので一緒に動く")]
        public bool cutBelowWaist = true;
        [Tooltip("切る高さを腰からどれだけ下にするか（キャラの高さ 1 に対して）。前に出した前腕・手が残る所まで下げる")]
        public float cutDepth = 0.24f;
        [Tooltip("切る線の上のこの幅にある大きな粒を縦につぶし、線より下へ垂れないようにする（0 で切る）")]
        public float cutSoftBand = 0.12f;
        [Tooltip("つぶす時、縦の広がり（σ）の何倍までを線の上に収めるか")]
        public float cutSoftSigma = 2f;

        enum Gesture
        {
            None, LookAside, Tilt, SmallNod, GlanceUp, Wink, DoubleBlink, Smile, Breath, Shake,
            // 体の仕草（上半身・腕の骨がある時だけ）
            Sway, Bow, Stretch, Wave, Shrug, HandsBehind, Fidget
        }

        /// <summary>上半身と腕の姿勢（度）。breath は 0〜1 の息の量。</summary>
        struct Pose
        {
            public Vector3 body; // x = 前後（- でおじぎ）、y = ひねり、z = 横に傾く
            public float raiseL, raiseR, swingL, swingR, elbowL, elbowR, liftL, liftR, breath;

            public static Pose Lerp(Pose a, Pose b, float k) => new Pose
            {
                body = Vector3.Lerp(a.body, b.body, k),
                raiseL = Mathf.Lerp(a.raiseL, b.raiseL, k), raiseR = Mathf.Lerp(a.raiseR, b.raiseR, k),
                swingL = Mathf.Lerp(a.swingL, b.swingL, k), swingR = Mathf.Lerp(a.swingR, b.swingR, k),
                elbowL = Mathf.Lerp(a.elbowL, b.elbowL, k), elbowR = Mathf.Lerp(a.elbowR, b.elbowR, k),
                liftL = Mathf.Lerp(a.liftL, b.liftL, k), liftR = Mathf.Lerp(a.liftR, b.liftR, k),
                breath = Mathf.Lerp(a.breath, b.breath, k),
            };

            // 右手を振る（side > 0 なら左手）。big = 腕を横から上げて大きく振る、でなければ胸の前で小さく振る
            public void Wave(float side, float amount, float time, float speed = 2.2f, bool big = false)
            {
                float r, l, e, sw;
                var osc = Mathf.Sin(time * 2 * Mathf.PI * speed);
                if (big) { r = 40; l = 95 + 20 * osc; e = 10; sw = 5; }
                else { r = 4; l = 12 + 14 * osc; e = 85; sw = 14; } // ひじを曲げて手を胸の前へ、前腕だけ左右に
                if (side > 0) { raiseL += r * amount; liftL += l * amount; elbowL += e * amount; swingL += sw * amount; }
                else { raiseR += r * amount; liftR += l * amount; elbowR += e * amount; swingR += sw * amount; }
            }
        }

        Pose _pose;
        // 台本から足す動き
        float _reach, _reachGoal, _reachSide = -1f;
        float _peek, _peekGoal;
        float _waveAt = -100f, _waveDur;
        float _lookAt = -100f, _lookDur, _lookBoost;
        Gesture _g, _gLast;
        float _gAt, _gDur, _gNext, _gSide = 1f;
        float _talkBob;

        Live3DRig _rig;
        AvatarController _avatar;
        Vector3 _head, _headComp;
        string _rigPath;
        Vector3 _waist = new Vector3(float.NaN, 0, 0);
        Quaternion _baseLocalRot;
        Vector3 _baseLocalPos;
        bool _baseSaved;
        float _eyes = 1f, _mouth;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        static void Init()
        {
            SplatModels.Created -= OnCreated;
            SplatModels.Created += OnCreated;
        }

        static void OnCreated(GaussianSplatRenderer r, string name)
        {
            var path = Path.Combine(Application.streamingAssetsPath, "Live3D", name + ".l3d.json");
            if (!File.Exists(path))
            {
                Debug.Log($"[SRDViewer] Live3D のリグはありません（{path}）。体ごと動かします");
                return;
            }
            var rig = Live3DRig.Attach(r, path);
            if (rig == null) return;
            rig.lookAtTarget = true;
            r.gameObject.AddComponent<Live3DAvatar>()._rigPath = path;
        }

        void Start()
        {
            _rig = GetComponent<Live3DRig>();
            // SRD では見る人の目の位置（WatcherAnchor、顔の追跡で動く）を見る。Main Camera は SRD の表示に使われず、
            // シーンの既定の位置（0,1,-10）のままなので、それを見ると倒した箱の中では顔が下へ向く
            // Live3DRig は自分の Transform の中で目標の向きを測るが、GS の Transform は z が裏返っている（scale.z < 0）ので、
            // 目標をそのまま渡すと上下・左右が逆になる。箱（DisplayVolume、正面 -z・上 +y）から見た見る人の向きを、
            // リグの中で同じ向きになる点（_lookProxy）に置き直して渡す
            if (_rig != null && _rig.lookTarget == null)
            {
                var watcher = GameObject.Find("WatcherAnchor");
                if (watcher != null)
                {
                    _watcher = watcher.transform;
                    _lookVolume = FindFirstObjectByType<DisplayVolume>();
                    _lookProxy = new GameObject("Live3DLookTarget").transform;
                    _rig.lookTarget = _lookProxy;
                    // SRD は見る人が斜め上（画面に対して 20〜45°）から見るので、首を見る人へまっすぐ向ける
                    _rig.lookWeight = 1f;
                    _rig.lookLimitPitch = 35f;
                    _rig.lookLimitYaw = 35f;
                    var sa = System.Environment.GetCommandLineArgs();
                    var si = System.Array.IndexOf(sa, "-l3d-shot");
                    if (si >= 0 && si + 1 < sa.Length)
                    {
                        var sv = sa[si + 1].Split(',');
                        StartCoroutine(ShotFromFixedCamera(new Vector3(float.Parse(sv[0]), float.Parse(sv[1]), float.Parse(sv[2]))));
                    }
                }
            }
            _avatar = FindFirstObjectByType<AvatarController>();
            if (_avatar != null) _avatar.BodyMotion = bodyMotion;
            _mouth = restMouth;
            ReadWaist();
            ApplyFraming();
            UpdateWaistCut();
        }

        void OnDestroy()
        {
            if (_avatar != null) _avatar.BodyMotion = 1f;
            if (_lookProxy != null) Destroy(_lookProxy.gameObject); // N / P で切り替えるたびに残らないように
            // 次のモデルは箱の中心を見る置き方から始める
            var volume = FindFirstObjectByType<DisplayVolume>();
            if (volume != null && volume.UsesPreviewCamera) volume.ResetPreviewAim();
        }

        /// <summary>
        /// バストアップなら、腰から上が箱の高さに収まる大きさにして、下端を箱の底に合わせる。
        /// 幅・奥行きは見ない（横に広がった髪は画面の端で切れてよい）。切っている時は全身を箱に収める。
        /// </summary>
        // 腰（上半身の骨 chest の支点）の位置をリグのファイルから読む（Live3DRig は高さだけ公開しているため）
        void ReadWaist()
        {
            try
            {
                if (string.IsNullOrEmpty(_rigPath) || !File.Exists(_rigPath)) return;
                var f = JsonUtility.FromJson<RigFile>(File.ReadAllText(_rigPath));
                if (f?.bones == null) return;
                foreach (var b in f.bones)
                    if (b.kind == "chest" && b.pivot != null && b.pivot.Length >= 3) { _waist = new Vector3(b.pivot[0], b.pivot[1], b.pivot[2]); break; }
                // live3d_rig.py は chest の支点を首の真下に置くので、体の傾きは測れない。
                // <名前>.body.json（{"waist":[x,y,z]}、ply の座標で腰の高さの胴の真ん中）があればそちらを使う
                var body = _rigPath.EndsWith(".l3d.json") ? _rigPath.Substring(0, _rigPath.Length - 9) + ".body.json" : null;
                if (body != null && File.Exists(body))
                {
                    var o = JsonUtility.FromJson<BodyFile>(File.ReadAllText(body));
                    if (o?.waist != null && o.waist.Length >= 3) _waist = new Vector3(o.waist[0], o.waist[1], o.waist[2]);
                    if (o != null && o.uprightBody >= 0) uprightBody = o.uprightBody;
                    if (o != null) _headRollExtra = o.headRoll;
                    if (o != null && o.alignLean >= 0) alignLean = o.alignLean;
                    if (o != null && !float.IsNaN(o.headYaw)) headYaw = o.headYaw;
                    if (o != null && o.headDepthCenter >= 0) headDepthCenter = o.headDepthCenter; // 奥行きを頭にどれだけ寄せるか
                    if (o != null) _depthShift = o.depthShift; // 胸像を箱の中で手前（+）・奥（-）へずらす [m]。SRD で顔を画面の面に置くのに使う
                }
            }
            catch (System.Exception e) { Debug.LogWarning($"[SRDViewer] Live3D: リグの腰の位置を読めません: {e.Message}"); }
        }

        [System.Serializable]
        class BodyFile { public float[] waist; public float uprightBody = -1f; public float headRoll; public float alignLean = -1f; public float headYaw = float.NaN; public float headDepthCenter = -1f; public float depthShift; }
        Transform _watcher, _lookProxy;
        DisplayVolume _lookVolume;

        void UpdateLookProxy()
        {
            // 検証用: -l3d-pitch <度> で首の上下を固定（目で追うのを止める）。+ が上を向くかを画像で確かめる
            var args = System.Environment.GetCommandLineArgs();
            var pi = System.Array.IndexOf(args, "-l3d-head");
            if (pi >= 0 && pi + 1 < args.Length && _rig != null)
            {
                var hv = args[pi + 1].Split(',');
                _rig.lookAtTarget = false;
                _rig.headAngles = new Vector3(float.Parse(hv[0]), hv.Length > 1 ? float.Parse(hv[1]) : 0, 0);
                return;
            }
            if (_lookProxy == null || _watcher == null || _rig == null) return;
            var head = transform.TransformPoint(_rig.HeadPivot);
            var rot = _lookVolume != null ? _lookVolume.transform.rotation : Quaternion.identity;
            // 検証用: -l3d-target x,y,z で見る目標を固定する（ワールド座標、m）
            var target = _watcher.position;
            var ti = System.Array.IndexOf(args, "-l3d-target");
            if (ti >= 0 && ti + 1 < args.Length)
            {
                var tv = args[ti + 1].Split(',');
                target = new Vector3(float.Parse(tv[0]), float.Parse(tv[1]), float.Parse(tv[2]));
            }
            var v = Quaternion.Inverse(rot) * (target - head); // 箱の向きで（正面 -z）
            // GS の Transform は z が裏返っていて、リグの首の回転が上下・左右とも見た目と逆になる
            // （-l3d-target と -l3d-shot で、目標の位置に置いた固定カメラから撮って確かめた。上下・左右とも逆）。そのぶん目標の上下・左右を反転して渡す
            if (transform.localToWorldMatrix.determinant < 0) { v.x = -v.x; v.y = -v.y; }
            _lookProxy.position = transform.TransformPoint(_rig.HeadPivot + v);
            if (Time.time - _lookLogAt > 2f)
            {
                _lookLogAt = Time.time;
                var f = typeof(Live3DRig).GetField("_lookSmoothed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var d = transform.InverseTransformPoint(_lookProxy.position) - _rig.HeadPivot;
                Debug.Log($"[Live3DLook] t={Time.time:F1} watcher={_watcher.position:F3} target={target:F3} head={head:F3} v={v:F3} d={d:F3} headAngles={_rig.headAngles:F1} look={f?.GetValue(_rig)}");
            }
        }
        float _lookLogAt = -10f;

        // 検証用: -l3d-shot x,y,z で、決まった位置のカメラから顔を撮って persistentDataPath/l3d_shot.png に書き出す
        // （SRD の目のカメラは見る人の頭で動くので、向きの比べ合いには使えない）
        System.Collections.IEnumerator ShotFromFixedCamera(Vector3 pos)
        {
            yield return new WaitForSeconds(7f);
            var go = new GameObject("L3DShotCam");
            var cam = go.AddComponent<Camera>();
            var head = transform.TransformPoint(_rig.HeadPivot);
            go.transform.position = pos;
            go.transform.LookAt(head);
            cam.fieldOfView = 6f;
            cam.nearClipPlane = 0.01f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.gray;
            var rt = new RenderTexture(512, 512, 24, RenderTextureFormat.ARGB32);
            cam.targetTexture = rt;
            yield return null;
            yield return new WaitForEndOfFrame();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(512, 512, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, 512, 512), 0, 0);
            tex.Apply();
            RenderTexture.active = prev;
            var path = System.IO.Path.Combine(Application.persistentDataPath, "l3d_shot.png");
            System.IO.File.WriteAllBytes(path, tex.EncodeToPNG());
            Debug.Log($"[Live3DLook] shot from {pos:F3} at head {head:F3} -> {path}");
            Destroy(go);
        }

        float _depthShift;
        float _headRollExtra;  // 元の絵の顔の傾きを首でさらに戻す角度（body.json の headRoll、度）

        void ApplyFraming()
        {
            var volume = FindFirstObjectByType<DisplayVolume>();
            var holder = transform.parent;
            var r = GetComponent<GaussianSplatRenderer>();
            if (volume == null || holder == null || r == null || r.m_Asset == null) return;
            if (!_baseSaved) { _baseLocalRot = transform.localRotation; _baseLocalPos = transform.localPosition; _baseSaved = true; }
            transform.localRotation = _baseLocalRot;
            transform.localPosition = _baseLocalPos;
            _headComp = Vector3.zero;
            var min = r.m_Asset.boundsMin;
            var max = r.m_Asset.boundsMax;
            if (!bustUp)
            {
                if (transform.localScale.z < 0) (min.z, max.z) = (-max.z, -min.z);
                var b = new Bounds();
                b.SetMinMax(min, max);
                volume.Fit(holder, b);
            }
            else
            {
                // 置き場所の座標（holder の中、大きさ 1）で測る
                holder.localRotation = Quaternion.identity;
                holder.localScale = Vector3.one;
                holder.localPosition = Vector3.zero;
                Vector3 H(Vector3 p) => holder.InverseTransformPoint(transform.TransformPoint(p));
                var hasHead = _rig.HeadPivot != Vector3.zero;
                var hasWaist = !float.IsNaN(_waist.x);

                // 前かがみの向きを見る人の方（-z）へ（縦の軸のまわりだけ回す）。顔の向きは lookAt に任せる
                if (alignLean > 0 && hasHead && hasWaist)
                {
                    var d = H(_rig.HeadPivot) - H(_waist);
                    if (new Vector2(d.x, d.z).sqrMagnitude > 1e-6f)
                    {
                        var yaw = Mathf.Clamp(Mathf.Atan2(d.x, -d.z) * Mathf.Rad2Deg * alignLean, -90f, 90f);
                        var Y = Quaternion.AngleAxis(yaw, Vector3.up);
                        transform.localRotation = Y * transform.localRotation;
                        transform.localPosition = Y * transform.localPosition;
                        Debug.Log($"[SRDViewer] Live3D: 前かがみの向き {yaw:F1}° を正面に");
                    }
                }

                // 横に傾いた上半身をまっすぐに（奥行きの軸のまわりだけ回す）。顔の傾きは首の骨で戻す
                if (uprightBody > 0 && hasHead && hasWaist)
                {
                    var d = H(_rig.HeadPivot) - H(_waist);
                    var roll = Mathf.Clamp(Mathf.Atan2(d.x, d.y) * Mathf.Rad2Deg * uprightBody, -45f, 45f);
                    var R = Quaternion.AngleAxis(roll, Vector3.forward);
                    transform.localRotation = R * _baseLocalRot;
                    transform.localPosition = R * _baseLocalPos;
                    // 首の骨（モデルの中の座標）で R の逆を掛ける = 顔は元の向きのまま
                    var m = Matrix4x4.TRS(Vector3.zero, _baseLocalRot, transform.localScale);
                    var qm = (m.inverse * Matrix4x4.Rotate(Quaternion.Inverse(R)) * m).rotation;
                    qm.ToAngleAxis(out var ang, out var axis);
                    if (ang > 180f) ang -= 360f;
                    if (!float.IsNaN(axis.x)) { var rv = axis * ang; _headComp = new Vector3(rv.x, rv.y, -rv.z); }
                    _headComp.z += _headRollExtra;
                    Debug.Log($"[SRDViewer] Live3D: 上半身の横の傾き {roll:F1}° をまっすぐに（顔は首で {_headComp.z:F1}° 戻す）");
                }

                // 下端 = 腰より少し下。上端 = 回した後の範囲のいちばん上
                var top = float.NegativeInfinity;
                for (var i = 0; i < 8; i++)
                    top = Mathf.Max(top, H(new Vector3((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y, (i & 4) == 0 ? min.z : max.z)).y);
                var lowest = top;
                for (var i = 0; i < 8; i++)
                    lowest = Mathf.Min(lowest, H(new Vector3((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y, (i & 4) == 0 ? min.z : max.z)).y);
                var unit = Mathf.Abs(transform.lossyScale.y);
                float bottom;
                if (hasWaist) bottom = H(_waist).y - bustBelowWaist * unit;
                else if (!float.IsNaN(_rig.WaistY)) bottom = H(new Vector3(0, _rig.WaistY, 0)).y - bustBelowWaist * unit;
                else bottom = Mathf.Lerp(lowest, top, bustBottomFallback);
                bottom = Mathf.Clamp(bottom, lowest, top - 0.05f * unit);
                var s = volume.margin * volume.size.y * (1 - volume.topSpace) * bustFill / Mathf.Max(top - bottom, 1e-4f);

                var c = H((min + max) / 2);
                var anchor = new Vector3(c.x, bottom, c.z);
                if (hasHead)
                {
                    var head = H(_rig.HeadPivot);
                    // 左右: 上半身の真ん中（腰と首の間）か頭。奥行きは頭に寄せる
                    anchor.x = centerOnHead || !hasWaist ? head.x : H(Vector3.Lerp(_waist, _rig.HeadPivot, 0.5f)).x;
                    anchor.z = Mathf.Lerp(anchor.z, head.z, headDepthCenter);
                }
                holder.localScale = Vector3.one * s;
                holder.localPosition = new Vector3(0, -volume.size.y / 2, -_depthShift) - anchor * s;
            }
            _headComp.y += headYaw;
            if (_avatar != null) _avatar.Rebase(holder.localPosition, holder.localScale);
            // GS は学習した周回の高さ（ほぼ水平）の正面が一番きれいなので、顔の高さを水平に見る位置を定位置にする
            if (!volume.UsesPreviewCamera) return;
            if (bustUp) volume.PlacePreviewCamera(transform.TransformPoint(_rig.HeadPivot + Vector3.up * faceAboveNeck), 0f);
            else volume.ResetPreviewAim();
        }

        /// <summary>顔の中心（首の支点より少し上）のワールド座標と、頭の大きさの目安（半径）。リグが無ければ false。</summary>
        public bool TryGetHead(out Vector3 world, out float radius)
        {
            world = Vector3.zero; radius = 0f;
            if (_rig == null || _rig.HeadPivot == Vector3.zero) return false;
            world = transform.TransformPoint(_rig.HeadPivot + Vector3.up * faceAboveNeck);
            radius = 1.6f * faceAboveNeck * transform.lossyScale.y;
            return true;
        }

        /// <summary>ShotDirector の "send": "Live3D:命令:数" から呼ばれる（DisplayVolume から BroadcastMessage で届く）。</summary>
        public void Live3D(string cmd)
        {
            var p = (cmd ?? "").Split(':');
            float N(int i, float d) =>
                i < p.Length && float.TryParse(p[i], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
            var now = Time.time;
            switch (p[0].Trim().ToLowerInvariant())
            {
                case "reach":
                    if (_rig != null && !_rig.HasArms) Debug.LogWarning("[SRDViewer] Live3D: このリグには腕の骨が無いので reach は効きません（live3d_rig.py で腕を検出できる GS が要る）");
                    _reachGoal = Mathf.Clamp01(N(1, 1f));
                    if (p.Length > 2) _reachSide = p[2].Trim().ToLowerInvariant().StartsWith("l") ? 1f : -1f;
                    break;
                case "wave":
                    if (_rig != null && !_rig.HasArms) Debug.LogWarning("[SRDViewer] Live3D: このリグには腕の骨が無いので wave は効きません");
                    _waveAt = now; _waveDur = Mathf.Max(0.5f, N(1, 2.5f)); break;
                case "look": _lookAt = now; _lookDur = Mathf.Max(0.5f, N(1, 3f)); break;
                case "peek": _peekGoal = Mathf.Clamp01(N(1, 1f)); break;
                case "arms": _armScale = Mathf.Clamp01(N(1, 1f)); break;
                case "stop":
                    _reachGoal = _peekGoal = 0; _waveAt = _lookAt = -100f;
                    break;
                default: Debug.LogWarning($"[SRDViewer] Live3D: 知らない命令 {cmd}"); break;
            }
        }

        // 台本の動きの間は、ときどきの仕草を混ぜない（手を伸ばしている時に別の手振りが入らないよう）
        bool ScriptedBusy(float time) =>
            _reach > 0 || _reachGoal > 0 || _peek > 0 || _peekGoal > 0 ||
            time - _waveAt < _waveDur || time - _lookAt < _lookDur;

        // 台本から足す動き（状態の姿勢の上に重ねる）
        void ApplyScripted(float time, ref float pitch, ref float yaw, ref float roll, ref float look, ref float eyes, ref Pose p)
        {
            var dt = Time.deltaTime;
            _reach = Mathf.MoveTowards(_reach, _reachGoal, dt / 1.2f);
            _peek = Mathf.MoveTowards(_peek, _peekGoal, dt / 0.8f);
            var r = _reach * _reach * (3 - 2 * _reach);
            if (r > 0)
            {
                // 腕を前へ（ひじは少しだけ曲げる）。指先で空気を確かめるように前腕が小さく揺れる
                var feel = Mathf.Sin(time * 2 * Mathf.PI * 0.9f) * r;
                if (_reachSide > 0) { p.swingL += 50 * r; p.elbowL += 18 * r + 8 * feel; p.raiseL -= 2 * r; p.liftL += 5 * feel; }
                else { p.swingR += 50 * r; p.elbowR += 18 * r + 8 * feel; p.raiseR -= 2 * r; p.liftR += 5 * feel; }
                p.body.x -= 3 * r;            // 少し前へ
                p.body.z += 2 * r * -_reachSide;
                pitch -= 5 * r;               // 手の先を見る
                yaw += 6 * r * -_reachSide;
                look *= 1 - 0.8f * r;
            }
            if (_peek > 0)
            {
                // おそるおそる: 首をすくめ、少し下を向いて上目づかい
                var k = _peek * _peek * (3 - 2 * _peek);
                pitch -= 8 * k; roll += 5 * k; eyes *= 1 + 0.08f * k;
                p.raiseL -= 3 * k; p.raiseR -= 3 * k; p.breath = Mathf.Max(p.breath, 0.3f * k);
            }
            _lookBoost = 0;
            var lu = (time - _lookAt) / _lookDur;
            if (lu >= 0 && lu < 1)
            {
                // 左 → 右 → 正面。目も一緒に動くので、こちらを見る重みは下げる
                var e = Env(lu, 0.15f);
                yaw += 30 * Mathf.Sin(lu * 2 * Mathf.PI) * e;
                pitch += 6 * Mathf.Sin(lu * 4 * Mathf.PI) * e;
                p.body.y += 10 * Mathf.Sin(lu * 2 * Mathf.PI) * e;  // 体ごと少しひねる
                _lookBoost = e;
                look *= 1 - 0.85f * e;
            }
            var wu = (time - _waveAt) / _waveDur;
            if (wu >= 0 && wu < 1) p.Wave(-1, Env(wu, 0.2f), time, 2.4f, bigArmMotions);
        }

        static float Fade(float t, float len) => Mathf.Clamp01((len - t) / 0.3f);

        // 0→1→0 のなだらかな山（入り・抜きを ease で）
        static float Env(float u, float edge = 0.25f) =>
            Mathf.SmoothStep(0, 1, Mathf.Clamp01(u / edge)) * Mathf.SmoothStep(0, 1, Mathf.Clamp01((1 - u) / edge));

        static bool AllowsGestures(AvatarState s) =>
            s == AvatarState.Idle || s == AvatarState.Listen || s == AvatarState.Call || s == AvatarState.Happy || s == AvatarState.Done;

        void PickGesture(AvatarState s, bool talking, float time)
        {
            // 聞いている・話している間は控えめな仕草だけ
            bool body = _rig.HasBody, arms = _rig.HasArms;
            var pool = new System.Collections.Generic.List<Gesture>();
            if (talking || s == AvatarState.Listen)
            {
                pool.AddRange(new[] { Gesture.SmallNod, Gesture.Tilt, Gesture.SmallNod, Gesture.Smile });
                if (body) pool.Add(Gesture.Sway);
                if (arms && talking) pool.Add(Gesture.Shrug);
            }
            else
            {
                pool.AddRange(new[] { Gesture.LookAside, Gesture.Tilt, Gesture.SmallNod, Gesture.GlanceUp, Gesture.Wink,
                                      Gesture.DoubleBlink, Gesture.Smile, Gesture.Breath, Gesture.LookAside, Gesture.Shake });
                if (body) pool.AddRange(new[] { Gesture.Sway, Gesture.Bow });
                if (arms) pool.AddRange(new[] { Gesture.Wave, Gesture.Shrug, Gesture.HandsBehind, Gesture.Fidget });
                if (arms && bigArmMotions) pool.Add(Gesture.Stretch);
            }
            var g = pool[Random.Range(0, pool.Count)];
            if (g == _gLast) g = pool[Random.Range(0, pool.Count)]; // 同じ仕草が続きにくく
            _g = _gLast = g;
            _gAt = time;
            _gSide = Random.value < 0.5f ? -1f : 1f;
            _gDur = g switch
            {
                Gesture.LookAside => Random.Range(1.8f, 3f),
                Gesture.Tilt => Random.Range(1.6f, 2.6f),
                Gesture.SmallNod => 0.9f,
                Gesture.GlanceUp => Random.Range(1.5f, 2.2f),
                Gesture.Wink => 0.8f,
                Gesture.DoubleBlink => 0.6f,
                Gesture.Smile => Random.Range(1.8f, 2.8f),
                Gesture.Breath => 2.6f,
                Gesture.Shake => 1.0f,
                Gesture.Sway => Random.Range(2.5f, 4f),
                Gesture.Bow => 2.0f,
                Gesture.Stretch => 3.2f,
                Gesture.Wave => Random.Range(2.2f, 3f),
                Gesture.Shrug => 1.4f,
                Gesture.HandsBehind => Random.Range(3f, 5f),
                Gesture.Fidget => Random.Range(2f, 3f),
                _ => 1f,
            };
            var gap = talking ? 0.6f : 1f;
            _gNext = time + _gDur + Random.Range(gestureInterval.x, gestureInterval.y) * gap;
        }

        // 仕草の分（首の角度、左右の目、口、視線の重み）を足し込む
        void ApplyGesture(float time, ref float pitch, ref float yaw, ref float roll, ref float eyeL, ref float eyeR,
                          ref float mouth, ref float look, ref Pose p)
        {
            if (_g == Gesture.None) return;
            var u = (time - _gAt) / _gDur;
            if (u >= 1) { _g = Gesture.None; return; }
            var e = Env(u);
            switch (_g)
            {
                case Gesture.LookAside:
                    yaw += 16 * _gSide * e; pitch -= 2 * e; look *= 1 - e; // 目も一緒によそを見る
                    break;
                case Gesture.Tilt:
                    roll += 10 * _gSide * e;
                    break;
                case Gesture.SmallNod:
                    pitch -= 9 * Mathf.Pow(Mathf.Max(0, Mathf.Sin(u * 2 * Mathf.PI * 1.5f)), 2);
                    break;
                case Gesture.GlanceUp:
                    pitch += 9 * e; yaw += 6 * _gSide * e; roll += 4 * _gSide * e; look *= 1 - e; mouth = Mathf.Lerp(mouth, 0.3f, e);
                    break;
                case Gesture.Wink:
                {
                    var w = Mathf.Sin(Mathf.Clamp01(u / 0.6f) * Mathf.PI); // 片目を閉じて開ける
                    if (_gSide > 0) eyeL *= 1 - w; else eyeR *= 1 - w;
                    roll += 6 * _gSide * e; mouth = Mathf.Lerp(mouth, 0.85f, e);
                    break;
                }
                case Gesture.DoubleBlink:
                {
                    var b = Mathf.Abs(Mathf.Sin(u * 2 * Mathf.PI));
                    eyeL *= 1 - b; eyeR *= 1 - b;
                    break;
                }
                case Gesture.Smile:
                    mouth = Mathf.Lerp(mouth, 0.9f, e); eyeL *= 1 - 0.3f * e; eyeR *= 1 - 0.3f * e; pitch += 3 * e;
                    roll += 4 * _gSide * e;
                    break;
                case Gesture.Breath: // 大きく息を吸って吐く
                    pitch += 7 * Mathf.Sin(u * Mathf.PI) - 4 * Mathf.Sin(Mathf.Clamp01((u - 0.5f) * 2) * Mathf.PI);
                    eyeL *= 1 - 0.25f * e; eyeR *= 1 - 0.25f * e;
                    p.breath += 1.5f * Mathf.Sin(Mathf.Clamp01(u * 1.6f) * Mathf.PI);
                    p.body.x += 2 * Mathf.Sin(u * Mathf.PI);
                    p.raiseL += 4 * e; p.raiseR += 4 * e;
                    break;
                case Gesture.Sway: // 体を左右にゆらゆら
                {
                    var w = Mathf.Sin(u * 2 * Mathf.PI * 1.5f) * e;
                    p.body.z += 4 * w; p.body.y += 3 * w; roll -= 3 * w;
                    p.swingL -= 4 * w; p.swingR += 4 * w;
                    break;
                }
                case Gesture.Bow: // ぺこり
                {
                    var b = Env(u, 0.3f);
                    p.body.x -= 14 * b; pitch -= 8 * b; look *= 1 - b;
                    p.swingL += 6 * b; p.swingR += 6 * b; p.elbowL += 10 * b; p.elbowR += 10 * b;
                    eyeL *= 1 - 0.5f * b; eyeR *= 1 - 0.5f * b;
                    break;
                }
                case Gesture.Stretch: // 両手を上げて伸び
                {
                    var b = Env(u, 0.35f);
                    p.raiseL += 70 * b; p.raiseR += 70 * b; p.liftL += 70 * b; p.liftR += 70 * b;
                    p.body.x += 6 * b; pitch += 8 * b; eyeL *= 1 - 0.8f * b; eyeR *= 1 - 0.8f * b;
                    p.breath += b; mouth = Mathf.Lerp(mouth, 1.0f, b);
                    p.body.z += 3 * Mathf.Sin(u * 2 * Mathf.PI) * b;
                    break;
                }
                case Gesture.Wave: // こちらへ手を振る
                    p.Wave(_gSide, e, time, 2.4f, bigArmMotions);
                    roll += 5 * _gSide * e; mouth = Mathf.Lerp(mouth, 0.9f, e); pitch += 2 * e;
                    p.body.z -= 2 * _gSide * e;
                    break;
                case Gesture.Shrug: // 肩をすくめる
                {
                    var b = Env(u, 0.3f);
                    p.raiseL += 12 * b; p.raiseR += 12 * b; p.elbowL += 55 * b; p.elbowR += 55 * b;
                    p.liftL += 25 * b; p.liftR += 25 * b; roll += 6 * _gSide * b; pitch -= 2 * b;
                    p.breath += 0.6f * b;
                    break;
                }
                case Gesture.HandsBehind: // 手を後ろで組んで少しのけぞる
                {
                    var b = Env(u, 0.2f);
                    p.swingL -= 18 * b; p.swingR -= 18 * b; p.raiseL -= 3 * b; p.raiseR -= 3 * b;
                    p.body.x += 3 * b; p.body.z += 2 * Mathf.Sin(time * 1.3f) * b; pitch += 3 * b;
                    break;
                }
                case Gesture.Fidget: // 手を前で合わせてもじもじ
                {
                    var b = Env(u, 0.25f);
                    var w = Mathf.Sin(time * 2 * Mathf.PI * 1.2f) * b;
                    p.swingL += 14 * b; p.swingR += 14 * b; p.elbowL += 45 * b + 6 * w; p.elbowR += 45 * b - 6 * w;
                    p.raiseL -= 6 * b; p.raiseR -= 6 * b; p.body.y += 3 * w; pitch -= 4 * b; roll += 4 * _gSide * b;
                    break;
                }
                case Gesture.Shake: // 小さく首を振る
                    yaw += 8 * Mathf.Sin(u * 2 * Mathf.PI * 2) * e;
                    break;
            }
        }

        // 腰より下を消す切り抜き（反転した箱）。最初に当たった切り抜きで決まるので、いつも m_Cutouts の先頭に置く
        void UpdateWaistCut()
        {
            var r = GetComponent<GaussianSplatRenderer>();
            if (r == null) return;
            var list = r.m_Cutouts ?? new GaussianCutout[0];
            var y = !float.IsNaN(_waist.x) ? _waist.y : _rig != null && !float.IsNaN(_rig.WaistY) ? _rig.WaistY : float.NaN;
            if (!cutBelowWaist || float.IsNaN(y))
            {
                r.m_SoftFloor = Vector4.zero;
                if (_waistCut != null && System.Array.IndexOf(list, _waistCut) >= 0)
                    r.m_Cutouts = System.Array.FindAll(list, c => c != _waistCut);
                return;
            }
            if (_waistCut == null)
            {
                var go = new GameObject("WaistCut");
                go.transform.SetParent(transform, false);
                _waistCut = go.AddComponent<GaussianCutout>();
                _waistCut.m_Type = GaussianCutout.Type.Box;
                _waistCut.m_Invert = true;
            }
            // モデルの座標（ply、高さ 1）で、切る高さより下を大きな箱で覆う
            const float e = 10f;
            _waistCut.transform.localPosition = new Vector3(0, y - cutDepth - e, 0);
            r.m_SoftFloor = new Vector4(y - cutDepth, cutSoftBand, cutSoftSigma, cutSoftBand > 0 ? 1 : 0);
            _waistCut.transform.localRotation = Quaternion.identity;
            _waistCut.transform.localScale = Vector3.one * e;
            if (list.Length > 0 && list[0] == _waistCut) return;
            var rest = System.Array.FindAll(list, c => c != _waistCut);
            var next = new GaussianCutout[rest.Length + 1];
            next[0] = _waistCut;
            rest.CopyTo(next, 1);
            r.m_Cutouts = next;
        }
        GaussianCutout _waistCut;

        void Update()
        {
            UpdateLookProxy();
            UpdateWaistCut();  // DimensionWindow・GsShotFx が m_Cutouts を作り直しても先頭に戻す
            if (_rig == null || _avatar == null) return;
            if (Input.GetKeyDown(KeyCode.U))
            {
                bustUp = !bustUp;
                ApplyFraming();
            }
            var s = _avatar.State;
            var t = _avatar.StateTime;
            var time = Time.time;

            // 首: x = 上下（+ で上）、y = 左右、z = かしげ
            float pitch = 0, yaw = 0, roll = 0, look = 1, eyes = 1, mouth = restMouth;
            var p = new Pose();
            float breathRate = 16f, breathDepth = 1f;
            switch (s)
            {
                case AvatarState.Idle:
                    roll = 2 * Mathf.Sin(time * 0.7f);
                    pitch = 1.5f * Mathf.Sin(time * 0.5f);
                    // 体もゆっくり重心を移し、腕は振り子のように少し遅れて揺れる
                    p.body.z = 1.5f * Mathf.Sin(time * 0.4f);
                    p.body.y = 1.5f * Mathf.Sin(time * 0.31f + 1f);
                    p.swingL = p.swingR = 2f * Mathf.Sin(time * 0.4f - 0.8f);
                    p.raiseL = p.raiseR = 2f;
                    break;
                case AvatarState.Listen:
                    // かしげる向きは聞き始めごとに変える
                    roll = 8 * (Mathf.Repeat(Mathf.Floor(time - t), 2) < 1 ? 1 : -1); pitch = -3;
                    // 少し前のめりで、手を前で軽く合わせる
                    p.body.x = -4; p.body.z = -roll * 0.25f;
                    p.swingL = p.swingR = 10; p.elbowL = p.elbowR = 35; p.raiseL = p.raiseR = -4;
                    break;
                case AvatarState.Think:
                    roll = 12; pitch = 6; look = 0.2f;
                    yaw = 18 * (Mathf.PerlinNoise(3.1f, time * 0.3f) * 2 - 1);
                    mouth = 0.15f;
                    // 体を少しひねり、右手をあごの方へ
                    p.body.z = 3; p.body.y = yaw * 0.2f; p.body.x = 2;
                    p.swingR = 22; p.elbowR = 95; p.raiseR = -6;
                    p.swingL = 8; p.elbowL = 30;
                    break;
                case AvatarState.Work:
                    pitch = -14; look = 0;
                    roll = 2 * Mathf.Sin(time * 3f);
                    eyes = 0.8f;
                    // 前かがみで手元を細かく動かす（キーを打つ）
                    p.body.x = -6;
                    p.swingL = p.swingR = 18;
                    p.elbowL = 55 + 5 * Mathf.Sin(time * 11f);
                    p.elbowR = 55 + 5 * Mathf.Sin(time * 13f + 1f);
                    break;
                case AvatarState.Read:
                    pitch = -18; look = 0;
                    yaw = 8 * Mathf.Sin(time * 2 * Mathf.PI * 0.45f);
                    eyes = 0.75f;
                    // 本を持つように両手を前へ
                    p.body.x = -5; p.body.y = yaw * 0.15f;
                    p.swingL = p.swingR = 20; p.elbowL = p.elbowR = 75; p.raiseL = p.raiseR = -5;
                    break;
                case AvatarState.Write:
                    pitch = -16; look = 0; roll = 4;
                    eyes = 0.8f;
                    // 右手でペンを動かす
                    p.body.x = -7; p.body.z = 2;
                    p.swingR = 24; p.elbowR = 60 + 6 * Mathf.Sin(time * 7f); p.liftR = 6 * Mathf.Sin(time * 4.3f);
                    p.swingL = 15; p.elbowL = 50;
                    break;
                case AvatarState.Nod:
                {
                    var nod = Mathf.Pow(Mathf.Max(0, Mathf.Sin(t * 2 * Mathf.PI * 1.5f)), 2) * Fade(t, 1.3f);
                    pitch = -18 * nod;
                    p.body.x = -4 * nod; // 体も少し一緒に
                    break;
                }
                case AvatarState.Happy:
                    pitch = 6; mouth = 1f;
                    roll = 8 * Mathf.Sin(t * Mathf.PI * 2.4f);
                    // 体を弾ませて、両手を胸の前で小さく振る
                    p.body.z = 3 * Mathf.Sin(t * Mathf.PI * 2.4f); p.body.x = 3;
                    p.swingL = p.swingR = 12; p.elbowL = p.elbowR = 70;
                    p.liftL = p.liftR = 10 + 8 * Mathf.Sin(t * Mathf.PI * 4.8f);
                    p.breath = 0.5f;
                    break;
                case AvatarState.Done:
                {
                    pitch = 6; mouth = 1f;
                    roll = 8 * Mathf.Sin(t * Mathf.PI * 2.4f);
                    // ばんざい（大きい動きが切れている時は胸の前で両手をぐっ）→ 片手を振る
                    var up = Env(Mathf.Clamp01(t / 1.6f), 0.3f);
                    if (bigArmMotions) { p.raiseL = p.raiseR = 75 * up; p.liftL = p.liftR = 55 * up; }
                    else { p.swingL = p.swingR = 16 * up; p.elbowL = p.elbowR = 95 * up; p.raiseL = p.raiseR = -4 * up; }
                    p.body.x = 4 * up + 2;
                    if (t > 1.6f) p.Wave(1, Mathf.Clamp01((t - 1.6f) / 0.4f), time, 2.2f, bigArmMotions);
                    p.body.z = 2 * Mathf.Sin(t * Mathf.PI * 2.4f);
                    break;
                }
                case AvatarState.Surprised:
                {
                    pitch = 10 * Mathf.Exp(-t * 2); eyes = 1.15f; mouth = 1.2f;
                    // びくっとのけぞり、手が上がる
                    var j = Mathf.Exp(-t * 1.5f);
                    p.body.x = 6 * j; p.breath = 1.2f * j;
                    p.raiseL = p.raiseR = 18 * j; p.elbowL = p.elbowR = 50 * j; p.swingL = p.swingR = 10 * j;
                    break;
                }
                case AvatarState.Call:
                    roll = 6 + 4 * Mathf.Sin(time * 2 * Mathf.PI * 1f); mouth = 0.9f;
                    // 手を振って呼ぶ
                    p.Wave(-1, 1, time, 2.6f, bigArmMotions);
                    p.body.z = 2; p.body.x = 2;
                    break;
                case AvatarState.Sleep:
                    pitch = -24 + 2 * Mathf.Sin(time * 2 * Mathf.PI * 0.22f); // 寝息
                    roll = 12; look = 0; eyes = 0f; mouth = 0.1f;
                    // こっくり: 上半身も前に落ち、腕は力が抜けて前へ垂れる。呼吸はゆっくり深く
                    p.body.x = -9 + 1.5f * Mathf.Sin(time * 2 * Mathf.PI * 0.22f); p.body.z = 4;
                    p.swingL = p.swingR = 6; p.raiseL = p.raiseR = -2;
                    breathRate = 9f; breathDepth = 1.6f;
                    break;
            }

            var talk = _avatar.Talk;
            var talking = talk > 0.02f;
            if (s != AvatarState.Sleep)
            {
                // いつも少しだけ揺らぐ（同じ周期の繰り返しに見えないよう Perlin ノイズ）
                yaw += microMotion * (Mathf.PerlinNoise(0.3f, time * 0.23f) * 2 - 1);
                pitch += microMotion * 0.7f * (Mathf.PerlinNoise(5.7f, time * 0.19f) * 2 - 1);
                roll += microMotion * 0.6f * (Mathf.PerlinNoise(9.2f, time * 0.17f) * 2 - 1);
                // 話している間は声に合わせて少し頭が動く
                _talkBob = Mathf.Lerp(_talkBob, talking ? Mathf.Clamp01(talk * 1.5f) : 0, 1 - Mathf.Exp(-Time.deltaTime * 8f));
                pitch += 3f * _talkBob * Mathf.Sin(time * 2 * Mathf.PI * 2.2f);
                yaw += 2f * _talkBob * Mathf.Sin(time * 2 * Mathf.PI * 0.7f);
            }
            ApplyScripted(time, ref pitch, ref yaw, ref roll, ref look, ref eyes, ref p);
            float eyeL = 1, eyeR = 1;
            if (AllowsGestures(s) && !ScriptedBusy(time))
            {
                if (_g == Gesture.None && time >= _gNext) PickGesture(s, talking, time);
                ApplyGesture(time, ref pitch, ref yaw, ref roll, ref eyeL, ref eyeR, ref mouth, ref look, ref p);
            }
            else
            {
                _g = Gesture.None;
                _gNext = Mathf.Max(_gNext, time + 1.5f); // 状態が戻ってすぐには仕草をしない
            }

            var k = 1 - Mathf.Exp(-Time.deltaTime * 6f);
            var want = Vector3.ClampMagnitude(new Vector3(pitch, yaw, roll) * angleScale, maxAngle * (1 + 0.7f * _lookBoost));  // 見回す間だけ首の上限をゆるめる
            _head = Vector3.Lerp(_head, want, k);
            _eyes = Mathf.Lerp(_eyes, eyes, k);
            // 話している間は声の大きさで口を開ける
            var target = talking ? Mathf.Lerp(0.2f, 1.15f, Mathf.Clamp01(talk * 1.5f)) : mouth;
            _mouth = Mathf.Lerp(_mouth, target, 1 - Mathf.Exp(-Time.deltaTime * 18f));

            _rig.headAngles = _head + _headComp;
            _rig.lookWeight = 0.4f * look;
            _rig.lookLimitYaw = 20f;
            _rig.lookLimitPitch = 10f;
            // まばたき・ウインクは速いので、なめらかにせずそのまま掛ける
            _rig.eyeOpenL = _eyes * eyeL;
            _rig.eyeOpenR = _eyes * eyeR;
            _rig.autoBlink = s != AvatarState.Sleep && _g != Gesture.Wink && _g != Gesture.DoubleBlink;
            // 表情付きのリグは 0 が閉じた口なので、しゃべっていない時の口（restMouth）を 0 に合わせる
            _rig.mouthOpen = _rig.HasExpr ? Mathf.Clamp01((_mouth - restMouth) / (1f - restMouth)) : _mouth;

            // 体・腕（リグに骨がある時だけ効く）。話している間は手が少し動く
            if (talking)
            {
                var w = _talkBob;
                p.elbowL += 12 * w * (0.5f + 0.5f * Mathf.Sin(time * 2 * Mathf.PI * 0.8f));
                p.elbowR += 12 * w * (0.5f + 0.5f * Mathf.Sin(time * 2 * Mathf.PI * 0.6f + 2f));
                p.swingL += 5 * w; p.swingR += 5 * w;
            }
            // 体は首よりゆっくり、腕は手振りが鈍らない程度に速く追う
            var kb = 1 - Mathf.Exp(-Time.deltaTime * 4f);
            var ka = 1 - Mathf.Exp(-Time.deltaTime * 12f);
            var sm = Pose.Lerp(_pose, p, ka);
            sm.body = Vector3.Lerp(_pose.body, p.body, kb);
            _pose = sm;
            _rig.bodyAngles = Vector3.ClampMagnitude(_pose.body * bodyScale, 18f);
            _rig.breath = Mathf.Clamp(_pose.breath, 0, 2);
            _rig.breathRate = breathRate;
            _rig.breathDepth = breathDepth;
            if (!bigArmMotions)
            {
                _pose.raiseL = Mathf.Min(_pose.raiseL, armLimit); _pose.raiseR = Mathf.Min(_pose.raiseR, armLimit);
                _pose.liftL = Mathf.Min(_pose.liftL, armLimit * 1.5f); _pose.liftR = Mathf.Min(_pose.liftR, armLimit * 1.5f);
            }
            var armK = bodyScale * _armScale;
            _rig.armRaiseL = _pose.raiseL * armK; _rig.armRaiseR = _pose.raiseR * armK;
            _rig.armSwingL = _pose.swingL * armK; _rig.armSwingR = _pose.swingR * armK;
            _rig.elbowL = _pose.elbowL * armK; _rig.elbowR = _pose.elbowR * armK;
            _rig.forearmLiftL = _pose.liftL * armK; _rig.forearmLiftR = _pose.liftR * armK;
        }
    }
}
