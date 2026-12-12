using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// リコの後ろの背景。画面（25° 奥へ倒れた面）のすぐ奥に、画面と平行な壁を置き、足元の床（y=0）をそこまで伸ばす。
    /// SRD は画面の面から離れた物ほど、また明暗差が大きいほど二重に見える（12/12 の検証: 黒地で ±2cm、明地で -3cm あたりから）。
    /// そこで壁は画面から depth（既定 1cm）だけ奥に置き、模様は明暗差を contrast（既定 0.12）に抑え、柔らかい形だけで描く。
    ///   kind 0 単色（カメラの背景色だけ）
    ///   kind 1 部屋（淡い壁紙と板張りの床）
    ///   kind 2 ぼけた光（暗めのグラデーションに、ぼかした丸い光）
    /// 値は RikoStage のキーで変え、RikoStage が Apply を呼ぶ。
    /// </summary>
    public class RikoBackdrop : MonoBehaviour
    {
        [Tooltip("URP/Unlit のマテリアル（RikoSceneBuild が作って入れる。シェーダーをビルドに含めるため）")]
        public Material baseMaterial;
        [Tooltip("URP/Lit のマテリアル（小物用。RikoSceneBuild が作って入れる）")]
        public Material litMaterial;

        // 窓（壁の上の座標、m。x は左右、y は床からの高さ）。リコの頭の左うしろに見える位置
        public static float WinX0 = -0.031f, WinX1 = 0.005f, WinY0 = 0.068f, WinY1 = 0.116f;
        // 窓から差す光の向き（右下手前へ）。床に落ちる光の形はこれで決まる
        // 窓から差す光の進む向き（右下、少し手前）。床に落ちる光の形も、リコと小物の影も、これ 1 つで決まる。
        // 画面の下辺（z=0）より手前の床は見えないので、影が手前へ逃げないよう横向きに近くしている
        public static readonly Vector3 SunDir = new Vector3(0.5f, -1.2f, -0.25f);

        const float Wide = 0.16f, WallH = 0.2f, ZFront = -0.03f;
        Transform _outside, _frame, _props;
        Material _outMat;
        Texture2D _outTex;
        Mesh _wallMesh;
        bool _sunLogged;
        float _feetZ = 0.017f;
        bool _window = true, _propsOn = true, _paintedWindow;

        public const int Kinds = 3;
        public static readonly string[] Names = { "単色", "部屋", "ぼけた光" };

        const float PanelH = 0.1233f, PanelD = 0.0575f, PanelW = 0.068f;
        Transform _wall, _floor;
        Material _wallMat, _floorMat;
        Texture2D _wallTex, _floorTex;
        int _kind = -1;
        float _floorDepth = 0.08f;
        float _light = -1, _contrast = -1, _paintedDepth = -1;

        void Build()
        {
            if (_wall != null) return;
            var shader = baseMaterial != null ? baseMaterial.shader : Shader.Find("Universal Render Pipeline/Unlit");
            _wall = Quad("BackdropWall", out _wallMat, shader);
            _floor = Quad("BackdropFloor", out _floorMat, shader, true);
            _outside = Quad("BackdropOutside", out _outMat, shader);
            _wallMesh = new Mesh { name = "WallWithWindow" };
            _wall.GetComponent<MeshFilter>().sharedMesh = _wallMesh;
            BuildFrame();
            BuildProps();
        }

        // 壁: 窓の所を抜いた 4 枚（左・右・下・上）を 1 つのメッシュに。UV は壁全体のテクスチャの位置
        void BuildWallMesh(bool window)
        {
            var verts = new System.Collections.Generic.List<Vector3>();
            var uvs = new System.Collections.Generic.List<Vector2>();
            var tris = new System.Collections.Generic.List<int>();
            void Rect(float x0, float y0, float x1, float y1)
            {
                if (x1 <= x0 || y1 <= y0) return;
                int b = verts.Count;
                foreach (var (x, y) in new[] { (x0, y0), (x1, y0), (x1, y1), (x0, y1) })
                {
                    verts.Add(new Vector3(x, y, 0));
                    uvs.Add(new Vector2((x + Wide / 2) / Wide, y / WallH));
                }
                // 見る人（-Z）から表が見える向き
                tris.AddRange(new[] { b, b + 2, b + 1, b, b + 3, b + 2 });
            }
            float L = -Wide / 2, R = Wide / 2;
            if (!window) Rect(L, 0, R, WallH);
            else
            {
                Rect(L, 0, WinX0, WallH);
                Rect(WinX1, 0, R, WallH);
                Rect(WinX0, 0, WinX1, WinY0);
                Rect(WinX0, WinY1, WinX1, WallH);
            }
            _wallMesh.Clear();
            _wallMesh.SetVertices(verts);
            _wallMesh.SetUVs(0, uvs);
            _wallMesh.SetTriangles(tris, 0);
            _wallMesh.RecalculateNormals();
            _wallMesh.RecalculateBounds();
        }

        Material Lit(Color c)
        {
            var m = litMaterial != null ? new Material(litMaterial) : new Material(Shader.Find("Universal Render Pipeline/Lit"));
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
            m.color = c;
            if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.2f);
            return m;
        }

        Transform Prim(PrimitiveType t, Transform parent, Vector3 pos, Vector3 scale, Material m, float rotY = 0)
        {
            var go = GameObject.CreatePrimitive(t);
            Destroy(go.GetComponent<Collider>());
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            go.transform.localScale = scale;
            go.transform.localRotation = Quaternion.Euler(0, rotY, 0);
            go.GetComponent<MeshRenderer>().sharedMaterial = m;
            return go.transform;
        }

        // 窓枠: 濃い木の色の細い角材。壁の面から少し手前に出す（窓台は手前に張り出す）
        void BuildFrame()
        {
            _frame = new GameObject("WindowFrame").transform;
            _frame.SetParent(transform, false);
            var wood = Lit(new Color(0.32f, 0.22f, 0.15f));
            const float t = 0.0022f, d = 0.004f;
            float cx = (WinX0 + WinX1) / 2, cy = (WinY0 + WinY1) / 2, w = WinX1 - WinX0, h = WinY1 - WinY0;
            Prim(PrimitiveType.Cube, _frame, new Vector3(cx, WinY1 + t / 2, -d / 2), new Vector3(w + 2 * t, t, d), wood);
            Prim(PrimitiveType.Cube, _frame, new Vector3(cx, WinY0 - t / 2, -0.004f), new Vector3(w + 4 * t, t, 0.008f), wood); // 窓台
            Prim(PrimitiveType.Cube, _frame, new Vector3(WinX0 - t / 2, cy, -d / 2), new Vector3(t, h, d), wood);
            Prim(PrimitiveType.Cube, _frame, new Vector3(WinX1 + t / 2, cy, -d / 2), new Vector3(t, h, d), wood);
            Prim(PrimitiveType.Cube, _frame, new Vector3(cx, cy, -0.001f), new Vector3(t * 0.6f, h, 0.0015f), wood);  // 縦の桟
            Prim(PrimitiveType.Cube, _frame, new Vector3(cx, cy, -0.001f), new Vector3(w, t * 0.6f, 0.0015f), wood);  // 横の桟
        }

        // 小物: キャラの後ろ（右奥）に鉢植え、前（左手前）に本。前の物は低く、画面の下辺の近く（＝画面の面の近く）に置いて飛び出しを抑える
        void BuildProps()
        {
            _props = new GameObject("Props").transform;
            _props.SetParent(transform, false);
            var pot = Lit(new Color(0.72f, 0.4f, 0.26f));
            var leaf = Lit(new Color(0.3f, 0.55f, 0.28f));
            var leaf2 = Lit(new Color(0.22f, 0.45f, 0.24f));
            var plant = new GameObject("Plant").transform;
            plant.SetParent(_props, false);
            plant.localPosition = new Vector3(0.025f, 0, 0.034f);
            plant.localScale = Vector3.one * 0.8f;
            Prim(PrimitiveType.Cylinder, plant, new Vector3(0, 0.006f, 0), new Vector3(0.012f, 0.006f, 0.012f), pot);
            Prim(PrimitiveType.Sphere, plant, new Vector3(0, 0.018f, 0), Vector3.one * 0.016f, leaf);
            Prim(PrimitiveType.Sphere, plant, new Vector3(-0.004f, 0.024f, -0.002f), Vector3.one * 0.012f, leaf2);
            Prim(PrimitiveType.Sphere, plant, new Vector3(0.004f, 0.023f, 0.003f), Vector3.one * 0.011f, leaf);
            var books = new GameObject("Books").transform;
            books.SetParent(_props, false);
            books.localPosition = new Vector3(-0.02f, 0, 0.011f);
            Prim(PrimitiveType.Cube, books, new Vector3(0, 0.002f, 0), new Vector3(0.016f, 0.004f, 0.011f), Lit(new Color(0.6f, 0.2f, 0.18f)), 8);
            Prim(PrimitiveType.Cube, books, new Vector3(0.001f, 0.006f, 0), new Vector3(0.014f, 0.0035f, 0.010f), Lit(new Color(0.2f, 0.28f, 0.5f)), -10);
            Prim(PrimitiveType.Cube, books, new Vector3(0, 0.0095f, 0), new Vector3(0.012f, 0.003f, 0.009f), Lit(new Color(0.85f, 0.8f, 0.65f)), 4);
        }

        Transform Quad(string name, out Material mat, Shader shader, bool receiveShadow = false)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = name;
            Destroy(go.GetComponent<Collider>());
            go.transform.SetParent(transform, false);
            // 床と壁は影を受けるよう Lit（リコ・小物の影が落ちる）。外の風景は Unlit
            mat = receiveShadow && litMaterial != null ? new Material(litMaterial)
                : baseMaterial != null ? new Material(baseMaterial) : new Material(shader);
            if (receiveShadow && mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0f);
            if (receiveShadow && mat.HasProperty("_SpecularHighlights")) mat.SetFloat("_SpecularHighlights", 0f);
            go.GetComponent<MeshRenderer>().sharedMaterial = mat;
            go.GetComponent<MeshRenderer>().shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            return go.transform;
        }

        /// <param name="depth">壁を画面の面からどれだけ奥に置くか（m、画面に垂直に測る）</param>
        public void Apply(int kind, float light, float depth, float contrast, bool window = true, bool props = true, float feetZ = 0.017f)
        {
            var feetMoved = !Mathf.Approximately(feetZ, _feetZ);
            _feetZ = feetZ;
            Build();
            var on = kind != 0;
            _wall.gameObject.SetActive(on);
            _floor.gameObject.SetActive(on);
            var win = on && kind == 1 && window;
            _outside.gameObject.SetActive(win);
            _frame.gameObject.SetActive(win);
            _props.gameObject.SetActive(props);
            var repaint = props != _propsOn;
            _propsOn = props;
            if (win != _window || _wallMesh.vertexCount == 0) { _window = win; BuildWallMesh(win); }
            SetupSun(on);
            if (!on) { _kind = kind; return; }

            // 部屋: 足元の床（y=0）を奥へ伸ばし、奥に垂直な壁を立てる。床の板の継ぎ目が奥へ向かって集まり、消失点のある遠近になる。
            // depth は壁の位置（画面の下辺から奥へ、m）。画面は 25° 倒れているので、壁の下の角ほど画面から遠く（視差が大きく）、
            // 上へ行くほど画面に近づく（高さ 0.1233 で画面の奥行きは 0.0575）。
            const float wide = Wide, zFront = ZFront;
            _wall.localRotation = Quaternion.identity;
            _wall.localPosition = new Vector3(0, 0, depth); // メッシュは壁の座標（下端 y=0）で作ってある
            _wall.localScale = Vector3.one;
            _frame.localPosition = new Vector3(0, 0, depth);
            // 外の風景: 窓の 1.2cm 奥の絵（静止画）。遠くの山は絵の中の遠近と霞で奥行きを出し、実際の奥行きは浅くして二重を抑える
            _outside.localRotation = Quaternion.identity;
            _outside.localPosition = new Vector3((WinX0 + WinX1) / 2, (WinY0 + WinY1) / 2 + 0.01f, depth + 0.012f);
            _outside.localScale = new Vector3(0.09f, 0.09f, 1);
            _floor.localRotation = Quaternion.Euler(90, 0, 0); // 上を向く。テクスチャの縦が奥行き（+z）
            _floor.localPosition = new Vector3(0, -0.0005f, (depth + zFront) / 2);
            _floor.localScale = new Vector3(wide, depth - zFront, 1);
            _floorDepth = depth - zFront;

            if (kind != _kind || !Mathf.Approximately(light, _light) || !Mathf.Approximately(contrast, _contrast) || !Mathf.Approximately(_floorDepth, _paintedDepth) || win != _paintedWindow || repaint || feetMoved)
            {
                _kind = kind; _light = light; _contrast = contrast; _paintedDepth = _floorDepth; _paintedWindow = win;
                Paint(kind, light, contrast);
            }
        }

        void Paint(int kind, float light, float contrast)
        {
            const int W = 128, H = 256, FW = 256;
            if (_wallTex == null)
            {
                _wallTex = new Texture2D(W, H, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
                _floorTex = new Texture2D(FW, FW, TextureFormat.RGBA32, true) { anisoLevel = 8, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
            }
            var wall = new Color[W * H];
            var floor = new Color[FW * FW];
            var rnd = new System.Random(12);
            if (kind == 1)
            {
                // 部屋: 暖かい色の壁紙（ごく淡い縦縞と上へ明るくなるグラデーション）、壁の下に幅木、床は板張り
                var wallC = new Color(0.95f, 0.88f, 0.78f) * light;
                var woodC = new Color(0.78f, 0.6f, 0.42f) * light * 0.9f;
                for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    var t = (float)y / H;
                    var stripe = Mathf.Sin(x / (float)W * Mathf.PI * 2 * 7) * 0.5f;
                    var c = wallC * (1 + contrast * (0.6f * stripe + (t - 0.5f) * 0.8f));
                    if (y < H * 0.035f) c = wallC * (1 - contrast * 1.5f); // 幅木（壁の下の板）
                    if (_window) c += LightBand(x / (float)W * Wide - Wide / 2, (float)y / H * WallH, true) * light;
                    c.a = 1; wall[y * W + x] = c;
                }
                for (int y = 0; y < FW; y++)
                for (int x = 0; x < FW; x++)
                {
                    // 板は奥へ向かって長く（継ぎ目が消失点へ集まる線）、板の端の継ぎ目を 3cm ごとに互い違いに
                    const int planks = 10;
                    var u = x / (float)FW * planks;
                    var plank = Mathf.Floor(u);
                    var zm = y / (float)FW * _floorDepth;             // 床の手前の端からの奥行き（m）
                    var endSeam = Mathf.Repeat(zm + (plank % 2) * 0.015f, 0.03f) < 0.0008f;
                    var seam = (u - plank) < 0.06f || endSeam ? -1.2f : 0f;
                    var grain = Mathf.Sin(zm * 900f + plank * 2.1f) * 0.15f + ((int)plank % 3 - 1) * 0.25f;
                    var c = woodC * (1 + contrast * (grain + seam));
                    if (_window) c += LightBand(x / (float)FW * Wide - Wide / 2, ZFront + zm, false) * light;
                    c *= 1 - 0.35f * FeetShadow(x / (float)FW * Wide - Wide / 2, ZFront + zm);
                    if (_propsOn) c *= 1 - 0.25f * ContactShadow(x / (float)FW * Wide - Wide / 2, ZFront + zm); // 接地の薄い影（向きのある影はライトで出る）
                    c.a = 1; floor[y * FW + x] = c;
                }
            }
            else
            {
                // ぼけた光: 下ほど暗い青紫のグラデーションに、ぼかした丸い光を散らす（輪郭が無いので二重が目立たない）
                var top = new Color(0.55f, 0.5f, 0.75f) * light;
                var bottomC = new Color(0.28f, 0.25f, 0.42f) * light;
                for (int y = 0; y < H; y++)
                {
                    var t = (float)y / H;
                    var c = Color.Lerp(bottomC, top, t);
                    for (int x = 0; x < W; x++) { var cc = c; cc.a = 1; wall[y * W + x] = cc; }
                }
                for (int i = 0; i < 14; i++)
                {
                    float cx = (float)rnd.NextDouble() * W, cy = H * (0.25f + 0.75f * (float)rnd.NextDouble());
                    float r = 8 + 14 * (float)rnd.NextDouble();
                    var tint = Color.HSVToRGB((float)(0.08 + 0.2 * rnd.NextDouble()), 0.35f, 1f);
                    for (int y = Mathf.Max(0, (int)(cy - r)); y < Mathf.Min(H, (int)(cy + r)); y++)
                    for (int x = Mathf.Max(0, (int)(cx - r)); x < Mathf.Min(W, (int)(cx + r)); x++)
                    {
                        var d = Mathf.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) / r;
                        var a = Mathf.Clamp01(1 - d); a *= a * contrast * 4f;
                        wall[y * W + x] += tint * light * a;
                    }
                }
                for (int i = 0; i < floor.Length; i++) { var c = bottomC * 0.9f; c.a = 1; floor[i] = c; }
            }
            _wallTex.SetPixels(wall); _wallTex.Apply(true);
            _floorTex.SetPixels(floor); _floorTex.Apply(true);
            if (_window) PaintOutside();
            SetTex(_wallMat, _wallTex);
            SetTex(_floorMat, _floorTex);
        }

        // 小物の足元の柔らかい影（床は光を受けないマテリアルなので、絵として描く）
        float ContactShadow(float x, float z)
        {
            float Blob(float cx, float cz, float rx, float rz)
            {
                var d = ((x - cx) * (x - cx)) / (rx * rx) + ((z - cz) * (z - cz)) / (rz * rz);
                return Mathf.Clamp01(1.2f - d);
            }
            return Mathf.Max(Blob(0.025f, 0.034f, 0.0075f, 0.0075f), Blob(-0.02f, 0.011f, 0.011f, 0.008f));
        }

        // リコの足元の接地の影（足が床に着いて見えるように）
        float FeetShadow(float x, float z)
        {
            var d = (x * x) / (0.016f * 0.016f) + ((z - _feetZ) * (z - _feetZ)) / (0.008f * 0.008f);
            return Mathf.Clamp01(1.1f - d);
        }

        // 窓から差す光（絵として描く）。床の明るい形は、窓を SunDir の向きに床へ写したもの（桟の影ごと）。
        // それと同じ向きで、窓の下から壁を伝って床へ降り、床の光につながる薄い光の筋も描く（窓→壁→床がひと続きに見える）
        Color LightBand(float x, float yOrZ, bool onWall)
        {
            var wallZ = _floorDepth + ZFront;
            float qx, qy; // 光の来た方へたどって、窓の面（壁）に当たる点
            if (onWall) { qx = x; qy = yOrZ; if (qy > WinY0) return Color.clear; }
            else
            {
                var s = (yOrZ - wallZ) / SunDir.z;   // 床の点から光の来た方へ戻って壁に当たるまで
                if (s < 0) return Color.clear;
                qx = x - SunDir.x * s;
                qy = -SunDir.y * s;
            }
            const float soft = 0.0025f;
            float In(float v, float a, float b) => Mathf.Clamp01((v - a) / soft) * Mathf.Clamp01((b - v) / soft);
            float cx = (WinX0 + WinX1) / 2, cy = (WinY0 + WinY1) / 2;
            if (qy >= WinY0)
            {
                // 窓そのものを通った光: 明るく、縦横の桟の影を抜く
                var m = In(qx, WinX0, WinX1) * In(qy, WinY0, WinY1);
                m *= Mathf.Clamp01(Mathf.Abs(qx - cx) / 0.0012f) * Mathf.Clamp01(Mathf.Abs(qy - cy) / 0.0012f);
                return new Color(1f, 0.82f, 0.55f) * (0.7f * m);
            }
            // 窓の下の光の筋: 窓の下端から下へ行くほど、光の向きのとおり右へずれる。下ほど薄く
            var drop = WinY0 - qy;
            var sx = qx - SunDir.x / -SunDir.y * drop;
            var mm = In(sx, WinX0, WinX1) * Mathf.Lerp(0.22f, 0.12f, Mathf.Clamp01(drop / WinY0));
            return new Color(1f, 0.85f, 0.6f) * mm;
        }

        // 影: シーンの Directional Light を光の帯と同じ向きにし、影を出す。部屋が 10cm ほどなので、影の届く距離を縮めて細かくする
        void SetupSun(bool on)
        {
            var sun = System.Array.Find(FindObjectsByType<Light>(FindObjectsSortMode.None), l => l.type == LightType.Directional);
            if (sun == null) { sun = new GameObject("Sun").AddComponent<Light>(); sun.type = LightType.Directional; }
            sun.transform.rotation = transform.rotation * Quaternion.LookRotation(SunDir.normalized, Vector3.up);
            sun.shadows = on ? LightShadows.Soft : LightShadows.None;
            sun.shadowStrength = 0.85f;
            sun.shadowBias = 0.02f; sun.shadowNormalBias = 0.2f;
            sun.intensity = 0.9f;
            sun.color = new Color(1f, 0.93f, 0.82f);
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.5f, 0.5f, 0.55f);
            DynamicGI.UpdateEnvironment();
            var rp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            var prop = rp != null ? rp.GetType().GetProperty("shadowDistance") : null;
            if (prop != null && prop.CanWrite) prop.SetValue(rp, 0.5f);
            if (!_sunLogged) { _sunLogged = true; Debug.Log($"[RikoBackdrop] 影 {sun.name} 向き {SunDir} 影の距離 {(prop != null ? prop.GetValue(rp) : "?")}"); }
        }

        // 窓の外の風景（静止画）: 上が青い空、太陽のにじみ、霞んだ遠い山・近い山、手前の木々
        void PaintOutside()
        {
            const int N = 512;
            if (_outTex == null) _outTex = new Texture2D(N, N, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
            var px = new Color[N * N];
            var rnd = new System.Random(3);
            float Hill(float u, float baseH, float amp, float f, float ph) =>
                baseH + amp * (0.6f * Mathf.Sin(u * f + ph) + 0.3f * Mathf.Sin(u * f * 2.3f + ph * 1.7f) + 0.1f * Mathf.Sin(u * f * 5.1f));
            for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                float u = x / (float)N, v = y / (float)N;
                var sky = Color.Lerp(new Color(0.95f, 0.9f, 0.82f), new Color(0.45f, 0.65f, 0.92f), Mathf.Pow(v, 0.8f));
                var sun = Mathf.Exp(-((u - 0.7f) * (u - 0.7f) + (v - 0.62f) * (v - 0.62f)) / 0.006f);
                var c = sky + new Color(1f, 0.85f, 0.6f) * sun * 0.6f;
                if (v < Hill(u, 0.42f, 0.06f, 7f, 0.3f)) c = Color.Lerp(new Color(0.6f, 0.68f, 0.8f), c, 0.35f);   // 遠い山（霞む）
                if (v < Hill(u, 0.32f, 0.07f, 11f, 1.9f)) c = Color.Lerp(new Color(0.42f, 0.55f, 0.5f), c, 0.2f);  // 近い山
                if (v < Hill(u, 0.2f, 0.05f, 31f, 0.7f)) c = new Color(0.22f, 0.36f, 0.22f);                         // 手前の木々
                c.a = 1; px[y * N + x] = c;
            }
            _outTex.SetPixels(px); _outTex.Apply(true);
            SetTex(_outMat, _outTex);
        }

        static void SetTex(Material m, Texture t)
        {
            m.mainTexture = t;
            if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", t);
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", Color.white);
        }

        /// <summary>壁の色の平均（カメラの背景色を壁に近づけ、壁の外が見えても目立たないようにする）。</summary>
        public Color EdgeColor(int kind, float light) =>
            kind == 1 ? new Color(0.95f, 0.88f, 0.78f) * light * 0.9f : new Color(0.28f, 0.25f, 0.42f) * light;
    }
}
