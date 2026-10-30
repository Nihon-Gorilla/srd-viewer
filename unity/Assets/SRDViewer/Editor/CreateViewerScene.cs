using UnityEditor;
using UnityEngine;

namespace SRDViewer.EditorTools
{
    /// <summary>
    /// メニュー「SRDViewer / ビューアをシーンに置く」: DisplayVolume ＞ ModelRoot と各スクリプトを置いてつなぐ。
    /// SRD の Prefab（PortraitSRDisplayManager）がシーンにあれば、その下に入れる。
    /// </summary>
    public static class CreateViewerScene
    {
        [MenuItem("SRDViewer/ビューアをシーンに置く")]
        static void Create()
        {
            var volumeGo = new GameObject("DisplayVolume");
            var volume = volumeGo.AddComponent<DisplayVolume>();

            var srd = GameObject.Find("PortraitSRDisplayManager") ?? GameObject.Find("SRDisplayManager");
            if (srd != null) volumeGo.transform.SetParent(srd.transform, false);

            var root = new GameObject("ModelRoot");
            root.transform.SetParent(volumeGo.transform, false);
            root.AddComponent<TurntableController>();

            var library = volumeGo.AddComponent<ModelLibrary>();
            library.modelRoot = root.transform;
            library.volume = volume;
            volumeGo.AddComponent<ViewerHud>().library = library;

            if (srd == null) PlacePreviewCamera(volume);

            Undo.RegisterCreatedObjectUndo(volumeGo, "Create SRD Viewer");
            Selection.activeGameObject = volumeGo;
            Debug.Log(srd != null
                ? $"[SRDViewer] {srd.name} の下に置きました。DisplayVolume の位置・大きさを見える範囲に合わせてください"
                : "[SRDViewer] SRD の Prefab が無いので単独で置き、Main Camera を箱の正面に寄せました。Plugin を入れたら SRDisplayManager の下へ移してください");
        }

        /// <summary>
        /// Plugin が無い間の確認用: Main Camera を箱（数 cm〜十数 cm）がちょうど画面に入る距離に置く。
        /// 既定の near clip（0.3 m）だと箱が切れるので縮める。
        /// </summary>
        static void PlacePreviewCamera(DisplayVolume volume)
        {
            var cam = Camera.main;
            if (cam == null) return;
            Undo.RecordObject(cam.transform, "Place Preview Camera");
            Undo.RecordObject(cam, "Place Preview Camera");

            var halfHeight = volume.size.y / 2;
            var distance = halfHeight / Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) * 1.3f + volume.size.z / 2;
            var center = volume.transform.position;
            // 卓上のディスプレイを少し上から見下ろす向き
            var dir = Quaternion.Euler(20f, 0f, 0f) * Vector3.back;
            cam.transform.position = center + dir * distance;
            cam.transform.LookAt(center);
            cam.nearClipPlane = 0.01f;
            cam.farClipPlane = 10f;
        }
    }
}
