using System.Collections.Generic;
using UniVRM10;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// VRM の体を AvatarController の状態に合わせて骨と表情で動かす（アニメーションのファイルは使わない）。
    ///
    /// UniVRM の ControlRig（骨の向きを T ポーズ = 回転なし・ワールドの軸にそろえた操作用の骨）を Update で動かす。
    /// Vrm10Instance が LateUpdate でそれを本当の骨に写す。下の角度は「体の前 = +Z、体の右 = +X」で書き、
    /// UniVRM の ControlRig（体の前 = -Z）へは Y 軸 180° で読み替える（2026-10-31 に実機で確認）。
    /// まばたき・口パク（声の大きさ）・喜ぶ / 驚く の表情も付ける。体ごと傾ける動き（AvatarController）は弱める。
    /// </summary>
    public class VrmRig : MonoBehaviour
    {
        [Range(0f, 1f)] public float bodyMotion = 0.3f;
        public float lookLimitYaw = 45f, lookLimitPitch = 25f;
        [Tooltip("ControlRig の中で体が -Z を向いている（UniVRM の既定）")]
        public bool rigFacesMinusZ = true;
        [Tooltip("首を向ける先。空なら SRD の見る人の目（WatcherAnchor）、無ければ Main Camera")]
        public Transform lookTarget;
        [Tooltip("見る人を首で追うか（RikoStage の L で切り替え）")]
        public bool lookAtViewer = true;
        /// <summary>外から足す表情（リコの本体の感情・動作。名前は happy / angry / sad / relaxed / surprised、0〜1）。RikoLink が入れる</summary>
        public readonly System.Collections.Generic.Dictionary<string, float> moodExpr = new System.Collections.Generic.Dictionary<string, float>();
        float _angry, _sad, _relaxed;
        Vector3? _testTarget;  // -vrm-target x,y,z（検証用: 首を向ける先をワールドの点に固定）
        static readonly Quaternion Turn = Quaternion.Euler(0, 180, 0);

        Vrm10Instance _vrm;
        AvatarController _avatar;
        readonly Dictionary<HumanBodyBones, (Transform t, Quaternion rest)> _bones = new Dictionary<HumanBodyBones, (Transform, Quaternion)>();
        readonly Dictionary<HumanBodyBones, Quaternion> _current = new Dictionary<HumanBodyBones, Quaternion>();
        float _blinkAt, _blink, _happy, _surprised, _aa;
        Vector2 _look;

        static readonly HumanBodyBones[] Used =
        {
            HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.Neck, HumanBodyBones.Head,
            HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand,
            HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand,
        };

        void Start()
        {
            _vrm = GetComponent<Vrm10Instance>();
            _avatar = FindFirstObjectByType<AvatarController>();
            if (_avatar != null) _avatar.BodyMotion = bodyMotion;
            var rig = _vrm != null && _vrm.Runtime != null ? _vrm.Runtime.ControlRig : null;
            if (rig == null)
            {
                Debug.LogWarning("[SRDViewer] VRM の ControlRig がありません。骨は動かさず体ごと動かします");
                enabled = false;
                return;
            }
            foreach (var b in Used)
            {
                var t = rig.GetBoneTransform(b);
                if (t != null) _bones[b] = (t, t.localRotation);
            }
            _blinkAt = Time.time + Random.Range(2f, 5f);
            FindSwapExpressions();
            if (lookTarget == null)
            {
                var w = GameObject.Find("WatcherAnchor");
                if (w != null) lookTarget = w.transform;
            }
            var tv = ArgVec("-vrm-target");
            if (tv.HasValue) _testTarget = tv;
            var sv = ArgVec("-vrm-shot");
            if (sv.HasValue) StartCoroutine(ShotFromFixedCamera(sv.Value));
        }

        static Vector3? ArgVec(string name)
        {
            var a = System.Environment.GetCommandLineArgs();
            var i = System.Array.IndexOf(a, name);
            if (i < 0 || i + 1 >= a.Length) return null;
            var v = a[i + 1].Split(',');
            var c = System.Globalization.CultureInfo.InvariantCulture;
            return new Vector3(float.Parse(v[0], c), float.Parse(v[1], c), float.Parse(v[2], c));
        }

        /// <summary>検証用: 7 秒後に pos に置いたカメラから頭を撮り、persistentDataPath/vrm_shot.png に書く。
        /// 目標（-vrm-target）と同じ所から撮ると、首の向きが合っていれば正面の顔が写る。</summary>
        System.Collections.IEnumerator ShotFromFixedCamera(Vector3 pos)
        {
            yield return new WaitForSeconds(7f);
            if (!_bones.TryGetValue(HumanBodyBones.Head, out var head)) yield break;
            var go = new GameObject("VrmShotCam");
            var cam = go.AddComponent<Camera>();
            go.transform.position = pos;
            go.transform.LookAt(head.t.position + Vector3.up * 0.004f);
            cam.fieldOfView = 2.5f;
            cam.nearClipPlane = 0.01f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.gray;
            var rt = new RenderTexture(512, 512, 24, RenderTextureFormat.ARGB32);
            cam.targetTexture = rt;
            cam.Render();
            RenderTexture.active = rt;
            var tex = new Texture2D(512, 512, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, 512, 512), 0, 0);
            tex.Apply();
            RenderTexture.active = null;
            var path = System.IO.Path.Combine(Application.persistentDataPath, "vrm_shot.png");
            System.IO.File.WriteAllBytes(path, tex.EncodeToPNG());
            Debug.Log($"[VrmRig] shot {path} from {pos} head {head.t.position} look {_look}");
            Destroy(go);
        }

        void OnDestroy()
        {
            if (_avatar != null) _avatar.BodyMotion = 1f;
        }

        // 腕: down = T ポーズから下ろす角度、fwd = 前へ出す角度、elbow = 肘を前へ曲げる角度、raise = 肘から先を上へ曲げる角度
        struct Arm { public float down, fwd, elbow, raise; }

        void Update()
        {
            if (_avatar == null || _vrm == null) return;
            var s = _avatar.State;
            var t = _avatar.StateTime;
            var time = Time.time;
            var talk = _avatar.Talk;

            var left = new Arm { down = 72, fwd = 6, elbow = 12 };
            var right = new Arm { down = 72, fwd = 6, elbow = 12 };
            float headPitch = 0, headRoll = 0, headYawAdd = 0, chestPitch = 0, lookW = 1;
            float happy = 0, surprised = 0;
            var breath = Mathf.Sin(time * 2 * Mathf.PI * 0.25f);

            switch (s)
            {
                case AvatarState.Idle:
                    headRoll = 2 * Mathf.Sin(time * 0.7f);
                    break;
                case AvatarState.Listen:
                    headRoll = 7; headPitch = 4; chestPitch = 3;
                    break;
                case AvatarState.Think:
                    headRoll = 12; headPitch = -6; lookW = 0.2f;
                    headYawAdd = 18 * (Mathf.PerlinNoise(3.1f, time * 0.3f) * 2 - 1);
                    right = new Arm { down = 70, fwd = 35, elbow = 120 };  // 手をあごへ
                    break;
                case AvatarState.Work:
                    headPitch = 14; lookW = 0;
                    left = right = new Arm { down = 70, fwd = 30, elbow = 65 };
                    left.elbow += 4 * Mathf.Sin(time * 2 * Mathf.PI * 7f);
                    right.elbow += 4 * Mathf.Sin(time * 2 * Mathf.PI * 7f + 1.7f);
                    break;
                case AvatarState.Read:
                    headPitch = 20; lookW = 0;
                    headYawAdd = 8 * Mathf.Sin(time * 2 * Mathf.PI * 0.45f);
                    left = right = new Arm { down = 65, fwd = 25, elbow = 85 };
                    break;
                case AvatarState.Write:
                    headPitch = 16; lookW = 0; headRoll = 4;
                    left = new Arm { down = 68, fwd = 25, elbow = 70 };
                    right = new Arm { down = 66, fwd = 30, elbow = 75 + 6 * Mathf.Sin(time * 2 * Mathf.PI * 2.2f) };
                    break;
                case AvatarState.Nod:
                    headPitch = 18 * Mathf.Pow(Mathf.Max(0, Mathf.Sin(t * 2 * Mathf.PI * 1.5f)), 2) * Fade(t, 1.3f);
                    break;
                case AvatarState.Happy:
                case AvatarState.Done:
                    happy = 1;
                    var up = Mathf.Abs(Mathf.Sin(t * Mathf.PI * 2.4f));
                    left = right = new Arm { down = -40 - 30 * up, fwd = 10, elbow = 20 };  // 両手を上へ
                    headPitch = -8;
                    break;
                case AvatarState.Surprised:
                    surprised = 1;
                    left = right = new Arm { down = 35, fwd = 20, elbow = 40 };
                    headPitch = -10 * Mathf.Exp(-t * 2);
                    break;
                case AvatarState.Call:
                    // 右手を振る
                    right = new Arm { down = -60, fwd = 15, elbow = 10, raise = 35 + 25 * Mathf.Sin(time * 2 * Mathf.PI * 2f) };
                    headRoll = 6;
                    break;
                case AvatarState.Sleep:
                    headPitch = 28; headRoll = 12; lookW = 0;
                    left = right = new Arm { down = 80, fwd = 12, elbow = 25 };
                    breath = Mathf.Sin(time * 2 * Mathf.PI * 0.15f) * 2;
                    break;
            }

            // 見ている人の方へ首を向ける
            var cam = Camera.main;
            var target = Vector2.zero;
            Vector3? goal = _testTarget ?? (lookTarget != null ? lookTarget.position : cam != null ? cam.transform.position : (Vector3?)null);
            if (!lookAtViewer && !_testTarget.HasValue) goal = null;
            if (goal.HasValue && _bones.TryGetValue(HumanBodyBones.Head, out var head))
            {
                // transform は拡大縮小されるので、向きだけを見る（InverseTransformDirection は大きさに依らない）
                var d = transform.InverseTransformDirection(goal.Value - head.t.position);
                // transform（VRM の root）の中では体は +Z を向いている（-Z を向くのは ControlRig の骨の中だけ。それは Set で直す）。
                // ここで前後を反転すると、正面の人を見る時に 180° 向こうを向こうとして上限の 45° に張り付く（固定カメラで確認）
                var h = new Vector2(d.x, d.z).magnitude;
                target = new Vector2(Mathf.Clamp(Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg, -lookLimitYaw, lookLimitYaw),
                                     Mathf.Clamp(Mathf.Atan2(-d.y, h) * Mathf.Rad2Deg, -lookLimitPitch, lookLimitPitch)) * lookW;
            }
            _look = Vector2.Lerp(_look, target, 1 - Mathf.Exp(-Time.deltaTime * 6f));
            var yaw = _look.x + headYawAdd;
            var pitch = _look.y + headPitch + 3f * talk;

            Set(HumanBodyBones.Spine, Quaternion.Euler(chestPitch * 0.5f + breath * 0.6f, yaw * 0.15f, 0));
            Set(HumanBodyBones.Chest, Quaternion.Euler(chestPitch * 0.5f + breath * 0.8f, yaw * 0.15f, 0));
            Set(HumanBodyBones.Neck, Quaternion.Euler(pitch * 0.4f, yaw * 0.3f, headRoll * 0.4f));
            Set(HumanBodyBones.Head, Quaternion.Euler(pitch * 0.6f, yaw * 0.4f, headRoll * 0.6f));
            SetArm(left, true);
            SetArm(right, false);
            Expressions(happy, surprised, talk, s == AvatarState.Sleep);
        }

        void SetArm(Arm a, bool isLeft)
        {
            var sgn = isLeft ? 1f : -1f;  // 左腕は -X、右腕は +X を向いている
            // 下ろす（Z 軸）→ 前へ（-X 回り）
            Set(isLeft ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm,
                Quaternion.Euler(-a.fwd, 0, 0) * Quaternion.Euler(0, 0, sgn * a.down));
            // 肘を前へ（Y 軸）、肘から先を上へ（Z 軸）
            Set(isLeft ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm,
                Quaternion.Euler(0, sgn * a.elbow, -sgn * a.raise));
            Set(isLeft ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand, Quaternion.identity);
        }

        void Set(HumanBodyBones b, Quaternion pose)
        {
            if (!_bones.TryGetValue(b, out var bone)) return;
            if (rigFacesMinusZ) pose = Turn * pose * Quaternion.Inverse(Turn);
            var goal = pose * bone.rest;
            var cur = _current.TryGetValue(b, out var c) ? c : bone.rest;
            cur = Quaternion.Slerp(cur, goal, 1 - Mathf.Exp(-Time.deltaTime * 10f));
            _current[b] = cur;
            bone.t.localRotation = cur;
        }

        void Expressions(float happy, float surprised, float talk, bool sleeping)
        {
            var ex = _vrm.Runtime.Expression;
            if (ex == null) return;
            var a = 1 - Mathf.Exp(-Time.deltaTime * 8f);
            _happy = Mathf.Lerp(_happy, happy, a);
            _surprised = Mathf.Lerp(_surprised, surprised, a);
            _aa = Mathf.Lerp(_aa, Mathf.Clamp01(talk * 1.4f), 1 - Mathf.Exp(-Time.deltaTime * 20f));

            // まばたき（2〜5 秒ごとに 0.15 秒）。眠っている間は閉じたまま
            if (Time.time >= _blinkAt)
            {
                _blink = 0.15f;
                _blinkAt = Time.time + Random.Range(2f, 5f);
            }
            var blink = 0f;
            if (_blink > 0)
            {
                blink = Mathf.Sin((1 - _blink / 0.15f) * Mathf.PI);
                _blink -= Time.deltaTime;
            }
            if (sleeping) blink = 1;

            float M(string k) => moodExpr.TryGetValue(k, out var w) ? Mathf.Clamp01(w) : 0f;
            _happy = Mathf.Lerp(_happy, Mathf.Max(happy, M("happy")), a);
            _surprised = Mathf.Lerp(_surprised, Mathf.Max(surprised, M("surprised")), a);
            _angry = Mathf.Lerp(_angry, M("angry"), a);
            _sad = Mathf.Lerp(_sad, M("sad"), a);
            _relaxed = Mathf.Lerp(_relaxed, M("relaxed"), a);
            ex.SetWeight(ExpressionKey.Angry, Snap(ExpressionKey.Angry, _angry));
            ex.SetWeight(ExpressionKey.Sad, Snap(ExpressionKey.Sad, _sad));
            ex.SetWeight(ExpressionKey.Relaxed, Snap(ExpressionKey.Relaxed, _relaxed));
            ex.SetWeight(ExpressionKey.Happy, Snap(ExpressionKey.Happy, _happy * 0.9f));
            ex.SetWeight(ExpressionKey.Surprised, Snap(ExpressionKey.Surprised, _surprised));
            ex.SetWeight(ExpressionKey.Aa, _aa * (1 - _happy * 0.3f));
            ex.SetWeight(ExpressionKey.Blink, _happy > 0.5f ? 0 : blink);
        }

        // 「差し替え型」の表情: まつ毛などの部品を丸ごと頭の中へ引っ込め、代わりに描いた目を前に出す作りのもの
        // （ぺこら・ころね・サラなどの relaxed。ぺこらはまつ毛 2244 頂点すべてが 5.5cm 奥へ動く）。
        // 途中の重み（呆れ 0.55 など）だと、まつ毛はもう奥に消え、描いた目はまだ顔の裏で、まつ毛の黒が無い目になる。
        // こういう表情は 0 か 1 だけにする（0.5 以上なら 1）。
        readonly HashSet<ExpressionKey> _swap = new HashSet<ExpressionKey>();
        float Snap(ExpressionKey k, float w) => _swap.Contains(k) ? (w >= 0.5f ? 1f : 0f) : w;

        void FindSwapExpressions()
        {
            var obj = _vrm != null ? _vrm.Vrm : null;
            if (obj == null || obj.Expression == null) return;
            var list = new (ExpressionKey key, VRM10Expression clip)[] {
                (ExpressionKey.Relaxed, obj.Expression.Relaxed), (ExpressionKey.Happy, obj.Expression.Happy),
                (ExpressionKey.Angry, obj.Expression.Angry), (ExpressionKey.Sad, obj.Expression.Sad),
                (ExpressionKey.Surprised, obj.Expression.Surprised) };
            foreach (var (key, clip) in list)
            {
                if (clip == null) continue;
                foreach (var b in clip.MorphTargetBindings)
                {
                    var t = transform.Find(b.RelativePath);
                    var smr = t != null ? t.GetComponent<SkinnedMeshRenderer>() : null;
                    var mesh = smr != null ? smr.sharedMesh : null;
                    if (mesh == null || b.Index < 0 || b.Index >= mesh.blendShapeCount) continue;
                    var d = new Vector3[mesh.vertexCount];
                    mesh.GetBlendShapeFrameVertices(b.Index, mesh.GetBlendShapeFrameCount(b.Index) - 1, d, null, null);
                    for (var si = 0; si < mesh.subMeshCount && !_swap.Contains(key); si++)
                    {
                        var sm = mesh.GetSubMesh(si);
                        if (sm.vertexCount < 8) continue;
                        var far = 0;
                        for (var v = sm.firstVertex; v < sm.firstVertex + sm.vertexCount; v++) if (d[v].magnitude > 0.025f) far++;
                        if (far >= sm.vertexCount * 0.9f)
                        {
                            _swap.Add(key);
                            Debug.Log($"[SRDViewer] 表情 {key} は差し替え型（{smr.sharedMaterials[Mathf.Min(si, smr.sharedMaterials.Length - 1)].name} を {far}/{sm.vertexCount} 頂点 2.5cm 以上動かす）→ 0 か 1 で使う");
                        }
                    }
                }
            }
        }

        static float Fade(float t, float len) => Mathf.Clamp01((len - t) / (len * 0.3f));
    }
}
