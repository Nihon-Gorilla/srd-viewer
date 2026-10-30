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

            Undo.RegisterCreatedObjectUndo(volumeGo, "Create SRD Viewer");
            Selection.activeGameObject = volumeGo;
            Debug.Log(srd != null
                ? $"[SRDViewer] {srd.name} の下に置きました。DisplayVolume の位置・大きさを見える範囲に合わせてください"
                : "[SRDViewer] SRD の Prefab が無いので単独で置き、再生時に Main Camera を箱の正面へ寄せます。Plugin を入れたら SRDisplayManager の下へ移してください");
        }
    }
}
