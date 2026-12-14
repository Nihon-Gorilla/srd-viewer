using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace SRDDepth.EditorTools
{
    /// <summary>
    /// SRDDepth.exe のシーンを組んで書き出す:
    ///   Unity.exe -batchmode -projectPath depth -executeMethod SRDDepth.EditorTools.DepthSceneBuild.Build [-depth-out &lt;exe&gt;]
    /// </summary>
    public static class DepthSceneBuild
    {
        const string Dir = "Assets/SRDDepth";
        const string Output = "Builds/SRDDepth/SRDDepth.exe";
        const string PrefabPath = "Assets/SRDisplayUnityPlugin/Runtime/Prefabs/PortraitSRDisplayManager.prefab";
        static readonly Color Bg = new Color(0.22f, 0.22f, 0.23f);

        static string Arg(string name)
        {
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }

        [MenuItem("SRD Depth/Build")]
        public static void Build()
        {
            var code = 1;
            try { code = Run(); }
            catch (Exception e) { Debug.LogException(e); }
            if (Application.isBatchMode) EditorApplication.Exit(code);
        }

        static int Run()
        {
            Directory.CreateDirectory(Dir + "/Materials");
            Directory.CreateDirectory("Assets/Scenes");
            var sh = Shader.Find("SRDDepth/DepthSurface");
            if (sh == null) { Debug.LogError("[Depth] SRDDepth/DepthSurface が無い"); return 2; }
            var matPath = Dir + "/Materials/DepthSurface.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (mat == null) { mat = new Material(sh); AssetDatabase.CreateAsset(mat, matPath); }
            var uiPath = Dir + "/Materials/DepthUI.mat";
            var uiMat = AssetDatabase.LoadAssetAtPath<Material>(uiPath);
            if (uiMat == null) { uiMat = new Material(Shader.Find("SRDDepth/UI")); AssetDatabase.CreateAsset(uiMat, uiPath); }
            _uiMat = uiMat;
            AssetDatabase.SaveAssets();

            var boot = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("DepthBoot").AddComponent<DepthBoot>();
            EditorSceneManager.SaveScene(boot, "Assets/Scenes/Boot.unity");

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            if (prefab == null) { Debug.LogError("[Depth] SRD Plugin の Prefab が無い: " + PrefabPath); return 3; }
            var srd = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            srd.name = "PortraitSRDisplayManager";
            srd.AddComponent<SRDViewer.Calibration.SrdBackdrop>().color = Bg;
            AddSurface(srd.transform, mat);
            EditorSceneManager.SaveScene(scene, "Assets/Scenes/Depth.unity");

            var pv = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var root = new GameObject("SRDSpace (preview)");
            AddSurface(root.transform, mat);
            var camGo = new GameObject("PreviewCamera");
            camGo.transform.SetParent(root.transform, false);
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Bg;
            camGo.tag = "MainCamera";
            camGo.AddComponent<DepthPreviewCamera>();
            EditorSceneManager.SaveScene(pv, "Assets/Scenes/DepthPreview.unity");

            var scenes = new[] { "Assets/Scenes/Boot.unity", "Assets/Scenes/Depth.unity", "Assets/Scenes/DepthPreview.unity" };
            EditorBuildSettings.scenes = Array.ConvertAll(scenes, s => new EditorBuildSettingsScene(s, true));
            AssetDatabase.SaveAssets();
            var outPath = Arg("-depth-out") ?? Output;
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes, locationPathName = outPath, target = BuildTarget.StandaloneWindows64, options = BuildOptions.None,
            });
            Debug.Log($"[Depth] build {report.summary.result} -> {outPath}");
            return report.summary.result == BuildResult.Succeeded ? 0 : 4;
        }

        static Material _uiMat;

        static void AddSurface(Transform parent, Material mat)
        {
            var go = new GameObject("DepthSurface");
            go.transform.SetParent(parent, false);
            go.SetActive(false);
            var surf = go.AddComponent<DepthSurface>();
            surf.material = mat;
            var ui = new GameObject("DepthUI");
            ui.transform.SetParent(go.transform, false);
            var c = ui.AddComponent<DepthUI>();
            c.material = _uiMat;
            c.surface = surf;
            go.SetActive(true);
        }
    }
}
