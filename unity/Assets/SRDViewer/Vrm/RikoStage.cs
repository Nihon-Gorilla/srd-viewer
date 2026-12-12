using System;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// ELF-MN1 でキャラを全身で立たせる置き方（Animates のように、画面の下辺から手前へ伸びる床に立つ）を、
    /// 実行中にキーで変える。画面は 25° 奥へ倒れているので、まっすぐ立った体は上ほど画面より手前に出る（飛び出す）。
    ///
    ///   1 / 2  足の位置を手前 / 奥へ（5 mm。Shift で 1 mm）… 体全体の飛び出し量
    ///   3 / 4  背を低く / 高く（5 mm）
    ///   5 / 6  体を前へ / 後ろへ倒す（5°。Shift で 1°）… 後ろへ倒すと頭の飛び出しが減る
    ///   7 / 8  足の高さを下 / 上へ（5 mm）
    ///   9 / 0  背景を暗く / 明るく（0.1）
    ///   L      首で見る人を追う / 追わない
    ///   F2     値の表示
    ///   Enter  保存（persistentDataPath/riko_stage.json。次の起動で読む）
    ///   Backspace 既定に戻す
    ///
    /// 座標は PortraitSRDisplayManager の中（m）: 画面の下辺が y=0,z=0、上辺が y=0.1233,z=0.0575（奥が +z）。
    /// 起動引数 -stage "z=0.01,h=0.11,lean=0,y=0,bg=0.6" で値を上書きできる（検証用、保存はしない）。
    /// </summary>
    public class RikoStage : MonoBehaviour
    {
        [Serializable]
        public class Values
        {
            public float feetZ = 0.017f;   // 足の位置（画面の下辺から奥へ）
            public float feetY = 0.001f;   // 足の高さ
            public float height = 0.105f;   // 背の高さ
            public float lean = 5f;        // 後ろへ倒す角度（°）
            public float bg = 0f;          // 背景の明るさ
            public bool look = true;       // 首で見る人を追う
            public int kind = 1;           // 背景の種類（RikoBackdrop.Names）
            public float light = 0.7f;     // 背景（壁・床）の明るさ
            public float wallZ = 0.05f;    // 奥の壁の位置（画面の下辺から奥へ、m）
            public float contrast = 0.12f; // 背景の模様の濃さ（明暗差）
            public bool window = true;     // 奥の壁の窓（外の風景と床に落ちる光）
            public bool props = true;      // キャラの前後の小物
        }

        public DisplayVolume volume;
        public RikoBackdrop backdrop;
        public Values v = new Values();

        const float PanelH = 0.1233f, PanelD = 0.0575f; // 画面の上辺の高さと奥行き
        const float BoxH = 0.12f;                       // DisplayVolume の箱の高さ（これを拡大縮小して背の高さにする）
        bool _show = true;
        float _showUntil;
        string Path_ => Path.Combine(Application.persistentDataPath, "riko_stage.json");

        void Start()
        {
            if (GetComponent<RikoLink>() == null) gameObject.AddComponent<RikoLink>(); // 声と会話（リコの本体 :8795 につなぐ）
            if (volume == null) volume = GetComponent<DisplayVolume>();
            volume.size = new Vector3(0.1f, BoxH, 0.1f); // 幅・奥行きは縛らない（VrmModels が幅を身長の 0.4 にして返す）
            volume.margin = 1f;
            volume.sitOnFloor = true;
            if (File.Exists(Path_))
            {
                try { JsonUtility.FromJsonOverwrite(File.ReadAllText(Path_), v); Debug.Log("[RikoStage] 読み込み " + Path_); }
                catch (Exception e) { Debug.LogWarning("[RikoStage] 読めない: " + e.Message); }
            }
            ApplyArgs();
            Apply();
            _showUntil = Time.time + 6f;
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-stage-text") >= 0) _showUntil = 1e6f; // 検証用: 文字を出したままにする
        }

        void ApplyArgs()
        {
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, "-stage");
            if (i < 0 || i + 1 >= a.Length) return;
            foreach (var kv in a[i + 1].Split(','))
            {
                var p = kv.Split('=');
                if (p.Length != 2) continue;
                var x = float.Parse(p[1], CultureInfo.InvariantCulture);
                switch (p[0].Trim())
                {
                    case "z": v.feetZ = x; break;
                    case "y": v.feetY = x; break;
                    case "h": v.height = x; break;
                    case "lean": v.lean = x; break;
                    case "bg": v.bg = x; break;
                    case "look": v.look = x > 0; break;
                    case "kind": v.kind = (int)x; break;
                    case "light": v.light = x; break;
                    case "depth": v.wallZ = x; break;
                    case "contrast": v.contrast = x; break;
                    case "window": v.window = x > 0; break;
                    case "props": v.props = x > 0; break;
                    case "hide": _hideModel = x > 0; break; // 検証用: キャラを隠して背景だけの視差を測る
                }
            }
        }

        // ── PC の設定ウィンドウ（本体の /srd）から変える ──

        /// <summary>設定ウィンドウから来た値（{"feetZ":0.02,...}。無い項目はそのまま）を当てる。</summary>
        public void SetFromJson(string json)
        {
            JsonUtility.FromJsonOverwrite(json, v);
            Apply(); _showUntil = Time.time + 3f; _dirty = true;
        }

        public void Save()
        {
            File.WriteAllText(Path_, JsonUtility.ToJson(v, true));
            _saved = "保存しました"; _showUntil = Time.time + 3f;
            Debug.Log("[RikoStage] 保存 " + Path_);
        }

        public void ResetValues() { v = new Values(); Apply(); _dirty = true; }

        bool _dirty = true;
        float _nextReport;
        static readonly System.Net.Http.HttpClient Http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };

        /// <summary>今の値を本体に知らせる（設定ウィンドウが読む）。変わった時と 5 秒ごと。</summary>
        void Report()
        {
            if (!_dirty && Time.time < _nextReport) return;
            var link = GetComponent<RikoLink>();
            if (link == null || !link.Connected) return;
            _dirty = false; _nextReport = Time.time + 5f;
            var body = "{\"values\":" + JsonUtility.ToJson(v) + ",\"kinds\":[\"" + string.Join("\",\"", RikoBackdrop.Names) + "\"]"
                     + ",\"mic\":" + (link.MicOn ? "true" : "false") + ",\"micName\":\"" + (link.MicName ?? "").Replace("\"", "") + "\"}";
            _ = Http.PostAsync(link.url + "/api/srd/state", new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        }
        public void MarkDirty() => _dirty = true;

        void Update()
        {
            Report();
            if (ViewerInput.Blocked) return;
            var fine = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            float mm = fine ? 0.001f : 0.005f, deg = fine ? 1f : 5f;
            var changed = true;
            if (Input.GetKeyDown(KeyCode.Alpha1)) v.feetZ -= mm;
            else if (Input.GetKeyDown(KeyCode.Alpha2)) v.feetZ += mm;
            else if (Input.GetKeyDown(KeyCode.Alpha3)) v.height = Mathf.Max(0.03f, v.height - mm);
            else if (Input.GetKeyDown(KeyCode.Alpha4)) v.height += mm;
            else if (Input.GetKeyDown(KeyCode.Alpha5)) v.lean -= deg;
            else if (Input.GetKeyDown(KeyCode.Alpha6)) v.lean += deg;
            else if (Input.GetKeyDown(KeyCode.Alpha7)) v.feetY -= mm;
            else if (Input.GetKeyDown(KeyCode.Alpha8)) v.feetY += mm;
            else if (Input.GetKeyDown(KeyCode.Alpha9)) { if (v.kind == 0) v.bg = Mathf.Clamp01(v.bg - 0.1f); else v.light = Mathf.Clamp(v.light - 0.05f, 0.05f, 1.2f); }
            else if (Input.GetKeyDown(KeyCode.Alpha0)) { if (v.kind == 0) v.bg = Mathf.Clamp01(v.bg + 0.1f); else v.light = Mathf.Clamp(v.light + 0.05f, 0.05f, 1.2f); }
            else if (Input.GetKeyDown(KeyCode.B)) v.kind = (v.kind + 1) % RikoBackdrop.Kinds;
            else if (Input.GetKeyDown(KeyCode.W)) v.window = !v.window;
            else if (Input.GetKeyDown(KeyCode.O)) v.props = !v.props;
            else if (Input.GetKeyDown(KeyCode.LeftBracket)) v.wallZ = Mathf.Max(0.005f, v.wallZ - mm);
            else if (Input.GetKeyDown(KeyCode.RightBracket)) v.wallZ += mm;
            else if (Input.GetKeyDown(KeyCode.Minus)) v.contrast = Mathf.Max(0f, v.contrast - 0.03f);
            else if (Input.GetKeyDown(KeyCode.Equals)) v.contrast = Mathf.Min(0.6f, v.contrast + 0.03f);
            else if (Input.GetKeyDown(KeyCode.L)) v.look = !v.look;
            else if (Input.GetKeyDown(KeyCode.Backspace)) v = new Values();
            else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || Input.GetKeyDown(KeyCode.S))
            {
                // S は SrdTuner の保存（SRD の調整値）と同じキー。押した人には「保存」は 1 つなので、置き方も一緒に保存する
                _saved = "保存しました";
                File.WriteAllText(Path_, JsonUtility.ToJson(v, true));
                Debug.Log("[RikoStage] 保存 " + Path_);
            }
            else changed = false;
            if (Input.GetKeyDown(KeyCode.F2)) { _show = !_show; _showUntil = Time.time + 1e6f; }
            if (changed) { Apply(); _showUntil = Time.time + 4f; _dirty = true; }
            UpdateText();
        }

        void LateUpdate()
        {
            var c = v.kind == 0 || backdrop == null ? new Color(v.bg, v.bg * 0.97f, v.bg * 0.94f) : backdrop.EdgeColor(v.kind, v.light);
            foreach (var cam in Camera.allCameras)
            {
                if (cam.targetTexture != null && cam.name.StartsWith("VrmShot")) continue;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = c;
            }
            if (_hideModel) foreach (var r in GetComponentsInChildren<Renderer>()) r.enabled = false;
            var rig = GetComponentInChildren<VrmRig>();
            if (rig != null)
            {
                rig.lookAtViewer = v.look;
                rig.lookLimitPitch = 35f; // SRD は斜め上から見るので、上を向く幅を広げる
                if (rig != _measuredRig) Measure(rig);
                if (rig == _measuredRig) { if (rig.GetComponent<VrmSpringStep>() == null) rig.gameObject.AddComponent<VrmSpringStep>(); LogHair(rig); }
            }
        }

        // -hair-log: 3〜8 秒の間、毎フレーム、髪の骨の先の動き（頭から見た位置の、前のフレームからの移動、mm）を記録
        static readonly bool HairLog = System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-hair-log") >= 0;
        Transform[] _hairTips; Vector3[] _hairPrev; Transform _head; Quaternion _headRot;
        System.Text.StringBuilder _hairSb;
        void LogHair(VrmRig rig)
        {
            if (!HairLog) return;
            var t = Time.timeSinceLevelLoad;
            if (t < 3f) return;
            var vrm = rig.GetComponent<UniVRM10.Vrm10Instance>();
            if (_hairTips == null)
            {
                var list = new System.Collections.Generic.List<Transform>();
                foreach (var sp in vrm.SpringBone.Springs)
                    if (sp.Joints.Count > 0 && sp.Joints[sp.Joints.Count - 1] != null) list.Add(sp.Joints[sp.Joints.Count - 1].transform);
                _hairTips = list.ToArray();
                _hairPrev = new Vector3[_hairTips.Length];
                _head = vrm.GetComponent<Animator>() != null ? vrm.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Head) : vrm.transform;
                _hairSb = new System.Text.StringBuilder();
                for (int i = 0; i < _hairTips.Length; i++) _hairPrev[i] = _head.InverseTransformPoint(_hairTips[i].position);
                _headRot = _head.rotation;
                return;
            }
            if (_hairSb == null) return;
            float max = 0, sum = 0;
            for (int i = 0; i < _hairTips.Length; i++)
            {
                var p = _head.InverseTransformPoint(_hairTips[i].position);
                var d = (p - _hairPrev[i]).magnitude * _head.lossyScale.x * 1000f; // 世界の mm
                _hairPrev[i] = p; max = Mathf.Max(max, d); sum += d;
            }
            var ang = Quaternion.Angle(_headRot, _head.rotation); _headRot = _head.rotation;
            _hairSb.Append($"{t:F3} max {max:F3} mean {sum / _hairTips.Length:F3} headDeg {ang:F3}\n");
            if (t > 8f)
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(Application.persistentDataPath, "hair_log.txt"), _hairSb.ToString());
                Debug.Log($"[RikoStage] 髪の記録 {_hairTips.Length} 本");
                _hairSb = null;
            }
        }

        VrmRig _measuredRig;
        float _corr = 1f; // 箱の高さに対する、実際の体の高さ（髪の飾りなどで箱より低く収まる分）

        /// <summary>読み込んだ体の実際の高さを測り、「背」が体の高さになるよう補正する。</summary>
        void Measure(VrmRig rig)
        {
            var rs = rig.GetComponentsInChildren<SkinnedMeshRenderer>();
            if (rs.Length == 0) return;
            var b = rs[0].bounds;
            foreach (var r in rs) b.Encapsulate(r.bounds);
            var real = b.size.y / Mathf.Max(0.2f, Mathf.Cos(v.lean * Mathf.Deg2Rad));
            var box = v.height * _corr;
            if (real < 1e-4f) return;
            _corr = _corr * v.height / real;
            _measuredRig = rig;
            Debug.Log($"[RikoStage] 体の高さ {real * 100:F1}cm（箱 {box * 100:F1}cm）→ 補正 {_corr:F2}");
            Apply();
        }

        /// <summary>箱（DisplayVolume）を、足を床の点に置き、後ろへ lean 倒し、背の高さに拡大縮小する。</summary>
        void Apply()
        {
            var feet = new Vector3(0, v.feetY, v.feetZ);
            var rot = Quaternion.Euler(v.lean, 0, 0); // +x 回り = 頭が奥（+z）へ（lean が + で後ろへ倒れる）
            var k = v.height * _corr / BoxH;
            volume.transform.localRotation = rot;
            volume.transform.localScale = Vector3.one * k;
            volume.transform.localPosition = feet + rot * new Vector3(0, BoxH * k / 2, 0);
            if (backdrop == null) backdrop = GetComponentInChildren<RikoBackdrop>();
            if (backdrop == null)
            {
                backdrop = new GameObject("RikoBackdrop").AddComponent<RikoBackdrop>();
                backdrop.transform.SetParent(volume.transform.parent, false);
            }
            backdrop.Apply(v.kind, v.light, v.wallZ, v.contrast, v.window, v.props, v.feetZ);
            Debug.Log($"[RikoStage] {Describe()}");
        }

        /// <summary>頭のてっぺんが、その高さの画面よりどれだけ手前に出るか（cm、+ が手前）。</summary>
        float PopOut(float up)
        {
            var rot = Quaternion.Euler(v.lean, 0, 0);
            var p = new Vector3(0, v.feetY, v.feetZ) + rot * new Vector3(0, up, 0);
            var screenZ = Mathf.Clamp(p.y, 0, PanelH) * PanelD / PanelH;
            return (screenZ - p.z) * 100f;
        }

        string Describe() =>
            $"足 z {v.feetZ * 100:F1}cm y {v.feetY * 100:F1}cm、背 {v.height * 100:F1}cm、倒し {v.lean:F0}°、背景 {RikoBackdrop.Names[v.kind]} 明 {(v.kind == 0 ? v.bg : v.light):F2} 奥 {v.wallZ * 100:F1}cm 濃 {v.contrast:F2}、首 {(v.look ? "追う" : "止める")}" +
            $" ｜ 飛び出し 頭 {PopOut(v.height * 0.93f):F1}cm 胸 {PopOut(v.height * 0.72f):F1}cm 足 {PopOut(0):F1}cm";

        // 文字は画面の面（視差 0）に置いた 3D の文字で出す。OnGUI の 2D 表示は SRD のレンズを通ると二重に見える
        TextMesh _text;
        public static float TextScale = 0.00045f;

        void UpdateText()
        {
            if (_text == null)
            {
                var go = new GameObject("StageText");
                go.transform.SetParent(volume.transform.parent, false);
                // 画面の上の方、画面の面の上: 高さ y の画面は奥行き y * PanelD / PanelH。画面と同じく 25° 奥へ倒す
                const float y = 0.128f * PanelH / 0.136f; // 上辺から少し下
                go.transform.localPosition = new Vector3(-0.032f, y, y * PanelD / PanelH);
                go.transform.localRotation = Quaternion.Euler(Mathf.Atan2(PanelD, PanelH) * Mathf.Rad2Deg, 0, 0);
                _text = go.AddComponent<TextMesh>();
                _text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                go.GetComponent<MeshRenderer>().sharedMaterial = _text.font.material;
                _text.fontSize = 48;
                _text.characterSize = TextScale;
                _text.anchor = TextAnchor.UpperLeft;
                _text.color = new Color(1f, 0.95f, 0.6f);
            }
            var on = _show && Time.time <= _showUntil;
            _text.gameObject.SetActive(on);
            if (!on) return;
            _text.text =
                $"足 奥 {v.feetZ * 100:F1}cm 高 {v.feetY * 100:F1}cm\n" +
                $"背 {v.height * 100:F1}cm 倒し {v.lean:F0}° 背景 {v.bg:F1}\n" +
                $"飛び出し 頭 {PopOut(v.height * 0.93f):F1} 胸 {PopOut(v.height * 0.72f):F1}cm\n" +
                $"背景 {RikoBackdrop.Names[v.kind]}" + (v.kind == 0 ? "" : $" 明 {v.light:F2} 奥 {v.wallZ * 100:F1}cm 濃 {v.contrast:F2}") + "\n" +
                $"窓 {(v.window ? "あり" : "なし")} 小物 {(v.props ? "あり" : "なし")}\n" +
                $"首 {(v.look ? "追う" : "止める")}  {_saved}";
        }
        string _saved = "";
        bool _hideModel;
    }
}
