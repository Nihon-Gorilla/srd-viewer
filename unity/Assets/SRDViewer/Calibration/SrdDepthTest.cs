using System.Collections.Generic;
using UnityEngine;

namespace SRDViewer.Calibration
{
    /// <summary>
    /// 起動引数 -srd-test で出す検証用の場面。サンプルの中身を隠し、黒背景に次を置く（位置は実寸、メートル）。
    ///  ・奥行きの印: 画面の面から手前・奥へ決まった距離だけ離した、色違いの細い縦棒（DepthsCm の順に左から）
    ///  ・グレーの段階: 画面の面の上に 16 段（合成と画面出力の色の変換を調べる）
    /// 書き出した左右の目の画像で、各棒の左右のずれが理論値 e*d/(D+d) と合うかを確かめる。
    /// 実機では、どの距離の棒から二重に見えるかを読めば、見え方を数字で比べられる。
    /// </summary>
    public static class SrdDepthTest
    {
        /// <summary>画面の面からの距離（cm、+ が奥、- が手前）</summary>
        public static readonly float[] DepthsCm = { -3f, -2f, -1f, 0f, 1f, 2f, 3f, 5f };
        public static readonly Color[] Colors =
        {
            new Color(1, 0, 0), new Color(1, 0.5f, 0), new Color(1, 1, 0), new Color(1, 1, 1),
            new Color(0, 1, 0), new Color(0, 1, 1), new Color(0, 0.3f, 1), new Color(1, 0, 1),
        };

        static Material _mat;

        static Material Mat(Color c)
        {
            if (_mat == null) _mat = new Material(Shader.Find("Hidden/Internal-Colored"));
            var m = new Material(_mat);
            m.SetColor("_Color", c);
            m.SetInt("_ZWrite", 1);
            m.SetInt("_Cull", 0);
            return m;
        }

        /// <param name="presence">SRD Manager の Presence（ローカル座標がランタイムの座標＝メートル）</param>
        /// <param name="bb">BodyBounds の四隅（ランタイム座標）: leftBottom, rightBottom, leftUp</param>
        public static void Build(Transform presence, Vector3 leftBottom, Vector3 rightBottom, Vector3 leftUp)
        {
            // サンプルの中身を隠す（SRD Manager の下以外のレンダラー）
            foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
                if (!r.transform.IsChildOf(presence.root)) r.enabled = false;
            foreach (var l in Object.FindObjectsByType<Light>(FindObjectsSortMode.None)) l.enabled = false;
            // -srd-bright: Animates の窓枠に合わせ、明るい背景（0.75）に暗い棒（元の色の 0.3 倍）
            var bright = System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-srd-bright") >= 0;
            foreach (var c in Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                c.clearFlags = CameraClearFlags.SolidColor;
                c.backgroundColor = bright ? new Color(0.75f, 0.75f, 0.75f) : Color.black;
            }

            // -srd-wmap: 左目は真っ白・右目は真っ黒にして、合成画像そのものを「左目の重み」の地図にする
            if (System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-srd-wmap") >= 0)
            {
                foreach (var c in Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    var n = c.name.ToLowerInvariant();
                    if (n.Contains("left")) { c.backgroundColor = Color.white; c.cullingMask = 0; }
                    else if (n.Contains("right")) { c.backgroundColor = Color.black; c.cullingMask = 0; }
                }
                Debug.Log("[SrdDepthTest] wmap mode: left=white right=black");
                return;
            }

            var root = new GameObject("SrdDepthTest").transform;
            root.SetParent(presence, false);

            var right = (rightBottom - leftBottom);
            var up = (leftUp - leftBottom);
            var width = right.magnitude;
            var height = up.magnitude;
            right /= width; up /= height;
            var towardViewer = Vector3.Cross(up, right).normalized; // 左手系: up × right は手前（-z 寄り）
            if (towardViewer.z > 0) towardViewer = -towardViewer;

            var log = new System.Text.StringBuilder("[SrdDepthTest] built. panel w=" + width.ToString("F4") + " h=" + height.ToString("F4") +
                                                    " right=" + right.ToString("F4") + " up=" + up.ToString("F4") + " toward=" + towardViewer.ToString("F4") + "\n");
            // 奥行きの棒: 太さ 3mm、高さ 3cm、画面の中ほどに横に並べる
            for (int i = 0; i < DepthsCm.Length; i++)
            {
                var u = (i + 0.5f) / DepthsCm.Length;
                var onPanel = leftBottom + right * (width * u) + up * (height * 0.55f);
                var pos = onPanel - towardViewer * (DepthsCm[i] / 100f);
                var bar = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Object.Destroy(bar.GetComponent<Collider>());
                bar.name = $"bar_{DepthsCm[i]:+0;-0;0}cm";
                bar.transform.SetParent(root, false);
                bar.transform.localPosition = pos;
                bar.transform.localRotation = Quaternion.LookRotation(-towardViewer, up);
                bar.transform.localScale = new Vector3(0.003f, 0.03f, 0.001f);
                bar.GetComponent<Renderer>().sharedMaterial = Mat(bright ? new Color(Colors[i].r * 0.3f, Colors[i].g * 0.3f, Colors[i].b * 0.3f, 1f) : Colors[i]);
                log.Append($"  {bar.name} color={Colors[i]} pos={pos:F4}\n");
            }
            // グレー 16 段: 画面の面の上、下の方に横帯で
            for (int k = 0; k < 16; k++)
            {
                var g = k / 15f;
                var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
                Object.Destroy(q.GetComponent<Collider>());
                q.name = $"gray_{k}";
                q.transform.SetParent(root, false);
                q.transform.localPosition = leftBottom + right * (width * (k + 0.5f) / 16f) + up * (height * 0.15f) - towardViewer * 0.0005f;
                q.transform.localRotation = Quaternion.LookRotation(-towardViewer, up);
                q.transform.localScale = new Vector3(width / 16f, height * 0.1f, 1);
                q.GetComponent<Renderer>().sharedMaterial = Mat(new Color(g, g, g));
            }
            Debug.Log(log.ToString());
        }
    }
}
