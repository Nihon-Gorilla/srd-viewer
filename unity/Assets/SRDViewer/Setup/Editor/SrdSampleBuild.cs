using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace SRDViewer.Setup
{
    /// <summary>
    /// ソニーの SRD Plugin に付いてくる ELF-MN1 用サンプル（Samples/Mobile の 3 シーン）を Windows 用に書き出す。
    /// メニュー「SRDViewer / SRD サンプルを書き出す」、またはコマンドラインから
    ///   Unity.exe -batchmode -quit -projectPath unity -executeMethod SRDViewer.Setup.SrdSampleBuild.Build
    /// 出力は unity/Builds/SRDSamples/SRDSamples.exe。起動して「Connect to Spatial Reality Display」を押すと ELF-MN1 に出る。
    /// </summary>
    public static class SrdSampleBuild
    {
        const string SampleRoot = "Assets/SRDisplayUnityPlugin/Samples/Mobile";
        static readonly string[] Scenes =
        {
            SampleRoot + "/1_SimpleSample/Scenes/SimpleSample.unity",
            SampleRoot + "/2_LookAtSample/Scenes/LookAtSample.unity",
            SampleRoot + "/3_MoveCubeSample/Scenes/MoveCubeSample.unity",
        };
        const string Output = "Builds/SRDSamples/SRDSamples.exe";
        const string GammaOutput = "Builds/SRDSamplesGamma/SRDSamples.exe";

        /// <summary>見え方の比較用に、色空間を Gamma にした版を Builds/SRDSamplesGamma に書き出す（プロジェクトの設定は Linear に戻す）。</summary>
        [MenuItem("SRDViewer/SRD サンプルを書き出す（Gamma 比較用）")]
        public static void BuildGamma()
        {
            var before = PlayerSettings.colorSpace;
            PlayerSettings.colorSpace = ColorSpace.Gamma;
            try { BuildTo(GammaOutput, exitWhenDone: false); }
            finally { PlayerSettings.colorSpace = before; AssetDatabase.SaveAssets(); }
            if (Application.isBatchMode) EditorApplication.Exit(File.Exists(GammaOutput) ? 0 : 1);
        }

        [MenuItem("SRDViewer/SRD サンプルを書き出す")]
        public static void Build() => BuildTo(Output, exitWhenDone: true);

        static void BuildTo(string output, bool exitWhenDone)
        {
            var missing = Scenes.Where(s => !File.Exists(s)).ToArray();
            if (missing.Length > 0)
            {
                Debug.LogError("[SRDViewer] SRD Plugin のサンプルが見つかりません。先に srdisplay-unity-plugin の unitypackage を入れてください: " + string.Join(", ", missing));
                if (exitWhenDone && Application.isBatchMode) EditorApplication.Exit(2);
                return;
            }

            // Windows・Intel 64-bit・VSync なし（SRD の手順書どおり）
            EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64);
            var names = QualitySettings.names;
            var current = QualitySettings.GetQualityLevel();
            for (int i = 0; i < names.Length; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.vSyncCount = 0;
            }
            QualitySettings.SetQualityLevel(current, false);
            AssetDatabase.SaveAssets();

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = Scenes,
                locationPathName = output,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None,
            });
            var ok = report.summary.result == BuildResult.Succeeded;
            Debug.Log($"[SRDViewer] SRD サンプルの書き出し: {report.summary.result}（{Path.GetFullPath(output)}）");
            if (exitWhenDone && Application.isBatchMode) EditorApplication.Exit(ok ? 0 : 1);
        }
    }
}
