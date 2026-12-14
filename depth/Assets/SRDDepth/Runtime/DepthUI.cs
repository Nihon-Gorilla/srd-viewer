using System;
using System.Collections.Generic;
using UnityEngine;

namespace SRDDepth
{
    /// <summary>
    /// 画面の下の操作バー。マウスを動かすと出て、3 秒触らないと消える（起動直後は 6 秒）。
    /// 画面の面（DepthSurface の 2mm 手前）に置くので、マウスの位置（窓 = 画面全体）からそのまま当たりを決められる。
    ///   1 段目: TikTok / Shorts / 手元の動画（ドキュメント\SRDViewer\Clips）
    ///   2 段目: 前 / 再生・停止 / 次 / 音
    ///   3 段目: 立体を弱く / 今の強さ / 強く / 戻す
    /// キー 1・2・3 でもサイトを切り替える。-depth-ui を付けるとずっと出す（確認用）。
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

        class Button
        {
            public Rect r;          // 画面の面の上の位置 [m]（中心が原点、x 右、y 上）
            public Action act;
            public Func<bool> on;   // 選ばれている（色を変える）
            public Renderer bg;
            public TextMesh text;
            public Material bgMat;
        }

        readonly List<Button> _buttons = new List<Button>();
        readonly List<Material> _textMats = new List<Material>();
        Font _font;
        Material _panelMat;
        TextMesh _strength;
        float _shownUntil;
        Vector3 _lastMouse;
        float _alpha;
        bool _always;

        static float SlantH => Mathf.Sqrt(DepthSurface.PanelH * DepthSurface.PanelH + DepthSurface.PanelD * DepthSurface.PanelD);

        void Start()
        {
            _always = DepthBoot.Has("-depth-ui");
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Yu Gothic UI", "Yu Gothic", "Meiryo", "MS Gothic", "Arial" }, 64);
            transform.localPosition = new Vector3(0, 0, -0.002f);
            transform.localRotation = Quaternion.identity;

            const float mm = 0.001f;
            float bottom = -SlantH / 2;
            float Row(int i) => bottom + (6 + i * 9.5f) * mm;  // 下から 3 段目、2 段目、1 段目
            _panelMat = Quad("Panel", new Rect(-34 * mm, bottom + 1 * mm, 68 * mm, 30 * mm), new Color(0.08f, 0.08f, 0.09f, 0.82f), -0.0002f);

            // 1 段目: サイト
            for (var i = 0; i < Sites.Length; i++)
            {
                var s = Sites[i];
                Add(new Rect((-32 + i * 21.67f) * mm, Row(2) - 4 * mm, 20.67f * mm, 8 * mm), s.label, s.label.Length > 4 ? 2.7f : 3.1f, () => Open(s.key), () => surface.Site == s.key);
            }
            // 2 段目: 再生
            Add(new Rect(-32 * mm, Row(1) - 4 * mm, 13 * mm, 8 * mm), "▲ 前", 3.0f, () => surface.Send("prev"));
            Add(new Rect(-18 * mm, Row(1) - 4 * mm, 20 * mm, 8 * mm), "再生／停止", 2.6f, () => surface.Send("toggle"));
            Add(new Rect(3 * mm, Row(1) - 4 * mm, 13 * mm, 8 * mm), "▼ 次", 3.0f, () => surface.Send("next"));
            Add(new Rect(17 * mm, Row(1) - 4 * mm, 15 * mm, 8 * mm), "音を出す", 2.6f, () => surface.Send("unmute"));
            // 3 段目: 立体
            Add(new Rect(-32 * mm, Row(0) - 4 * mm, 15 * mm, 8 * mm), "弱く", 3.0f, () => surface.Stronger(false));
            _strength = Text("立体 1.0", new Vector2(-8.5f * mm, Row(0)), 3.0f, new Color(0.85f, 0.85f, 0.85f));
            Add(new Rect(1 * mm, Row(0) - 4 * mm, 15 * mm, 8 * mm), "強く", 3.0f, () => surface.Stronger(true));
            Add(new Rect(17 * mm, Row(0) - 4 * mm, 15 * mm, 8 * mm), "戻す", 3.0f, () => surface.ResetDepth());

            _shownUntil = Time.unscaledTime + 6f;
            _lastMouse = Input.mousePosition;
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

        // 半透明どうしは距離で並べ替えられるので、描く順を決めておく（板 → ボタン → 文字）
        Material NewMat(Color c, Texture tex = null, int order = 0)
        {
            var m = new Material(material) { color = c, renderQueue = 4000 + order };
            m.mainTexture = tex != null ? tex : Texture2D.whiteTexture;
            return m;
        }

        Material Quad(string name, Rect r, Color c, float z = 0, int order = 0)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = name;
            Destroy(go.GetComponent<Collider>());
            go.transform.SetParent(transform, false);
            go.transform.localPosition = new Vector3(r.center.x, r.center.y, z);
            go.transform.localScale = new Vector3(r.width, r.height, 1);
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = NewMat(c, null, order);
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            return mr.sharedMaterial;
        }

        TextMesh Text(string s, Vector2 center, float heightMm, Color c)
        {
            var go = new GameObject("Text");
            go.transform.SetParent(transform, false);
            go.transform.localPosition = new Vector3(center.x, center.y, -0.0004f);
            var tm = go.AddComponent<TextMesh>();
            tm.font = _font;
            tm.fontSize = 64;
            // TextMesh の 1 行の高さ ≒ fontSize × characterSize / 10（ローカル単位）。文字の見た目の高さはその 7 割ほど
            tm.characterSize = heightMm * 0.001f / 0.7f * 10f / 64f;
            tm.anchor = TextAnchor.MiddleCenter;
            tm.alignment = TextAlignment.Center;
            tm.color = c;
            tm.text = s;
            var mat = NewMat(Color.white, _font.material.mainTexture, 2);
            _textMats.Add(mat);
            go.GetComponent<MeshRenderer>().sharedMaterial = mat;
            return tm;
        }

        void Add(Rect r, string label, float hmm, Action act, Func<bool> on = null)
        {
            var b = new Button { r = r, act = act, on = on };
            b.bgMat = Quad("Button " + label, r, new Color(0.25f, 0.25f, 0.27f, 0.95f), -0.0001f, 1);
            b.text = Text(label, r.center, hmm, Color.white);
            _buttons.Add(b);
        }

        /// <summary>マウスの位置 → 画面の面の上の位置 [m]。窓は画面全体（1080×2160）なので比率のまま。</summary>
        Vector2 MouseOnPanel()
        {
            var m = Input.mousePosition;
            return new Vector2((m.x / Screen.width - 0.5f) * DepthSurface.PanelW, (m.y / Screen.height - 0.5f) * SlantH);
        }

        void Update()
        {
            if (surface == null) return;
            // キー 1・2・3 でサイト
            for (var i = 0; i < Sites.Length; i++)
                if (Input.GetKeyDown(KeyCode.Alpha1 + i) || Input.GetKeyDown(KeyCode.Keypad1 + i)) Open(Sites[i].key);

            var mouse = Input.mousePosition;
            var moved = (mouse - _lastMouse).sqrMagnitude > 4f;
            _lastMouse = mouse;
            var p = MouseOnPanel();
            Button hover = null;
            foreach (var b in _buttons) if (b.r.Contains(p)) hover = b;
            if (moved || Input.GetMouseButtonDown(0) || Input.anyKeyDown) _shownUntil = Mathf.Max(_shownUntil, Time.unscaledTime + 3f);
            if (hover != null) _shownUntil = Mathf.Max(_shownUntil, Time.unscaledTime + 1f);
            var visible = _always || Time.unscaledTime < _shownUntil;
            if (visible && _alpha > 0.5f && hover != null && Input.GetMouseButtonDown(0)) hover.act();

            _alpha = Mathf.MoveTowards(_alpha, visible ? 1 : 0, Time.unscaledDeltaTime * (visible ? 8f : 3f));
            _strength.text = $"立体 {surface.Strength:0.0}";
            _panelMat.color = new Color(0.08f, 0.08f, 0.09f, 0.82f * _alpha);
            foreach (var b in _buttons)
            {
                var on = b.on != null && b.on();
                var c = on ? new Color(0.95f, 0.17f, 0.33f) : b == hover ? new Color(0.42f, 0.42f, 0.46f) : new Color(0.25f, 0.25f, 0.27f);
                if (b == hover && Input.GetMouseButton(0)) c *= 0.8f;
                c.a = 0.95f * _alpha;
                b.bgMat.color = c;
                b.text.color = new Color(1, 1, 1, _alpha);
            }
            _strength.color = new Color(0.85f, 0.85f, 0.85f, _alpha);
            foreach (var m in _textMats) if (m.mainTexture != _font.material.mainTexture) m.mainTexture = _font.material.mainTexture;
            // 出ている間はカーソルを見せ、消えたら隠す
            Cursor.visible = _alpha > 0.01f;
        }
    }
}
