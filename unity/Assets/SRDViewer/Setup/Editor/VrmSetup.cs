using System;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace SRDViewer.Setup
{
    /// <summary>
    /// メニュー「SRDViewer / VRM を使えるようにする」:
    /// 1. UniVRM（vrm-c、MIT）の com.vrmc.gltf と com.vrmc.vrm（VRM 1.0、0.x も読める）を git の URL で入れる
    /// 2. コンパイルの後にもう一度実行すると、シーンの DisplayVolume に VrmModels を足す
    /// その後は StreamingAssets/Models に .vrm を置くと、N / P の一覧に並び、アバターの状態に合わせて骨・表情で動く。
    /// </summary>
    static class VrmSetup
    {
        const string Version = "v0.131.4";
        static readonly string[] Urls =
        {
            $"https://github.com/vrm-c/UniVRM.git?path=/Packages/UniGLTF#{Version}",
            $"https://github.com/vrm-c/UniVRM.git?path=/Packages/VRM10#{Version}",
        };
        const string ComponentType = "SRDViewer.VrmModels, SRDViewer.Vrm";

        [MenuItem("SRDViewer/VRM を使えるようにする")]
        static void Run()
        {
            if (EditorApplication.isPlaying)
            {
                EditorUtility.DisplayDialog("SRDViewer", "再生を止めてから実行してください。", "OK");
                return;
            }
            if (UnityEditor.PackageManager.PackageInfo.FindForPackageName("com.vrmc.vrm") == null)
            {
                Debug.Log($"[SRDViewer] UniVRM {Version} を入れます。コンパイルが終わったら、このメニューをもう一度実行してください");
                Client.AddAndRemove(Urls, null);
                return;
            }
            var type = Type.GetType(ComponentType);
            if (type == null)
            {
                Debug.LogWarning("[SRDViewer] VrmModels が見つかりません。コンパイルが終わってからもう一度実行してください");
                return;
            }
            var volume = GameObject.Find("DisplayVolume");
            if (volume == null)
            {
                EditorUtility.DisplayDialog("SRDViewer", "DisplayVolume がありません。ビューアのシーンを開いてから実行してください。", "OK");
                return;
            }
            if (volume.GetComponent(type) == null)
            {
                Undo.AddComponent(volume, type);
                EditorSceneManager.MarkSceneDirty(volume.scene);
            }
            Debug.Log("[SRDViewer] VRM を使えるようにしました。シーンを保存し、Assets/StreamingAssets/Models に .vrm を置いて再生してください");
        }
    }
}
