using System;
using UnityEngine;

namespace SRDMaps
{
    /// <summary>
    /// 操作（キーボード・マウス）と、Google マップの URL のコピーでの連動、文字での場所検索。
    /// </summary>
    public partial class MapsViewer
    {
        string _lastClip;
        float _nextClip;
        bool _typing;
        string _typed = "";
        Vector3 _lastMouse;
        bool _showHelp = true;
        float _helpUntil = 20f;

        void HandleInput()
        {
            WatchClipboard();
            if (_typing) { HandleTyping(); return; }

            var dt = Time.unscaledDeltaTime;
            var shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            var ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            var changed = false;

            // 移動（箱の幅の 1/2 を 1 秒で）
            var pan = PanelW * 0.5f * dt * (shift ? 3 : 1);
            float dx = 0, dz = 0;
            if (Input.GetKey(KeyCode.LeftArrow)) dx -= pan;
            if (Input.GetKey(KeyCode.RightArrow)) dx += pan;
            if (Input.GetKey(KeyCode.UpArrow)) dz += pan;
            if (Input.GetKey(KeyCode.DownArrow)) dz -= pan;
            if (dx != 0 || dz != 0) Pan(dx, dz);

            // 回す・傾ける・寄る
            if (Input.GetKey(KeyCode.Q)) { _cfg.heading -= 60 * dt; changed = true; }
            if (Input.GetKey(KeyCode.E)) { _cfg.heading += 60 * dt; changed = true; }
            if (Input.GetKey(KeyCode.W)) { _cfg.tilt = Mathf.Clamp(_cfg.tilt + 30 * dt, MinTilt, 65); changed = true; }
            if (Input.GetKey(KeyCode.S) && !ctrl) { _cfg.tilt = Mathf.Clamp(_cfg.tilt - 30 * dt, MinTilt, 65); changed = true; }
            var zoom = 0f;
            if (Input.GetKey(KeyCode.Z) || Input.GetKey(KeyCode.Equals) || Input.GetKey(KeyCode.KeypadPlus) || Input.GetKey(KeyCode.PageUp)) zoom -= dt;
            if (Input.GetKey(KeyCode.X) || Input.GetKey(KeyCode.Minus) || Input.GetKey(KeyCode.KeypadMinus) || Input.GetKey(KeyCode.PageDown)) zoom += dt;
            zoom -= Input.mouseScrollDelta.y * 0.12f;
            if (zoom != 0) { _cfg.width = Math.Max(30, Math.Min(60000, _cfg.width * Math.Exp(zoom * 1.2))); changed = true; _fitAt = Time.unscaledTime + 0.6f; }

            // 高さの倍率（1/2）と、地面の奥行き（3/4）、コントラスト（5/6）
            if (Input.GetKeyDown(KeyCode.Alpha1)) { _cfg.exaggeration = Mathf.Max(0.05f, _cfg.exaggeration / 1.25f); _cfg.autoHeight = false; changed = true; Say($"高さ ×{_cfg.exaggeration:F2}（手動）"); }
            if (Input.GetKeyDown(KeyCode.Alpha2)) { _cfg.exaggeration = Mathf.Min(3f, _cfg.exaggeration * 1.25f); _cfg.autoHeight = false; changed = true; Say($"高さ ×{_cfg.exaggeration:F2}（手動）"); }
            if (Input.GetKeyDown(KeyCode.Alpha3)) { _cfg.depth = Mathf.Max(-0.02f, _cfg.depth - 0.002f); changed = true; Say($"地面 画面の奥 {_cfg.depth * 100:F1}cm"); }
            if (Input.GetKeyDown(KeyCode.Alpha4)) { _cfg.depth = Mathf.Min(0.05f, _cfg.depth + 0.002f); changed = true; Say($"地面 画面の奥 {_cfg.depth * 100:F1}cm"); }
            if (Input.GetKeyDown(KeyCode.Alpha5)) { _cfg.contrast = Mathf.Max(0.4f, _cfg.contrast - 0.05f); changed = true; Say($"コントラスト {_cfg.contrast:F2}"); }
            if (Input.GetKeyDown(KeyCode.Alpha6)) { _cfg.contrast = Mathf.Min(1f, _cfg.contrast + 0.05f); changed = true; Say($"コントラスト {_cfg.contrast:F2}"); }
            if (Input.GetKeyDown(KeyCode.B)) { _cfg.clip = !_cfg.clip; changed = true; Say(_cfg.clip ? "箱の外を消す" : "箱の外も出す（奥が二重になりやすい）"); }
            if (Input.GetKeyDown(KeyCode.G) && !string.IsNullOrEmpty(_cfg.Key))
            {
                _cfg.source = UsePlateau ? "google" : "plateau";
                MarkDirty(); CreateSource(); ApplyAll(); Fit();
                Say(UsePlateau ? "地図: PLATEAU ＋ 地理院の空中写真" : "地図: Google Photorealistic 3D Tiles");
            }
            if (Input.GetKeyDown(KeyCode.N)) { _cfg.heading = 0; changed = true; Say("北を奥に"); }
            if (Input.GetKeyDown(KeyCode.R))
            {
                var d = new MapsConfig();
                _cfg.tilt = d.tilt; _cfg.depth = d.depth; _cfg.contrast = d.contrast; _cfg.autoHeight = true;
                changed = true; Say("見え方を初期値に（高さは自動）"); Fit();
            }
            if (Input.GetKeyDown(KeyCode.H) || Input.GetKeyDown(KeyCode.F2)) { _showHelp = !_showHelp; _helpUntil = _showHelp ? Time.unscaledTime + 1e6f : 0; }
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || Input.GetKeyDown(KeyCode.Slash))
            {
                _typing = true; _typed = "";
                Input.imeCompositionMode = IMECompositionMode.On;
                return;
            }
            if (ctrl && Input.GetKeyDown(KeyCode.V)) { _lastClip = null; _nextClip = 0; }

            // マウス: 左ドラッグ = 回す（横）・傾ける（縦）、右ドラッグ = 動かす、ホイール = 寄る
            var mp = Input.mousePosition;
            var md = mp - _lastMouse;
            _lastMouse = mp;
            var px = Mathf.Max(1, Screen.height);
            if (Input.GetMouseButton(0) && !Input.GetMouseButtonDown(0))
            {
                _cfg.heading -= md.x / px * 180;
                _cfg.tilt = Mathf.Clamp(_cfg.tilt - md.y / px * 90, MinTilt, 65);
                if (md.sqrMagnitude > 0) changed = true;
            }
            if ((Input.GetMouseButton(1) || Input.GetMouseButton(2)) && !Input.GetMouseButtonDown(1) && !Input.GetMouseButtonDown(2) && md.sqrMagnitude > 0)
                Pan(-md.x / px * PanelH * 1.0f, -md.y / px * PanelH * 1.0f);

            if (changed)
            {
                _cfg.heading = (_cfg.heading % 360 + 360) % 360;
                ApplyAll();
                MarkDirty();
                _settleAt = Time.unscaledTime + 0.3f;   // 傾き・向きで手前への出方が変わるので、止まったら決め直す（測り直さない）
            }
        }

        void HandleTyping()
        {
            if (Input.GetKeyDown(KeyCode.Escape)) { _typing = false; Input.imeCompositionMode = IMECompositionMode.Auto; return; }
            foreach (var ch in Input.inputString)
            {
                if (ch == '\b') { if (_typed.Length > 0) _typed = _typed.Substring(0, _typed.Length - 1); }
                else if (ch == '\n' || ch == '\r')
                {
                    _typing = false;
                    Input.imeCompositionMode = IMECompositionMode.Auto;
                    var q = _typed.Trim();
                    if (q.Length > 0) Request(q);
                    return;
                }
                else if (!char.IsControl(ch)) _typed += ch;
            }
            if (Input.GetKey(KeyCode.LeftControl) && Input.GetKeyDown(KeyCode.V)) _typed += GUIUtility.systemCopyBuffer ?? "";
        }

        /// <summary>
        /// Google マップで場所を開いて URL をコピーすると、この表示もそこへ移る（共有の短縮リンクでもよい）。
        /// API キーが無い間は、コピーされたキー（AIza…）を設定に保存して読み込む。
        /// </summary>
        void WatchClipboard()
        {
            if (Time.unscaledTime < _nextClip) return;
            _nextClip = Time.unscaledTime + 0.5f;
            string clip;
            try { clip = GUIUtility.systemCopyBuffer; } catch { return; }
            if (clip == _lastClip) return;
            var first = _lastClip == null && Time.unscaledTime < 3f;  // 起動時にすでに入っていた物は使わない
            _lastClip = clip;
            if (first || string.IsNullOrEmpty(clip)) return;

            var key = MapsLink.ApiKeyIn(clip);
            if (key != null && key != _cfg.Key)
            {
                _cfg.apiKey = key; _cfg.keyOverride = null;
                _cfg.Save();
                Say("API キーを保存して読み込みます", 6f);
                CreateSource();
                ApplyAll();
                Fit();
                return;
            }
            if (_cfg.watchClipboard && MapsLink.LooksLikeMapsUrl(clip)) Request(clip);
        }
    }
}
