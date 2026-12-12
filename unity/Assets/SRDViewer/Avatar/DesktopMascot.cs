using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// ビルドした .exe を、枠なし・最前面の小さな窓にして画面の端に置く（常駐型のマスコット）。エディタでは何もしない。
    ///
    /// 左ドラッグ: 窓を動かす / Ctrl + ホイール・＋ −: 大きさ / ダブルクリック: 右下に戻す /
    /// F: 最前面のオン・オフ / B: 背景色を切り替える / T: 背景を透かす（試し）/ Ctrl+Q: 終わる。位置と大きさは次の起動でも同じ。
    ///
    /// 背景を透かすのは DWM（DwmExtendFrameIntoClientArea）で試す。GS に要る Direct3D12 の窓では透けないことがある。
    /// その時は背景色（background）のまま使う。
    /// </summary>
    public class DesktopMascot : MonoBehaviour
    {
        public Vector2Int size = new Vector2Int(300, 520);
        public int margin = 12;
        [Tooltip("箱の高さの何倍を窓に入れるか（DisplayVolume.previewFrame。小さいほどキャラクターが大きい）")]
        public float framing = 1.0f;
        public bool topmost = true;
        public bool transparent = false;
        public Color background = new Color(0.07f, 0.08f, 0.11f, 1f);
        [Tooltip("B キーで順に切り替える背景色（選んだ色は次の起動でも同じ）")]
        public Color[] presets =
        {
            new Color(0.07f, 0.08f, 0.11f), new Color(0.16f, 0.17f, 0.20f), new Color(0.93f, 0.93f, 0.95f),
            new Color(0.10f, 0.16f, 0.13f), new Color(0.17f, 0.12f, 0.18f), new Color(0f, 0f, 0f),
        };
        int _preset = -1;
        [Tooltip("エディタの再生中も窓の操作を試す（エディタの窓が動くので普段はオフ）")]
        public bool inEditor = false;

        IntPtr _hwnd;
        bool _active, _dragging;
        Vector2Int _dragCursor, _dragWindow;
        float _lastClick;
        Camera _cam;

        void Start()
        {
#if UNITY_STANDALONE_WIN
            _active = !Application.isEditor || inEditor;
#endif
            if (!_active) return;
            _hwnd = GetActiveWindow();
            if (_hwnd == IntPtr.Zero) { _active = false; return; }

            // 回転台・説明は使わない（アバターはこちらを向く）
            var tt = FindFirstObjectByType<TurntableController>();
            if (tt != null) tt.enabled = false;
            var hud = FindFirstObjectByType<ViewerHud>();
            if (hud != null) hud.visible = false;
            // 小さな窓なので箱いっぱいまで寄る
            var vol = FindFirstObjectByType<DisplayVolume>();
            if (vol != null) { vol.previewFrame = framing; vol.PlacePreviewCamera(); }

            topmost = PlayerPrefs.GetInt("mascot.topmost", topmost ? 1 : 0) == 1;
            transparent = PlayerPrefs.GetInt("mascot.transparent", transparent ? 1 : 0) == 1;
            _preset = PlayerPrefs.GetInt("mascot.bg", -1);
            if (_preset >= 0 && _preset < presets.Length) background = presets[_preset];
            var w = PlayerPrefs.GetInt("mascot.w", size.x);
            var h = PlayerPrefs.GetInt("mascot.h", size.y);
            var area = WorkArea();
            var x = PlayerPrefs.GetInt("mascot.x", area.right - w - margin);
            var y = PlayerPrefs.GetInt("mascot.y", area.bottom - h - margin);

            Screen.fullScreenMode = FullScreenMode.Windowed;
            SetWindowLong(_hwnd, GWL_STYLE, (uint)(WS_POPUP | WS_VISIBLE));
            Place(x, y, w, h);
            ApplyBackground();
        }

        void Update()
        {
            if (!_active) return;
            var ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (ctrl && Input.GetKeyDown(KeyCode.Q)) Application.Quit();
            if (ViewerInput.Blocked) { _dragging = false; return; }

            if (Input.GetKeyDown(KeyCode.F))
            {
                topmost = !topmost;
                PlayerPrefs.SetInt("mascot.topmost", topmost ? 1 : 0);
                var r = WindowRect();
                Place(r.left, r.top, r.right - r.left, r.bottom - r.top);
            }
            if (Input.GetKeyDown(KeyCode.T))
            {
                transparent = !transparent;
                PlayerPrefs.SetInt("mascot.transparent", transparent ? 1 : 0);
                ApplyBackground();
            }

            if (Input.GetKeyDown(KeyCode.B) && presets.Length > 0)
            {
                _preset = (_preset + 1) % presets.Length;
                background = presets[_preset];
                PlayerPrefs.SetInt("mascot.bg", _preset);
                ApplyBackground();
            }

            var zoom = 0f;
            if (ctrl) zoom = Input.mouseScrollDelta.y;
            if (Input.GetKeyDown(KeyCode.Equals) || Input.GetKeyDown(KeyCode.KeypadPlus) || Input.GetKeyDown(KeyCode.Semicolon)) zoom = 1;
            if (Input.GetKeyDown(KeyCode.Minus) || Input.GetKeyDown(KeyCode.KeypadMinus)) zoom = -1;
            if (zoom != 0) Resize(zoom > 0 ? 1.1f : 1 / 1.1f);

            // 左ドラッグで窓を動かす（カーソルの画面上の位置で追う）
            if (Input.GetMouseButtonDown(0))
            {
                if (Time.unscaledTime - _lastClick < 0.3f)
                {
                    var r = WindowRect();
                    var area = WorkArea();
                    int w = r.right - r.left, h = r.bottom - r.top;
                    Place(area.right - w - margin, area.bottom - h - margin, w, h);
                    _dragging = false;
                }
                else if (GetCursorPos(out var p))
                {
                    var r = WindowRect();
                    _dragCursor = new Vector2Int(p.x, p.y);
                    _dragWindow = new Vector2Int(r.left, r.top);
                    _dragging = true;
                }
                _lastClick = Time.unscaledTime;
            }
            if (_dragging && Input.GetMouseButton(0) && GetCursorPos(out var c))
            {
                var r = WindowRect();
                Place(_dragWindow.x + c.x - _dragCursor.x, _dragWindow.y + c.y - _dragCursor.y,
                      r.right - r.left, r.bottom - r.top, save: false);
            }
            if (_dragging && Input.GetMouseButtonUp(0))
            {
                _dragging = false;
                Save();
            }
        }

        void Resize(float k)
        {
            var r = WindowRect();
            int w = r.right - r.left, h = r.bottom - r.top;
            int nw = Mathf.Clamp(Mathf.RoundToInt(w * k), 120, 2000), nh = Mathf.Clamp(Mathf.RoundToInt(h * k), 200, 3000);
            // 右下を動かさずに大きさを変える
            Place(r.right - nw, r.bottom - nh, nw, nh);
            var vol = FindFirstObjectByType<DisplayVolume>();
            if (vol != null) vol.PlacePreviewCamera();
        }

        void Place(int x, int y, int w, int h, bool save = true)
        {
            SetWindowPos(_hwnd, topmost ? HWND_TOPMOST : HWND_NOTOPMOST, x, y, w, h, SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            if (save) Save();
        }

        void Save()
        {
            var r = WindowRect();
            PlayerPrefs.SetInt("mascot.x", r.left);
            PlayerPrefs.SetInt("mascot.y", r.top);
            PlayerPrefs.SetInt("mascot.w", r.right - r.left);
            PlayerPrefs.SetInt("mascot.h", r.bottom - r.top);
            PlayerPrefs.Save();
        }

        void ApplyBackground()
        {
            if (_cam == null) _cam = Camera.main;
            if (_cam != null)
            {
                _cam.clearFlags = CameraClearFlags.SolidColor;
                _cam.backgroundColor = transparent ? new Color(0, 0, 0, 0) : background;
            }
            try
            {
                var m = transparent ? new MARGINS { left = -1, right = -1, top = -1, bottom = -1 } : new MARGINS();
                DwmExtendFrameIntoClientArea(_hwnd, ref m);
            }
            catch (Exception e) { Debug.LogWarning($"[SRDViewer] 背景を透かせません: {e.Message}"); }
        }

        RECT WindowRect()
        {
            GetWindowRect(_hwnd, out var r);
            return r;
        }

        static RECT WorkArea()
        {
            var r = new RECT();
            if (!SystemParametersInfo(SPI_GETWORKAREA, 0, ref r, 0))
                r = new RECT { left = 0, top = 0, right = Display.main.systemWidth, bottom = Display.main.systemHeight };
            return r;
        }

        // ---- Win32 ----
        const int GWL_STYLE = -16;
        const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000;
        const uint SWP_FRAMECHANGED = 0x0020, SWP_SHOWWINDOW = 0x0040;
        const uint SPI_GETWORKAREA = 0x0030;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1), HWND_NOTOPMOST = new IntPtr(-2);

        [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct MARGINS { public int left, right, top, bottom; }

        [DllImport("user32.dll")] static extern IntPtr GetActiveWindow();
        [DllImport("user32.dll")] static extern uint SetWindowLong(IntPtr hWnd, int nIndex, uint dwNewLong);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, ref RECT r, uint winIni);
        [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS m);
    }
}
