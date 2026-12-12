using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

namespace SRDViewer.Setup
{
    /// <summary>
    /// プロジェクトを開いたときに 1 回だけ、ビューアに要る設定をそろえる（メニュー「SRDViewer / プロジェクトを設定」でやり直せる）。
    /// - glTFast（com.unity.cloud.gltfast）を入れる
    /// - Active Input Handling を Both にする（SRD の RunWithout とスクリプトが Input Manager を使うため）
    /// ビューア本体（SRDViewer.asmdef）は glTFast が入るまでコンパイルされないので、この Assembly は他に依存しない。
    /// </summary>
    [InitializeOnLoad]
    static class ProjectSetup
    {
        const string GltfastPackage = "com.unity.cloud.gltfast";
        const string DoneKey = "SRDViewer.ProjectSetup.Done";
        const int InputBoth = 2;

        static ProjectSetup()
        {
            if (SessionState.GetBool(DoneKey, false)) return;
            SessionState.SetBool(DoneKey, true);
            EditorApplication.delayCall += () => Run(false);
        }

        [MenuItem("SRDViewer/プロジェクトを設定")]
        static void RunFromMenu() => Run(true);

        static void Run(bool verbose)
        {
            if (UnityEditor.PackageManager.PackageInfo.FindForPackageName(GltfastPackage) == null)
            {
                Debug.Log($"[SRDViewer] {GltfastPackage} を入れます");
                Client.Add(GltfastPackage);
            }
            else if (verbose)
            {
                Debug.Log($"[SRDViewer] {GltfastPackage} は入っています");
            }

            var settings = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset");
            if (settings.Length == 0) return;
            var so = new SerializedObject(settings[0]);
            var input = so.FindProperty("activeInputHandler");
            if (input != null && input.intValue != InputBoth)
            {
                input.intValue = InputBoth;
                so.ApplyModifiedPropertiesWithoutUndo();
                AssetDatabase.SaveAssets();
                if (EditorUtility.DisplayDialog("SRDViewer",
                        "Active Input Handling を Both にしました。反映にはエディタの再起動が要ります。今すぐ再起動しますか？",
                        "再起動", "あとで"))
                {
                    EditorApplication.OpenProject(System.IO.Directory.GetCurrentDirectory());
                }
            }
            else if (verbose)
            {
                Debug.Log("[SRDViewer] Active Input Handling は Both です");
            }
        }
    }
}
