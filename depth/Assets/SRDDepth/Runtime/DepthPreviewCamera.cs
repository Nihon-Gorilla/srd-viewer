using System.Collections;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace SRDDepth
{
    /// <summary>DepthPreview のカメラ。見る人の目の位置から画面の中心を見る。-depth-shot で撮る。</summary>
    public class DepthPreviewCamera : MonoBehaviour
    {
        public Vector3 eye = new Vector3(0, 0.30f, -0.28f);
        public float eyeOffsetX;
        Camera _cam;

        void Start()
        {
            _cam = GetComponent<Camera>();
            var x = DepthBoot.Arg("-depth-eye");
            if (x != null && float.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var ex)) eyeOffsetX = ex;
            transform.localPosition = eye + new Vector3(eyeOffsetX, 0, 0);
            transform.LookAt(transform.parent.TransformPoint(DepthSurface.ScreenCenter));
            var d = Vector3.Distance(transform.localPosition, DepthSurface.ScreenCenter);
            _cam.fieldOfView = 2 * Mathf.Atan(0.075f / d) * Mathf.Rad2Deg;
            _cam.nearClipPlane = 0.02f;
            _cam.farClipPlane = 5f;
            var shot = DepthBoot.Arg("-depth-shot");
            if (shot != null) StartCoroutine(Shot(shot));
            var rec = DepthBoot.Arg("-depth-rec");
            if (rec != null) StartCoroutine(Record(rec));
        }

        static float ArgF(string name, float def) =>
            float.TryParse(DepthBoot.Arg(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;

        /// <summary>
        /// 広報用の動画を撮る: -depth-rec &lt;mp4&gt; [-depth-rec-sec 20] [-depth-rec-swing 0.13] [-depth-rec-period 8]
        /// 目を左右にゆっくり振りながら（斜めから見た立体感が伝わるように）、1080×1920・30fps で ffmpeg に流す。
        /// </summary>
        IEnumerator Record(string path)
        {
            var t0 = Time.realtimeSinceStartup;
            var surf = FindAnyObjectByType<DepthSurface>();
            while (surf != null && surf.Frames < 3 && Time.realtimeSinceStartup - t0 < 30f) yield return null;
            float sec = ArgF("-depth-rec-sec", 20), swing = ArgF("-depth-rec-swing", 0.13f), period = ArgF("-depth-rec-period", 8);
            const int w = 1080, h = 1920, fps = 30;
            Application.targetFrameRate = fps;
            QualitySettings.vSyncCount = 0;
            var rt = new RenderTexture(w, h, 24) { antiAliasing = 4 };
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            var psi = new System.Diagnostics.ProcessStartInfo("ffmpeg",
                $"-y -loglevel error -f rawvideo -pix_fmt rgb24 -s {w}x{h} -r {fps} -i - -vf vflip -c:v libx264 -preset medium -crf 18 -pix_fmt yuv420p -movflags +faststart \"{Path.GetFullPath(path)}\"")
            { UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true };
            var ff = System.Diagnostics.Process.Start(psi);
            var o = ff.StandardInput.BaseStream;
            var basePos = eye;
            var start = Time.realtimeSinceStartup;
            int n = 0, total = Mathf.RoundToInt(sec * fps);
            while (n < total)
            {
                // 実時間に合わせる（動画は実時間で流れているので、遅れたらコマを重ねて追いつく）
                var t = Time.realtimeSinceStartup - start;
                var a = Mathf.Sin(2 * Mathf.PI * t / period);
                transform.localPosition = basePos + new Vector3(swing * a, 0.02f * Mathf.Sin(4 * Mathf.PI * t / period), 0);
                transform.LookAt(transform.parent.TransformPoint(DepthSurface.ScreenCenter));
                _cam.targetTexture = rt; _cam.aspect = (float)w / h;
                _cam.Render();
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                RenderTexture.active = null;
                _cam.targetTexture = null;
                var bytes = tex.GetRawTextureData();
                int due = Mathf.Min(total, Mathf.FloorToInt(t * fps) + 1);
                do { o.Write(bytes, 0, bytes.Length); n++; } while (n < due);
                yield return null;
            }
            o.Close();
            ff.WaitForExit(60000);
            Debug.Log($"[Depth] 録画: {path}（{n} コマ、実時間 {Time.realtimeSinceStartup - start:F1} 秒）");
            if (DepthBoot.Has("-depth-quit")) Application.Quit();
        }

        IEnumerator Shot(string path)
        {
            // 最初の 1 枚が届いてから（最長 30 秒）
            var t0 = Time.realtimeSinceStartup;
            var surf = FindAnyObjectByType<DepthSurface>();
            while (surf != null && surf.Frames < 3 && Time.realtimeSinceStartup - t0 < 30f) yield return null;
            yield return new WaitForSecondsRealtime(0.5f);
            yield return new WaitForEndOfFrame();
            const int w = 1080, h = 2160;
            var rt = new RenderTexture(w, h, 24);
            var prev = _cam.targetTexture; var aspect = _cam.aspect;
            _cam.targetTexture = rt; _cam.aspect = (float)w / h;
            _cam.Render();
            RenderTexture.active = rt;
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply();
            RenderTexture.active = null;
            _cam.targetTexture = prev; _cam.aspect = aspect;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            File.WriteAllBytes(path, tex.EncodeToPNG());
            Debug.Log($"[Depth] 撮影: {path}");
            if (DepthBoot.Has("-depth-quit")) Application.Quit();
        }
    }
}
