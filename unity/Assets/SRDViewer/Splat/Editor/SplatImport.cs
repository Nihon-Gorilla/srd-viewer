using System;
using System.Linq;
using System.Reflection;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEngine;

namespace SRDViewer.Editor
{
    /// <summary>
    /// メニュー「SRDViewer / GS（.ply）を取り込む」: train_gs.py の .ply から GaussianSplatAsset を作り、
    /// シーンの SplatModels に足す（無ければ作る）。再生すると N / P の一覧の glb の後ろに並ぶ。
    ///
    /// asset を作る処理は UnityGaussianSplatting の「Tools / Gaussian Splats / Create GaussianSplatAsset」の
    /// 中身（private）をリフレクションで呼ぶ。パッケージの版が変わって呼べない時は、その画面で作って
    /// （Import Cameras は外す）、できた asset を選んで「SRDViewer / 選んだ GS をビューアに足す」を使う。
    /// </summary>
    static class SplatImport
    {
        const string OutputFolder = "Assets/GaussianAssets";

        [MenuItem("SRDViewer/GS（.ply）を取り込む")]
        static void ImportPly()
        {
            if (RefuseInPlayMode()) return;
            var ply = EditorUtility.OpenFilePanel("Gaussian Splatting の .ply", "", "ply");
            if (string.IsNullOrEmpty(ply)) return;
            var asset = CreateAsset(ply);
            if (asset == null)
            {
                EditorUtility.DisplayDialog("SRDViewer",
                    "asset を作れませんでした（Console を確認）。Tools > Gaussian Splats > Create GaussianSplatAsset で作り、" +
                    "できた asset を選んで「SRDViewer / 選んだ GS をビューアに足す」を使ってください。", "OK");
                return;
            }
            AddToScene(asset);
        }

        const string FolderPrefKey = "SRDViewer.SplatFolder";

        [MenuItem("SRDViewer/GS のフォルダをまとめて取り込む")]
        static void ImportFolder()
        {
            if (RefuseInPlayMode()) return;
            var dir = EditorUtility.OpenFolderPanel("GS の .ply のフォルダ（Web UI の .ply の置き場）",
                EditorPrefs.GetString(FolderPrefKey, ""), "");
            if (string.IsNullOrEmpty(dir)) return;
            EditorPrefs.SetString(FolderPrefKey, dir);
            var models = UnityEngine.Object.FindFirstObjectByType<SplatModels>(FindObjectsInactive.Include);
            var have = models != null ? models.assets.Where(a => a != null).Select(a => a.name).ToHashSet()
                                      : new System.Collections.Generic.HashSet<string>();
            int added = 0, skipped = 0;
            foreach (var ply in System.IO.Directory.GetFiles(dir, "*.ply").OrderBy(p => p))
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(ply);
                if (have.Contains(name))
                {
                    skipped++;
                    continue;
                }
                var asset = CreateAsset(ply);
                if (asset == null) continue;
                AddToScene(asset);
                added++;
            }
            EditorUtility.DisplayDialog("SRDViewer", $"{added} 体を取り込みました（取り込み済みで飛ばしたもの {skipped}）。シーンを保存してください。", "OK");
        }

        [MenuItem("SRDViewer/選んだ GS をビューアに足す")]
        static void AddSelected()
        {
            if (RefuseInPlayMode()) return;
            var assets = Selection.objects.OfType<GaussianSplatAsset>().ToArray();
            if (assets.Length == 0)
            {
                EditorUtility.DisplayDialog("SRDViewer", "Project で GaussianSplatAsset を選んでから実行してください。", "OK");
                return;
            }
            foreach (var a in assets) AddToScene(a);
        }

        static bool RefuseInPlayMode()
        {
            if (!EditorApplication.isPlayingOrWillChangePlaymode) return false;
            EditorUtility.DisplayDialog("SRDViewer", "再生中の変更は止めると消えます。再生を止めてから実行してください。", "OK");
            return true;
        }

        static GaussianSplatAsset CreateAsset(string ply)
        {
            var type = Type.GetType("GaussianSplatting.Editor.GaussianSplatAssetCreator, GaussianSplattingEditor");
            if (type == null)
            {
                Debug.LogError("[SRDViewer] GaussianSplatAssetCreator が見つかりません");
                return null;
            }
            const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var creator = ScriptableObject.CreateInstance(type);
            try
            {
                void Set(string name, object value)
                {
                    var f = type.GetField(name, F) ?? throw new MissingFieldException(type.Name, name);
                    f.SetValue(creator, value);
                }
                Set("m_InputFile", ply);
                Set("m_OutputFolder", OutputFolder);
                // train_gs.py の作業フォルダの cameras.json は形式が違うので読ませない
                Set("m_ImportCameras", false);
                var quality = type.GetField("m_Quality", F);
                quality.SetValue(creator, Enum.Parse(quality.FieldType, "Medium"));
                type.GetMethod("ApplyQualityLevel", F)?.Invoke(creator, null);
                type.GetMethod("CreateAsset", F).Invoke(creator, null);
                var err = type.GetField("m_ErrorMessage", F)?.GetValue(creator) as string;
                if (!string.IsNullOrEmpty(err))
                {
                    Debug.LogError($"[SRDViewer] {err}");
                    return null;
                }
                return Selection.activeObject as GaussianSplatAsset;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.ClearProgressBar();
                return null;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(creator);
            }
        }

        /// <summary>シェーダー・ComputeShader の参照（スクリプトの既定の参照）が空なら入れる。</summary>
        static void ApplyDefaultReferences(MonoBehaviour mb)
        {
            var script = MonoScript.FromMonoBehaviour(mb);
            if (AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(script)) is not MonoImporter importer) return;
            var so = new SerializedObject(mb);
            foreach (var name in new[] { "m_ShaderSplats", "m_ShaderComposite", "m_ShaderDebugPoints", "m_ShaderDebugBoxes",
                                         "m_CSSplatUtilities", "m_CSFfxSort" })
            {
                var prop = so.FindProperty(name);
                if (prop != null && prop.objectReferenceValue == null)
                    prop.objectReferenceValue = importer.GetDefaultReference(name);
            }
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        static void AddToScene(GaussianSplatAsset asset)
        {
            var models = UnityEngine.Object.FindFirstObjectByType<SplatModels>(FindObjectsInactive.Include);
            if (models == null)
            {
                var lib = UnityEngine.Object.FindFirstObjectByType<ModelLibrary>();
                var go = new GameObject("SplatModels");
                Undo.RegisterCreatedObjectUndo(go, "SplatModels");
                if (lib != null) go.transform.SetParent(lib.transform, false);
                models = go.AddComponent<SplatModels>();
            }
            if (models.template == null)
            {
                // エディタで AddComponent するとシェーダーなどの既定の参照が入る。無効にして複製の元にする
                var t = new GameObject("SplatTemplate");
                t.transform.SetParent(models.transform, false);
                models.template = t.AddComponent<GaussianSplatRenderer>();
                ApplyDefaultReferences(models.template);
                t.SetActive(false);
            }
            Undo.RecordObject(models, "GS を足す");
            if (!models.assets.Contains(asset))
                models.assets = models.assets.Append(asset).ToArray();
            EditorUtility.SetDirty(models);
            UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(models.gameObject.scene);
            Selection.activeObject = models.gameObject;
            Debug.Log($"[SRDViewer] {asset.name} を SplatModels に足しました（{asset.splatCount:N0} 点）。シーンを保存して再生してください");
        }
    }
}
