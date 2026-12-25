using System;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace SRDDepth
{
    /// <summary>
    /// 取り込んだ動画を、深度で凹凸をつけた板として ELF-MN1 の画面の面に置く。
    /// 置き方: SRD の Prefab の座標（画面の下辺の中心が原点、画面は高さ 12.33cm・奥行き 5.75cm で 25° 奥へ倒れている）で、
    /// 画面の中心に、画面に沿って置く。板の z（+ が奥）を深度で動かす（シェーダー SRDDepth/DepthSurface）。
    /// キー: ↑↓ 立体の強さ、←→ 前後の位置、R 既定に戻す。手の操作（HandCommands、UDP 9335）でも同じことができる。ホイール・PageDown/Up・N/B 次/前の動画、Space 再生/一時停止、M 音。設定は persistentDataPath/depth.json。
    /// </summary>
    public class DepthSurface : MonoBehaviour
    {
        public const float PanelH = 0.1233f, PanelD = 0.0575f, PanelW = 0.068f;
        public static readonly float PanelTilt = Mathf.Atan2(PanelD, PanelH) * Mathf.Rad2Deg;
        public static Vector3 ScreenCenter => new Vector3(0, PanelH / 2, PanelD / 2);
        public static Vector3 ScreenInward => new Vector3(0, -Mathf.Sin(PanelTilt * Mathf.Deg2Rad), Mathf.Cos(PanelTilt * Mathf.Deg2Rad));
        public static Vector3 ScreenUp => new Vector3(0, Mathf.Cos(PanelTilt * Mathf.Deg2Rad), Mathf.Sin(PanelTilt * Mathf.Deg2Rad));

        public Material material;   // SRDDepth/DepthSurface
        public int gridLong = 320;  // 長い辺の頂点数

        [Serializable]
        public class Config
        {
            public float nearCm = 1.0f;   // 一番手前（画面より手前へ）。二重が出にくいのは 2cm 未満
            public float farCm = 2.5f;    // 一番奥（画面より奥へ）
            public float shiftCm = 0f;    // 全体を奥へ
            public float fill = 0.97f;    // 画面に対する大きさ
            public bool sound = false;     // 音を出す（DepthUI の音のボタン・M キー）
            public string site = "tiktok"; // 最後に開いたサイト（DepthUI.Sites の key）。次の起動はここから
        }

        public static Config LoadConfig()
        {
            var c = new Config();
            try { var p = Path.Combine(Application.persistentDataPath, "depth.json"); if (File.Exists(p)) JsonUtility.FromJsonOverwrite(File.ReadAllText(p), c); }
            catch (Exception e) { Debug.LogWarning(e); }
            return c;
        }

        public string Site { get => _cfg.site; set { _cfg.site = value; Save(); } }
        public bool Sound { get => _cfg.sound; set { _cfg.sound = value; Save(); Send(value ? "sound on" : "sound off"); } }
        /// <summary>立体の強さ（既定を 1 とする）</summary>
        public float Strength => _cfg.nearCm / new Config().nearCm;

        public void Stronger(bool up)
        {
            var k = up ? 1.2f : 1 / 1.2f;
            _cfg.nearCm *= k; _cfg.farCm *= k;
            Save();
        }

        public void ResetDepth()
        {
            var site = _cfg.site;
            _cfg = new Config { site = site };
            Save();
        }

        void Save()
        {
            Debug.Log($"[Depth] 手前 {_cfg.nearCm - _cfg.shiftCm:F2}cm 奥 {_cfg.farCm + _cfg.shiftCm:F2}cm サイト {_cfg.site}");
            if (DepthBoot.Has("-depth-hand-port")) return;   // 確認用の窓は depth.json を書かない
            try { File.WriteAllText(CfgPath, JsonUtility.ToJson(_cfg, true)); } catch (Exception e) { Debug.LogWarning(e); }
        }

        Config _cfg = new Config();
        DepthCastReader _reader;
        public long Frames => _reader?.Frames ?? 0;
        MeshFilter _mf;
        Material _mat;
        Vector2 _size;
        float _aspect = -1;
        float _logAt;
        long _lastFrames;
        string CfgPath => Path.Combine(Application.persistentDataPath, "depth.json");

        void Awake()
        {
            _cfg = LoadConfig();
            float F(string name, float v) { var s = DepthBoot.Arg(name); return s != null && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : v; }
            _cfg.nearCm = F("-depth-near", _cfg.nearCm);
            _cfg.farCm = F("-depth-far", _cfg.farCm);
            _cfg.shiftCm = F("-depth-shift", _cfg.shiftCm);
            _reader = new DepthCastReader();
            transform.localPosition = ScreenCenter;
            transform.localRotation = Quaternion.LookRotation(ScreenInward, ScreenUp);
            _mf = gameObject.AddComponent<MeshFilter>();
            var mr = gameObject.AddComponent<MeshRenderer>();
            _mat = new Material(material);
            mr.sharedMaterial = _mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            BuildMesh(9f / 16f);
            StartHandListener();
            Debug.Log($"[Depth] 手前 {_cfg.nearCm}cm 奥 {_cfg.farCm}cm ずらし {_cfg.shiftCm}cm");
        }

        void BuildMesh(float aspect)
        {
            _aspect = aspect;
            var maxW = PanelW * _cfg.fill; var maxH = PanelH * _cfg.fill;
            _size = aspect > maxW / maxH ? new Vector2(maxW, maxW / aspect) : new Vector2(maxH * aspect, maxH);
            int nx, ny;
            if (aspect >= 1) { nx = gridLong; ny = Mathf.Max(2, Mathf.RoundToInt(gridLong / aspect)); }
            else { ny = gridLong; nx = Mathf.Max(2, Mathf.RoundToInt(gridLong * aspect)); }
            var v = new Vector3[nx * ny];
            var uv = new Vector2[nx * ny];
            for (var j = 0; j < ny; j++)
            for (var i = 0; i < nx; i++)
            {
                var u = new Vector2(i / (nx - 1f), j / (ny - 1f));
                uv[j * nx + i] = u;
                v[j * nx + i] = new Vector3((u.x - 0.5f) * _size.x, (u.y - 0.5f) * _size.y, 0);
            }
            var idx = new int[(nx - 1) * (ny - 1) * 6];
            var k = 0;
            for (var j = 0; j < ny - 1; j++)
            for (var i = 0; i < nx - 1; i++)
            {
                var a = j * nx + i; var b = a + 1; var c = a + nx; var d = c + 1;
                idx[k++] = a; idx[k++] = c; idx[k++] = b;
                idx[k++] = b; idx[k++] = c; idx[k++] = d;
            }
            var m = new Mesh { indexFormat = UnityEngine.Rendering.IndexFormat.UInt32, name = "DepthGrid" };
            m.vertices = v; m.uv = uv; m.triangles = idx;
            // 頂点はシェーダーで前後に動くので、境界は前後に広く取る
            m.bounds = new Bounds(Vector3.zero, new Vector3(_size.x, _size.y, 0.2f));
            if (_mf.sharedMesh != null) Destroy(_mf.sharedMesh);
            _mf.sharedMesh = m;
        }

        float _soundAt = 3f;

        bool _monoDone;
        /// <summary>撮影用: -depth-mono で片目の絵を両目に出す（SRD の IsSRRenderingActive = false。視線追従は SDK 側で続く想定）。F9 で切り替え</summary>
        void ApplyMono()
        {
            var m = FindAnyObjectByType<SRD.Core.SRDManager>();
            if (m == null) return;
            if (!_monoDone) { _monoDone = true; if (DepthBoot.Has("-depth-mono")) { m.IsSRRenderingActive = false; Hud("撮影用: 片目の絵（F9 で戻す）"); } }
            if (Input.GetKeyDown(KeyCode.F9)) { m.IsSRRenderingActive = !m.IsSRRenderingActive; Hud(m.IsSRRenderingActive ? "立体に戻しました" : "撮影用: 片目の絵"); }
        }

        void Update()
        {
            ApplyMono();
            // depthcast は音の設定を知らないので、起動してしばらくは時々送る（depthcast の起動を待つ）
            if (_soundAt > 0 && Time.unscaledTime >= _soundAt)
            {
                Send(_cfg.sound ? "sound on" : "sound off");
                _soundAt = Time.unscaledTime < 30f ? Time.unscaledTime + 3f : -1;
            }
            if (_reader.Poll())
            {
                var c = _reader.Color;
                var a = (float)c.width / c.height;
                if (Mathf.Abs(a - _aspect) > 0.005f) BuildMesh(a);
                _mat.SetTexture("_MainTex", c);
                _mat.SetTexture("_DepthTex", _reader.Depth);
            }
            Keys();
            HandCommands();
            _mat.SetFloat("_Near", _cfg.nearCm / 100f);
            _mat.SetFloat("_Far", _cfg.farCm / 100f);
            _mat.SetFloat("_Shift", _cfg.shiftCm / 100f);
            _mat.SetVector("_Size", new Vector4(_size.x, _size.y, 0, 0));
            if (Time.realtimeSinceStartup >= _logAt)
            {
                var dt = Time.realtimeSinceStartup - (_logAt - 5f);
                if (_logAt > 0) Debug.Log($"[Depth] 受け取り {(_reader.Frames - _lastFrames) / dt:F1} fps, 遅れ {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _reader.LastStamp} ms, 表示 {1f / Time.smoothDeltaTime:F0} fps");
                _lastFrames = _reader.Frames;
                _logAt = Time.realtimeSinceStartup + 5f;
            }
        }

        System.Net.Sockets.UdpClient _udp;
        float _wheelAt;

        /// <summary>ブラウザの操作を depthcast.py（127.0.0.1:9334）へ送る。</summary>
        public void Send(string cmd)
        {
            if (DepthBoot.Has("-depth-hand-port")) return;   // 確認用の窓（別の番号で手の合図を受ける）は、動いている depthcast へ何も送らない
            try
            {
                _udp ??= new System.Net.Sockets.UdpClient();
                var b = System.Text.Encoding.ASCII.GetBytes(cmd);
                _udp.Send(b, b.Length, "127.0.0.1", 9334);
            }
            catch (Exception e) { Debug.LogWarning(e.Message); }
        }

        void Keys()
        {
            // ブラウザ: ホイール・PageDown/PageUp・N/B で次/前の動画、Space で再生/一時停止、M で音を出す
            var wheel = Input.mouseScrollDelta.y;
            if (wheel != 0 && Time.unscaledTime >= _wheelAt) { Send(wheel < 0 ? "next" : "prev"); _wheelAt = Time.unscaledTime + 0.5f; }
            if (Input.GetKeyDown(KeyCode.PageDown) || Input.GetKeyDown(KeyCode.N)) Send("next");
            if (Input.GetKeyDown(KeyCode.PageUp) || Input.GetKeyDown(KeyCode.B)) Send("prev");
            if (Input.GetKeyDown(KeyCode.Space)) Send("toggle");
            if (Input.GetKeyDown(KeyCode.T)) Send("tutorial");   // 手の操作の練習を始める / 飛ばす
            if (Input.GetKeyDown(KeyCode.V)) Send("tutvoice");   // 練習の声のあり・なし（動画の音 M とは別）
            if (Input.GetKeyDown(KeyCode.M)) Sound = !Sound;
            if (Input.GetKeyDown(KeyCode.UpArrow)) Stronger(true);
            if (Input.GetKeyDown(KeyCode.DownArrow)) Stronger(false);
            if (Input.GetKeyDown(KeyCode.LeftArrow)) { _cfg.shiftCm -= 0.25f; Save(); }
            if (Input.GetKeyDown(KeyCode.RightArrow)) { _cfg.shiftCm += 0.25f; Save(); }
            if (Input.GetKeyDown(KeyCode.R)) ResetDepth();
        }

        // ---- 手の操作（depthcast.py --hand の handnav.py から UDP 127.0.0.1:9335）----
        // next / prev: 次・前の動画、site +1 / site -1: サイトを切り替え、sound toggle: 音、
        // adjust begin → shift <cm>（始めからの差）/ strength <倍率>（始めからの比）→ adjust end（保存）、hud <文字>: 表示だけ、
        // status {"g":止めるゲージ 0〜1,"t":"文字","s":"短い 2 行"}: 認識の状態の板（s があれば s を出す）
        public const int HandPort = 9335;
        System.Net.Sockets.UdpClient _handUdp;
        readonly System.Collections.Concurrent.ConcurrentQueue<string> _handCmds = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Config _adjBase;
        /// <summary>手の操作の表示（DepthUI が出す）</summary>
        public string HudText { get; private set; } = "";
        public float HudUntil { get; private set; }
        public bool Adjusting => _adjBase != null;
        /// <summary>手の認識の状態（handnav が 10 回 / 秒送る。DepthUI が画面の上の板に出す）</summary>
        public string StatusText { get; private set; } = "";
        public float StatusGauge { get; private set; }
        /// <summary>状態の板を出していない時に出す最小限の 1 行（設定モードの中だけ。handnav の m）</summary>
        public string StatusMin { get; private set; } = "";
        public float StatusAt { get; private set; } = -100f;
        [Serializable] public class HandTut { public int i, n, s; public string icon, title, text, stage, gl, hs; public float g, g2 = -1; }
        [Serializable] class HandStatus { public float g; public string t, s, m; public HandTut tut; }
        /// <summary>手の操作の練習（handnav が status の tut で送る。n == 0 なら練習していない）</summary>
        public HandTut Tutorial { get; private set; }

        void StartHandListener()
        {
            try
            {
                _handUdp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, int.TryParse(DepthBoot.Arg("-depth-hand-port"), out var hp) ? hp : HandPort));
                new System.Threading.Thread(() =>
                {
                    var ep = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
                    while (true)
                    {
                        try { _handCmds.Enqueue(System.Text.Encoding.UTF8.GetString(_handUdp.Receive(ref ep)).Trim()); }
                        catch { return; }
                    }
                }) { IsBackground = true, Name = "hand" }.Start();
            }
            catch (Exception e) { Debug.LogWarning("[Depth] 手の操作を受けられない: " + e.Message); }
        }

        void Hud(string text, float sec = 1.2f) { HudText = text; HudUntil = Time.unscaledTime + sec; }

        void HandCommands()
        {
            while (_handCmds.TryDequeue(out var cmd))
            {
                var sp = cmd.IndexOf(' ');
                var head = sp < 0 ? cmd : cmd.Substring(0, sp);
                var arg = sp < 0 ? "" : cmd.Substring(sp + 1);
                float.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var v);
                switch (head)
                {
                    case "next": Send("next"); Hud("▼ 次"); break;
                    case "prev": Send("prev"); Hud("▲ 前"); break;
                    case "sound": Sound = !Sound; Hud(Sound ? "音 あり" : "音 なし"); break;
                    case "site":
                    {
                        var i = Array.FindIndex(DepthUI.Sites, s => s.key == Site);
                        var n = DepthUI.Sites.Length;
                        var st = DepthUI.Sites[((i < 0 ? 0 : i) + (v < 0 ? -1 : 1) + n) % n];
                        Site = st.key; Send(st.cmd); Hud(st.label, 1.6f);
                        break;
                    }
                    case "adjust":
                        if (arg == "begin") { _adjBase = JsonUtility.FromJson<Config>(JsonUtility.ToJson(_cfg)); Hud("調整", 0.8f); }
                        else if (_adjBase != null) { _adjBase = null; Save(); Hud("決定", 0.8f); }
                        break;
                    case "shift":
                        if (_adjBase == null) break;
                        _cfg.shiftCm = Mathf.Clamp(_adjBase.shiftCm + v, -3f, 3f);
                        Hud($"位置 {(_cfg.shiftCm >= 0 ? "奥" : "手前")} {Mathf.Abs(_cfg.shiftCm):0.00}cm", 0.6f);
                        break;
                    case "strength":
                    {
                        if (_adjBase == null) break;
                        var d = new Config();
                        var k = Mathf.Clamp(_adjBase.nearCm * Mathf.Max(0.01f, v), d.nearCm * 0.3f, d.nearCm * 3f) / _adjBase.nearCm;
                        _cfg.nearCm = _adjBase.nearCm * k; _cfg.farCm = _adjBase.farCm * k;
                        Hud($"3D ×{Strength:0.0}", 0.6f);
                        break;
                    }
                    case "hud": Hud(arg, 1.0f); break;
                    case "status":
                        try
                        {
                            var st = JsonUtility.FromJson<HandStatus>(arg); StatusText = !string.IsNullOrEmpty(st.s) ? st.s : (st.t ?? ""); StatusMin = st.m ?? ""; StatusGauge = st.g; StatusAt = Time.unscaledTime;
                            Tutorial = st.tut != null && st.tut.n > 0 ? st.tut : null;
                        }
                        catch { }
                        break;
                }
            }
        }

        void OnDestroy() { _reader?.Dispose(); _udp?.Close(); _handUdp?.Close(); }
    }
}
