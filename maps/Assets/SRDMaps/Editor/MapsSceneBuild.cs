using System.Linq;
using System;
using System.IO;
using SRDMaps;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace SRDMaps.EditorTools
{
    /// <summary>
    /// 地図ビューア（SRDMaps.exe）のシーンを組んで書き出す。コマンドラインから:
    ///   Unity.exe -batchmode -projectPath maps -executeMethod SRDMaps.EditorTools.MapsSceneBuild.Build [-maps-out &lt;exe&gt;]
    /// シーン: Boot（引数で選ぶ）→ Maps（ELF-MN1）/ MapsPreview（SRD に接続しない確認用）
    /// API キーはビルドに入れない（ドキュメント\SRDViewer\maps.json か環境変数 GOOGLE_MAPS_API_KEY）。
    /// </summary>
    public static class MapsSceneBuild
    {
        const string Dir = "Assets/SRDMaps";
        const string Output = "Builds/SRDMaps/SRDMaps.exe";
        const string PrefabPath = "Assets/SRDisplayUnityPlugin/Runtime/Prefabs/PortraitSRDisplayManager.prefab";
        static readonly Color Sky = new Color(0.80f, 0.85f, 0.90f);

        static string Arg(string name)
        {
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }

        [MenuItem("SRD Maps/Build")]
        public static void Build()
        {
            var code = 1;
            try { code = Run(); }
            catch (Exception e) { Debug.LogException(e); }
            if (Application.isBatchMode) EditorApplication.Exit(code);
        }

        static Material Mat(string path, Func<Material> make)
        {
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m != null) return m;
            m = make();
            AssetDatabase.CreateAsset(m, path);
            return m;
        }

        static int Run()
        {
            Directory.CreateDirectory(Dir + "/Materials");
            Directory.CreateDirectory("Assets/Scenes");
            var tileShader = Shader.Find("SRDMaps/ClippedTile");
            if (tileShader == null) { Debug.LogError("[Maps] SRDMaps/ClippedTile が無い"); return 2; }
            var tileMat = Mat(Dir + "/Materials/ClippedTile.mat", () => new Material(tileShader));
            var uiShader = Shader.Find("SRDMaps/ScreenUi");
            Material Ui(string name, int queue, bool alphaFromTex)
            {
                var m = Mat(Dir + "/Materials/" + name + ".mat", () => new Material(uiShader));
                m.shader = uiShader;
                m.renderQueue = queue;
                m.SetFloat("_AlphaFromTex", alphaFromTex ? 1 : 0);
                EditorUtility.SetDirty(m);
                return m;
            }
            var uiMat = Ui("MapsUi", 4000, false);
            var textMat = Ui("MapsText", 4001, true);
            var logoMat = Ui("MapsLogo", 4001, false);
            AssetDatabase.SaveAssets();

            // Boot
            var boot = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("MapsBoot").AddComponent<MapsBoot>();
            EditorSceneManager.SaveScene(boot, "Assets/Scenes/Boot.unity");

            // Maps（ELF-MN1）
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            if (prefab == null) { Debug.LogError("[Maps] SRD Plugin の Prefab が無い: " + PrefabPath); return 3; }
            var srd = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            srd.name = "PortraitSRDisplayManager";
            var bd = srd.AddComponent<SRDViewer.Calibration.SrdBackdrop>();
            bd.color = Sky;
            AddViewer(srd.transform, tileMat, uiMat, textMat, logoMat);
            EditorSceneManager.SaveScene(scene, "Assets/Scenes/Maps.unity");

            // MapsPreview（SRD なし。SRD の Prefab と同じ座標の root に地図と、見る人の位置のカメラ）
            var pv = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var root = new GameObject("SRDSpace (preview)");
            var viewer = AddViewer(root.transform, tileMat, uiMat, textMat, logoMat);
            var camGo = new GameObject("PreviewCamera");
            camGo.transform.SetParent(root.transform, false);
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Sky;
            camGo.tag = "MainCamera";
            var pc = camGo.AddComponent<MapsPreviewCamera>();
            pc.viewer = viewer;
            EditorSceneManager.SaveScene(pv, "Assets/Scenes/MapsPreview.unity");

            var scenes = new[] { "Assets/Scenes/Boot.unity", "Assets/Scenes/Maps.unity", "Assets/Scenes/MapsPreview.unity" };
            EditorBuildSettings.scenes = Array.ConvertAll(scenes, s => new EditorBuildSettingsScene(s, true));
            AssetDatabase.SaveAssets();

            var outPath = Arg("-maps-out") ?? Output;
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = outPath,
                target = BuildTarget.StandaloneWindows64,
                options = Arg("-maps-out") != null && Environment.GetCommandLineArgs().Contains("-maps-dev") ? BuildOptions.Development : BuildOptions.None,
            });
            Debug.Log($"[Maps] build {report.summary.result} -> {outPath}");
            return report.summary.result == BuildResult.Succeeded ? 0 : 4;
        }

        static MapsViewer AddViewer(Transform parent, Material tile, Material ui, Material text, Material logo)
        {
            var go = new GameObject("Maps");
            go.transform.SetParent(parent, false);
            var v = go.AddComponent<MapsViewer>();
            v.tileMaterial = tile;
            v.uiMaterial = ui;
            v.textMaterial = text;
            v.logoMaterial = logo;
            return v;
        }
    }
}
