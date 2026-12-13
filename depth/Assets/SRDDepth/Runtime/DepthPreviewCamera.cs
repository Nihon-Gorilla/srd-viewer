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
