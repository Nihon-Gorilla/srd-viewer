using System.Collections;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace SRDMaps
{
    /// <summary>MapsPreview のカメラ。見る人の目の位置から画面の中心を見る。-maps-shot で撮る。</summary>
    public class MapsPreviewCamera : MonoBehaviour
    {
        public MapsViewer viewer;
        [Tooltip("見る人の目（SRD の座標、m）。ELF-MN1 の既定の見る位置に近いところ")]
        public Vector3 eye = new Vector3(0, 0.30f, -0.28f);
        public float eyeOffsetX;   // 左右の目の確認用（-0.032 / +0.032）

        Camera _cam;

        void Start()
        {
            _cam = GetComponent<Camera>();
            var x = MapsBoot.Arg("-maps-eye");
            if (x != null && float.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var ex)) eyeOffsetX = ex;
            var hd = MapsBoot.Arg("-maps-head");   // 目の位置 "x,y,z"（SRD の座標、m）。実機の SrdTuner の "head at dump" と合わせる時に
            if (hd != null)
            {
                var v = hd.Split(',');
                if (v.Length == 3) eye = new Vector3(float.Parse(v[0], CultureInfo.InvariantCulture), float.Parse(v[1], CultureInfo.InvariantCulture), float.Parse(v[2], CultureInfo.InvariantCulture));
            }
            Place();
            var shot = MapsBoot.Arg("-maps-shot");
            if (shot != null) StartCoroutine(Shot(shot));
        }

        void Place()
        {
            transform.localPosition = eye + new Vector3(eyeOffsetX, 0, 0);
            transform.LookAt(transform.parent.TransformPoint(MapsViewer.ScreenCenter));
            // 画面の長さ（13.6cm）が縦に入る視野
            var d = Vector3.Distance(transform.localPosition, MapsViewer.ScreenCenter);
            _cam.fieldOfView = 2 * Mathf.Atan(0.075f / d) * Mathf.Rad2Deg;
            _cam.nearClipPlane = 0.02f;
            _cam.farClipPlane = 5f;
        }

        IEnumerator Shot(string path)
        {
            // 読み込みが落ち着くまで待つ（最長 90 秒）
            var t0 = Time.realtimeSinceStartup;
            yield return new WaitForSecondsRealtime(4f);
            var stable = 0;
            while (Time.realtimeSinceStartup - t0 < 90f)
            {
                var p = viewer != null ? viewer.LoadProgress : 100f;
                stable = p >= 99.9f ? stable + 1 : 0;
                if (stable >= 6) break;
                yield return new WaitForSecondsRealtime(0.5f);
            }
            yield return new WaitForSecondsRealtime(1f);
            yield return new WaitForEndOfFrame();
            var w = 1080; var h = 2160;
            var rt = new RenderTexture(w, h, 24);
            var prev = _cam.targetTexture;
            var aspect = _cam.aspect;
            _cam.targetTexture = rt;
            _cam.aspect = (float)w / h;
            _cam.Render();
            RenderTexture.active = rt;
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply();
            RenderTexture.active = null;
            _cam.targetTexture = prev;
            _cam.aspect = aspect;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            File.WriteAllBytes(path, tex.EncodeToPNG());
            Debug.Log($"[Maps] 撮影: {path}（読み込み {viewer?.LoadProgress:F0}%、{Time.realtimeSinceStartup - t0:F1} 秒）");
            if (MapsBoot.Has("-maps-quit")) Application.Quit();
        }
    }
}
