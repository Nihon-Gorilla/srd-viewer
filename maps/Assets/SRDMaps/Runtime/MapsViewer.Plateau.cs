using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CesiumForUnity;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Networking;

namespace SRDMaps
{
    /// <summary>
    /// API キーの要らない地図: PLATEAU（国土交通省の 3D 都市モデル、CC BY 4.0）の建物 ＋ 地理院タイルの空中写真を貼った地面。
    ///   建物: PLATEAU のデータカタログ（api.plateauview.mlit.go.jp/datacatalog）の bldg・3D Tiles（LOD2 テクスチャ付きを優先）。
    ///         場所の市区町村は地理院の逆ジオコーダーで調べ、箱の四隅にかかる市区町村も読む。
    ///   地面: 地理院タイルの標高（dem_png）で起伏のある網を作り、シームレス空中写真を 1 枚の絵につないで貼る。
    ///         標高は海抜なので、地理院のジオイド高を足して楕円体高（PLATEAU・Cesium の高さ）にそろえる。
    ///         （Cesium の楕円体タイル＋ラスターオーバーレイは、縮尺の小さいこの箱では粗い絵しか選ばれないので使わない）
    ///   地名検索: 地理院の住所検索（キー不要）。
    /// 日本の中だけ。帰属表示は画面の下の帯に出す。
    /// </summary>
    public partial class MapsViewer
    {
        public const string PlateauAttribution = "3D都市モデル: Project PLATEAU（国土交通省）CC BY 4.0 · 地面: 地理院タイル（シームレス空中写真）· 標高: 国土地理院";
        const string CatalogUrl = "https://api.plateauview.mlit.go.jp/datacatalog/plateau-datasets";

        bool UsePlateau => _cfg.source == "plateau" || (_cfg.source != "google" && string.IsNullOrEmpty(_cfg.Key));

        GroundPhoto _photo;
        readonly Dictionary<string, Cesium3DTileset> _bldg = new Dictionary<string, Cesium3DTileset>();
        double _geoidN = 36;        // ジオイド高 [m]（楕円体高 = 標高 + これ）
        List<PlateauEntry> _catalog;

        [Serializable] public class PlateauEntry { public string id, city, city_code, ward_code, type_en, url, lod, format; public bool texture; public int year; }
        [Serializable] class PlateauCatalog { public PlateauEntry[] datasets; }

        void CreatePlateau()
        {
            DestroyTiles();
            _photo = new GroundPhoto(this, _exag, tileMaterial);
            Debug.Log("[Maps] PLATEAU ＋ 地理院タイルで表示（API キー不要）");
        }

        void DestroyTiles()
        {
            if (_tiles != null) Destroy(_tiles.gameObject);
            _tiles = null;
            _photo?.Dispose();
            _photo = null;
            foreach (var t in _bldg.Values) if (t != null) Destroy(t.gameObject);
            _bldg.Clear();
        }

        /// <summary>空中写真の地面を今の場所・縮尺・地面の高さに置く（毎フレーム）。</summary>
        void PlaceGround()
        {
            _photo?.Place(_cfg.lat, _cfg.lon, Scale, (_geoidN - _originH) * Scale, BoxRadius);
        }

        float BoxRadius => Mathf.Max(Mathf.Max(-boxMin.x, boxMax.x), Mathf.Max(-boxMin.z, boxMax.z));

        float PlateauProgress()
        {
            var all = _bldg.Values.Where(t => t != null).Select(t => t.ComputeLoadProgress()).ToList();
            if (_photo != null) all.Add(_photo.Progress);
            return all.Count == 0 ? 100f : all.Min();
        }

        // ---- 高さ ----

        /// <summary>PLATEAU の時の高さ: 地面は地理院の標高＋ジオイド高、各点は建物の屋上（無ければ地面）。</summary>
        async Task<(double ground, double[] heights, bool[] ok)> PlateauHeights(double3[] pts)
        {
            // 建物・ジオイド高・標高は同時に取りに行く（順番に待つと、遠くへ移った時に地面の高さが合うまで長く空になる）
            var bldgTask = EnsureBuildings(pts);
            var geoidTask = GeoidHeight(_cfg.lat, _cfg.lon);
            var terrainTask = Dem.Heights(pts, 14);
            var n = await geoidTask;
            if (!double.IsNaN(n)) _geoidN = n;
            PlaceGround();
            var terrain = await terrainTask;
            await bldgTask;
            var heights = terrain.Select(h => h + _geoidN).ToArray();
            var sorted = heights.OrderBy(h => h).ToList();
            var ground = sorted[(int)(sorted.Count * 0.2)];
            var ok = Enumerable.Repeat(true, pts.Length).ToArray();
            // 建物の高さは Cesium の SampleHeightMostDetailed では測らない（測る点の下のいちばん細かいタイルを、
            // テクスチャ付きで何百枚も読んで画面が止まる）。読み込んである建物の形から Settle で取る
            if (MapsBoot.Has("-maps-test-oldsample"))   // 確認用: 前の測り方
                foreach (var t in _bldg.Values.ToList())
                {
                    if (t == null) continue;
                    try
                    {
                        var r = await t.SampleHeightMostDetailed(pts);
                        for (var i = 0; i < pts.Length; i++)
                            if (r.sampleSuccess[i]) heights[i] = Math.Max(heights[i], r.longitudeLatitudeHeightPositions[i].z);
                    }
                    catch { }
                }
            return (ground, heights, ok);
        }

        /// <summary>ジオイド高（地理院のジオイド計算）。楕円体高 = 標高 + ジオイド高。</summary>
        async Task<double> GeoidHeight(double lat, double lon)
        {
            var inv = CultureInfo.InvariantCulture;
            var geoid = await GetText($"https://vldb.gsi.go.jp/sokuchi/surveycalc/geoid/calcgh/cgi/geoidcalc.pl?outputType=json&latitude={lat.ToString("F7", inv)}&longitude={lon.ToString("F7", inv)}");
            var n = JsonNumber(geoid, "geoidHeight");
            if (double.IsNaN(n)) Debug.LogWarning("[Maps] ジオイド高が取れません");
            else Debug.Log($"[Maps] ジオイド高 {n:F2}m");
            return n;
        }

        static double JsonNumber(string json, string key)
        {
            if (json == null) return double.NaN;
            var m = System.Text.RegularExpressions.Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"?(-?[0-9.]+)");
            return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
        }

        // ---- 建物（市区町村ごとの 3D Tiles）----

        async Task EnsureBuildings(double3[] pts)
        {
            if (_catalog == null) _catalog = await LoadCatalog();
            if (_catalog == null || _catalog.Count == 0) return;
            // 中心と箱の四隅の市区町村
            var probe = new List<double3> { new double3(_cfg.lon, _cfg.lat, 0) };
            if (pts.Length > 0)
            {
                probe.Add(pts.OrderBy(p => p.x + p.y).First());
                probe.Add(pts.OrderBy(p => p.x + p.y).Last());
                probe.Add(pts.OrderBy(p => p.x - p.y).First());
                probe.Add(pts.OrderBy(p => p.x - p.y).Last());
            }
            var munis = new List<string>();
            var answers = await Task.WhenAll(probe.Select(p => GetText($"https://mreversegeocoder.gsi.go.jp/reverse-geocoder/LonLatToAddress?lat={p.y.ToString("F7", CultureInfo.InvariantCulture)}&lon={p.x.ToString("F7", CultureInfo.InvariantCulture)}")));
            foreach (var j in answers)
            {
                var m = j == null ? null : System.Text.RegularExpressions.Regex.Match(j, "\"muniCd\"\\s*:\\s*\"(\\d+)\"");
                if (m != null && m.Success) { var c = m.Groups[1].Value.PadLeft(5, '0'); if (!munis.Contains(c)) munis.Add(c); }
            }
            var want = new Dictionary<string, PlateauEntry>();
            foreach (var mu in munis)
            {
                var e = FindBuildings(mu);
                if (e != null) want[e.id] = e;
            }
            foreach (var k in _bldg.Keys.ToList())
                if (!want.ContainsKey(k)) { if (_bldg[k] != null) Destroy(_bldg[k].gameObject); _bldg.Remove(k); }
            foreach (var e in want.Values)
            {
                if (_bldg.ContainsKey(e.id)) continue;
                var g = new GameObject("PLATEAU " + e.id);
                g.transform.SetParent(_geo.transform, false);
                g.SetActive(false);
                var t = g.AddComponent<Cesium3DTileset>();
                t.tilesetSource = CesiumDataSource.FromUrl;
                t.url = e.url;
                t.opaqueMaterial = tileMaterial;
                t.maximumScreenSpaceError = _cfg.sse;
                t.createPhysicsMeshes = false;
                t.maximumSimultaneousTileLoads = TileLoads;
                t.preloadSiblings = PreloadSiblings;
                t.OnTileGameObjectCreated += ShadeUntextured;
                g.SetActive(true);
                _bldg[e.id] = t;
                Debug.Log($"[Maps] PLATEAU 建物: {e.id} {e.city}（{e.year} LOD{e.lod}{(e.texture ? " テクスチャ" : "")}）");
            }
            if (munis.Count > 0 && want.Count == 0) Say("この場所には PLATEAU の建物がありません（空中写真だけ）", 6f);
        }

        static readonly int BaseTex = Shader.PropertyToID("_baseColorTexture");
        static readonly int BaseFactor = Shader.PropertyToID("_baseColorFactor");
        static readonly int ShadeId = Shader.PropertyToID("_Shade");

        /// <summary>写真の貼られていない建物（LOD1 など）は真っ白に見えるので、薄い灰色にして面の向きで陰を付ける。</summary>
        static void ShadeUntextured(GameObject go)
        {
            foreach (var r in go.GetComponentsInChildren<MeshRenderer>(true))
            foreach (var m in r.sharedMaterials)
            {
                if (m == null || m.GetTexture(BaseTex) != null) continue;
                var c = m.GetColor(BaseFactor);
                if (c.r > 0.9f && c.g > 0.9f && c.b > 0.9f) m.SetColor(BaseFactor, new Color(0.86f, 0.84f, 0.80f, 1));
                m.SetFloat(ShadeId, 1);
            }
        }

        PlateauEntry FindBuildings(string muni)
        {
            IEnumerable<PlateauEntry> c = _catalog.Where(e => e.city_code == muni || e.ward_code == muni);
            if (!c.Any() && muni.Length == 5) c = _catalog.Where(e => e.city_code == muni.Substring(0, 3) + "00");   // 政令市の区 → 市
            // LOD2 テクスチャ付き > LOD2 > LOD1、新しい年
            return c.OrderByDescending(e => (e.lod == "2" ? 2 : e.lod == "1" ? 1 : 0) * 2 + (e.texture ? 1 : 0)).ThenByDescending(e => e.year).FirstOrDefault();
        }

        /// <summary>PLATEAU のカタログ（建物の 3D Tiles だけ）。ドキュメント\SRDViewer\plateau_bldg.json に 30 日置いておく。</summary>
        async Task<List<PlateauEntry>> LoadCatalog()
        {
            var path = Path.Combine(MapsConfig.Dir, "plateau_bldg.json");
            try
            {
                if (File.Exists(path) && (DateTime.Now - File.GetLastWriteTime(path)).TotalDays < 30)
                {
                    var cached = JsonUtility.FromJson<PlateauCatalog>(File.ReadAllText(path));
                    if (cached?.datasets != null && cached.datasets.Length > 0) return cached.datasets.ToList();
                }
            }
            catch { }
            Say("PLATEAU のカタログを読んでいます…", 10f);
            var text = await GetText(CatalogUrl, 60);
            if (text == null) { Say("PLATEAU のカタログを読めません"); return null; }
            var all = JsonUtility.FromJson<PlateauCatalog>(text);
            var bldg = all.datasets.Where(e => e.type_en == "bldg" && e.format == "3D Tiles").ToArray();
            try
            {
                Directory.CreateDirectory(MapsConfig.Dir);
                File.WriteAllText(path, JsonUtility.ToJson(new PlateauCatalog { datasets = bldg }));
            }
            catch { }
            Debug.Log($"[Maps] PLATEAU カタログ: 建物 {bldg.Length} 件");
            return bldg.ToList();
        }

        internal static Task<string> GetText(string url, int timeout = 10, string userAgent = null)
        {
            var tcs = new TaskCompletionSource<string>();
            var req = UnityWebRequest.Get(url);
            req.timeout = timeout;
            if (userAgent != null) req.SetRequestHeader("User-Agent", userAgent);
            req.SendWebRequest().completed += _ =>
            {
                tcs.TrySetResult(req.result == UnityWebRequest.Result.Success ? req.downloadHandler.text : null);
                if (req.result != UnityWebRequest.Result.Success) Debug.LogWarning($"[Maps] 取得失敗 {req.error}: {url}");
                req.Dispose();
            };
            return tcs.Task;
        }

        // ---- 地名検索（キー不要）: OpenStreetMap の Nominatim、無ければ地理院の住所検索 ----

        [Serializable] class OsmPlace { public string lat, lon, display_name; public string[] boundingbox; }
        [Serializable] class OsmList { public OsmPlace[] items; }
        [Serializable] class GsiGeometry { public double[] coordinates; }
        [Serializable] class GsiProps { public string title; }
        [Serializable] class GsiFeature { public GsiGeometry geometry; public GsiProps properties; }
        [Serializable] class GsiList { public GsiFeature[] items; }

        async void FreeSearch(string name, double? width, double? heading)
        {
            Say($"「{name}」を探しています…", 10f);
            var inv = CultureInfo.InvariantCulture;
            // Nominatim: 1 秒に 1 回まで・名前の分かる User-Agent が決まり（人が打った時だけ呼ぶ）
            var j = await GetText("https://nominatim.openstreetmap.org/search?format=jsonv2&limit=1&countrycodes=jp&accept-language=ja&q=" + Uri.EscapeDataString(name), 10, "SRDMaps/0.1 (desktop 3D map viewer)");
            OsmPlace o = null;
            try { o = JsonUtility.FromJson<OsmList>("{\"items\":" + j + "}")?.items?.FirstOrDefault(); } catch { }
            if (o != null && double.TryParse(o.lat, NumberStyles.Float, inv, out var la) && double.TryParse(o.lon, NumberStyles.Float, inv, out var lo))
            {
                var w = width ?? 400.0;
                if (!width.HasValue && o.boundingbox != null && o.boundingbox.Length == 4
                    && double.TryParse(o.boundingbox[0], NumberStyles.Float, inv, out var s0) && double.TryParse(o.boundingbox[1], NumberStyles.Float, inv, out var n0))
                    w = Math.Max(300, Math.Min(20000, (n0 - s0) * 111320 * 2.5));
                Debug.Log($"[Maps] OpenStreetMap の検索: {name} → {o.display_name}");
                GoTo(new MapsTarget { lat = la, lon = lo, label = name, widthMeters = w, heading = heading }, name);
                Say($"→ {name}（検索: OpenStreetMap）", 6f);
                return;
            }
            // 住所なら地理院の住所検索（名前がいちばん合うもの）
            j = await GetText("https://msearch.gsi.go.jp/address-search/AddressSearch?q=" + Uri.EscapeDataString(name));
            GsiList r = null;
            try { r = JsonUtility.FromJson<GsiList>("{\"items\":" + j + "}"); } catch { }
            var f = r?.items?.Where(x => x.geometry?.coordinates != null && x.geometry.coordinates.Length >= 2)
                .OrderByDescending(x => x.properties?.title == name ? 2 : (x.properties?.title ?? "").Contains(name) ? 1 : 0).FirstOrDefault();
            if (f == null) { Say($"「{name}」は見つかりません"); return; }
            Debug.Log($"[Maps] 地理院の住所検索: {name} → {f.properties?.title}");
            GoTo(new MapsTarget { lon = f.geometry.coordinates[0], lat = f.geometry.coordinates[1], label = name, widthMeters = width ?? 400, heading = heading }, name);
        }
    }

    /// <summary>地理院タイルの標高（dem_png、海抜 m）。読んだタイルは覚えておく。</summary>
    static class Dem
    {
        const string Url = "https://cyberjapandata.gsi.go.jp/xyz/dem_png/{0}/{1}/{2}.png";
        static readonly Dictionary<long, Task<float[]>> Cache = new Dictionary<long, Task<float[]>>();

        public static Task<float[]> Tile(int z, int x, int y)
        {
            var key = ((long)z << 48) | ((long)x << 24) | (uint)y;
            if (Cache.TryGetValue(key, out var t)) return t;
            if (Cache.Count > 400) Cache.Clear();
            t = Load(z, x, y);
            Cache[key] = t;
            return t;
        }

        static Task<float[]> Load(int z, int x, int y)
        {
            var tcs = new TaskCompletionSource<float[]>();
            var req = UnityEngine.Networking.UnityWebRequestTexture.GetTexture(string.Format(Url, z, x, y), false);
            req.timeout = 15;
            req.SendWebRequest().completed += _ =>
            {
                float[] h = null;
                try
                {
                    if (req.result == UnityEngine.Networking.UnityWebRequest.Result.Success)
                    {
                        var tex = UnityEngine.Networking.DownloadHandlerTexture.GetContent(req);
                        var px = tex.GetPixels32();
                        h = new float[256 * 256];
                        // Unity の画素は下の行から。h は上の行から並べる
                        for (var row = 0; row < 256; row++)
                        for (var col = 0; col < 256; col++)
                        {
                            var c = px[(255 - row) * 256 + col];
                            var v = (c.r << 16) | (c.g << 8) | c.b;
                            h[row * 256 + col] = v == (1 << 23) ? float.NaN : (v < (1 << 23) ? v : v - (1 << 24)) * 0.01f;
                        }
                        UnityEngine.Object.Destroy(tex);
                    }
                }
                catch (Exception e) { Debug.LogWarning("[Maps] 標高タイル: " + e.Message); }
                finally { req.Dispose(); tcs.TrySetResult(h); }   // 海などで無いタイルは null（0 m とする）
            };
            return tcs.Task;
        }

        public static double PixelX(double lon, int z) => (lon + 180) / 360 * (1 << z) * 256;
        public static double PixelY(double lat, int z) { var r = lat * Math.PI / 180; return (1 - Math.Log(Math.Tan(r) + 1 / Math.Cos(r)) / Math.PI) / 2 * (1 << z) * 256; }

        /// <summary>読み込み済みのタイルから標高を補間して取る（無ければ 0）。</summary>
        public static double At(Dictionary<long, float[]> tiles, int z, double px, double py)
        {
            px -= 0.5; py -= 0.5;
            int x0 = (int)Math.Floor(px), y0 = (int)Math.Floor(py);
            double fx = px - x0, fy = py - y0;
            double Get(int x, int y)
            {
                var tx = x >> 8; var ty = y >> 8;
                if (!tiles.TryGetValue(((long)tx << 24) | (uint)ty, out var h) || h == null) return 0;
                var v = h[(y & 255) * 256 + (x & 255)];
                return float.IsNaN(v) ? 0 : v;
            }
            return (Get(x0, y0) * (1 - fx) + Get(x0 + 1, y0) * fx) * (1 - fy) + (Get(x0, y0 + 1) * (1 - fx) + Get(x0 + 1, y0 + 1) * fx) * fy;
        }

        /// <summary>範囲（画素）にかかるタイルを全部読む。キーは (tx << 24) | ty。</summary>
        public static async Task<Dictionary<long, float[]>> Area(int z, double pxMin, double pyMin, double pxMax, double pyMax)
        {
            var d = new Dictionary<long, float[]>();
            var jobs = new List<(long, Task<float[]>)>();
            for (var ty = (int)Math.Floor(pyMin / 256) ; ty <= (int)Math.Floor(pyMax / 256); ty++)
            for (var tx = (int)Math.Floor(pxMin / 256); tx <= (int)Math.Floor(pxMax / 256); tx++)
                jobs.Add((((long)tx << 24) | (uint)ty, Tile(z, tx, ty)));
            foreach (var (k, t) in jobs) d[k] = await t;
            return d;
        }

        /// <summary>点（経度, 緯度）の標高。</summary>
        public static async Task<double[]> Heights(double3[] pts, int z)
        {
            if (pts.Length == 0) return new double[0];
            var xs = pts.Select(p => PixelX(p.x, z)).ToArray();
            var ys = pts.Select(p => PixelY(p.y, z)).ToArray();
            var tiles = await Area(z, xs.Min() - 1, ys.Min() - 1, xs.Max() + 1, ys.Max() + 1);
            return pts.Select((p, i) => At(tiles, z, xs[i], ys[i])).ToArray();
        }
    }

    /// <summary>
    /// 起伏のある地面: 地理院の標高で網を作り、シームレス空中写真をつないだ 1 枚の絵を貼る。
    /// 「その場所を中心に箱がすっぽり入る広さ」で作り、場所が 1/4 以上ずれるか縮尺が変わったら、動きが止まってから作り直す。
    /// 網は東を x、北を z、海抜を y [m] で作り、置く時に縮尺とジオイド高・原点の高さで合わせる。
    /// </summary>
    class GroundPhoto : IDisposable
    {
        const string Url = "https://cyberjapandata.gsi.go.jp/xyz/seamlessphoto/{0}/{1}/{2}.jpg";
        const int Target = 2048;     // 絵の 1 辺のおよその画素
        const int Grid = 150;        // 網の 1 辺の点の数
        readonly GameObject _go;
        readonly Material _mat;
        readonly Mesh _mesh;
        Texture2D _tex;
        double _lat, _lon, _sizeM;    // 今の地面の中心と 1 辺 [m]
        bool _has;
        int _serial, _pending, _total;
        float _changedAt;
        double _wantLat, _wantLon, _wantSize;

        public GroundPhoto(MapsViewer owner, Transform parent, Material baseMat)
        {
            _go = new GameObject("Ground (GSI dem + seamlessphoto)");
            _go.transform.SetParent(parent, false);
            _mesh = new Mesh { indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            _go.AddComponent<MeshFilter>().sharedMesh = _mesh;
            var mr = _go.AddComponent<MeshRenderer>();
            _mat = new Material(baseMat);
            _mat.SetTexture("_baseColorTexture", Texture2D.grayTexture);
            mr.sharedMaterial = _mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _go.SetActive(false);
        }

        public float Progress => _total == 0 ? 100f : 100f * (_total - _pending) / _total;

        public void Place(double lat, double lon, double scale, double y, float boxRadius)
        {
            var want = 2.4 * boxRadius / scale;   // 回しても箱の角まで届く広さ [m]
            var moved = !_has || Math.Abs(lat - _lat) * 111320 > _sizeM / 4 || Math.Abs(lon - _lon) * 111320 * Math.Cos(lat * Math.PI / 180) > _sizeM / 4
                        || want > _sizeM / 1.1 || want < _sizeM / 3;
            if (moved)
            {
                if (Math.Abs(lat - _wantLat) + Math.Abs(lon - _wantLon) > 1e-9 || Math.Abs(want - _wantSize) > 1e-6) _changedAt = Time.unscaledTime;
                _wantLat = lat; _wantLon = lon; _wantSize = want;
                if (Time.unscaledTime - _changedAt > 0.4f && _pending == 0) Build(lat, lon, want * 1.25);
            }
            if (!_has) return;
            var east = (_lon - lon) * 111320 * Math.Cos(lat * Math.PI / 180);
            var north = (_lat - lat) * 111320;
            _go.transform.localPosition = new Vector3((float)(east * scale), (float)y, (float)(north * scale));
            _go.transform.localScale = Vector3.one * (float)scale;
        }

        async void Build(double lat, double lon, double sizeM)
        {
            var serial = ++_serial;
            var coslat = Math.Cos(lat * Math.PI / 180);
            // 写真: 1 画素 ≈ sizeM / Target m になるズーム
            var z = (int)Math.Floor(Math.Log(156543.034 * coslat * Target / sizeM, 2));
            z = Math.Max(2, Math.Min(18, z));
            var mpp = 156543.034 * coslat / (1 << z);
            var half = sizeM / 2 / mpp;
            double cx = Dem.PixelX(lon, z), cy = Dem.PixelY(lat, z);
            int x0 = (int)Math.Floor((cx - half) / 256), x1 = (int)Math.Floor((cx + half) / 256);
            int y0 = (int)Math.Floor((cy - half) / 256), y1 = (int)Math.Floor((cy + half) / 256);
            var w = (x1 - x0 + 1) * 256; var h = (y1 - y0 + 1) * 256;
            var tex = new Texture2D(w, h, TextureFormat.RGB24, true) { wrapMode = TextureWrapMode.Clamp, anisoLevel = 4 };
            var fill = new Color32[w * h];
            for (var i = 0; i < fill.Length; i++) fill[i] = new Color32(170, 178, 170, 255);
            tex.SetPixels32(fill);
            _total = (x1 - x0 + 1) * (y1 - y0 + 1) + 1; _pending = _total;
            var jobs = new List<Task>();
            for (var ty = y0; ty <= y1; ty++)
            for (var tx = x0; tx <= x1; tx++)
                jobs.Add(LoadTile(z, tx, ty, tex, (tx - x0) * 256, h - (ty - y0 + 1) * 256));
            // 標高: 網の 1 目より細かいズーム（14 まで）
            var zd = Math.Max(2, Math.Min(14, (int)Math.Floor(Math.Log(156543.034 * coslat * Grid / sizeM, 2)) + 1));
            var dHalf = sizeM / 2 / (156543.034 * coslat / (1 << zd));
            double dcx = Dem.PixelX(lon, zd), dcy = Dem.PixelY(lat, zd);
            var demTask = Dem.Area(zd, dcx - dHalf - 2, dcy - dHalf - 2, dcx + dHalf + 2, dcy + dHalf + 2);
            await Task.WhenAll(jobs);
            var dem = await demTask;
            _pending = 0;
            if (serial != _serial || _go == null) { UnityEngine.Object.Destroy(tex); return; }
            tex.Apply(true, true);

            // 網: 東 x・北 z [m]、y = 海抜 [m]。uv は写真の絵の中の位置
            var n = Grid;
            var verts = new Vector3[n * n];
            var uvs = new Vector2[n * n];
            var mPerDeg = 111320.0;
            for (var j = 0; j < n; j++)
            for (var i = 0; i < n; i++)
            {
                var ex = (i / (double)(n - 1) - 0.5) * sizeM;
                var nz = (j / (double)(n - 1) - 0.5) * sizeM;
                var la = lat + nz / mPerDeg;
                var lo = lon + ex / (mPerDeg * coslat);
                var hh = Dem.At(dem, zd, Dem.PixelX(lo, zd), Dem.PixelY(la, zd));
                verts[j * n + i] = new Vector3((float)ex, (float)hh, (float)nz);
                uvs[j * n + i] = new Vector2((float)((Dem.PixelX(lo, z) - x0 * 256) / w), (float)(1 - (Dem.PixelY(la, z) - y0 * 256) / h));
            }
            var tris = new int[(n - 1) * (n - 1) * 6];
            var k = 0;
            for (var j = 0; j < n - 1; j++)
            for (var i = 0; i < n - 1; i++)
            {
                var a = j * n + i;
                tris[k++] = a; tris[k++] = a + n; tris[k++] = a + 1;
                tris[k++] = a + 1; tris[k++] = a + n; tris[k++] = a + n + 1;
            }
            _mesh.Clear();
            _mesh.vertices = verts;
            _mesh.uv = uvs;
            _mesh.triangles = tris;
            _mesh.RecalculateBounds();
            _mat.SetTexture("_baseColorTexture", tex);
            _mat.SetVector("_baseColorTexture_ST", new Vector4(1, 1, 0, 0));
            _mat.SetVector("_baseColorTextureRotation", new Vector4(0, 1, 0, 0));
            _mat.SetFloat("_baseColorTextureCoordinateIndex", 0);
            if (_tex != null) UnityEngine.Object.Destroy(_tex);
            _tex = tex;
            _lat = lat; _lon = lon; _sizeM = sizeM; _has = true;
            _go.SetActive(true);
            Debug.Log($"[Maps] 地面: 写真 z{z} {x1 - x0 + 1}x{y1 - y0 + 1} 枚・標高 z{zd} {dem.Count} 枚, 1 辺 {sizeM:F0}m, 海抜 {verts.Min(v => v.y):F0}〜{verts.Max(v => v.y):F0}m");
        }

        Task LoadTile(int z, int x, int y, Texture2D dst, int px, int py)
        {
            var tcs = new TaskCompletionSource<bool>();
            var req = UnityEngine.Networking.UnityWebRequestTexture.GetTexture(string.Format(Url, z, x, y), false);
            req.timeout = 15;
            req.SendWebRequest().completed += _ =>
            {
                try
                {
                    if (req.result == UnityEngine.Networking.UnityWebRequest.Result.Success)
                    {
                        var t = UnityEngine.Networking.DownloadHandlerTexture.GetContent(req);
                        if (t != null && t.width == 256 && t.height == 256 && dst != null)
                            dst.SetPixels32(px, py, 256, 256, t.GetPixels32());
                        UnityEngine.Object.Destroy(t);
                    }
                }
                catch (Exception e) { Debug.LogWarning("[Maps] 空中写真: " + e.Message); }
                finally { req.Dispose(); _pending = Math.Max(1, _pending - 1); tcs.TrySetResult(true); }
            };
            return tcs.Task;
        }

        public void Dispose()
        {
            _serial++;
            if (_go != null) UnityEngine.Object.Destroy(_go);
            if (_mat != null) UnityEngine.Object.Destroy(_mat);
            if (_tex != null) UnityEngine.Object.Destroy(_tex);
            if (_mesh != null) UnityEngine.Object.Destroy(_mesh);
        }
    }
}
