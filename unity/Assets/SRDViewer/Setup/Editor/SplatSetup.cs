using System;
using System.Linq;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using UnityEngine.Rendering;

namespace SRDViewer.Setup
{
    /// <summary>
    /// メニュー「SRDViewer / GS を使えるようにする」: Gaussian Splatting を表示するための設定。
    /// 1. UnityGaussianSplatting（aras-p、MIT）のパッケージを git の URL で入れる
    /// 2. Windows の Graphics API を Direct3D12 にする（このパッケージは DX11 では動かない）
    /// 3. URP の Renderer に GaussianSplatURPFeature を足す（パッケージがコンパイルされた後。もう一度メニューを実行）
    /// 他のアセンブリに依存しないよう、URP とパッケージの型は名前で探す。
    /// </summary>
    static class SplatSetup
    {
        const string PackageName = "org.nesnausk.gaussian-splatting";
        const string PackageUrl = "https://github.com/aras-p/UnityGaussianSplatting.git?path=package";
        const string FeatureType = "GaussianSplatting.Runtime.GaussianSplatURPFeature, GaussianSplatting";

        [MenuItem("SRDViewer/GS を使えるようにする")]
        static void Run()
        {
            if (UnityEditor.PackageManager.PackageInfo.FindForPackageName(PackageName) == null)
            {
                Debug.Log($"[SRDViewer] {PackageName} を入れます（{PackageUrl}）。コンパイルが終わったら、このメニューをもう一度実行してください");
                Client.Add(PackageUrl);
                SetD3D12();
                return;
            }
            SetD3D12();
            AddUrpFeature();
        }

        static void SetD3D12()
        {
            var target = BuildTarget.StandaloneWindows64;
            var apis = PlayerSettings.GetGraphicsAPIs(target);
            if (!PlayerSettings.GetUseDefaultGraphicsAPIs(target) && apis.Length > 0 && apis[0] == GraphicsDeviceType.Direct3D12)
            {
                Debug.Log("[SRDViewer] Graphics API は Direct3D12 です");
                return;
            }
            PlayerSettings.SetUseDefaultGraphicsAPIs(target, false);
            PlayerSettings.SetGraphicsAPIs(target, new[] { GraphicsDeviceType.Direct3D12 });
            AssetDatabase.SaveAssets();
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 &&
                EditorUtility.DisplayDialog("SRDViewer",
                    "Windows の Graphics API を Direct3D12 にしました（Gaussian Splatting は DX11 では動きません）。" +
                    "エディタにも反映するには再起動が要ります。今すぐ再起動しますか？", "再起動", "あとで"))
            {
                EditorApplication.OpenProject(System.IO.Directory.GetCurrentDirectory());
            }
        }

        static void AddUrpFeature()
        {
            var type = Type.GetType(FeatureType);
            if (type == null)
            {
                Debug.LogWarning("[SRDViewer] GaussianSplatURPFeature が見つかりません。パッケージのコンパイル後にもう一度実行してください");
                return;
            }
            var guids = AssetDatabase.FindAssets("t:UniversalRendererData");
            if (guids.Length == 0)
            {
                Debug.LogWarning("[SRDViewer] URP の Renderer（UniversalRendererData）が見つかりません");
                return;
            }
            foreach (var guid in guids)
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var data = AssetDatabase.LoadMainAssetAtPath(path) as ScriptableObject;
                if (data == null) continue;
                var so = new SerializedObject(data);
                var features = so.FindProperty("m_RendererFeatures");
                var map = so.FindProperty("m_RendererFeatureMap");
                var has = Enumerable.Range(0, features.arraySize)
                    .Any(i => features.GetArrayElementAtIndex(i).objectReferenceValue?.GetType() == type);
                if (has)
                {
                    Debug.Log($"[SRDViewer] {path} には GaussianSplatURPFeature があります");
                    continue;
                }
                var feature = ScriptableObject.CreateInstance(type);
                feature.name = "GaussianSplatURPFeature";
                AssetDatabase.AddObjectToAsset(feature, data);
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out _, out long localId);
                so.Update();
                features.arraySize++;
                features.GetArrayElementAtIndex(features.arraySize - 1).objectReferenceValue = feature;
                map.arraySize++;
                map.GetArrayElementAtIndex(map.arraySize - 1).longValue = localId;
                so.ApplyModifiedProperties();
                EditorUtility.SetDirty(data);
                Debug.Log($"[SRDViewer] {path} に GaussianSplatURPFeature を足しました");
            }
            AssetDatabase.SaveAssets();
        }
    }
}
