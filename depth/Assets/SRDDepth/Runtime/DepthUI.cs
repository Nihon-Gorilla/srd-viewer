using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace SRDDepth
{
    /// <summary>
    /// 画面の下の操作バー。マウスを動かすと出て、3 秒触らないと消える（起動直後は 6 秒）。
    ///   上の段: TikTok / Shorts / 手元の動画（ドキュメント\SRDViewer\Clips）の切り替え
    ///   下の段: 前 / 再生・停止 / 次 / 音 | 立体を弱く / 強さ（押すと既定に戻す）/ 強く
    /// 画面の面（DepthSurface の 2mm 手前）に置く。
    /// マウス: SRD の絵は Unity の主窓ではなく SRD の画面に開いた別の窓に出るので、Input.mousePosition は使えない。
    /// Win32 でカーソルの位置とボタンを読み、この exe の一番大きい窓（SRD の画面）の中で、
    /// 真ん中の縦長の部分（高さ:幅 = 2:1、ELF-MN1 の 1080×2160）を画面の面に対応させる。
    /// キー 1・2・3 でもサイトを切り替える。-depth-ui を付けるとずっと出す、-depth-noui で出さない（確認・撮影用）。
    /// </summary>
    public class DepthUI : MonoBehaviour
    {
        public Material material;   // SRDDepth/UI
        public DepthSurface surface;

        public static readonly (string key, string label, string cmd)[] Sites =
        {
            ("tiktok", "TikTok", "open https://www.tiktok.com/foryou"),
            ("shorts", "Shorts", "open https://www.youtube.com/shorts"),
            ("clips", "手元の動画", "clips"),
        };

        const float mm = 0.001f;
        static readonly Color Accent = new Color(1f, 0.17f, 0.33f);

        class Button
        {
            public Rect r;              // 画面の面の上の位置 [m]（中心が原点、x 右、y 上）
            public Action act;
            public Func<bool> on;       // 選ばれている
            public Material bg;         // ホバー・選択の時の背景
            public List<Material> fg = new List<Material>();   // 図形
            public TextMesh text;
            public float hover;         // 0..1（なめらかに）
        }

        readonly List<Button> _buttons = new List<Button>();
        readonly List<Material> _arcs = new List<Material>(), _cross = new List<Material>();
        Button _soundBtn;
        readonly List<Material> _textMats = new List<Material>();
        Font _font;
        Material _panel, _segTrack, _divider;
        TextMesh _strength, _hud, _status;
        Material _statusBg, _gaugeTrack, _gaugeFill;
        Transform _gaugeFillT;
        float _gaugeW, _statusAlpha, _tutAlpha;
        // 手の操作の練習の板（画面の真ん中）: 絵（記号）・題・説明・できたかのゲージ・何番目か
        TextMesh _tutIcon, _tutTitle, _tutText, _tutStep;
        Material _tutBg, _tutTrack, _tutFill;
        Transform _tutFillT;
        float _tutGaugeW;
        readonly List<Material> _dots = new List<Material>();
        float _shownUntil;
        Vector2Int _lastCursor;
        float _alpha;
        bool _always, _never, _wasDown;

        static float SlantH => Mathf.Sqrt(DepthSurface.PanelH * DepthSurface.PanelH + DepthSurface.PanelD * DepthSurface.PanelD);

        void Start()
        {
            _always = DepthBoot.Has("-depth-ui");
            _never = DepthBoot.Has("-depth-noui");  // 撮影用
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Yu Gothic UI Semibold", "Yu Gothic UI", "Meiryo UI", "Segoe UI", "Segoe UI Emoji", "Segoe UI Symbol", "Arial" }, 64);
            transform.localPosition = new Vector3(0, 0, -0.002f);
            transform.localRotation = Quaternion.identity;

            float bottom = -SlantH / 2;
            // 板: 幅 60mm、高さ 22mm、角の丸み 5mm、下から 4mm
            var panel = new Rect(-30 * mm, bottom + 4 * mm, 60 * mm, 22 * mm);
            _panel = Shape("Panel", RoundRect(panel.size, 5 * mm), panel.center, new Color(0.05f, 0.05f, 0.06f, 0.78f), 0);

            // 上の段: サイトの切り替え（つながった 1 本のつまみ）
            var segY = panel.yMax - 7 * mm;
            var seg = new Rect(-27 * mm, segY - 3.5f * mm, 54 * mm, 7 * mm);
            _segTrack = Shape("SegTrack", RoundRect(seg.size, 3.5f * mm), seg.center, new Color(1, 1, 1, 0.08f), 1);
            var sw = seg.width / Sites.Length;
            for (var i = 0; i < Sites.Length; i++)
            {
                var s = Sites[i];
                var r = new Rect(seg.x + i * sw, seg.y, sw, seg.height);
                var b = NewButton(r, () => Open(s.key), () => surface.Site == s.key, 3.2f * mm);
                b.text = Text(s.label, r.center, s.label.Length > 4 ? 2.0f : 2.3f);
            }

            // 下の段: 再生（丸いボタン）と立体の強さ
            var rowY = panel.y + 6.5f * mm;
            const float d = 6.6f;  // 丸の直径 [mm]
            float x = -27 * mm + d / 2 * mm;
            var prev = NewButton(Circle(x, rowY, d), () => surface.Send("prev"), null, d / 2 * mm);
            Icon(prev, Triangle(new Vector2(x, rowY + 0.5f * mm), 3.2f * mm, true));
            x += 7.6f * mm;
            var play = NewButton(Circle(x, rowY, d), () => surface.Send("toggle"), null, d / 2 * mm);
            Icon(play, Triangle(new Vector2(x - 1.3f * mm, rowY), 2.8f * mm, false, true));
            Icon(play, Bar(new Vector2(x + 0.9f * mm, rowY), 0.55f * mm, 2.8f * mm));
            Icon(play, Bar(new Vector2(x + 2.0f * mm, rowY), 0.55f * mm, 2.8f * mm));
            x += 7.6f * mm;
            var next = NewButton(Circle(x, rowY, d), () => surface.Send("next"), null, d / 2 * mm);
            Icon(next, Triangle(new Vector2(x, rowY - 0.5f * mm), 3.2f * mm, false));
            x += 7.6f * mm;
            var snd = NewButton(Circle(x, rowY, d), () => surface.Sound = !surface.Sound, null, d / 2 * mm);
            Speaker(snd, new Vector2(x - 0.4f * mm, rowY));
            _soundBtn = snd;

            _divider = Shape("Divider", RoundRect(new Vector2(0.25f * mm, 5 * mm), 0.12f * mm), new Vector2(x + 4.8f * mm, rowY), new Color(1, 1, 1, 0.18f), 1);

            // 立体: − ●●●●● ＋（中の点の数が強さ。点の所を押すと既定に戻す）
            float rx = 27 * mm - d / 2 * mm;
            var plus = NewButton(Circle(rx, rowY, d), () => surface.Stronger(true), null, d / 2 * mm);
            Icon(plus, Bar(new Vector2(rx, rowY), 2.8f * mm, 0.5f * mm));
            Icon(plus, Bar(new Vector2(rx, rowY), 0.5f * mm, 2.8f * mm));
            float lx = x + 4.8f * mm + 1.0f * mm + d / 2 * mm;
            var minus = NewButton(Circle(lx, rowY, d), () => surface.Stronger(false), null, d / 2 * mm);
            Icon(minus, Bar(new Vector2(lx, rowY), 2.8f * mm, 0.5f * mm));
            var mid = (lx + rx) / 2;
            var meter = new Rect(lx + d / 2 * mm, rowY - 3.5f * mm, rx - lx - d * mm, 7 * mm);
            NewButton(meter, () => surface.ResetDepth(), null, 3.5f * mm);
            for (var i = 0; i < 5; i++)
                _dots.Add(Shape("Dot", RoundRect(new Vector2(1.1f * mm, 1.1f * mm), 0.55f * mm), new Vector2(mid + (i - 2) * 1.8f * mm, rowY + 0.9f * mm), Color.white, 3));
            _strength = Text("3D", new Vector2(mid, rowY - 1.6f * mm), 1.5f);

            // 手の操作の表示（操作バーの上）
            _hud = Text("", new Vector2(0, panel.yMax + 6 * mm), 4f);

            // 手の認識の状態の板（画面の上。手の操作を使っている間だけ出る）: 今の形・止めるゲージ・モード・値・直近の操作・操作一覧
            var top = SlantH / 2;
            var sb = new Rect(-32 * mm, top - 3 * mm - 34 * mm, 64 * mm, 34 * mm);
            _statusBg = Shape("StatusBg", RoundRect(sb.size, 3 * mm), sb.center, new Color(0.05f, 0.05f, 0.06f, 0.72f), 0);
            _gaugeW = sb.width - 6 * mm;
            _gaugeTrack = Shape("GaugeTrack", RoundRect(new Vector2(_gaugeW, 1.2f * mm), 0.6f * mm), new Vector2(0, sb.yMax - 3 * mm), new Color(1, 1, 1, 0.15f), 1);
            _gaugeFill = Shape("GaugeFill", RoundRect(new Vector2(_gaugeW, 1.2f * mm), 0.6f * mm), new Vector2(0, sb.yMax - 3 * mm), Accent, 2);
            _gaugeFillT = transform.Find("GaugeFill");
            _status = Text("", new Vector2(sb.x + 3 * mm, sb.yMax - 5 * mm), 1.7f);
            _status.anchor = TextAnchor.UpperLeft;
            _status.alignment = TextAlignment.Left;

            var tb = new Rect(-31 * mm, -24 * mm, 62 * mm, 48 * mm);
            _tutBg = Shape("TutBg", RoundRect(tb.size, 4 * mm), tb.center, new Color(0.04f, 0.04f, 0.05f, 0.9f), 1);
            _tutStep = Text("", new Vector2(0, tb.yMax - 4 * mm), 1.8f);
            _tutIcon = Text("", new Vector2(0, tb.yMax - 15 * mm), 9f);
            _tutTitle = Text("", new Vector2(0, tb.y + 20 * mm), 3.2f);
            _tutText = Text("", new Vector2(0, tb.y + 12.5f * mm), 1.8f);
            _tutGaugeW = tb.width - 10 * mm;
            _tutTrack = Shape("TutTrack", RoundRect(new Vector2(_tutGaugeW, 1.6f * mm), 0.8f * mm), new Vector2(0, tb.y + 5 * mm), new Color(1, 1, 1, 0.15f), 2);
            _tutFill = Shape("TutFill", RoundRect(new Vector2(_tutGaugeW, 1.6f * mm), 0.8f * mm), new Vector2(0, tb.y + 5 * mm), Accent, 3);
            _tutFillT = transform.Find("TutFill");
            foreach (var tm in new[] { _tutStep, _tutIcon, _tutTitle, _tutText })
                tm.transform.localPosition += new Vector3(0, 0, -0.0008f);   // 板より手前

            _shownUntil = Time.unscaledTime + 6f;
            Font.textureRebuilt += OnFontRebuilt;
        }

        void OnDestroy() => Font.textureRebuilt -= OnFontRebuilt;

        void OnFontRebuilt(Font f)
        {
            if (f != _font) return;
            foreach (var m in _textMats) m.mainTexture = _font.material.mainTexture;
        }

        void Open(string key)
        {
            foreach (var s in Sites)
                if (s.key == key) { surface.Site = key; surface.Send(s.cmd); }
        }

        // ---- 形 ----

        static Rect Circle(float x, float y, float dMm) => new Rect(x - dMm / 2 * mm, y - dMm / 2 * mm, dMm * mm, dMm * mm);

        static Mesh RoundRect(Vector2 size, float radius, int seg = 8)
        {
            radius = Mathf.Min(radius, size.x / 2, size.y / 2);
            var v = new List<Vector3> { Vector3.zero };
            var hx = size.x / 2 - radius; var hy = size.y / 2 - radius;
            var corners = new[] { new Vector2(hx, hy), new Vector2(-hx, hy), new Vector2(-hx, -hy), new Vector2(hx, -hy) };
            for (var c = 0; c < 4; c++)
                for (var i = 0; i <= seg; i++)
                {
                    var a = (c * 90 + i * 90f / seg) * Mathf.Deg2Rad;
                    v.Add(corners[c] + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radius);
                }
            var idx = new List<int>();
            for (var i = 1; i < v.Count; i++) { idx.Add(0); idx.Add(i % (v.Count - 1) + 1); idx.Add(i); }
            var m = new Mesh();
            m.SetVertices(v);
            m.SetUVs(0, new List<Vector2>(new Vector2[v.Count]));
            m.SetTriangles(idx, 0);
            return m;
        }

        static Mesh Poly(params Vector2[] p)
        {
            var m = new Mesh();
            var v = new List<Vector3>();
            foreach (var q in p) v.Add(q);
            var idx = new List<int>();
            for (var i = 1; i < p.Length - 1; i++) { idx.Add(0); idx.Add(i + 1); idx.Add(i); }
            m.SetVertices(v);
            m.SetUVs(0, new List<Vector2>(new Vector2[v.Count]));
            m.SetTriangles(idx, 0);
            return m;
        }

        /// <summary>三角: up = 上向き（前）/ 下向き（次）、right = 右向き（再生）</summary>
        static (Mesh, Vector2) Triangle(Vector2 c, float s, bool up, bool right = false)
        {
            var h = s * 0.8f;
            if (right) return (Poly(new Vector2(-h / 2, -s / 2), new Vector2(h / 2, 0), new Vector2(-h / 2, s / 2)), c);
            return up ? (Poly(new Vector2(-s / 2, -h / 2), new Vector2(0, h / 2), new Vector2(s / 2, -h / 2)), c)
                      : (Poly(new Vector2(-s / 2, h / 2), new Vector2(s / 2, h / 2), new Vector2(0, -h / 2)), c);
        }

        static (Mesh, Vector2) Bar(Vector2 c, float w, float h) => (RoundRect(new Vector2(w, h), Mathf.Min(w, h) * 0.3f, 2), c);

        void Speaker(Button b, Vector2 c)
        {
            Icon(b, (Poly(new Vector2(-1.6f * mm, -0.7f * mm), new Vector2(-1.6f * mm, 0.7f * mm), new Vector2(-0.6f * mm, 0.7f * mm),
                          new Vector2(0.6f * mm, 1.6f * mm), new Vector2(0.6f * mm, -1.6f * mm), new Vector2(-0.6f * mm, -0.7f * mm)), c));
            // 消音の時の ×
            var xc = c + new Vector2(2.1f * mm, 0);
            for (var k = 0; k < 2; k++)
            {
                var dir = new Vector2(1, k == 0 ? 1 : -1).normalized * 1.1f * mm; var n = new Vector2(-dir.y, dir.x).normalized * 0.22f * mm;
                _cross.Add(Shape("Cross", Poly(-dir - n, -dir + n, dir + n, dir - n), xc, Color.white, 3));
            }
            for (var k = 0; k < 2; k++)  // 音の弧
            {
                var r = (1.4f + k * 1.0f) * mm;
                var pts = new List<Vector2>();
                for (var i = 0; i <= 6; i++) { var a = (-40 + i * 80f / 6) * Mathf.Deg2Rad; pts.Add(new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r); }
                for (var i = 0; i < 6; i++)
                {
                    var p0 = pts[i]; var p1 = pts[i + 1]; var n0 = p0.normalized * 0.22f * mm; var n1 = p1.normalized * 0.22f * mm;
                    _arcs.Add(Shape("Arc", Poly(p0 - n0, p0 + n0, p1 + n1, p1 - n1), c + new Vector2(0.6f * mm, 0), Color.white, 3));
                }
            }
        }

        Material NewMat(Color c, Texture tex, int order)
        {
            var m = new Material(material) { color = c, renderQueue = 4000 + order };
            m.mainTexture = tex != null ? tex : Texture2D.whiteTexture;
            return m;
        }

        Material Shape(string name, Mesh mesh, Vector2 at, Color c, int order)
        {
            var go = new GameObject(name);
            go.transform.SetParent(transform, false);
            go.transform.localPosition = new Vector3(at.x, at.y, -0.0001f * order);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = NewMat(c, null, order);
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            return mr.sharedMaterial;
        }

        /// <summary>日本語を n 文字ほどで折り返す（「、」「（」「 」の近くで切る）</summary>
        static string Wrap(string s, int n)
        {
            var lines = new System.Collections.Generic.List<string>();
            while (s.Length > n)
            {
                int cut = -1;
                for (int i = System.Math.Min(n, s.Length - 1); i >= 6; i--)
                {
                    char c = s[i - 1];
                    if (c == '、' || c == '。') { cut = i; break; }          // 「、」の後ろで切る
                    if (s[i] == '（' || s[i] == '「') { cut = i; break; }    // 括弧の前で切る
                }
                if (cut < 0) cut = n;
                lines.Add(s.Substring(0, cut).TrimEnd()); s = s.Substring(cut).TrimStart();
            }
            lines.Add(s);
            return string.Join("\n", lines);
        }

        TextMesh Text(string s, Vector2 center, float heightMm)
        {
            var go = new GameObject("Text " + s);
            go.transform.SetParent(transform, false);
            go.transform.localPosition = new Vector3(center.x, center.y, -0.0004f);
            var tm = go.AddComponent<TextMesh>();
            tm.font = _font;
            tm.fontSize = 64;
            // TextMesh の 1 行の高さ ≒ fontSize × characterSize / 10（ローカル単位）。漢字の見た目の高さはその 7 割ほど
            tm.characterSize = heightMm * mm / 0.7f * 10f / 64f;
            tm.anchor = TextAnchor.MiddleCenter;
            tm.alignment = TextAlignment.Center;
            tm.text = s;
            var mat = NewMat(Color.white, _font.material.mainTexture, 4);
            _textMats.Add(mat);
            go.GetComponent<MeshRenderer>().sharedMaterial = mat;
            return tm;
        }

        Button NewButton(Rect r, Action act, Func<bool> on, float radius)
        {
            var b = new Button { r = r, act = act, on = on };
            b.bg = Shape("Button", RoundRect(r.size, radius), r.center, new Color(1, 1, 1, 0), 2);
            _buttons.Add(b);
            return b;
        }

        void Icon(Button b, (Mesh mesh, Vector2 at) s) => b.fg.Add(Shape("Icon", s.mesh, s.at, Color.white, 3));

        // ---- マウス（Win32） ----

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int l, t, r, b; }
        delegate bool EnumProc(IntPtr h, IntPtr p);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr p);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);

        RECT _srdWin;
        float _winAt = -10;

        /// <summary>この exe の一番大きい見えている窓（= SRD の画面いっぱいの窓）</summary>
        void FindSrdWindow()
        {
            var pid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            long best = 0; var found = new RECT();
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var p);
                if (p == pid && IsWindowVisible(h) && GetWindowRect(h, out var r))
                {
                    long a = (long)(r.r - r.l) * (r.b - r.t);
                    if (a > best) { best = a; found = r; }
                }
                return true;
            }, IntPtr.Zero);
            _srdWin = found;
        }

        /// <summary>カーソル → 画面の面の上の位置 [m]。SRD の窓の外なら null。</summary>
        Vector2? CursorOnPanel(out Vector2Int raw)
        {
            GetCursorPos(out var p);
            raw = new Vector2Int(p.x, p.y);
            if (Time.unscaledTime - _winAt > 2f) { FindSrdWindow(); _winAt = Time.unscaledTime; }
            var w = _srdWin.r - _srdWin.l; var h = _srdWin.b - _srdWin.t;
            if (w <= 0 || h <= 0) return null;
            var pw = Mathf.Min(w, h / 2);           // 縦長の部分（1080×2160）
            var left = _srdWin.l + (w - pw) / 2f;
            var u = (p.x - left) / pw; var v = 1 - (p.y - _srdWin.t) / (float)h;
            if (u < 0 || u > 1 || v < 0 || v > 1) return null;
            return new Vector2((u - 0.5f) * DepthSurface.PanelW, (v - 0.5f) * SlantH);
        }

        void Update()
        {
            if (surface == null) return;
            for (var i = 0; i < Sites.Length; i++)
                if (Input.GetKeyDown(KeyCode.Alpha1 + i) || Input.GetKeyDown(KeyCode.Keypad1 + i)) Open(Sites[i].key);

            var pos = CursorOnPanel(out var raw);
            var moved = (raw - _lastCursor).sqrMagnitude > 4;
            _lastCursor = raw;
            var down = (GetAsyncKeyState(0x01) & 0x8000) != 0;
            var click = down && !_wasDown;
            _wasDown = down;

            Button hover = null;
            if (pos.HasValue) foreach (var b in _buttons) if (b.r.Contains(pos.Value)) hover = b;
            if ((moved && pos.HasValue) || Input.anyKeyDown) _shownUntil = Mathf.Max(_shownUntil, Time.unscaledTime + 3f);
            if (hover != null) _shownUntil = Mathf.Max(_shownUntil, Time.unscaledTime + 1.5f);
            if (surface.Adjusting) _shownUntil = Mathf.Max(_shownUntil, Time.unscaledTime + 1.5f);   // 手で調整している間は強さの目盛りを出す
            var visible = !_never && (_always || Time.unscaledTime < _shownUntil);
            if (click && visible && _alpha > 0.5f && hover != null) { Debug.Log($"[Depth] ボタン {_buttons.IndexOf(hover)}"); hover.act(); }

            _alpha = Mathf.MoveTowards(_alpha, visible ? 1 : 0, Time.unscaledDeltaTime * (visible ? 6f : 2.5f));
            var a = Mathf.SmoothStep(0, 1, _alpha);
            _panel.color = new Color(0.05f, 0.05f, 0.06f, 0.78f * a);
            _segTrack.color = new Color(1, 1, 1, 0.08f * a);
            _divider.color = new Color(1, 1, 1, 0.18f * a);
            foreach (var b in _buttons)
            {
                b.hover = Mathf.MoveTowards(b.hover, b == hover ? 1 : 0, Time.unscaledDeltaTime * 10f);
                var on = b.on != null && b.on();
                var pressed = b == hover && down;
                var bg = on ? new Color(1, 1, 1, 0.95f) : new Color(1, 1, 1, (0.16f * b.hover + (pressed ? 0.12f : 0)));
                bg.a *= a;
                b.bg.color = bg;
                var fg = on ? new Color(0.05f, 0.05f, 0.06f, a) : new Color(1, 1, 1, (0.78f + 0.22f * b.hover) * a);
                foreach (var m in b.fg) m.color = fg;
                if (b.text != null) b.text.color = fg;
            }
            // 音: 出ている時は弧、消音の時は ×
            var sc = _soundBtn.fg.Count > 0 ? _soundBtn.fg[0].color : new Color(1, 1, 1, a);
            foreach (var m in _arcs) m.color = surface.Sound ? sc : Color.clear;
            foreach (var m in _cross) m.color = surface.Sound ? Color.clear : sc;
            // 強さ 1 で 3 つ、×1.2 ごとに 1 つ増減
            var lit = Mathf.Clamp(Mathf.RoundToInt(3 + Mathf.Log(surface.Strength) / Mathf.Log(1.2f)), 0, 5);
            for (var i = 0; i < _dots.Count; i++) _dots[i].color = i < lit ? new Color(Accent.r, Accent.g, Accent.b, a) : new Color(1, 1, 1, 0.22f * a);
            _strength.text = $"3D ×{surface.Strength:0.0}";
            _strength.color = new Color(1, 1, 1, 0.6f * a);
            var ha = _never ? 0 : Mathf.Clamp01((surface.HudUntil - Time.unscaledTime) / 0.3f);
            _hud.text = surface.HudText;
            _hud.color = new Color(1, 1, 1, 0.95f * ha);
            // 認識の状態の板: handnav から 1 秒以上届かなければ消す
            var sv = !_never && Time.unscaledTime - surface.StatusAt < 1f;
            _statusAlpha = Mathf.MoveTowards(_statusAlpha, sv ? 1 : 0, Time.unscaledDeltaTime * 4f);
            var sa = Mathf.SmoothStep(0, 1, _statusAlpha);
            _statusBg.color = new Color(0.05f, 0.05f, 0.06f, 0.72f * sa);
            _gaugeTrack.color = new Color(1, 1, 1, 0.15f * sa);
            var gv = Mathf.Clamp01(surface.StatusGauge);
            _gaugeFill.color = gv >= 1 ? new Color(0.3f, 0.9f, 0.5f, sa) : new Color(Accent.r, Accent.g, Accent.b, sa);
            if (_gaugeFillT != null)
            {
                _gaugeFillT.localScale = new Vector3(Mathf.Max(0.001f, gv), 1, 1);
                var p = _gaugeFillT.localPosition; p.x = -_gaugeW / 2 * (1 - gv); _gaugeFillT.localPosition = p;
            }
            // 練習の板（練習中は状態の板の代わり）
            var tut = Time.unscaledTime - surface.StatusAt < 1f ? surface.Tutorial : null;
            _tutAlpha = Mathf.MoveTowards(_tutAlpha, tut != null && !_never ? 1 : 0, Time.unscaledDeltaTime * 4f);
            var ta = Mathf.SmoothStep(0, 1, _tutAlpha);
            if (tut != null)
            {
                _tutStep.text = $"手の操作の練習 {tut.i} / {tut.n}　（T キーで飛ばす）";
                _tutIcon.text = tut.icon ?? "";
                _tutTitle.text = tut.title ?? "";
                _tutText.text = Wrap(tut.text ?? "", 20);
                var tg = Mathf.Clamp01(tut.g);
                if (_tutFillT != null)
                {
                    _tutFillT.localScale = new Vector3(Mathf.Max(0.001f, tg), 1, 1);
                    var tp = _tutFillT.localPosition; tp.x = -_tutGaugeW / 2 * (1 - tg); _tutFillT.localPosition = tp;
                }
                _tutFill.color = tg >= 1 ? new Color(0.3f, 0.9f, 0.5f, ta) : new Color(Accent.r, Accent.g, Accent.b, ta);
            }
            else _tutFill.color = new Color(Accent.r, Accent.g, Accent.b, ta);
            _tutBg.color = new Color(0.04f, 0.04f, 0.05f, 0.9f * ta);
            _tutTrack.color = new Color(1, 1, 1, 0.15f * ta);
            foreach (var tm in new[] { _tutStep, _tutIcon, _tutTitle, _tutText }) tm.color = new Color(1, 1, 1, 0.95f * ta);
            if (tut != null) sa = 0;   // 練習中は状態の板を出さない
            _statusBg.color = new Color(0.05f, 0.05f, 0.06f, 0.72f * sa);
            _gaugeTrack.color = new Color(1, 1, 1, 0.15f * sa);
            _gaugeFill.color = new Color(_gaugeFill.color.r, _gaugeFill.color.g, _gaugeFill.color.b, sa);
            _status.text = surface.StatusText;
            _status.color = new Color(1, 1, 1, 0.92f * sa);
            foreach (var m in _textMats) if (m.mainTexture != _font.material.mainTexture) m.mainTexture = _font.material.mainTexture;
        }
    }
}
