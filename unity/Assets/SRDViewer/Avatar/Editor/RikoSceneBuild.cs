using System;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace SRDViewer.EditorTools
{
    /// <summary>
    /// ELF-MN1 でリコ（VRM）を全身で立たせるシーンを組み、Windows 用に書き出す。コマンドラインから:
    ///   Unity.exe -batchmode -projectPath unity -executeMethod SRDViewer.EditorTools.RikoSceneBuild.Build -riko-vrm &lt;riko.vrm&gt;
    /// UniVRM（com.vrmc.vrm）が Packages/manifest.json に入っている必要がある。
    /// 1. Assets/Scenes/Riko.unity: PortraitSRDisplayManager ＞ DisplayVolume ＞ ModelRoot、VrmModels・RikoStage・アバター一式
    /// 2. VRM のシェーダー（MToon など）をビルドに含める
    /// 3. Builds/Riko/Riko.exe に書き出す。VRM は入れない（ドキュメント\SRDViewer\Models か、本体から受け取る）
    /// 置き方（足の位置・背・倒し・背景）は実行中に RikoStage のキーで変える。
    /// </summary>
    public static class RikoSceneBuild
    {
        const string ScenePath = "Assets/Scenes/Riko.unity";
        const string Output = "Builds/Riko/Riko.exe";
        const string PrefabPath = "Assets/SRDisplayUnityPlugin/Runtime/Prefabs/PortraitSRDisplayManager.prefab";

        static string Arg(string name)
        {
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }

        public static void Build()
        {
            int code = 1;
            try { code = Run(); }
            catch (Exception e) { Debug.LogException(e); }
            if (Application.isBatchMode) EditorApplication.Exit(code);
        }

        static int Run()
        {
            // VRM はビルドに入れない（ドキュメント\SRDViewer\Models・Releases のサンプル・本体から受け取る）。-riko-vrm は古い呼び方のために受け付けるだけ
            var vrmModels = Type.GetType("SRDViewer.VrmModels, SRDViewer.Vrm");
            var stageType = Type.GetType("SRDViewer.RikoStage, SRDViewer.Vrm");
            if (vrmModels == null || stageType == null) { Debug.LogError("[Riko] SRDViewer.Vrm が無い（UniVRM が入っていない？）"); return 3; }

            // 1. シーン
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            var srd = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            srd.name = "PortraitSRDisplayManager";
            // 画面の下辺を通る縦の面より手前を切る「空間クリッピング」を切る。足を下辺より奥に置いても、
            // 前へ出した手はその面を越えて消える（カメラがメッシュに近づきすぎた時と同じ見え方になる）。K で入れ直せる
            foreach (var c in srd.GetComponents<MonoBehaviour>())
            {
                var f = c.GetType().GetField("IsSpatialClippingActive");
                if (f != null) { f.SetValue(c, false); Debug.Log("[Riko] 空間クリッピングを切った: " + c.GetType().Name); }
            }
            Type.GetType("SRDViewer.EditorTools.CreateViewerScene, SRDViewer.Editor").GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            var dv = UnityEngine.Object.FindFirstObjectByType<DisplayVolume>();
            dv.transform.SetParent(srd.transform, false);
            dv.gameObject.AddComponent(vrmModels);
            var stage = dv.gameObject.AddComponent(stageType);
            // 背景: URP/Unlit のマテリアルを asset にして参照させる（実行中に Shader.Find すると、ビルドでシェーダーが落ちることがある）
            const string matPath = "Assets/SRDViewer/Vrm/RikoBackdrop.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (mat == null)
            {
                mat = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
                AssetDatabase.CreateAsset(mat, matPath);
            }
            var bdType = Type.GetType("SRDViewer.RikoBackdrop, SRDViewer.Vrm");
            var bd = new GameObject("RikoBackdrop").AddComponent(bdType);
            bd.transform.SetParent(srd.transform, false);
            bdType.GetField("baseMaterial").SetValue(bd, mat);
            const string litPath = "Assets/SRDViewer/Vrm/RikoProps.mat";
            var lit = AssetDatabase.LoadAssetAtPath<Material>(litPath);
            if (lit == null)
            {
                lit = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                AssetDatabase.CreateAsset(lit, litPath);
            }
            bdType.GetField("litMaterial").SetValue(bd, lit);
            stageType.GetField("backdrop").SetValue(stage, bd);
            var turn = dv.GetComponentInChildren<TurntableController>();
            if (turn != null) turn.autoRotate = false;
            typeof(AvatarSetup).GetMethod("Setup", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            var avatar = dv.GetComponent<AvatarController>();
            if (avatar != null) avatar.lookAtViewer = false; // 体は正面のまま。見る人へは首（VrmRig）で向く
            Directory.CreateDirectory("Assets/Scenes");
            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };

            // 2. シェーダー
            MascotBuild.IncludeRuntimeShaders();
            IncludeLitVariants();
            AssetDatabase.SaveAssets();

            // 3. 書き出し
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = Arg("-riko-out") ?? Output,   // -riko-out: 動いている Riko.exe を止めずに別の所へ書き出して試す
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None,
            });
            Debug.Log($"[Riko] build {report.summary.result} -> {Arg("-riko-out") ?? Output}");
            if (report.summary.result != BuildResult.Succeeded) return 4;
            return 0;
        }

        /// <summary>
        /// MToon を持たない VRM（glTF の PBR のまま）は、UniVRM が実行中に URP/Lit で作る。
        /// URP/Lit の「光る色（_EMISSION）」や「切り抜き・半透明」は、ビルドのどこかのマテリアルで使っていないと
        /// シェーダーの組み合わせごとビルドから外れ、その部分が真っ黒になる（ぺこらは色を全部エミッシブに入れている）。
        /// その組み合わせのマテリアルを Resources に置いて、ビルドに残す。
        /// </summary>
        static void IncludeLitVariants()
        {
            const string dir = "Assets/SRDViewer/Vrm/Resources/RikoLitVariants";
            Directory.CreateDirectory(dir);
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) { Debug.LogWarning("[Riko] URP/Lit が見つからない"); return; }
            var n = 0;
            foreach (var emission in new[] { false, true })
            foreach (var normal in new[] { false, true })
            foreach (var surf in new[] { "opaque", "clip", "blend" })
            {
                var path = $"{dir}/lit_{(emission ? "em" : "no")}_{(normal ? "nm" : "no")}_{surf}.mat";
                var m = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (m == null) { m = new Material(shader); AssetDatabase.CreateAsset(m, path); }
                m.shader = shader;
                m.shaderKeywords = new string[0];
                if (emission) { m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", Color.white); m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive; }
                if (normal) m.EnableKeyword("_NORMALMAP");
                m.SetFloat("_Surface", surf == "blend" ? 1 : 0);
                m.SetFloat("_AlphaClip", surf == "clip" ? 1 : 0);
                if (surf == "clip") m.EnableKeyword("_ALPHATEST_ON");
                if (surf == "blend") { m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT"); m.renderQueue = 3000; }
                EditorUtility.SetDirty(m);
                n++;
            }
            AssetDatabase.SaveAssets();
            Debug.Log($"[Riko] URP/Lit の組み合わせを {n} 個ビルドに残す（{dir}）");
        }
    }
}
