using System.Text;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// せりふを箱の上の方に 3D の文字で出す（空間再現ディスプレイでも見えるように、画面の UI ではなくシーンに置く）。
    /// 文字は OS のフォント（メイリオ・游ゴシックなど）を使うので、日本語も出る。しばらくすると消える。
    /// DisplayVolume の子に置く（回転台では回らない）。
    /// 常駐アプリ（DesktopMascot がある時）は、せりふを窓の下（チャット欄の上）に画面の UI の窓で出し、体の前に重ねる（screenWindow）。
    /// </summary>
    public class AvatarBubble : MonoBehaviour
    {
        public DisplayVolume volume;
        [Tooltip("1 行の文字数（日本語の全角で）")]
        public int lineChars = 14;
        public int maxLines = 3;
        [Tooltip("1 行の高さ（箱の高さに対する割合）")]
        public float lineHeight = 0.075f;
        [Tooltip("文字の上端の高さ（-0.5 = 底、0.5 = 天井）。文字はここから下へ伸びる")]
        public float height = 0.46f;
        [Tooltip("モデルを文字の下に収めるため、箱の上を空ける割合（DisplayVolume.topSpace が 0 の時に入れる）")]
        [Range(0f, 0.6f)] public float reserveTop = 0.2f;
        [Tooltip("せりふを画面の下に UI の窓で出す（DesktopMascot があれば自動でオン）。オフなら 3D の文字で箱の上に出す")]
        public bool screenWindow = false;
        [Tooltip("UI の窓の下端を画面の下からどれだけ上げるか [px]（チャット欄の分）")]
        public int windowBottom = 82;
        public Color windowColor = new Color(0f, 0f, 0f, 0.62f);
        [Tooltip("表示する秒数 = 基本 + 1 文字あたり")]
        public Vector2 showSeconds = new Vector2(2.5f, 0.12f);
        public Color color = new Color(1f, 0.97f, 0.85f);
        public string[] fonts = { "Meiryo", "Yu Gothic UI", "Yu Gothic", "MS Gothic", "Noto Sans CJK JP", "Arial" };

        TextMesh _text;
        MeshRenderer _renderer;
        float _hideAt = -1;
        string _screenText = "";
        GUIStyle _style;
        Texture2D _bg;
        int _fitFrame = -1;
        int _shrinks;  // 画面からはみ出していたら、この回数まで少しずつ縮める
        const float Probe = 1e-3f;  // 測る間の小さな大きさ（見えない）

        void Awake()
        {
            if (volume == null) volume = GetComponentInParent<DisplayVolume>();
            if (FindFirstObjectByType<DesktopMascot>() != null) screenWindow = true;
            // 3D の文字がキャラクターにかぶらないよう、モデルを箱の下の方に収める（Awake は最初のモデルを合わせる前）
            if (!screenWindow && volume != null && volume.topSpace <= 0f) volume.topSpace = reserveTop;
            var go = new GameObject("BubbleText");
            go.transform.SetParent(transform, false);
            _text = go.AddComponent<TextMesh>();
            _renderer = go.GetComponent<MeshRenderer>();
            var font = Font.CreateDynamicFontFromOSFont(fonts, 64);
            _text.font = font;
            _renderer.sharedMaterial = font.material;
            _text.fontSize = 64;
            _text.characterSize = 1f;
            _text.anchor = TextAnchor.UpperCenter;  // 箱の天井から下へ（上に伸びると画面から切れる）
            _text.alignment = TextAlignment.Center;
            _text.color = color;
            _text.text = "";
            _renderer.enabled = false;
        }

        public void Show(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length == 0)
            {
                Hide();
                return;
            }
            _hideAt = Time.time + showSeconds.x + showSeconds.y * s.Length;
            if (screenWindow)
            {
                _screenText = s.Length > 160 ? s.Substring(0, 160) + "…" : s;
                _renderer.enabled = false;
                return;
            }
            _text.text = Wrap(s);
            // 大きさは次のフレームで測って合わせる（それまでは見えない大きさで置く）
            _text.transform.localScale = Vector3.one * Probe;
            _renderer.enabled = true;
            _fitFrame = Time.frameCount + 1;
        }

        static bool InView(Camera cam, Bounds b)
        {
            var mn = b.min;
            var mx = b.max;
            for (var i = 0; i < 8; i++)
            {
                var p = new Vector3((i & 1) == 0 ? mn.x : mx.x, (i & 2) == 0 ? mn.y : mx.y, (i & 4) == 0 ? mn.z : mx.z);
                var v = cam.WorldToViewportPoint(p);
                if (v.z <= 0 || v.x < 0.02f || v.x > 0.98f || v.y < 0.02f || v.y > 0.98f) return false;
            }
            return true;
        }

        public void Hide()
        {
            _hideAt = -1;
            _screenText = "";
            if (_renderer != null) _renderer.enabled = false;
        }

        // 常駐アプリ: 窓の下（チャット欄の上）に半透明の窓でせりふを出す
        void OnGUI()
        {
            if (!screenWindow || string.IsNullOrEmpty(_screenText)) return;
            if (_bg == null)
            {
                _bg = new Texture2D(1, 1);
                _bg.SetPixel(0, 0, windowColor);
                _bg.Apply();
            }
            var fs = Mathf.Clamp(Screen.width / 17, 12, 30);
            if (_style == null || _style.fontSize != fs)
            {
                _style = new GUIStyle(GUI.skin.label) { fontSize = fs, wordWrap = true, alignment = TextAnchor.UpperLeft };
                _style.normal.textColor = color;
                _style.padding = new RectOffset(10, 10, 6, 6);
            }
            var w = Screen.width - 16f;
            var h = Mathf.Min(_style.CalcHeight(new GUIContent(_screenText), w), Screen.height * 0.45f);
            var r = new Rect(8, Screen.height - windowBottom - h, w, h);
            GUI.DrawTexture(r, _bg);
            GUI.Label(r, _screenText, _style);
        }

        string Wrap(string s)
        {
            var sb = new StringBuilder();
            int lines = 1, w = 0;
            foreach (var ch in s.Replace("\r", ""))
            {
                if (ch == '\n') { if (++lines > maxLines) break; sb.Append('\n'); w = 0; continue; }
                var cw = ch < 0x2000 ? 1 : 2;  // 半角は半分の幅
                if (w + cw > lineChars * 2)
                {
                    if (++lines > maxLines) { sb.Append('…'); break; }
                    sb.Append('\n');
                    w = 0;
                }
                sb.Append(ch);
                w += cw;
            }
            return sb.ToString();
        }

        void LateUpdate()
        {
            if (_hideAt > 0 && Time.time > _hideAt) Hide();
            if (volume == null || _text == null) return;
            var size = volume.size;
            transform.localPosition = new Vector3(0, size.y * height, -size.z * 0.35f);

            if (_fitFrame >= 0 && Time.frameCount >= _fitFrame)
            {
                // 1 行の高さ・箱の幅に収まるように大きさを合わせる（箱の座標で測る）
                var b = _renderer.bounds;
                var vs = Mathf.Max(volume.transform.lossyScale.x, 1e-6f) * Probe;
                var lines = Mathf.Max(1, _text.text.Split('\n').Length);
                var h = b.size.y / vs / lines;
                var w = Mathf.Max(b.size.x, b.size.z) / vs;
                if (h > 1e-6f)
                {
                    var s = Mathf.Min(size.y * lineHeight / h, w > 1e-6f ? size.x * 1.1f / w : float.MaxValue);
                    _text.transform.localScale = Vector3.one * s;
                }
                _fitFrame = -1;
                _shrinks = 12;
            }

            // 見ている人の方へ向ける（縦は保つ）
            var cam = Camera.main;
            if (cam != null)
            {
                var d = _text.transform.position - cam.transform.position;
                var up = volume.transform.up;
                d = Vector3.ProjectOnPlane(d, up);
                if (d.sqrMagnitude > 1e-10f) _text.transform.rotation = Quaternion.LookRotation(d, up);

                // 画面（カメラに写る範囲）からはみ出していたら縮める
                if (_shrinks > 0 && _renderer.enabled && _fitFrame < 0 && !InView(cam, _renderer.bounds))
                {
                    _text.transform.localScale *= 0.88f;
                    _shrinks--;
                }
            }
        }
    }
}
