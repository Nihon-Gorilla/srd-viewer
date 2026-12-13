using UniVRM10;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// AI の通知役のミニキャラ（Unity の基本形だけで組んだ自作の形。外部のモデルは使わない）。
    /// 画面の横の外から床を歩いてきてリコの足元の横で止まり、こちらを向いて話し、話し終えたら帰る。
    ///   shape "tako"  … まるい頭と 6 本の足のたこ（Claude）
    ///   shape "slime" … しずく形の体に小さな角のスライム（muse）
    ///   model（.vrm のパス）… その VRM を背の高さ height に縮めて使う（腕を下ろし、声で口「あ」、まばたき）。読めなければ shape
    /// 座標は RikoStage と同じ（PortraitSRDisplayManager の中、m）: 画面の下辺が y=0,z=0、床は y=0 で奥が +z。
    /// 背は約 2.2cm。立つ所は画面の下辺から約 1cm 奥で、頭のてっぺんも画面の面のすぐ奥（手前に飛び出さない）。
    /// </summary>
    public class AgentMini : MonoBehaviour
    {
        public float Talk;            // 声の大きさ 0..1（口と体の弾み）
        public Transform Head => _head;
        /// <summary>リコが見る点。ミニキャラそのものだと首が下を向きすぎて顔が隠れるので、ミニキャラの側の、見る人に近い高めの所。</summary>
        public Transform LookPoint => _look;
        public bool Arrived => _state == S.Here;
        public bool Gone => _state == S.Gone;

        const float PanelW = 0.068f;
        enum S { Gone, In, Here, Out }
        S _state = S.Gone;
        Transform _body, _head, _mouth, _look;
        Transform[] _legs, _pupils;
        Vector3 _home, _off;
        float _hopT = -10f, _blinkT, _walkPhase;
        int _side;

        Vrm10Instance _vrm;

        public void Build(Color color, string shape, int side, float feetZ, string model = null, float height = 0.024f)
        {
            _side = side >= 0 ? 1 : -1;
            // リコ（x=0, z=feetZ）の横。右から来る子は少し手前、左から来る子は左手前の本（z 0.6〜1.7cm、高さ 1.1cm）に隠れないよう
            // 少し奥（2.4cm）。見る人は上から見るので、奥ほど画面の上に出て本より上に見える（1.3cm 奥では本に隠れた）。
            // 3.2cm 奥では、細かい模様の VRM が二重に見えた（12/13 の書き出し。明暗差の大きい物は ±2cm あたりから二重）
            _home = _side > 0 ? new Vector3(0.019f, 0, Mathf.Clamp(feetZ - 0.004f, 0.009f, 0.02f)) : new Vector3(-0.018f, 0, 0.024f);
            _off = new Vector3((PanelW / 2 + 0.015f) * _side, 0, _home.z);
            transform.localPosition = _off;

            _body = new GameObject("Body").transform;
            _body.SetParent(transform, false);
            _legs = new Transform[0];
            _look = new GameObject("AgentLookPoint_" + name).transform;
            _look.SetParent(transform.parent, false);
            if (!string.IsNullOrEmpty(model) && System.IO.File.Exists(model))
            {
                _head = new GameObject("Head").transform;   // 読み込むまでの仮
                _head.SetParent(_body, false);
                _head.localPosition = new Vector3(0, height * 0.85f, 0);
                LoadVrm(model, height, color, shape);
                gameObject.SetActive(false);
                return;
            }
            BuildShape(color, shape);
            gameObject.SetActive(false);
        }

        async void LoadVrm(string path, float height, Color color, string shape)
        {
            try
            {
                _vrm = await Vrm10.LoadPathAsync(path, canLoadVrm0X: true);
            }
            catch (System.Exception e) { Debug.LogWarning($"[AgentMini] VRM を読めない（{path}）: {e.Message}。自作の形にする"); }
            if (this == null) { if (_vrm != null) Destroy(_vrm.gameObject); return; }
            if (_vrm == null) { BuildShape(color, shape); return; }
            // 読まれた直後（シーンの原点に立って +Z を向き、まだ表示されている）のうちに腕を下ろして大きさを測る。
            // こちらの下に入れると、隠している間は Renderer.bounds が 0 になる
            var t = _vrm.transform;
            var anim = _vrm.GetComponent<Animator>();
            // T ポーズの腕を下ろす（腕の向きをそのまま下へ回す。軸の符号に頼らない）
            foreach (var (up, lo) in new[] { (HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm), (HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm) })
            {
                var a = anim != null ? anim.GetBoneTransform(up) : null;
                var b = anim != null ? anim.GetBoneTransform(lo) : null;
                if (a == null || b == null) continue;
                var d = (b.position - a.position).normalized;
                var goal = Vector3.Slerp(d, Vector3.down, 0.82f);
                a.rotation = Quaternion.FromToRotation(d, goal) * a.rotation;
            }
            var rs = _vrm.GetComponentsInChildren<Renderer>();
            float h = 1f, minY = 0f;
            if (rs.Length > 0)
            {
                var wb = rs[0].bounds; foreach (var r in rs) wb.Encapsulate(r.bounds);
                h = Mathf.Max(1e-3f, wb.size.y); minY = wb.min.y - t.position.y;
            }
            var k = height / h;
            t.SetParent(_body, false);
            t.localScale = Vector3.one * k;
            t.localRotation = Quaternion.Euler(0, 180, 0);   // VRM は +Z を向いて読まれる。こちらの前は -Z（見る人）
            t.localPosition = new Vector3(0, -minY * k, 0);   // 足を床に
            var head = anim != null ? anim.GetBoneTransform(HumanBodyBones.Head) : null;
            if (head != null) { Destroy(_head.gameObject); _head = head; }
            foreach (var r in rs) r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
        }

        void BuildShape(Color color, string shape)
        {
            var baseMat = FindLit();
            Material M(Color c, float smooth = 0.35f)
            {
                var m = baseMat != null ? new Material(baseMat) : new Material(Shader.Find("Universal Render Pipeline/Lit"));
                if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
                m.color = c;
                if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
                return m;
            }
            var skin = M(color);
            var dark = M(color * 0.75f + new Color(0, 0, 0, 1));
            var white = M(new Color(0.97f, 0.97f, 0.97f), 0.6f);
            var black = M(new Color(0.06f, 0.05f, 0.07f), 0.8f);
            var cheek = M(Color.Lerp(color, new Color(1f, 0.55f, 0.65f), 0.6f), 0.2f);
            var mouthM = M(new Color(0.35f, 0.08f, 0.1f), 0.3f);
            if (shape == "slime")
            {
                // しずく形: 下がふくらんだ体、先のとがった頭、小さな角 2 本
                _head = Prim(PrimitiveType.Sphere, _body, new Vector3(0, 0.0085f, 0), new Vector3(0.019f, 0.016f, 0.017f), skin);
                Prim(PrimitiveType.Sphere, _head, new Vector3(0, 0.42f, 0.02f), new Vector3(0.45f, 0.55f, 0.45f), skin);
                Prim(PrimitiveType.Capsule, _head, new Vector3(-0.22f, 0.6f, 0.05f), new Vector3(0.09f, 0.16f, 0.09f), dark).localRotation = Quaternion.Euler(0, 0, 25);
                Prim(PrimitiveType.Capsule, _head, new Vector3(0.22f, 0.6f, 0.05f), new Vector3(0.09f, 0.16f, 0.09f), dark).localRotation = Quaternion.Euler(0, 0, -25);
                Face(_head, white, black, cheek, mouthM, 0.06f);
            }
            else
            {
                // たこ: まるい頭（少し縦長）と 6 本の足
                _head = Prim(PrimitiveType.Sphere, _body, new Vector3(0, 0.0125f, 0), new Vector3(0.0165f, 0.0165f, 0.0155f), skin);
                Prim(PrimitiveType.Sphere, _head, new Vector3(0, 0.16f, 0.1f), new Vector3(0.86f, 0.84f, 0.84f), skin);   // 頭の後ろ上のふくらみ（段にならないよう大きく重ねる）
                _legs = new Transform[6];
                for (var i = 0; i < 6; i++)
                {
                    var a = (i + 0.5f) / 6f * Mathf.PI * 2f;
                    var pivot = new GameObject("Leg" + i).transform;
                    pivot.SetParent(_body, false);
                    pivot.localPosition = new Vector3(Mathf.Sin(a) * 0.0045f, 0.0055f, Mathf.Cos(a) * 0.0045f);
                    pivot.localRotation = Quaternion.Euler(0, a * Mathf.Rad2Deg, 0);
                    // 外へ向かって下りる足（先が少し外へ反る）
                    var leg = Prim(PrimitiveType.Capsule, pivot, new Vector3(0, -0.0025f, 0.0022f), new Vector3(0.0034f, 0.0034f, 0.0034f), i % 2 == 0 ? skin : dark);
                    leg.localRotation = Quaternion.Euler(55, 0, 0);
                    Prim(PrimitiveType.Sphere, pivot, new Vector3(0, -0.0048f, 0.0045f), new Vector3(0.0032f, 0.0022f, 0.0036f), skin);
                    _legs[i] = pivot;
                }
                Face(_head, white, black, cheek, mouthM, 0f);
            }
        }

        void Face(Transform head, Material white, Material black, Material cheek, Material mouthM, float dy)
        {
            // 顔は -z（見る人の側）。頭の球（半径 0.5）の表面に貼る
            _pupils = new Transform[2];
            for (var s = -1; s <= 1; s += 2)
            {
                var eye = Prim(PrimitiveType.Sphere, head, new Vector3(0.2f * s, 0.06f + dy, -0.42f), new Vector3(0.24f, 0.28f, 0.14f), white);
                _pupils[(s + 1) / 2] = Prim(PrimitiveType.Sphere, eye, new Vector3(0.05f * s, -0.05f, -0.42f), new Vector3(0.62f, 0.66f, 0.4f), black);
                Prim(PrimitiveType.Sphere, _pupils[(s + 1) / 2], new Vector3(-0.18f, 0.22f, -0.4f), Vector3.one * 0.3f, white);   // 目の光
                Prim(PrimitiveType.Sphere, head, new Vector3(0.33f * s, -0.12f + dy, -0.36f), new Vector3(0.16f, 0.08f, 0.06f), cheek);
            }
            _mouth = Prim(PrimitiveType.Sphere, head, new Vector3(0, -0.15f + dy, -0.46f), new Vector3(0.1f, 0.03f, 0.05f), mouthM);
        }

        static Material FindLit()
        {
            var bd = FindObjectOfType<RikoBackdrop>();
            return bd != null ? bd.litMaterial : null;
        }

        static Transform Prim(PrimitiveType t, Transform parent, Vector3 pos, Vector3 scale, Material m)
        {
            var go = GameObject.CreatePrimitive(t);
            Destroy(go.GetComponent<Collider>());
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            go.transform.localScale = scale;
            go.GetComponent<MeshRenderer>().sharedMaterial = m;
            return go.transform;
        }

        public void Enter()
        {
            gameObject.SetActive(true);
            if (_state == S.Gone) transform.localPosition = _off;
            _state = S.In;
        }

        public void Leave() { if (_state != S.Gone) _state = S.Out; }

        public void Hop() => _hopT = Time.time;

        void Update()
        {
            const float speed = 0.014f;   // 2cm 足らずを 1 秒で
            var dt = Time.deltaTime;
            var target = _state == S.Out ? _off : _home;
            var pos = transform.localPosition;
            var moving = false;
            if (_state == S.In || _state == S.Out)
            {
                var d = target - pos;
                var step = speed * dt;
                if (d.magnitude <= step)
                {
                    pos = target;
                    if (_state == S.In) { _state = S.Here; Hop(); }
                    else { _state = S.Gone; gameObject.SetActive(false); }
                }
                else { pos += d.normalized * step; moving = true; }
                transform.localPosition = new Vector3(pos.x, 0, pos.z);
            }
            // 向き: 歩く時は進む向き、着いたらこちら（-z）を少しリコ寄りに
            float yawGoal = moving ? Mathf.Atan2(-(target - pos).x, -(target - pos).z) * Mathf.Rad2Deg : 12f * _side;
            var yaw = Mathf.LerpAngle(transform.localEulerAngles.y, yawGoal, 1 - Mathf.Exp(-dt * 10f));
            transform.localRotation = Quaternion.Euler(0, yaw, 0);

            // 体: 歩くとぴょこぴょこ、話すと弾む、跳ねる
            if (moving) _walkPhase += dt * 14f;
            var bob = moving ? Mathf.Abs(Mathf.Sin(_walkPhase)) * 0.0016f : 0f;
            var hop = Time.time - _hopT < 0.45f ? Mathf.Sin((Time.time - _hopT) / 0.45f * Mathf.PI) * 0.004f : 0f;
            var breathe = Mathf.Sin(Time.time * 2.2f) * 0.02f;
            var squash = 1f + breathe + Talk * 0.06f;
            _body.localPosition = new Vector3(0, bob + hop + Talk * 0.0006f, 0);
            _body.localScale = new Vector3(1f / Mathf.Sqrt(squash), squash, 1f / Mathf.Sqrt(squash));
            _body.localRotation = Quaternion.Euler(moving ? Mathf.Sin(_walkPhase) * 4f : 0, 0, moving ? Mathf.Sin(_walkPhase * 0.5f) * 6f : Mathf.Sin(Time.time * 1.3f) * 2f);

            // 足: 歩く時は交互に大きく、止まっている時はゆらゆら
            for (var i = 0; i < _legs.Length; i++)
            {
                var a = (i + 0.5f) / 6f * 360f;
                var w = moving ? Mathf.Sin(_walkPhase + i * Mathf.PI / 3f) * 22f : Mathf.Sin(Time.time * 2.5f + i * 1.1f) * 7f;
                _legs[i].localRotation = Quaternion.Euler(w, a, 0);
            }
            // リコが見る点: 見る人（上 43・手前 55cm あたり）より少し低く、ミニキャラの側へずらした所。
            // ミニキャラそのものや低い点を見ると、見る人からは首が大きく下を向いて顔が前髪に隠れる（12/13 の書き出し）。
            // 首は横へ約 20°、上へ約 22°（見る人を見る時は上限の 25°）
            if (_look != null) _look.localPosition = new Vector3(Mathf.Sign(transform.localPosition.x) * 0.13f, 0.25f, -0.35f);
            // 口とまばたき
            if (_vrm != null && _vrm.Runtime != null)
            {
                var ex = _vrm.Runtime.Expression;
                ex.SetWeight(ExpressionKey.Aa, Mathf.Clamp01(Talk * 1.4f));
                if (Time.time > _blinkT + 3.2f) _blinkT = Time.time + Random.Range(0f, 1.5f);
                ex.SetWeight(ExpressionKey.Blink, Time.time > _blinkT && Time.time < _blinkT + 0.12f ? 1f : 0f);
                return;
            }
            if (_mouth != null) _mouth.localScale = new Vector3(0.1f + Talk * 0.04f, 0.03f + Talk * 0.11f, 0.05f);
            if (Time.time > _blinkT + 3.2f) _blinkT = Time.time + Random.Range(0f, 1.5f);
            var blink = Time.time > _blinkT && Time.time < _blinkT + 0.12f ? 0.15f : 1f;
            if (_pupils != null) foreach (var p in _pupils) if (p != null) p.parent.localScale = new Vector3(p.parent.localScale.x, 0.28f * blink, p.parent.localScale.z);
        }
    }
}
