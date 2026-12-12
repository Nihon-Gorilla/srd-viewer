using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace SRDViewer.EditorTools
{
    /// <summary>
    /// メニュー「SRDViewer / 常駐アプリをビルド」: 今のシーンを、枠なし・最前面の小さな窓の .exe（Builds/SRDAvatar/SRDAvatar.exe）にする。
    /// 先に「アバターにする」を済ませたシーンを開いておく（DesktopMascot はここで足す）。
    /// </summary>
    public static class MascotBuild
    {
        const string OutDir = "Builds/SRDAvatar";

        [MenuItem("SRDViewer/常駐アプリをビルド")]
        static void Build()
        {
            if (EditorApplication.isPlaying)
            {
                EditorUtility.DisplayDialog("SRDViewer", "再生を止めてから実行してください。", "OK");
                return;
            }
            var volume = Object.FindFirstObjectByType<DisplayVolume>();
            if (volume == null || volume.GetComponent<AvatarController>() == null)
            {
                EditorUtility.DisplayDialog("SRDViewer", "先にビューアのシーンで「SRDViewer > アバターにする」を実行してください。", "OK");
                return;
            }
            if (volume.GetComponent<DesktopMascot>() == null)
            {
                Undo.AddComponent<DesktopMascot>(volume.gameObject);
                EditorSceneManager.MarkSceneDirty(volume.gameObject.scene);
            }
            var scene = volume.gameObject.scene;
            if (scene.isDirty && !EditorSceneManager.SaveScene(scene)) return;
            if (string.IsNullOrEmpty(scene.path))
            {
                EditorUtility.DisplayDialog("SRDViewer", "シーンを保存してから実行してください。", "OK");
                return;
            }

            PlayerSettings.productName = "SRD Avatar";
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.defaultScreenWidth = 300;
            PlayerSettings.defaultScreenHeight = 520;
            PlayerSettings.resizableWindow = true;
            PlayerSettings.runInBackground = true;
            PlayerSettings.visibleInBackground = true;
            PlayerSettings.forceSingleInstance = true;
            PlayerSettings.allowFullscreenSwitch = false;
            PlayerSettings.useFlipModelSwapchain = false;  // Direct3D11 の時に透かせるように（Direct3D12 には効かない）

            IncludeRuntimeShaders();

            var exe = Path.Combine(OutDir, "SRDAvatar.exe");
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { scene.path },
                locationPathName = exe,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None,
            });
            if (report.summary.result == BuildResult.Succeeded)
            {
                var full = Path.GetFullPath(exe);
                Debug.Log($"[SRDViewer] 常駐アプリができました: {full}（{report.summary.totalSize / 1048576} MB、{report.summary.totalTime.TotalSeconds:F0} 秒）");
                EditorUtility.RevealInFinder(full);
            }
            else
            {
                Debug.LogError($"[SRDViewer] ビルドに失敗しました: {report.summary.result}（エラー {report.summary.totalErrors}）");
            }
        }
        /// <summary>
        /// 実行中に読み込むモデル（VRM の MToon、glTF の Unlit など）のシェーダーはシーンから参照されないので、
        /// ビルドに入るよう Graphics Settings の Always Included Shaders に足す（入れないと .exe で VRM が見えない）。
        /// </summary>
        internal static void IncludeRuntimeShaders()
        {
            var wanted = AssetDatabase.FindAssets("t:Shader", new[] { "Packages/com.vrmc.vrm", "Packages/com.vrmc.gltf" })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Select(AssetDatabase.LoadAssetAtPath<Shader>)
                .Where(s => s != null && !s.name.StartsWith("Hidden/") && (s.name.Contains("MToon") || s.name.Contains("UniUnlit")))
                .ToList();
            var gs = AssetDatabase.LoadAssetAtPath<Object>("ProjectSettings/GraphicsSettings.asset");
            if (gs == null || wanted.Count == 0) return;
            var so = new SerializedObject(gs);
            var list = so.FindProperty("m_AlwaysIncludedShaders");
            var have = Enumerable.Range(0, list.arraySize).Select(i => list.GetArrayElementAtIndex(i).objectReferenceValue).ToList();
            var added = 0;
            foreach (var s in wanted)
            {
                if (have.Contains(s)) continue;
                list.InsertArrayElementAtIndex(list.arraySize);
                list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = s;
                added++;
            }
            if (added > 0)
            {
                so.ApplyModifiedProperties();
                AssetDatabase.SaveAssets();
                Debug.Log($"[SRDViewer] 実行中に読むモデルのシェーダー {added} 個をビルドに含めます: {string.Join(", ", wanted.Select(s => s.name))}");
            }
        }
    }
}
