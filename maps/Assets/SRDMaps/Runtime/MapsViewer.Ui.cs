using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using CesiumForUnity;
using UnityEngine;
using UnityEngine.UIElements;

namespace SRDMaps
{
    /// <summary>
    /// 文字と帰属表示。2D の重ね描き（OnGUI・UI Toolkit）は SRD のレンズを通ると二重に見えるので、
    /// 画面の面（視差 0）に置いた板と 3D の文字で出す。
    ///   上の帯: 場所・メッセージ・操作の説明
    ///   下の帯: Google の帰属表示（Cesium が集めたタイルの著作権表示とロゴ）。規約で常に出す。
    /// </summary>
    public partial class MapsViewer
    {
        Transform _ui;
        TextMesh _hud, _credit, _brand;
        Renderer _topBand, _bottomBand, _barBack, _barFill;
        readonly List<Renderer> _logos = new List<Renderer>();
        MaterialPropertyBlock _mpb;
        Font _font;
        Material _textMat;

        const float CreditChar = 0.00030f, HudChar = 0.00036f, BrandChar = 0.00042f;
        static readonly Color BandColor = new Color(0.93f, 0.93f, 0.91f);
        static readonly Color InkColor = new Color(0.18f, 0.18f, 0.2f);

        void SetupUi()
        {
            _mpb = new MaterialPropertyBlock();
            _ui = new GameObject("ScreenUi").transform;
            _ui.SetParent(transform, false);
            _font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            // 文字は ScreenUi（ZTest Always）でフォントのテクスチャを使う。動的フォントはテクスチャが作り直されるので追う
            _textMat = new Material(textMaterial) { mainTexture = _font.material.mainTexture };
            Font.textureRebuilt += f => { if (f == _font && _textMat != null) _textMat.mainTexture = _font.material.mainTexture; };
            _topBand = MakeQuad("TopBand", uiMaterial, BandColor);
            _bottomBand = MakeQuad("BottomBand", uiMaterial, BandColor);
            // 読み込みのバー（帯の上に描くので、描く順を後ろにした材質）
            var barMat = new Material(uiMaterial) { renderQueue = uiMaterial.renderQueue + 1 };
            _barBack = MakeQuad("LoadBarBack", barMat, new Color(0.78f, 0.78f, 0.76f));
            _barFill = MakeQuad("LoadBarFill", new Material(uiMaterial) { renderQueue = uiMaterial.renderQueue + 2 }, new Color(0.25f, 0.52f, 0.85f));
            _hud = MakeText("Hud", HudChar, TextAnchor.UpperLeft);
            _credit = MakeText("Credits", CreditChar, TextAnchor.LowerLeft);
            // Google Maps の表示（規約: ロゴが出せない時は「Google Maps」の文字）
            _brand = MakeText("GoogleMaps", BrandChar, TextAnchor.LowerLeft);
            _brand.text = "Google Maps";
        }

        Renderer MakeQuad(string name, Material mat, Color color)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            Destroy(go.GetComponent<Collider>());
            go.name = name;
            go.transform.SetParent(_ui, false);
            var r = go.GetComponent<Renderer>();
            r.sharedMaterial = mat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            SetColor(r, color);
            return r;
        }

        void SetColor(Renderer r, Color c)
        {
            r.GetPropertyBlock(_mpb);
            _mpb.SetColor("_BaseColor", c);
            r.SetPropertyBlock(_mpb);
        }

        TextMesh MakeText(string name, float size, TextAnchor anchor)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_ui, false);
            var t = go.AddComponent<TextMesh>();
            t.font = _font;
            go.GetComponent<MeshRenderer>().sharedMaterial = _textMat;
            t.fontSize = 48;
            t.characterSize = size;
            t.anchor = anchor;
            t.color = InkColor;
            return t;
        }

        /// <summary>板を画面の面に置く: 下辺から u0〜u1 [m]、横いっぱい。</summary>
        static void PlaceBand(Transform t, float u0, float u1, float z = 0)
        {
            t.localRotation = Quaternion.Euler(PanelTilt, 0, 0);
            t.localPosition = OnScreen(0, (u0 + u1) / 2) - ScreenInward * z;
            t.localScale = new Vector3(PanelW + 0.004f, Mathf.Max(0.0001f, u1 - u0), 1);
        }

        /// <summary>板を画面の面に置く: 横 x0〜x1、下辺から u0〜u1 [m]。</summary>
        static void PlaceRect(Transform t, float x0, float x1, float u0, float u1)
        {
            t.localRotation = Quaternion.Euler(PanelTilt, 0, 0);
            t.localPosition = OnScreen((x0 + x1) / 2, (u0 + u1) / 2);
            t.localScale = new Vector3(Mathf.Max(0.0001f, x1 - x0), Mathf.Max(0.0001f, u1 - u0), 1);
        }

        /// <summary>読み込み中か。場所を移って高さを測っている間と、タイル・地面の写真を読んでいる間。</summary>
        bool IsLoading(out float progress)
        {
            progress = LoadProgress;
            if (_fitBusy) progress = Mathf.Min(progress, 90f);
            return _fitBusy || progress < 99.5f;
        }

        static float LineHeight(float charSize) => charSize * 48 * 0.115f;   // TextMesh の 1 行の高さ（実測で合わせる）

        void UpdateUi()
        {
            UpdateHud();
            UpdateCredits();
        }

        void UpdateHud()
        {
            var sb = new StringBuilder();
            var placeLine = (_place.Length > 0 ? _place + "  " : "") +
                $"{_cfg.lat:F5}, {_cfg.lon:F5}  幅 {(_cfg.width >= 1000 ? (_cfg.width / 1000).ToString("F1") + "km" : _cfg.width.ToString("F0") + "m")}  {Compass(_cfg.heading)}" +
                (float.IsNaN(_depthRange.x) ? "" : $"  手前 {Mathf.Max(0, -_depthRange.x) * 100:F1}cm・奥 {_depthRange.y * 100:F1}cm");
            sb.Append(placeLine);
            if (_typing)
                sb.Append("\n探す: ").Append(_typed).Append(Input.compositionString).Append("▌  （Enter で決定・Esc でやめる）");
            else if (Time.unscaledTime < _messageUntil)
                sb.Append('\n').Append(_message);
            var loading = IsLoading(out var prog);
            if (!_typing && !(Time.unscaledTime < _messageUntil) && loading)
                sb.Append(_fitBusy ? $"\n読み込み中 {prog:F0}%（場所の高さを測っています）" : $"\n読み込み中 {prog:F0}%");
            if (_showHelp && Time.unscaledTime < _helpUntil)
            {
                sb.Append("\nGoogle マップの URL をコピー → ここへ移動");
                sb.Append("\nEnter 地名・住所で探す  ← → ↑ ↓ 移動");
                sb.Append("\nQ/E・左ドラッグ 回す  W/S 傾き  ホイール・Z/X 寄る");
                sb.Append("\n1/2 高さ  3/4 奥行き  5/6 コントラスト  N 北  R 戻す  H 説明");
                sb.Append(string.IsNullOrEmpty(_cfg.Key) ? "\n地図: PLATEAU（API キーなし）" : $"\nG 地図を切り替え（いま {(UsePlateau ? "PLATEAU" : "Google")}）");
            }
            var text = Wrap(sb.ToString(), HudChar);
            if (_hud.text != text) _hud.text = text;
            var lines = text.Count(c => c == '\n') + 1;
            var lh = LineHeight(HudChar);
            var top = PanelH / Mathf.Cos(PanelTilt * Mathf.Deg2Rad); // 画面の長さ（上辺の u）
            var barH = loading ? 0.0022f : 0;
            var height = lines * lh + 0.003f + (loading ? barH + 0.0015f : 0);
            PlaceBand(_topBand.transform, top - height, top + 0.002f);
            _barBack.gameObject.SetActive(loading);
            _barFill.gameObject.SetActive(loading);
            if (loading)
            {
                float x0 = -PanelW / 2 + 0.0025f, x1 = PanelW / 2 - 0.0025f;
                var u0 = top - height + 0.0012f;
                PlaceRect(_barBack.transform, x0, x1, u0, u0 + barH);
                PlaceRect(_barFill.transform, x0, Mathf.Lerp(x0, x1, Mathf.Clamp01(prog / 100f)), u0, u0 + barH);
            }
            _hud.transform.localRotation = Quaternion.Euler(PanelTilt, 0, 0);
            _hud.transform.localPosition = OnScreen(-PanelW / 2 + 0.0025f, top - 0.0015f) - ScreenInward * 0.0002f;
        }

        static string Compass(double heading)
        {
            string[] n = { "北", "北東", "東", "南東", "南", "南西", "西", "北西" };
            return "奥が" + n[(int)Math.Round(((heading % 360) + 360) % 360 / 45) % 8];
        }

        /// <summary>画面の幅に入るように改行する（全角 1、半角 0.55 文字として数える）。</summary>
        static string Wrap(string text, float charSize)
        {
            var em = LineHeight(charSize) * 0.86f;
            var max = (PanelW - 0.005f) / em;
            var sb = new StringBuilder();
            foreach (var line in text.Split('\n'))
            {
                if (sb.Length > 0) sb.Append('\n');
                float w = 0;
                foreach (var ch in line)
                {
                    var cw = ch < 0x2000 ? 0.55f : 1f;
                    if (w + cw > max) { sb.Append('\n'); w = 0; }
                    sb.Append(ch);
                    w += cw;
                }
            }
            return sb.ToString();
        }

        // ---- 帰属表示（Cesium の CesiumCreditSystem から読む）----

        CesiumCreditSystem _creditSystem;
        PropertyInfo _onScreenProp, _imagesProp;
        float _nextCredit;
        string _creditKey = "";

        static object Member(object o, string name)
        {
            if (o == null) return null;
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var t = o.GetType();
            var p = t.GetProperty(name, F);
            if (p != null) return p.GetValue(o);
            return t.GetField(name, F)?.GetValue(o);
        }

        void UpdateCredits()
        {
            if (Time.unscaledTime < _nextCredit) return;
            _nextCredit = Time.unscaledTime + 0.5f;
            if (_creditSystem == null)
            {
                _creditSystem = CesiumCreditSystem.GetDefaultCreditSystem();
                if (_creditSystem == null) return;
                var t = typeof(CesiumCreditSystem);
                _onScreenProp = t.GetProperty("onScreenCredits", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                _imagesProp = t.GetProperty("images", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                // Cesium 自身の 2D 表示（UI Toolkit）は隠す。同じ内容を画面の面に描く
                foreach (var doc in _creditSystem.GetComponentsInChildren<UIDocument>(true))
                    if (doc.rootVisualElement != null) doc.rootVisualElement.style.display = DisplayStyle.None;
            }
            var credits = _onScreenProp?.GetValue(_creditSystem) as IEnumerable;
            var images = _imagesProp?.GetValue(_creditSystem) as List<Texture2D>;
            foreach (var doc in _creditSystem.GetComponentsInChildren<UIDocument>(true))
                if (doc.rootVisualElement != null && doc.rootVisualElement.style.display != DisplayStyle.None) doc.rootVisualElement.style.display = DisplayStyle.None;

            var texts = new List<string>();
            var logoIds = new List<int>();
            // CesiumCredit・CesiumCreditComponent は internal なので反射で読む
            if (credits != null)
                foreach (var c in credits)
                {
                    var comps = Member(c, "components") as IEnumerable;
                    if (comps == null) continue;
                    var sbc = new StringBuilder();
                    foreach (var comp in comps)
                    {
                        var id = Member(comp, "imageId") is int i ? i : -1;
                        if (id >= 0) { if (!logoIds.Contains(id)) logoIds.Add(id); }
                        else sbc.Append(Member(comp, "text") as string);
                    }
                    var ct = sbc.ToString().Trim();
                    if (ct.Length > 0 && !texts.Contains(ct)) texts.Add(ct);
                }
            if (UsePlateau) { texts = new List<string> { PlateauAttribution }; logoIds.Clear(); }
            var key = (UsePlateau ? "P" : "G") + string.Join("|", texts) + "#" + string.Join(",", logoIds) + "#" + (images?.Count ?? 0);
            if (key == _creditKey) return;
            _creditKey = key;
            if (texts.Count > 0 || logoIds.Count > 0) Debug.Log($"[Maps] 帰属表示: {string.Join(" / ", texts)}（画像 {logoIds.Count}）");

            // ロゴ（左下）
            var x0 = -PanelW / 2 + 0.002f;
            var logoH = 0.0032f;
            var u0 = 0.0018f;
            foreach (var r in _logos) Destroy(r.gameObject);
            _logos.Clear();
            var x = x0;
            foreach (var id in logoIds)
            {
                if (images == null || id >= images.Count || images[id] == null) continue;
                var tex = images[id];
                var w = logoH * tex.width / Mathf.Max(1, tex.height);
                var r = MakeQuad("Logo" + id, logoMaterial, Color.white);
                r.GetPropertyBlock(_mpb);
                _mpb.SetTexture("_MainTex", tex);
                r.SetPropertyBlock(_mpb);
                r.transform.localRotation = Quaternion.Euler(PanelTilt, 0, 0);
                r.transform.localPosition = OnScreen(x + w / 2, u0 + logoH / 2) - ScreenInward * 0.0003f;
                r.transform.localScale = new Vector3(w, logoH, 1);
                _logos.Add(r);
                x += w + 0.0015f;
            }
            var text = Wrap(string.Join(" · ", texts), CreditChar);
            _credit.text = text;
            var lines = text.Length == 0 ? 0 : text.Count(c => c == '\n') + 1;
            var lh = LineHeight(CreditChar);
            var showBrand = _logos.Count == 0 && !UsePlateau;
            _brand.gameObject.SetActive(showBrand);
            var brandH = showBrand ? LineHeight(BrandChar) : 0;
            _brand.transform.localRotation = Quaternion.Euler(PanelTilt, 0, 0);
            _brand.transform.localPosition = OnScreen(x0, u0) - ScreenInward * 0.0002f;
            var textBottom = u0 + (_logos.Count > 0 ? logoH + 0.0008f : showBrand ? brandH + 0.0004f : 0);
            _credit.transform.localRotation = Quaternion.Euler(PanelTilt, 0, 0);
            _credit.transform.localPosition = OnScreen(x0, textBottom) - ScreenInward * 0.0002f;
            PlaceBand(_bottomBand.transform, -0.002f, textBottom + lines * lh + 0.0015f);
        }
    }
}
