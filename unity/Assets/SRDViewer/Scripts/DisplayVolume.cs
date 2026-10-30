using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// モデルを収める箱。大きさはメートル単位で、空間再現ディスプレイの見える範囲に合わせる
    /// （SRDisplayManager の下に置くと実寸で表示される）。Scene ビューに枠を描く。
    /// </summary>
    public class DisplayVolume : MonoBehaviour
    {
        [Tooltip("箱の大きさ [m]。ELF-MN1 の値は実機・SDK が来たら合わせる（仮に 6 型縦置きの画面の幅・高さ）")]
        public Vector3 size = new Vector3(0.075f, 0.15f, 0.075f);
        [Tooltip("箱に対してどこまで使うか（1 = ぴったり）")]
        [Range(0.3f, 1f)] public float margin = 0.9f;
        [Tooltip("モデルの底を箱の底に揃える（ジオラマ向け）。外すと中心を揃える")]
        public bool sitOnFloor = true;
        [Tooltip("SRD の Prefab の下に無いとき（Plugin が無い間の確認）、再生時に Main Camera を箱の正面へ寄せる")]
        public bool previewCamera = true;
        [Tooltip("見下ろす角度 [度]")]
        public float previewPitch = 20f;

        void Start()
        {
            if (previewCamera && !UnderSrdManager()) PlacePreviewCamera();
        }

        bool UnderSrdManager()
        {
            for (var t = transform.parent; t != null; t = t.parent)
                if (t.name.Contains("SRDisplayManager")) return true;
            return false;
        }

        /// <summary>
        /// Main Camera を箱（数 cm〜十数 cm）がちょうど画面に入る距離に置く。
        /// 既定の near clip（0.3 m）だと箱が切れるので縮める。
        /// </summary>
        public void PlacePreviewCamera()
        {
            var cam = Camera.main != null ? Camera.main : FindFirstObjectByType<Camera>();
            if (cam == null) return;
            var scale = transform.lossyScale.x;
            var halfHeight = size.y * scale / 2;
            var distance = halfHeight / Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) * 1.3f + size.z * scale / 2;
            var center = transform.position;
            cam.transform.position = center + Quaternion.Euler(previewPitch, 0f, 0f) * Vector3.back * distance;
            cam.transform.LookAt(center);
            cam.nearClipPlane = 0.01f;
            cam.farClipPlane = 10f;
        }

        /// <summary>
        /// target（ModelRoot の子）を箱に収まるように一様に拡大縮小し、位置を合わせる。
        /// ModelRoot はこの箱の子で、位置は原点にある前提（回転・拡大は測る間だけ外す）。
        /// </summary>
        public void Fit(Transform target)
        {
            var root = target.parent;
            var rot = root.localRotation;
            var scl = root.localScale;
            root.localRotation = Quaternion.identity;
            root.localScale = Vector3.one;
            target.localPosition = Vector3.zero;
            target.localRotation = Quaternion.identity;
            target.localScale = Vector3.one;

            var renderers = target.GetComponentsInChildren<Renderer>();
            if (renderers.Length > 0)
            {
                var b = renderers[0].bounds;
                foreach (var r in renderers) b.Encapsulate(r.bounds);

                // 箱の座標（ローカル）で測る
                var vs = transform.lossyScale.x;
                var bSize = b.size / vs;
                var bCenter = transform.InverseTransformPoint(b.center);
                var s = margin / Mathf.Max(bSize.x / size.x, bSize.y / size.y, bSize.z / size.z, 1e-6f);

                var anchor = sitOnFloor ? bCenter - new Vector3(0, bSize.y / 2, 0) : bCenter;
                var goal = sitOnFloor ? new Vector3(0, -size.y / 2, 0) : Vector3.zero;
                target.localScale = Vector3.one * s;
                target.localPosition = goal - anchor * s;
            }

            root.localRotation = rot;
            root.localScale = scl;
        }

        void OnDrawGizmos()
        {
            Gizmos.color = new Color(0.3f, 0.8f, 1f, 0.8f);
            Gizmos.matrix = transform.localToWorldMatrix;
            Gizmos.DrawWireCube(Vector3.zero, size);
        }
    }
}
