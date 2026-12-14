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
    /// キー: ↑↓ 立体の強さ、←→ 前後の位置、R 既定に戻す。ホイール・PageDown/Up・N/B 次/前の動画、Space 再生/一時停止、M 音。設定は persistentDataPath/depth.json。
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

        void Update()
        {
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
            if (Input.GetKeyDown(KeyCode.M)) Sound = !Sound;
            if (Input.GetKeyDown(KeyCode.UpArrow)) Stronger(true);
            if (Input.GetKeyDown(KeyCode.DownArrow)) Stronger(false);
            if (Input.GetKeyDown(KeyCode.LeftArrow)) { _cfg.shiftCm -= 0.25f; Save(); }
            if (Input.GetKeyDown(KeyCode.RightArrow)) { _cfg.shiftCm += 0.25f; Save(); }
            if (Input.GetKeyDown(KeyCode.R)) ResetDepth();
        }

        void OnDestroy() { _reader?.Dispose(); _udp?.Close(); }
    }
}
