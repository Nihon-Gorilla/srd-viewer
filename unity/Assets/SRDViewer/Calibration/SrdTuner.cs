using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;

namespace SRDViewer.Calibration
{
    /// <summary>
    /// SRD ランタイムの見え方の調整値を、実機を見ながらキーで変えるための道具。
    /// SRD の Manager（PortraitSRDManager など）があるシーンなら自動で動く。調整値は通常モニタ側のウィンドウ左上に出る。
    ///
    /// キー（通常モニタ側のウィンドウをクリックしてから）:
    ///   ← / →   Xtalk Adjust（左右の像のずれ幅）を -1 / +1
    ///   ↓ / ↑   System Tilt（画面の傾き、度）を -1 / +1
    ///   C        Crosstalk Correction のモードを順に切り替え（0..4）
    ///   G        Sensor Range のモードを順に切り替え（0..2）
    ///   P        Pose Smoother（顔の位置のなめらかさ）のオン・オフ
    ///   V        顔認識カメラの映像ウィンドウを出す・消す（顔がとれているか確認）
    ///   R        顔の追跡をやり直す
    ///   S        今の値を保存（次回の起動時に自動で入れる）
    ///   F1       この表示を出す・消す
    /// 保存先: Application.persistentDataPath/srd_tuning.json
    /// SRD Plugin の内部（session id）には反射で触り、値の読み書きはランタイムの DLL を直接呼ぶ。
    /// </summary>
    public class SrdTuner : MonoBehaviour
    {
        const string Dll = "xr_runtime_unity_wrapper";

        [DllImport(Dll, EntryPoint = "srd_ax_GetXtalkAdjustParam")] static extern int GetXtalk(int s, out int v);
        [DllImport(Dll, EntryPoint = "srd_ax_SetXtalkAdjustParam")] static extern int SetXtalk(int s, int v);
        [DllImport(Dll, EntryPoint = "srd_ax_GetSystemTiltDegree")] static extern int GetTilt(int s, out int v);
        [DllImport(Dll, EntryPoint = "srd_ax_SetSystemTiltDegree")] static extern int SetTilt(int s, int v);
        [DllImport(Dll, EntryPoint = "srd_ax_GetCrosstalkCorrectionMode")] static extern int GetXtMode(int s, out int v);
        [DllImport(Dll, EntryPoint = "srd_ax_SetCrosstalkCorrectionMode")] static extern int SetXtMode(int s, int v);
        [DllImport(Dll, EntryPoint = "srd_ax_GetSensorRangeMode")] static extern int GetRange(int s, out int v);
        [DllImport(Dll, EntryPoint = "srd_ax_SetSensorRangeMode")] static extern int SetRange(int s, int v);
        [DllImport(Dll, EntryPoint = "srd_ax_GetPoseSmootherEnabled")] static extern int GetSmooth(int s, [MarshalAs(UnmanagedType.U1)] out bool v);
        [DllImport(Dll, EntryPoint = "srd_ax_SetPoseSmootherEnabled")] static extern int SetSmooth(int s, [MarshalAs(UnmanagedType.U1)] bool v);
        [DllImport(Dll, EntryPoint = "srd_ax_SetCameraWindowEnabled")] static extern int SetCamWin(int s, [MarshalAs(UnmanagedType.U1)] bool v);
        [DllImport(Dll, EntryPoint = "srd_ax_RestartHeadTracking")] static extern int RestartTracking(int s);
        [DllImport(Dll, EntryPoint = "srd_xr_GetCachedHeadPose")] static extern int GetHeadPose(int s, out HeadPose p);

        [StructLayout(LayoutKind.Sequential)]
        struct Pose7 { public float qx, qy, qz, qw, x, y, z; }
        [StructLayout(LayoutKind.Sequential)]
        struct HeadPose { public Pose7 head, left, right; }

        [Serializable]
        class Saved { public int xtalk = int.MinValue; public int tilt = int.MinValue; public int xtMode = -1; public int range = -1; public int smooth = -1; }

        static string SavePath => Path.Combine(Application.persistentDataPath, "srd_tuning.json");

        int _session = -1;
        /// <summary>false にすると矢印・C・G・P・V・R・S の調整キーを使わない（地図ビューアなど、キーを自分で使うアプリ用）。</summary>
        public static bool HotkeysEnabled = true;
        /// <summary>起動時に左下の調整パネル（2D）を出すか。F1 で出し入れできるのは同じ。</summary>
        public static bool ShowPanelAtStart = true;
        bool _show = ShowPanelAtStart, _camWin, _applied;
        int _xtalk, _tilt, _xtMode, _range; bool _smooth;
        string _err = "", _status = "SRD の接続待ち";
        HeadPose _pose;
        float _nextRead;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            // 検証用: -srd-scene <名前> で最初にそのシーンを開く
            var a = Environment.GetCommandLineArgs();
            var si = Array.IndexOf(a, "-srd-scene");
            if (si >= 0 && si + 1 < a.Length && UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != a[si + 1])
            {
                UnityEngine.SceneManagement.SceneManager.LoadScene(a[si + 1]);
            }
            if (FindFirstObjectByType<SrdTuner>() != null) return;
            var go = new GameObject("SrdTuner");
            DontDestroyOnLoad(go);
            go.AddComponent<SrdTuner>();
        }

        void Update()
        {
            if (Input.GetKeyDown(KeyCode.F1)) _show = !_show;
            if (!_modelChecked) EnsureDeviceModel();
            _session = FindSessionId();
            if (_session < 0)
            {
                _status = "SRD の接続待ち（Connect を押す）"; _applied = false;
                TryAutoConnect();
                return;
            }
            _status = $"session {_session}";

            if (!_applied) { ApplySaved(); DumpDeviceInfo(); _applied = true; }
            if (_modelLogAt == 0) _modelLogAt = Time.unscaledTime + 5f;
            else if (_modelLogAt > 0 && Time.unscaledTime >= _modelLogAt) { _modelLogAt = -1; LogModel(); }
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-srd-eyediag") >= 0) LogEyeDiag();
            if (!_clipInit) { _clipInit = true; _clip = ReadClipping(); if (Array.IndexOf(Environment.GetCommandLineArgs(), "-srd-noclip") >= 0) SetClipping(false); if (Array.IndexOf(Environment.GetCommandLineArgs(), "-srd-clip") >= 0) SetClipping(true); }
            if (Input.GetKeyDown(KeyCode.K)) SetClipping(!_clip);
            CubeZFromArgs();
            BuildDepthTest();
            DumpEyes();
            if (HotkeysEnabled)
            {
                if (Input.GetKeyDown(KeyCode.RightArrow)) Do(SetXtalk(_session, _xtalk + 1), "xtalk+");
                if (Input.GetKeyDown(KeyCode.LeftArrow)) Do(SetXtalk(_session, _xtalk - 1), "xtalk-");
                if (Input.GetKeyDown(KeyCode.UpArrow)) Do(SetTilt(_session, _tilt + 1), "tilt+");
                if (Input.GetKeyDown(KeyCode.DownArrow)) Do(SetTilt(_session, _tilt - 1), "tilt-");
                if (Input.GetKeyDown(KeyCode.C)) Do(SetXtMode(_session, (_xtMode + 1) % 5), "xtmode");
                if (Input.GetKeyDown(KeyCode.G)) Do(SetRange(_session, (_range + 1) % 3), "range");
                if (Input.GetKeyDown(KeyCode.P)) Do(SetSmooth(_session, !_smooth), "smooth");
                if (Input.GetKeyDown(KeyCode.V)) { _camWin = !_camWin; Do(SetCamWin(_session, _camWin), "camwin"); }
                if (Input.GetKeyDown(KeyCode.R)) Do(RestartTracking(_session), "restart");
                if (Input.GetKeyDown(KeyCode.S)) Save();
            }

            if (Time.unscaledTime >= _nextRead || Input.anyKeyDown)
            {
                _nextRead = Time.unscaledTime + 0.25f;
                GetXtalk(_session, out _xtalk);
                GetTilt(_session, out _tilt);
                GetXtMode(_session, out _xtMode);
                GetRange(_session, out _range);
                GetSmooth(_session, out _smooth);
                GetHeadPose(_session, out _pose);
            }
        }

        void Do(int result, string what)
        {
            _err = result == 0 ? "" : $"{what}: 失敗 (code {result})";
            if (result != 0) Debug.LogWarning("[SrdTuner] " + _err);
            _nextRead = 0;
        }

        void ApplySaved()
        {
            if (!File.Exists(SavePath)) return;
            try
            {
                var s = JsonUtility.FromJson<Saved>(File.ReadAllText(SavePath));
                if (s.xtalk != int.MinValue) SetXtalk(_session, s.xtalk);
                if (s.tilt != int.MinValue) SetTilt(_session, s.tilt);
                if (s.xtMode >= 0) SetXtMode(_session, s.xtMode);
                if (s.range >= 0) SetRange(_session, s.range);
                if (s.smooth >= 0) SetSmooth(_session, s.smooth == 1);
                Debug.Log("[SrdTuner] 保存した値を入れました: " + SavePath);
            }
            catch (Exception e) { Debug.LogWarning("[SrdTuner] 保存値を読めません: " + e.Message); }
        }

        void Save()
        {
            var s = new Saved { xtalk = _xtalk, tilt = _tilt, xtMode = _xtMode, range = _range, smooth = _smooth ? 1 : 0 };
            File.WriteAllText(SavePath, JsonUtility.ToJson(s, true));
            _err = "保存しました: " + SavePath;
            Debug.Log("[SrdTuner] " + _err);
        }

        bool _clip = true, _clipInit, _cubeMoved;

        /// <summary>シーンに入っている今の IsSpatialClippingActive（K の切り替えをそこから始める）。</summary>
        bool ReadClipping()
        {
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                var f = mb.GetType().GetField("IsSpatialClippingActive");
                if (f != null) return (bool)f.GetValue(mb);
            }
            return true;
        }

        /// <summary>SRD Manager の IsSpatialClippingActive（目のカメラの手前を斜めに切る投影）を切り替える。</summary>
        void SetClipping(bool on)
        {
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                var f = mb.GetType().GetField("IsSpatialClippingActive");
                if (f == null) continue;
                f.SetValue(mb, on);
                _clip = on;
                Debug.Log("[SrdTuner] spatial clipping " + (on ? "on" : "off"));
            }
        }

        /// <summary>検証用: -srd-cubez &lt;z&gt; で MoveCube サンプルのキューブを手前・奥へ動かす（ワールド座標の z を足す）。</summary>
        void CubeZFromArgs()
        {
            if (_cubeMoved) return;
            var args = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(args, "-srd-cubez");
            if (i < 0 || i + 1 >= args.Length) { _cubeMoved = true; return; }
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                if (mb.GetType().Name != "MoveCube") continue;
                mb.transform.position += new Vector3(0, 0, float.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture));
                Debug.Log($"[SrdTuner] cube at {mb.transform.position:F3}");
                _cubeMoved = true;
            }
        }

        bool _testBuilt;

        /// <summary>-srd-test のとき、検証用の場面（SrdDepthTest）を SRD Manager の Presence の下に作る。</summary>
        void BuildDepthTest()
        {
            if (_testBuilt || Array.IndexOf(Environment.GetCommandLineArgs(), "-srd-test") < 0) return;
            const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                for (var t = mb.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    if (t.Name != "SRDManagerBase") continue;
                    var presence = t.GetProperty("Presence")?.GetValue(mb) as Transform;
                    var settings = t.GetProperty("Settings", F)?.GetValue(mb);
                    var info = settings?.GetType().GetProperty("DeviceInfo", F)?.GetValue(settings);
                    var bb = info?.GetType().GetProperty("BodyBounds", F)?.GetValue(info);
                    if (presence == null || bb == null) return;
                    Vector3 V(string n) => (Vector3)bb.GetType().GetProperty(n, F).GetValue(bb);
                    SrdDepthTest.Build(presence, V("LeftBottom"), V("RightBottom"), V("LeftUp"));
                    _testBuilt = true;
                    _connectedAt = Time.unscaledTime; // 書き出しは場面を作ってから 8 秒後
                    return;
                }
            }
        }

        bool _dumped;

        /// <summary>検証用: -srd-dumpeyes で、接続 8 秒後（-srd-dumpdelay で変える）に左右の目のカメラの画像を persistentDataPath/eyes_*.png に書き出す。</summary>
        void DumpEyes()
        {
            if (_dumped || Array.IndexOf(Environment.GetCommandLineArgs(), "-srd-dumpeyes") < 0) return;
            if (_connectedAt < 0) _connectedAt = Time.unscaledTime;
            if (Time.unscaledTime - _connectedAt < DumpDelay()) return;
            _dumped = true;
            // 画面そのもの（SRD 側ウィンドウのバックバッファ）を同じフレームで保存
            ScreenCapture.CaptureScreenshot(Path.Combine(Application.persistentDataPath, "eyes_Screen.png"));
            StartCoroutine(DumpEyesAtEndOfFrame());
        }
        float _connectedAt = -1;

        /// <summary>-srd-dumpdelay &lt;秒&gt;（既定 8）: 読み込みに時間がかかる場面（地図など）で遅らせる。</summary>
        static float DumpDelay()
        {
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, "-srd-dumpdelay");
            return i >= 0 && i + 1 < a.Length && float.TryParse(a[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 8f;
        }

        System.Collections.IEnumerator DumpEyesAtEndOfFrame()
        {
            yield return new WaitForEndOfFrame();
            foreach (var c in FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                var rt = c.targetTexture;
                if (rt == null || !c.name.ToLowerInvariant().Contains("eye")) continue;
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                tex.Apply();
                RenderTexture.active = prev;
                var path = Path.Combine(Application.persistentDataPath, $"eyes_{c.name}.png");
                File.WriteAllBytes(path, tex.EncodeToPNG());
                RenderTexture.active = rt;
                var ftex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false, true);
                ftex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                ftex.Apply();
                RenderTexture.active = prev;
                File.WriteAllBytes(Path.ChangeExtension(path, ".exr"), ftex.EncodeToEXR(Texture2D.EXRFlags.None));
                Debug.Log($"[SrdTuner] dumped {c.name} {rt.width}x{rt.height} {rt.format} sRGB={rt.sRGB} pos={c.transform.position:F3} -> {path}");
            }
            // 同じフレームの合成結果（SRD に出す 1080x2160）も書き出す
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                for (var t = mb.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    if (t.Name != "SRDManagerBase") continue;
                    if (t.GetField("_mainRenderTexture", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(mb) is RenderTexture main)
                    {
                        var prev = RenderTexture.active;
                        RenderTexture.active = main;
                        var tex = new Texture2D(main.width, main.height, TextureFormat.RGBAFloat, false, true);
                        tex.ReadPixels(new Rect(0, 0, main.width, main.height), 0, 0);
                        tex.Apply();
                        RenderTexture.active = prev;
                        File.WriteAllBytes(Path.Combine(Application.persistentDataPath, "eyes_Composite.exr"), tex.EncodeToEXR(Texture2D.EXRFlags.None));
                        Debug.Log($"[SrdTuner] dumped composite {main.width}x{main.height} {main.format} sRGB={main.sRGB}");
                    }
                }
            }
            LogCompositerParams();
            var pose = default(HeadPose);
            GetHeadPose(_session, out pose);
            Debug.Log($"[SrdTuner] head at dump {pose.head.x:F4},{pose.head.y:F4},{pose.head.z:F4} L {pose.left.x:F4},{pose.left.y:F4},{pose.left.z:F4} R {pose.right.x:F4},{pose.right.y:F4},{pose.right.z:F4}");
            Debug.Log("[SrdTuner] dump done");
        }

        /// <summary>合成シェーダー（MobileSRDCompositer._srdShader）に渡っている値を全部書き出す。</summary>
        void LogCompositerParams()
        {
            const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                for (var t = mb.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    if (t.Name != "SRDManagerBase") continue;
                    var core = t.GetField("_srdCoreRenderer", F)?.GetValue(mb);
                    var comp = core?.GetType().GetField("_stereoCompositer", F)?.GetValue(core);
                    var mat = comp?.GetType().GetField("_srdShader", F)?.GetValue(comp) as Material;
                    var m = comp?.GetType().GetField("_appToSRDMatrix", F)?.GetValue(comp);
                    if (mat == null) { Debug.Log("[SrdTuner] compositer material not found: " + comp?.GetType().Name); return; }
                    var sb = new System.Text.StringBuilder($"[SrdTuner] compositer {comp.GetType().Name} shader={mat.shader.name}\n appToSRD=\n{m}\n");
                    var presence = t.GetProperty("Presence")?.GetValue(mb) as Transform;
                    var dv = GameObject.Find("DisplayVolume");
                    if (dv != null)
                        foreach (var tr in dv.GetComponentsInChildren<Transform>(true))
                        {
                            var rr = tr.GetComponent<Renderer>();
                            sb.Append($" tree {tr.name} active={tr.gameObject.activeInHierarchy} pos={tr.position:F4} rot={tr.rotation.eulerAngles:F1} lossy={tr.lossyScale:F4}" +
                                      (rr != null ? $" bounds={rr.bounds.center:F4}/{rr.bounds.size:F4}" : "") + "\n");
                        }
                    if (presence != null) sb.Append($" Presence pos={presence.position:F4} rot={presence.rotation.eulerAngles:F3} lossy={presence.lossyScale:F3} manager pos={mb.transform.position:F4} rot={mb.transform.rotation.eulerAngles:F3}\n");
                    foreach (var c in FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    {
                        sb.Append($" camera {c.name} enabled={c.enabled} pos={c.transform.position:F4}");
                        for (var p = c.transform; p != null; p = p.parent) sb.Append($" <- {p.name} local={p.localPosition:F4} rot={p.localRotation.eulerAngles:F2} scale={p.localScale:F3}");
                        sb.Append('\n');
                    }
                    var sh = mat.shader;
                    for (int i = 0; i < sh.GetPropertyCount(); i++)
                    {
                        var n = sh.GetPropertyName(i);
                        var ty = sh.GetPropertyType(i);
                        sb.Append($" {n}({ty})=");
                        if (ty == UnityEngine.Rendering.ShaderPropertyType.Float || ty == UnityEngine.Rendering.ShaderPropertyType.Range) sb.Append(mat.GetFloat(n).ToString("G6"));
                        else if (ty == UnityEngine.Rendering.ShaderPropertyType.Int) sb.Append(mat.GetInteger(n));
                        else if (ty == UnityEngine.Rendering.ShaderPropertyType.Vector || ty == UnityEngine.Rendering.ShaderPropertyType.Color) sb.Append(mat.GetVector(n).ToString("G6"));
                        else if (ty == UnityEngine.Rendering.ShaderPropertyType.Texture) sb.Append(mat.GetTexture(n)?.name);
                        sb.Append('\n');
                    }
                    foreach (var n in new[] { "_xx", "_yy", "_zz", "_param1", "_param2", "_param3", "_param4", "_param5", "_param6", "_param7", "_param8", "_param9", "_param10", "_param11", "_param12", "_param13", "_param14", "_param15", "_param16", "_param17", "_param18", "_param19", "_is_passthrough_left", "_width", "_height" })
                        sb.Append($" [set] {n}={mat.GetFloat(n):G6} int={mat.GetInteger(n)}\n");
                    var arr = mat.GetFloatArray("_params");
                    if (arr != null) sb.Append(" _params[").Append(arr.Length).Append("]=").Append(string.Join(",", arr)).Append('\n');
                    Debug.Log(sb.ToString());
                    return;
                }
            }
        }

        float _nextDiag;
        string _diag = "";

        /// <summary>左右の目のカメラの位置・間隔と、画面の四隅がそのカメラでどこに写るかを調べて Player.log に書く。</summary>
        void LogEyeDiag()
        {
            if (Time.unscaledTime < _nextDiag) return;
            _nextDiag = Time.unscaledTime + 2f;
            Camera l = null, r = null;
            foreach (var c in FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                var n = c.name.ToLowerInvariant();
                if (!n.Contains("eye")) continue;
                if (n.Contains("left")) l = c; else if (n.Contains("right")) r = c;
            }
            var sb = new System.Text.StringBuilder("[SrdTuner] eyes:");
            if (l == null || r == null)
            {
                foreach (var c in FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None)) sb.Append(' ').Append(c.name);
                Debug.Log(sb.ToString());
                return;
            }
            var ipd = Vector3.Distance(l.transform.position, r.transform.position);
            sb.Append($" L={l.transform.position:F3} R={r.transform.position:F3} ipdWorld={ipd:F4} lossy={l.transform.lossyScale:F3}");
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                var t = mb.GetType();
                var edges = t.GetProperty("DisplayEdges")?.GetValue(mb);
                var scale = t.GetProperty("SRDViewSpaceScale")?.GetValue(mb);
                var lens = t.GetProperty("IsLensShiftEnabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(mb);
                if (edges == null) continue;
                sb.Append($" scale={scale} lensShift={lens} ipd/scale={ipd / Convert.ToSingle(scale):F4}");
                foreach (var corner in new[] { "LeftUp", "LeftBottom", "RightBottom", "RightUp" })
                {
                    var tr = edges.GetType().GetProperty(corner)?.GetValue(edges) as Transform;
                    if (tr == null) continue;
                    var p = tr.position;
                    var vl = l.projectionMatrix.MultiplyPoint(l.worldToCameraMatrix.MultiplyPoint(p));
                    var vr = r.projectionMatrix.MultiplyPoint(r.worldToCameraMatrix.MultiplyPoint(p));
                    sb.Append($"\n  {corner} {p:F3} ndcL=({vl.x:F3},{vl.y:F3}) ndcR=({vr.x:F3},{vr.y:F3})");
                }
                break;
            }
            _diag = $"目の間隔(実寸換算): {ipd:F3}";
            Debug.Log(sb.ToString());
        }

        bool _autoConnectTried;

        /// <summary>起動引数 -srd-autoconnect のとき、サンプルの AppController の Connect ボタンの処理を 1 回だけ呼ぶ。</summary>
        void TryAutoConnect()
        {
            if (_autoConnectTried || Time.unscaledTime < 3f) return;
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-srd-autoconnect") < 0) { _autoConnectTried = true; return; }
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                var m = mb.GetType().GetMethod("OnConnectToSRDButtonCliked", BindingFlags.Instance | BindingFlags.Public);
                if (m == null) continue;
                _autoConnectTried = true;
                Debug.Log("[SrdTuner] auto connect");
                m.Invoke(mb, null);
                return;
            }
        }

        /// <summary>Manager の Settings.DeviceInfo と画面の大きさを Player.log に書く（表示の不具合を調べるため）。</summary>
        float _modelLogAt;
        bool _modelChecked;
        int _fixStep, _fixTries;
        float _fixAt;
        System.Threading.Tasks.Task<bool> _reconnect;
        // 切ってすぐつなぐと SRD の常駐側がまだ前の接続を放していない（1 秒後は ERROR_RUNTIME_FAILURE だった）。
        // Riko.exe を閉じて開き直す時も 10 秒以上空けると安定していたので、それに合わせる
        const float ReconnectWait = 12f;

        // Plugin 3.0.0 の取りこぼしの手当て（2026-12-13、5 回に 1 回ほど起きる）。
        // SRDSession は、作ってすぐ StartAsync の IsRunning() で「もう動いている」と分かると、機種を読む LoadDeviceModel を通らない。
        // 機種は既定値の SR1 のままになり、据え置き型用の合成（StereoCompositerSystem.SRD）で描かれ、MN1 では一部しか立体に見えない。
        // つながったら機種を読み直し、違っていたら一度切ってつなぎ直す（つないだまま描き方だけ差し替えると落ちた）。
        void EnsureDeviceModel()
        {
            try
            {
                var mb = FindManager(out var t);
                if (mb == null) return;
                const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                switch (_fixStep)
                {
                    case 0:
                        if (!(t.GetProperty("IsConnectionActive", F)?.GetValue(mb) is bool on && on)) return;
                        var session = t.GetField("_session", F)?.GetValue(mb);
                        if (session == null) return;
                        var st = session.GetType();
                        var now = st.GetField("_deviceModel", F)?.GetValue(session);
                        var real = st.GetMethod("LoadDeviceModel", F)?.Invoke(session, null);
                        if (real == null || real.ToString() == "Unknown") return;
                        if (Equals(now, real)) { _modelChecked = true; if (_fixTries > 0) { Debug.Log($"[SrdTuner] つなぎ直して機種 {real} になった（{_fixTries} 回目）"); LogModel(); } return; }
                        if (_fixTries >= 3) { _modelChecked = true; Debug.LogWarning($"[SrdTuner] 3 回つなぎ直しても機種が {now} のまま（本当は {real}）"); return; }
                        _fixTries++;
                        Debug.LogWarning($"[SrdTuner] 機種が {now} になっている（本当は {real}）。一度切ってつなぎ直す（{_fixTries} 回目）");
                        t.GetMethod("Disconnect", F)?.Invoke(mb, null);
                        _fixStep = 1; _fixAt = Time.unscaledTime + ReconnectWait;
                        return;
                    case 1:
                        if (Time.unscaledTime < _fixAt) return;
                        _reconnect = t.GetMethod("ConnectAsync", F)?.Invoke(mb, null) as System.Threading.Tasks.Task<bool>;
                        _fixStep = 2;
                        return;
                    case 2:
                        if (_reconnect != null && !_reconnect.IsCompleted) return;
                        var ok = _reconnect != null && !_reconnect.IsFaulted && _reconnect.Result;
                        _reconnect = null;
                        if (ok) { _fixStep = 0; return; }
                        if (_fixTries >= 3) { _modelChecked = true; Debug.LogWarning("[SrdTuner] つなぎ直せなかった（3 回）"); return; }
                        _fixTries++;
                        Debug.LogWarning($"[SrdTuner] つなぎ直しに失敗。{ReconnectWait} 秒待ってもう一度（{_fixTries} 回目）");
                        _fixStep = 1; _fixAt = Time.unscaledTime + ReconnectWait;
                        return;
                }
            }
            catch (Exception e) { _modelChecked = true; Debug.LogWarning("[SrdTuner] 機種の確認に失敗: " + e); }
        }

        // つないで 5 秒後の機種と表示の組み立て（一部だけ立体になる起動の調べもの）
        static void LogModel()
        {
            try
            {
                var mb = FindManager(out var t);
                if (mb == null) return;
                const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var session = t.GetField("_session", F)?.GetValue(mb);
                var model = session?.GetType().GetField("_deviceModel", F)?.GetValue(session);
                var desc = t.GetField("_description", F)?.GetValue(mb);
                var sb = new System.Text.StringBuilder($"[SrdTuner] model={model} description:\n");
                Dump(desc, "desc", sb, 0);
                Debug.Log(sb.ToString());
            }
            catch (Exception e) { Debug.LogWarning("[SrdTuner] model log failed: " + e); }
        }

        static MonoBehaviour FindManager(out Type type)
        {
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
                for (var t = mb.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                    if (t.Name == "SRDManagerBase") { type = t; return mb; }
            type = null; return null;
        }

        static void DumpDeviceInfo()
        {
            try
            {
                foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
                {
                    for (var t = mb.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                    {
                        if (t.Name != "SRDManagerBase") continue;
                        var settings = t.GetProperty("Settings", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(mb);
                        var sb = new System.Text.StringBuilder("[SrdTuner] device info:\n");
                        Dump(settings, "Settings", sb, 0);
                        sb.Append($"Screen {Screen.width}x{Screen.height}, displays:");
                        foreach (var d in Display.displays) sb.Append($" [{d.systemWidth}x{d.systemHeight} render {d.renderingWidth}x{d.renderingHeight} active={d.active}]");
                        sb.Append($"\ncolorSpace={QualitySettings.activeColorSpace} quality={QualitySettings.names[QualitySettings.GetQualityLevel()]} gfx={SystemInfo.graphicsDeviceName}");
                        Debug.Log(sb.ToString());
                        return;
                    }
                }
            }
            catch (Exception e) { Debug.LogWarning("[SrdTuner] dump failed: " + e); }
        }

        static void Dump(object o, string name, System.Text.StringBuilder sb, int depth)
        {
            if (o == null || depth > 4) { sb.Append(' ', depth * 2).Append(name).Append(" = ").Append(o).Append('\n'); return; }
            var t = o.GetType();
            if (t.IsPrimitive || t.IsEnum || o is string || t.Namespace == "UnityEngine" || o is System.Collections.IEnumerable)
            {
                var s = o is Array a ? string.Join(",", System.Linq.Enumerable.Cast<object>(a)) : o.ToString();
                sb.Append(' ', depth * 2).Append(name).Append(" = ").Append(s).Append('\n');
                return;
            }
            sb.Append(' ', depth * 2).Append(name).Append(" (").Append(t.Name).Append(")\n");
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var f in t.GetFields(F)) Dump(f.GetValue(o), f.Name, sb, depth + 1);
            foreach (var p in t.GetProperties(F))
                if (p.GetIndexParameters().Length == 0 && p.CanRead)
                    try { Dump(p.GetValue(o), p.Name, sb, depth + 1); } catch { }
        }

        /// <summary>シーン内の SRD Manager の session id を探す（SRDManagerBase._session._sessionId）。</summary>
        static int FindSessionId()
        {
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                for (var t = mb.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    if (t.Name != "SRDManagerBase") continue;
                    var session = t.GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(mb);
                    if (session == null) return -1;
                    var id = session.GetType().GetField("_sessionId", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(session);
                    // IsRunning() は呼ばない。あれは「動き出していたら _isRunning を立てる」副作用があり、機種を読む処理（LoadDeviceModel）を通らない。
                    // Plugin が接続を待っている間にこちらが先に呼ぶと、Plugin の WaitForRunningState が「もう動いている」で素通りし、
                    // 機種が既定値の SR1 のまま → 据え置き型（SR1/SR2）用の合成で描いて、MN1 では一部しか立体に見えなかった（2026-12-13）。
                    // 状態はフィールドを読むだけにする。
                    var running = session.GetType().GetField("_isRunning", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(session);
                    if (id is int i && i >= 0 && (running == null || running is bool b && b)) return i;
                    return -1;
                }
            }
            return -1;
        }

        void OnGUI()
        {
            if (!_show) return;
            var h = _pose.head;
            var text =
                $"SRD 調整（F1 で隠す）  {_status}\n" +
                $"←/→ Xtalk Adjust: {_xtalk}\n" +
                $"↓/↑ System Tilt: {_tilt}°\n" +
                $"C  Crosstalk Correction: {_xtMode}\n" +
                $"G  Sensor Range: {_range}\n" +
                $"P  Pose Smoother: {(_smooth ? "on" : "off")}\n" +
                $"V  顔カメラ表示: {(_camWin ? "on" : "off")}   R 追跡やり直し   S 保存\n" +
                $"K  手前の斜め切り取り: {(_clip ? "on" : "off")}\n" +
                $"頭の位置 (m): {h.x:F3}, {h.y:F3}, {h.z:F3}\n" +
                _err;
            var style = new GUIStyle(GUI.skin.box) { fontSize = 18, alignment = TextAnchor.UpperLeft, wordWrap = true };
            // 下端に出す（サンプルの Connect ボタンが上にあるため）
            var w = Mathf.Min(520, Screen.width - 20);
            GUI.Box(new Rect(10, Screen.height - 290, w, 280), text, style);
        }
    }
}
