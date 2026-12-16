using System.IO;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

namespace SRDViewer.Setup
{
    /// <summary>
    /// メニュー「SRDViewer / Live3D を使えるようにする」: GS のキャラを Live2D のように動かす live3d-gs を入れる。
    /// 1. GS の描画パッケージ（org.nesnausk.gaussian-splatting）を、粒を動かせるようにした live3d-gs の版に差し替える
    /// 2. Live3D のパッケージ（com.nihongorilla.live3d-gs）を足す
    /// どちらも github.com/Nihon-Gorilla/live3d-gs から入れる。手元に clone があれば（下の LocalRoots）そちらを使う。
    /// リグ（.l3d.json と .l3d.bin.gz）は Assets/StreamingAssets/Live3D/ に置く。名前は GS の asset と同じにする。
    /// </summary>
    static class Live3DSetup
    {
        const string Repo = "https://github.com/Nihon-Gorilla/live3d-gs.git";
        // 環境変数 LIVE3D_GS_DIR か、プロジェクトの隣（srd-viewer と並べて clone した live3d-gs）
        static string[] LocalRoots => new[]
        {
            System.Environment.GetEnvironmentVariable("LIVE3D_GS_DIR"),
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "..", "live3d-gs")),
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "live3d-gs")),
        };

        [MenuItem("SRDViewer/Live3D を使えるようにする")]
        static void Run()
        {
            string gs, l3d;
            var local = System.Array.Find(LocalRoots, r => !string.IsNullOrEmpty(r) && File.Exists(Path.Combine(r, "live3d", "package.json")));
            if (local != null)
            {
                local = local.Replace('\\', '/');
                gs = "file:" + local + "/gaussian-splatting";
                l3d = "file:" + local + "/live3d";
            }
            else
            {
                gs = Repo + "?path=gaussian-splatting";
                l3d = Repo + "?path=live3d";
            }
            Debug.Log($"[SRDViewer] Live3D を入れます: {gs}、{l3d}。非公開のリポジトリの時は、git に GitHub のログインが要ります");
            Client.AddAndRemove(new[] { gs, l3d });
            Directory.CreateDirectory(Path.Combine(Application.streamingAssetsPath, "Live3D"));
            AssetDatabase.Refresh();
        }
    }
}
