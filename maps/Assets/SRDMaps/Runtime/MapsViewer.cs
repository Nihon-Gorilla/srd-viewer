using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CesiumForUnity;
using Unity.Mathematics;
using UnityEngine;

namespace SRDMaps
{
    /// <summary>
    /// ELF-MN1 の箱の中に Google の Photorealistic 3D Tiles を「ジオラマ」として置く。
    /// 置き方（SRD の Prefab の下、画面の下辺の中心が原点、画面は高さ 12.33cm・奥行き 5.75cm で 25° 奥へ倒れている）:
    ///   pivot（画面の中心から奥へ depth、地面を tilt だけ手前へ起こす）
    ///   └ yaw（heading の方角を画面の奥へ）
    ///     └ exag（高さの倍率）
    ///       └ CesiumGeoreference（scale = 箱の幅 / 範囲[m]、原点 = その場所の地面）
    ///         └ Cesium3DTileset（https://tile.googleapis.com/v1/3dtiles/root.json?key=…）
    /// タイルは SRDMaps/ClippedTile で描き、pivot の箱の外を捨てる。
    /// </summary>
    public partial class MapsViewer : MonoBehaviour
    {
        public Material tileMaterial;      // SRDMaps/ClippedTile
        public Material uiMaterial;        // SRDMaps/ScreenUi（帯の色、先に描く）
        public Material textMaterial;      // SRDMaps/ScreenUi（文字、テクスチャの a だけ使う）
        public Material logoMaterial;      // SRDMaps/ScreenUi（帰属表示の画像）

        // ELF-MN1 の画面（SRD の Prefab の座標、メートル）
        public const float PanelH = 0.1233f, PanelD = 0.0575f, PanelW = 0.068f;
        public static readonly float PanelTilt = Mathf.Atan2(PanelD, PanelH) * Mathf.Rad2Deg; // 25°
        public static Vector3 ScreenCenter => new Vector3(0, PanelH / 2, PanelD / 2);
        /// <summary>画面の奥向き（画面に垂直）</summary>
        public static Vector3 ScreenInward => new Vector3(0, -Mathf.Sin(PanelTilt * Mathf.Deg2Rad), Mathf.Cos(PanelTilt * Mathf.Deg2Rad));
        /// <summary>画面の上向き（画面に沿って）</summary>
        public static Vector3 ScreenUp => new Vector3(0, Mathf.Cos(PanelTilt * Mathf.Deg2Rad), Mathf.Sin(PanelTilt * Mathf.Deg2Rad));
        /// <summary>画面の上の u [m]（下辺から画面に沿って）・横 x の点</summary>
        public static Vector3 OnScreen(float x, float u) => new Vector3(x, 0, 0) + ScreenUp * u;

        // 箱（pivot の座標。地面が y=0、奥が +z）
        // 前後は、地面 45°・画面の 2cm 奥・高さ 2cm のとき、手前の端の屋上が約 1.9cm 手前・奥の端の地面が約 4.5cm 奥になる範囲
        // 横は画面より広く取る（画面より奥の地面は窓の縁で隠れる。画面の幅ちょうどだと、斜めから見た時に奥の端の外の空が見える）
        public Vector3 boxMin = new Vector3(-0.05f, -0.10f, -0.12f);   // 底と手前は深め（山頂から見下ろす斜面も消さない）。画面から popLimit より手前は別に消す
        public Vector3 boxMax = new Vector3(0.05f, 0.12f, 0.075f);

        MapsConfig _cfg;
        Transform _pivot, _yaw, _exag;
        CesiumGeoreference _geo;
        Cesium3DTileset _tiles;
        CesiumCameraManager _camMgr;
        double _originH = 40;      // 原点の高さ（楕円体高）[m]
        double _targetH = 40;
        int _sampleSerial;
        string _status = "";
        string _place = "";
        float _messageUntil;
        string _message = "";
        bool _dirtySave;
        float _saveAt;
        string _loadError;

        public MapsConfig Config => _cfg;
        public string Place => _place;

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void DisableProcessWindowsGhosting();
#endif

        // 同時に読むタイル数（Cesium の既定は 20）。読み終わったタイルのテクスチャを GPU へ送るのは描画の流れの中なので、
        // 多いと 1 フレームに何十枚も重なってカクつく（東京駅 800m で平均 90ms）。
        // 数を途中で変えると Cesium がタイルを全部作り直すので、数は固定にして、重いフレームの次は Cesium の更新を休ませる
        static uint TileLoads => uint.TryParse(MapsBoot.Arg("-maps-loads"), out var n) ? n : 2u;
        static float FrameBudgetMs => float.TryParse(MapsBoot.Arg("-maps-budget"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 40f;
        bool _suspended;

        void PaceTileLoading()
        {
            var budget = FrameBudgetMs;
            var slow = budget > 0 && Time.unscaledDeltaTime * 1000 > budget && !_suspended;
            if (slow == _suspended) return;
            _suspended = slow;
            foreach (var t in new[] { _tiles }.Concat(_bldg.Values))
                if (t != null) t.suspendUpdate = slow;
        }

        static bool PreloadSiblings => !MapsBoot.Has("-maps-nosiblings");

        void Awake()
        {
            // 描画は続いているのに、マウスの入力がたまると Windows が「応答なし」と見なして窓を白い偽物に差し替える。
            // 地図は動いているので、差し替えをやめる
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
            DisableProcessWindowsGhosting();
#endif
            Application.targetFrameRate = 60;
            FrameProbe.Attach(gameObject);
            _cfg = MapsConfig.Load();
            BuildHierarchy();
            SetupUi();
            CreateSource();
            ApplyAll();
            StartServer();
        }

        void Start()
        {
            var v = MapsBoot.Arg("-maps-view");
            if (v != null) SetView(ParseQuery(v));
            var g = MapsBoot.Arg("-maps-goto");
            if (g != null) Request(g);
            else Fit();
        }

        public float LoadProgress => UsePlateau ? PlateauProgress() : _tiles != null ? _tiles.ComputeLoadProgress() : 100f;

        void OnDestroy()
        {
            StopServer();
            if (_dirtySave) _cfg.Save();
        }

        void BuildHierarchy()
        {
            _pivot = new GameObject("MapPivot").transform;
            _pivot.SetParent(transform, false);
            _yaw = new GameObject("Heading").transform;
            _yaw.SetParent(_pivot, false);
            _exag = new GameObject("HeightScale").transform;
            _exag.SetParent(_yaw, false);
            var g = new GameObject("CesiumGeoreference");
            g.transform.SetParent(_exag, false);
            _geo = g.AddComponent<CesiumGeoreference>();
            _camMgr = g.AddComponent<CesiumCameraManager>();
            _camMgr.useMainCamera = false;
            _camMgr.useSceneViewCameraInEditor = true;
        }

        /// <summary>設定（source とキー）に合わせて、Google か PLATEAU のタイルを作り直す。</summary>
        void CreateSource()
        {
            if (UsePlateau) CreatePlateau();
            else if (string.IsNullOrEmpty(_cfg.Key)) { DestroyTiles(); Say("Google Maps の API キーがありません。キーをコピーすると読み込みます（docs/maps.md）", 1e6f); }
            else CreateTileset();
        }

        void CreateTileset()
        {
            DestroyTiles();
            _loadError = null;
            var t = new GameObject("Google Photorealistic 3D Tiles");
            t.transform.SetParent(_geo.transform, false);
            t.SetActive(false);
            _tiles = t.AddComponent<Cesium3DTileset>();
            _tiles.tilesetSource = CesiumDataSource.FromUrl;
            _tiles.url = "https://tile.googleapis.com/v1/3dtiles/root.json?key=" + Uri.EscapeDataString(_cfg.Key);
            _tiles.showCreditsOnScreen = true;      // Google の帰属表示（MapsCredits が画面の面に描く）
            _tiles.opaqueMaterial = tileMaterial;
            _tiles.maximumScreenSpaceError = _cfg.sse;
            _tiles.createPhysicsMeshes = false;
            _tiles.maximumSimultaneousTileLoads = TileLoads;
            _tiles.preloadSiblings = PreloadSiblings;
            _tiles.maximumCachedBytes = 512L * 1024 * 1024;
            t.SetActive(true);
            Cesium3DTileset.OnCesium3DTilesetLoadFailure -= OnLoadFailure;
            Cesium3DTileset.OnCesium3DTilesetLoadFailure += OnLoadFailure;
            Debug.Log("[Maps] Google 3D Tiles を読み込み開始");
        }

        void OnLoadFailure(Cesium3DTilesetLoadFailureDetails d)
        {
            _loadError = d.httpStatusCode != 0 ? $"HTTP {d.httpStatusCode}" : "";
            var hint = d.httpStatusCode == 403 || d.httpStatusCode == 400
                ? "API キーが使えません（Map Tiles API が有効か、請求先が設定されているか確認）"
                : d.httpStatusCode == 429 ? "使いすぎで止められました（しばらく待つ）" : "読み込めません";
            Say($"{hint} {_loadError}", 30f);
            Debug.LogWarning($"[Maps] 読み込み失敗: {d.type} {d.httpStatusCode} {d.message}");
        }

        // ---- 場所と見え方 ----

        double Scale => PanelW / Math.Max(10.0, _cfg.width);

        /// <summary>設定の値を全部 Transform に反映する。</summary>
        /// <summary>これより寝かせると、平らな地面の手前の端だけで画面から 2cm 近く飛び出す（実測: 20° で 1.9cm、0° で 2.8cm）。</summary>
        public const float MinTilt = 25f;

        // Cesium の原点（経緯度・高さ・縮尺）を変えると、読んだタイルの GameObject を全部置き直す。
        // 地図が多い所でドラッグ・ホイールのたびにやると 1 フレームが何秒にもなって「応答なし」になるので、
        // 動かしている間は CesiumGeoreference の Transform をずらす・拡大するだけにし、止まって 0.4 秒したら原点を合わせ直す。
        double _oLat = double.NaN, _oLon, _oH, _oScale;
        float _recenterAt = -1;

        void PlaceGeoreference()
        {
            if (double.IsNaN(_oLat) || Math.Abs(_oH - _originH) > 0.01 || MapsBoot.Has("-maps-test-oldorigin")) { Recenter(); return; }
            var s = Scale;
            var coslat = Math.Cos(_cfg.lat * Math.PI / 180);
            var k = (float)(s / _oScale);
            var dE = (_cfg.lon - _oLon) * 111320 * coslat;
            var dN = (_cfg.lat - _oLat) * 111320;
            var moved = Math.Abs(dE) + Math.Abs(dN) > 1e-6 || Math.Abs(k - 1) > 1e-6;
            _geo.transform.localScale = Vector3.one * k;
            _geo.transform.localPosition = new Vector3((float)(-dE * s), 0, (float)(-dN * s));
            if (moved) _recenterAt = Time.unscaledTime + 0.4f;
        }

        void Recenter()
        {
            _oLat = _cfg.lat; _oLon = _cfg.lon; _oH = _originH; _oScale = Scale;
            _geo.transform.localScale = Vector3.one;
            _geo.transform.localPosition = Vector3.zero;
            _geo.scale = _oScale;
            _geo.SetOriginLongitudeLatitudeHeight(_oLon, _oLat, _oH);
        }

        void ApplyAll()
        {
            _cfg.tilt = Mathf.Clamp(_cfg.tilt, MinTilt, 65);
            _pivot.localPosition = ScreenCenter + ScreenInward * (_cfg.depth + _push);
            _pivot.localRotation = Quaternion.Euler(-_cfg.tilt, 0, 0);
            _yaw.localRotation = Quaternion.Euler(0, -(float)_cfg.heading, 0);
            _exag.localScale = new Vector3(1, _cfg.exaggeration, 1);
            PlaceGeoreference();
            foreach (var t in new[] { _tiles }.Concat(_bldg.Values))
                if (t != null && Math.Abs(t.maximumScreenSpaceError - _cfg.sse) > 0.01f) t.maximumScreenSpaceError = _cfg.sse;
            PlaceGround();
        }

        /// <summary>場所へ移る（範囲・向きは分かれば変える）。高さは地面を測ってから合わせる。</summary>
        public void GoTo(MapsTarget t, string label = null)
        {
            _cfg.lat = t.lat; _cfg.lon = t.lon;
            if (t.widthMeters.HasValue) _cfg.width = Math.Max(30, Math.Min(60000, t.widthMeters.Value));
            if (t.heading.HasValue) _cfg.heading = t.heading.Value;
            _place = label ?? t.label ?? "";
            ApplyAll();
            Recenter();   // 遠くへ移る時はすぐ原点を合わせる
            MarkDirty();
            Say($"→ {(_place.Length > 0 ? _place + " " : "")}{t}", 6f);
            Debug.Log($"[Maps] 移動: {_place} {t}");
            Fit();
        }

        /// <summary>箱の中の地面の高さを測り、原点の高さと高さの倍率を決める。</summary>
        public async void Fit()
        {
            if (_tiles == null && !UsePlateau) return;
            var serial = ++_sampleSerial;
            _fitBusy = true;
            _settledAfterLoad = false;
            try { await FitCore(serial); }
            finally { if (serial == _sampleSerial) _fitBusy = false; }
        }

        bool _fitBusy;
        bool _settledAfterLoad;
        float _nextLoadCheck;   // 場所を移って高さを測っている間（地図がまだ正しい高さにいない）

        async System.Threading.Tasks.Task FitCore(int serial)
        {
            var pts = new List<double3>();
            var en = new List<Vector2>();   // 東・北 [m]
            var s = Scale;
            var coslat = Math.Cos(_cfg.lat * Math.PI / 180);
            // 箱を回してもかかる円の中を 13x13 の格子と中心で測る（塔のように細い物は中心にあることが多い）。
            // 回す・傾けるだけの時は測り直さず、この点で決め直す（Settle）
            var r = Mathf.Max(BoxRadius, PanelW / 2);
            var grid = new List<Vector2> { Vector2.zero };
            for (var iz = 0; iz < 13; iz++)
            for (var ix = 0; ix < 13; ix++)
            {
                var g = new Vector2(Mathf.Lerp(-r, r, (ix + 0.5f) / 13), Mathf.Lerp(-r, r, (iz + 0.5f) / 13));
                if (g.magnitude <= r * 1.05f) grid.Add(g);
            }
            var h = _cfg.heading * Math.PI / 180;
            foreach (var g in grid)
            {
                // 箱の x・z（今の向き）→ 東・北
                var east = (g.x * Math.Cos(h) + g.y * Math.Sin(h)) / s;
                var north = (-g.x * Math.Sin(h) + g.y * Math.Cos(h)) / s;
                pts.Add(new double3(_cfg.lon + east / (111320 * coslat), _cfg.lat + north / 111320, 0));
                en.Add(new Vector2((float)east, (float)north));
            }
            double[] heights; bool[] ok; double ground;
            if (UsePlateau)
            {
                (ground, heights, ok) = await PlateauHeights(pts.ToArray());
                if (serial != _sampleSerial || this == null) return;
            }
            else
            {
                CesiumSampleHeightResult res;
                try { res = await _tiles.SampleHeightMostDetailed(pts.ToArray()); }
                catch (Exception e) { Debug.LogWarning("[Maps] 高さを測れません: " + e.Message); return; }
                if (serial != _sampleSerial || this == null) return;
                heights = res.longitudeLatitudeHeightPositions.Select(p => p.z).ToArray();
                ok = res.sampleSuccess;
                var got = heights.Where((v, i) => ok[i]).OrderBy(v => v).ToList();
                if (got.Count == 0) { Debug.Log("[Maps] 高さ: 測れた点なし " + string.Join(",", res.warnings ?? new string[0])); return; }
                // 地面は低い方から 2 割の高さ（建物の屋上を地面と取り違えない）
                ground = got[(int)(got.Count * 0.2)];
            }
            _samples.Clear();
            for (var i = 0; i < heights.Length; i++)
                if (ok[i]) _samples.Add(new Vector3(en[i].x, (float)(heights[i] - ground), en[i].y));
            _sampleLat = _cfg.lat; _sampleLon = _cfg.lon;
            if (_samples.Count == 0) return;
            _targetH = ground;
            if (_cfg.autoHeight)
            {
                // 実寸での高低差 [m in box]。手前への出方は Settle で実際に測って押す・縮めるので、ここは起伏が 3 倍（6cm）を越える時だけ縮める
                var range = _samples.Max(p => p.y) * Scale;
                var maxRelief = _cfg.popLimit * 3;
                _cfg.exaggeration = Mathf.Max(0.05f, range > maxRelief ? (float)(maxRelief / range) : 1f);
            }
            Settle(true);
            Debug.Log($"[Maps] 高さ: 地面 {ground:F1}m 最高 {ground + _samples.Max(p => p.y):F1}m（{_samples.Count}/{pts.Count} 点）倍率 {_cfg.exaggeration:F2} 奥へ押す {_push * 100:F1}cm 奥行き {_depthRange.x * 100:F1}〜{_depthRange.y * 100:F1}cm");
        }

        /// <summary>読み込んである PLATEAU の建物タイルの上の面の点（pivot の座標、高さは倍率 1 に戻したもの）。</summary>
        List<Vector3> BuildingTops()
        {
            var list = new List<Vector3>();
            if (!UsePlateau) return list;
            var ex = Mathf.Max(0.01f, _exag.localScale.y);
            foreach (var t in _bldg.Values)
            {
                if (t == null) continue;
                foreach (var r in t.GetComponentsInChildren<MeshRenderer>(false))
                {
                    if (!r.enabled) continue;
                    var b = r.bounds;
                    var p = _pivot.InverseTransformPoint(new Vector3(b.center.x, b.max.y, b.center.z));
                    if (p.x < boxMin.x || p.x > boxMax.x || p.z < boxMin.z || p.z > boxMax.z) continue;
                    p.y /= ex;
                    list.Add(p);
                }
            }
            return list;
        }

        readonly List<Vector3> _samples = new List<Vector3>();   // 最後に測った点: x 東, y 地面からの高さ, z 北 [m]
        double _sampleLat, _sampleLon;

        /// <summary>
        /// 測ってある点から、画面の窓から見える所の奥行きを出し、手前へ出すぎるなら地図を奥へ押す・高さを縮める。
        /// 通信も Cesium も使わないので、回す・傾けるたびに呼んでよい。
        /// </summary>
        void Settle(bool fromFit = false)
        {
            if (_samples.Count == 0) return;
            var h = _cfg.heading * Math.PI / 180;
            var s = (float)Scale;
            var coslat = Math.Cos(_cfg.lat * Math.PI / 180);
            // 測った時の中心と今の中心のずれ [m]
            var dE = (float)((_cfg.lon - _sampleLon) * 111320 * coslat);
            var dN = (float)((_cfg.lat - _sampleLat) * 111320);
            var local = new Vector2[_samples.Count];
            for (var i = 0; i < _samples.Count; i++)
            {
                var e = _samples[i].x - dE; var n = _samples[i].z - dN;
                // 東・北 → 箱の x・z（Fit の逆）
                local[i] = new Vector2((float)(e * Math.Cos(h) - n * Math.Sin(h)) * s, (float)(e * Math.Sin(h) + n * Math.Cos(h)) * s);
            }
            // PLATEAU の建物: 読み込んであるタイルの形の上の面（箱の座標、倍率 1 の高さ）
            var tops = BuildingTops();
            Vector2 Range(float ex)
            {
                float nr = float.MaxValue, fr = float.MinValue;
                void Add(Vector3 pl)
                {
                    if (!SeenThroughScreen(pl)) return;   // 画面の窓から見えない所は数えない
                    var d = DepthFromScreen(pl);
                    nr = Mathf.Min(nr, d); fr = Mathf.Max(fr, d);
                }
                for (var i = 0; i < local.Length; i++) Add(new Vector3(local[i].x, _samples[i].y * s * ex, local[i].y));
                foreach (var t in tops) Add(new Vector3(t.x, t.y * ex, t.z));
                return new Vector2(nr, fr);
            }
            if (_cfg.autoHeight && !fromFit)
            {
                var range = Mathf.Max(_samples.Max(p => p.y) * s, tops.Count > 0 ? tops.Max(t => t.y) : 0);
                var maxRelief = _cfg.popLimit * 3;
                _cfg.exaggeration = Mathf.Max(0.05f, range > maxRelief ? maxRelief / range : 1f);
            }
            // 地面そのものが手前へ出すぎる（手前へ下る山の斜面など）時は、まず地図を奥へ押す（最大 3cm。火口の深さなどを残す）
            _push = 0;
            ApplyAll();
            var near0 = Range(_cfg.exaggeration).x;
            if (near0 < -_cfg.popLimit && near0 < float.MaxValue)
            {
                _push = Mathf.Min(0.03f, -_cfg.popLimit - near0);
                ApplyAll();
            }
            // それでも出すぎるなら、手前が popLimit を越えない所まで高さを縮める
            if (_cfg.autoHeight && Range(_cfg.exaggeration).x < -_cfg.popLimit)
            {
                float lo = 0.05f, hi = _cfg.exaggeration;
                for (var it = 0; it < 20; it++) { var mid = (lo + hi) / 2; if (Range(mid).x < -_cfg.popLimit) hi = mid; else lo = mid; }
                _cfg.exaggeration = lo;
                ApplyAll();
            }
            _depthRange = Range(_cfg.exaggeration);
            if (_depthRange.x == float.MaxValue) _depthRange = new Vector2(float.NaN, float.NaN);
        }

        Vector2 _depthRange = new Vector2(float.NaN, float.NaN);
        float _push;   // 手前へ出すぎる地面を奥へ押した分 [m]（Fit ごとに決め直す。設定には残さない）

        /// <summary>ふつうの見る位置から、画面の窓を通して見える点か（箱の pivot の座標）。</summary>
        bool SeenThroughScreen(Vector3 pivotLocal)
        {
            var p = transform.InverseTransformPoint(_pivot.TransformPoint(pivotLocal));
            var eye = new Vector3(0, 0.45f, -0.55f);
            var n = ScreenInward;
            var dir = p - eye;
            var den = Vector3.Dot(dir, n);
            if (Mathf.Abs(den) < 1e-6f) return false;
            var q = eye + dir * (Vector3.Dot(ScreenCenter - eye, n) / den);
            var up = new Vector3(0, PanelH, PanelD);
            var along = Vector3.Dot(q, up.normalized);
            return Mathf.Abs(q.x) <= PanelW / 2 && along >= 0 && along <= up.magnitude;
        }

        /// <summary>箱（pivot）の点が画面からどれだけ奥か [m]（手前がマイナス）。</summary>
        public float DepthFromScreen(Vector3 pivotLocal)
        {
            var p = transform.InverseTransformPoint(_pivot.TransformPoint(pivotLocal));
            return Vector3.Dot(p - ScreenCenter, ScreenInward);
        }

        void Update()
        {
            // 原点の高さは測れたら一度で合わせる（毎フレーム原点を動かすと、Cesium が読んだタイル全部を置き直して重い）
            if (Math.Abs(_targetH - _originH) > 0.01) { _originH = _targetH; _recenterAt = 0; PlaceGeoreference(); }
            if (_recenterAt >= 0 && Time.unscaledTime >= _recenterAt) { _recenterAt = -1; Recenter(); }
            // 建物が読み終わったら、その高さも入れて奥行きを決め直す（場所ごとに 1 回）
            if (!_settledAfterLoad && !_fitBusy && _samples.Count > 0 && Time.unscaledTime >= _nextLoadCheck)
            {
                _nextLoadCheck = Time.unscaledTime + 1f;
                if (LoadProgress >= 99.5f) { _settledAfterLoad = true; Settle(); }
            }
            PlaceGround();
            UpdateCameras();
            UpdateClip();
            HandleInput();
            if (Time.unscaledTime < _testDragUntil)
            {
                _cfg.heading = (_cfg.heading + 40 * Time.unscaledDeltaTime) % 360;
                Pan(PanelW * 0.3f * Time.unscaledDeltaTime, 0);
                _settleAt = Time.unscaledTime + 0.3f;
            }
            _maxFrame = Mathf.Max(_maxFrame * Mathf.Pow(0.5f, Time.unscaledDeltaTime / 5f), Time.unscaledDeltaTime);
            PumpServer();
            PaceTileLoading();
            UpdateUi();
            if (_dirtySave && Time.unscaledTime >= _saveAt) { _dirtySave = false; _cfg.Save(); }
        }

        bool _frontClipOff;

        /// <summary>
        /// SRD Plugin は目のカメラの近くの面を「本体の前の面（画面の下の辺を通る縦の面）」に斜めに合わせ、それより手前を消す
        /// （SRDManagerBase.IsSpatialClippingActive）。山頂から見下ろすと手前の斜面が画面の下の辺より手前・下へ下がるので、
        /// 画面の下が空になる。これを切り、手前に出すぎる所は ClippedTile の「画面から popLimit」の面で消す。
        /// Plugin の型を参照しないよう、名前で探して書き換える。
        /// </summary>
        void DisableBoxFrontClip()
        {
            if (_frontClipOff) return;
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                var f = mb.GetType().GetField("IsSpatialClippingActive");
                if (f == null || f.FieldType != typeof(bool)) continue;
                f.SetValue(mb, false);
                _frontClipOff = true;
                Debug.Log("[Maps] SRD の本体の前の面で切るのを止めた（" + mb.GetType().Name + "）");
            }
        }

        float _nextCamScan;
        readonly List<Camera> _cams = new List<Camera>();

        /// <summary>
        /// Cesium にタイルを選ばせるカメラ。SRD の目のカメラは投影が斜め（画面の窓に合わせた off-axis）なのに、
        /// Cesium は fieldOfView と aspect の対称な視野で見えないタイルを捨てるので、画面の下の方のタイルが読まれない。
        /// そこで見る人の頭（WatcherCamera）の位置から画面の中心を向き、画面と箱がまるごと入る視野の、描かないカメラを渡す。
        /// SRD が無い時（MapsPreview）は普通のカメラをそのまま使う。
        /// </summary>
        void UpdateCameras()
        {
            if (Time.unscaledTime < _nextCamScan && (_cullCam == null || _watcher != null)) { PlaceCullCamera(); return; }
            _nextCamScan = Time.unscaledTime + 1f;
            DisableBoxFrontClip();
            var all = FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            _watcher = all.FirstOrDefault(c => c.name == "WatcherCamera");
            List<Camera> use;
            if (_watcher != null)
            {
                if (_cullCam == null)
                {
                    var go = new GameObject("CesiumCullCamera");
                    go.transform.SetParent(transform, false);
                    _cullCam = go.AddComponent<Camera>();
                    _cullCam.enabled = false;   // 描かない。位置と視野だけ Cesium に使わせる
                    _cullCam.targetTexture = new RenderTexture(1080, 2160, 0);
                    _cullCam.nearClipPlane = 0.02f;
                    _cullCam.farClipPlane = 5f;
                }
                use = new List<Camera> { _cullCam };
            }
            else use = all.Where(c => c != _cullCam).ToList();
            PlaceCullCamera();
            var changed = use.Count != _camMgr.additionalCameras.Count || use.Any(c => !_camMgr.additionalCameras.Contains(c));
            if (!changed) return;
            _camMgr.additionalCameras.Clear();
            _camMgr.additionalCameras.AddRange(use);
            Debug.Log("[Maps] タイル選びのカメラ: " + string.Join(", ", use.Select(c => c.name)));
        }

        Camera _cullCam, _watcher;

        void PlaceCullCamera()
        {
            if (_cullCam == null || _watcher == null) return;
            var eye = transform.InverseTransformPoint(_watcher.transform.position);
            var t = _cullCam.transform;
            t.localPosition = eye;
            t.LookAt(transform.TransformPoint(ScreenCenter), transform.up);
            // 画面の四隅と箱の手前・奥の端が入る角度（縦・横）を求める
            float maxV = 0, maxH = 0;
            var top = PanelH / Mathf.Cos(PanelTilt * Mathf.Deg2Rad);
            foreach (var u in new[] { -0.01f, top + 0.01f })
            foreach (var x in new[] { -PanelW / 2 - 0.01f, PanelW / 2 + 0.01f })
            {
                var d = t.InverseTransformPoint(transform.TransformPoint(OnScreen(x, u)));
                if (d.z <= 0.01f) continue;
                maxV = Mathf.Max(maxV, Mathf.Abs(d.y / d.z));
                maxH = Mathf.Max(maxH, Mathf.Abs(d.x / d.z));
            }
            if (maxV <= 0) return;
            _cullCam.fieldOfView = 2 * Mathf.Atan(maxV * 1.1f) * Mathf.Rad2Deg;
            _cullCam.aspect = Mathf.Max(0.2f, maxH / maxV);
        }

        static readonly int WorldToBox = Shader.PropertyToID("_SrdMapsWorldToBox");
        static readonly int BoxMinId = Shader.PropertyToID("_SrdMapsBoxMin");
        static readonly int BoxMaxId = Shader.PropertyToID("_SrdMapsBoxMax");
        static readonly int ClipOn = Shader.PropertyToID("_SrdMapsClipOn");
        static readonly int Tint = Shader.PropertyToID("_SrdMapsTint");

        void UpdateClip()
        {
            Shader.SetGlobalMatrix(WorldToBox, _pivot.worldToLocalMatrix);
            Shader.SetGlobalVector(BoxMinId, boxMin);
            Shader.SetGlobalVector(BoxMaxId, boxMax);
            Shader.SetGlobalFloat(ClipOn, _cfg.clip ? 1 : 0);
            var n = transform.TransformDirection(ScreenInward).normalized;
            var c0 = transform.TransformPoint(ScreenCenter);
            Shader.SetGlobalVector("_SrdMapsScreenPlane", new Vector4(n.x, n.y, n.z, -Vector3.Dot(n, c0)));
            Shader.SetGlobalFloat("_SrdMapsScreenLimit", _cfg.popLimit + 0.002f);
            var c = Mathf.Clamp01(_cfg.contrast);
            Shader.SetGlobalVector(Tint, new Vector4(c, c, c, 0.55f * (1 - c)));
        }

        void MarkDirty() { _dirtySave = true; _saveAt = Time.unscaledTime + 2f; }

        public void Say(string msg, float seconds = 5f)
        {
            _message = msg;
            Debug.Log("[Maps] 表示: " + msg);
            _messageUntil = Time.unscaledTime + seconds;
        }

        /// <summary>箱の中の点（pivot の x, z）を地図上で動かす量 [m] に直して、場所をずらす。</summary>
        void Pan(float dx, float dz)
        {
            var h = _cfg.heading * Math.PI / 180;
            var s = Scale;
            var east = (dx * Math.Cos(h) + dz * Math.Sin(h)) / s;
            var north = (-dx * Math.Sin(h) + dz * Math.Cos(h)) / s;
            _cfg.lat += north / 111320;
            _cfg.lon += east / (111320 * Math.Cos(_cfg.lat * Math.PI / 180));
            _place = "";
            ApplyAll();
            MarkDirty();
            _fitAt = Time.unscaledTime + 0.6f;
        }

        float _fitAt = -1;
        float _testDragUntil, _maxFrame;
        float _settleAt = -1;   // 回す・傾けた後、止まってから奥行きを決め直す（測り直さない）

        void LateUpdate()
        {
            if (_fitAt > 0 && Time.unscaledTime >= _fitAt) { _fitAt = -1; Fit(); }
            if (_settleAt > 0 && Time.unscaledTime >= _settleAt) { _settleAt = -1; Settle(); }
        }

        public string StateJson()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return "{" +
                $"\"lat\":{_cfg.lat.ToString("R", inv)},\"lon\":{_cfg.lon.ToString("R", inv)}," +
                $"\"width\":{_cfg.width.ToString("F1", inv)},\"heading\":{_cfg.heading.ToString("F1", inv)}," +
                $"\"tilt\":{_cfg.tilt.ToString("F1", inv)},\"depth\":{_cfg.depth.ToString("F4", inv)}," +
                $"\"exaggeration\":{_cfg.exaggeration.ToString("F3", inv)},\"nearCm\":{(float.IsNaN(_depthRange.x) ? "null" : (_depthRange.x * 100).ToString("F2", inv))},\"farCm\":{(float.IsNaN(_depthRange.y) ? "null" : (_depthRange.y * 100).ToString("F2", inv))},\"groundHeight\":{_targetH.ToString("F1", inv)}," +
                $"\"place\":\"{Esc(_place)}\",\"hasKey\":{(string.IsNullOrEmpty(_cfg.Key) ? "false" : "true")}," +
                $"\"maxFrameMs\":{(_maxFrame * 1000).ToString("F0", inv)},\"source\":\"{(UsePlateau ? "plateau" : "google")}\",\"loadProgress\":{LoadProgress.ToString("F1", inv)}," +
                $"\"error\":\"{Esc(_loadError ?? "")}\",\"message\":\"{Esc(Time.unscaledTime < _messageUntil ? _message : "")}\"" +
                "}";
        }

        static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
    }
}
