using System;
using System.IO;
using System.Linq;
using System.Reflection;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace SRDViewer.Editor
{
    /// <summary>
    /// ELF-MN1 で GS のキャラ（Live3D のリグ付き）を胸像で見せるシーンを組み、Windows 用に書き出す。コマンドラインから:
    ///   Unity.exe -batchmode -projectPath unity -executeMethod SRDViewer.Editor.BustSceneBuild.Build -bust-ply &lt;a.ply&gt;[;&lt;b.ply&gt;...]
    /// .ply を ; で区切って複数渡すと全部シーンに入り、再生中に N / P で切り替えられる（並びは渡した順）。
    /// リグは各 .ply と同じフォルダから探す。
    /// 1. Graphics API を Direct3D12 に（GS は DX11 では動かない）、URP の Renderer に GaussianSplatURPFeature を足す
    /// 2. .ply から GaussianSplatAsset を作る（名前は .ply の名前。リグはその名前で探される）
    /// 3. リグ（&lt;名前&gt;.l3d.json / .l3d.bin.gz）を StreamingAssets/Live3D にコピー
    /// 4. Assets/Scenes/Bust.unity: PortraitSRDisplayManager ＞ DisplayVolume ＞ ModelRoot、SplatModels に asset
    /// 5. Builds/Bust/Bust.exe に書き出す
    /// </summary>
    public static class BustSceneBuild
    {
        const string ScenePath = "Assets/Scenes/Bust.unity";
        const string Output = "Builds/Bust/Bust.exe";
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
            var plys = (Arg("-bust-ply") ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (plys.Length == 0 || plys.Any(p => !File.Exists(p))) { Debug.LogError("[Bust] -bust-ply が無い: " + Arg("-bust-ply")); return 2; }

            // 1. D3D12 と URP の Feature（SplatSetup の処理をそのまま呼ぶ）
            EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64);
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.Direct3D12 });
            var setup = Type.GetType("SRDViewer.Setup.SplatSetup, SRDViewer.Setup");
            setup.GetMethod("AddUrpFeature", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            foreach (var i in Enumerable.Range(0, QualitySettings.names.Length))
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.vSyncCount = 0;
            }
            AssetDatabase.SaveAssets();

            var assetPaths = new System.Collections.Generic.List<string>();
            foreach (var ply in plys)
            {
                var name = Path.GetFileNameWithoutExtension(ply);
                // 2. asset（作り済みなら使う）
                var assetPath = $"Assets/GaussianAssets/{name}.asset";
                var asset = AssetDatabase.LoadAssetAtPath<GaussianSplatAsset>(assetPath);
                if (asset == null)
                {
                    var create = typeof(SplatImport).GetMethod("CreateAsset", BindingFlags.Static | BindingFlags.NonPublic);
                    asset = create.Invoke(null, new object[] { ply }) as GaussianSplatAsset;
                    if (asset == null) asset = AssetDatabase.LoadAssetAtPath<GaussianSplatAsset>(assetPath);
                }
                if (asset == null) { Debug.LogError("[Bust] GaussianSplatAsset を作れなかった: " + ply); return 3; }
                Debug.Log($"[Bust] asset {AssetDatabase.GetAssetPath(asset)} {asset.splatCount:N0} 点");
                assetPaths.Add(assetPath);

                // 3. リグ（.ply と同じフォルダ）
                var rigDir = Path.GetDirectoryName(ply);
                var dst = Path.Combine(Application.streamingAssetsPath, "Live3D");
                Directory.CreateDirectory(dst);
                var found = false;
                foreach (var ext in new[] { ".l3d.json", ".l3d.bin.gz", ".body.json" })
                {
                    var src = Path.Combine(rigDir, name + ext);
                    if (File.Exists(src)) { File.Copy(src, Path.Combine(dst, name + ext), true); Debug.Log("[Bust] rig " + src); found = true; }
                }
                if (!found) Debug.LogWarning($"[Bust] {name} のリグが {rigDir} に無い（体ごと動く表示になる）");
            }

            // 4. シーン
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            var srd = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            srd.name = "PortraitSRDisplayManager";
            var create2 = Type.GetType("SRDViewer.EditorTools.CreateViewerScene, SRDViewer.Editor");
            create2.GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            // 箱を ELF-MN1 の画面に合わせる: 画面の中心に置き、画面と同じく 25° 奥へ倒す。
            // こうすると人物は画面の面に沿って立ち（飛び出し・奥行きが小さく二重になりにくい）、
            // 斜め上から見る目には正面（GS が学習した水平の向き）に近く見える。
            // 画面の四隅（ランタイムの BodyBounds）: 下辺 y=0,z=0、上辺 y=0.1233,z=0.0575、幅 0.068
            var dv = UnityEngine.Object.FindFirstObjectByType<DisplayVolume>();
            dv.transform.localPosition = new Vector3(0f, 0.1233f / 2, 0.0575f / 2);
            dv.transform.localRotation = Quaternion.Euler(25f, 0f, 0f);
            // 箱の中心のままだと人物が画面より 0.8cm 手前に出る（左右の目の画像の視差の中央値 -12px）。
            // 画面の奥へ 0.9cm 下げ、いちばん手前の所も一重に見える範囲（約 1cm）に収める
            dv.transform.localPosition += dv.transform.localRotation * Vector3.forward * 0.009f;
            dv.size = new Vector3(0.068f, 0.136f, 0.05f);
            dv.margin = 0.95f;
            var turn = dv.GetComponentInChildren<TurntableController>();
            if (turn != null) turn.autoRotate = false; // 胸像は正面のまま（Space で回せる）
            srd.AddComponent<SRDViewer.Calibration.SrdBackdrop>();
            var add = typeof(SplatImport).GetMethod("AddToScene", BindingFlags.Static | BindingFlags.NonPublic);
            foreach (var ap in assetPaths) // 新しいシーンで読み直す
                add.Invoke(null, new object[] { AssetDatabase.LoadAssetAtPath<GaussianSplatAsset>(ap) });
            Directory.CreateDirectory("Assets/Scenes");
            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
            AssetDatabase.SaveAssets();

            // 5. 書き出し
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = Output,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None,
            });
            Debug.Log($"[Bust] build {report.summary.result} -> {Output}");
            return report.summary.result == BuildResult.Succeeded ? 0 : 4;
        }
    }
}
