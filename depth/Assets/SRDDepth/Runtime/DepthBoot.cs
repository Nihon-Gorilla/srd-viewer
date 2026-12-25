using System;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SRDDepth
{
    /// <summary>
    /// 最初のシーン。起動引数で開くシーンを選ぶ:
    ///   （なし）        Depth         ELF-MN1 に表示
    ///   -depth-preview  DepthPreview  SRD に接続しない確認用（ほかの SRD アプリが動いていても使える）
    /// どちらも tools/depthcast/depthcast.py が書く共有メモリを読む。
    /// 確認用: -depth-shot &lt;png&gt;（プレビューで撮る）、-depth-eye &lt;m&gt;（目を左右にずらす）、-depth-quit、
    ///         -depth-near / -depth-far / -depth-shift &lt;cm&gt;
    /// </summary>
    public class DepthBoot : MonoBehaviour
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Init()
        {
            SRDViewer.Calibration.SrdTuner.HotkeysEnabled = false;
            SRDViewer.Calibration.SrdTuner.ShowPanelAtStart = false;
            // VSync はオフ（SRD の推奨）。動画は 30fps 前後なので 60 で十分。上限なしだと Radeon で 800fps 回り、同じ GPU の LLM の邪魔になる
            Application.targetFrameRate = 60;
            // 描画が一時的に遅れても、Windows に「応答なし」の白い偽の窓へ差し替えさせない（地図ビューアと同じ対策）
            try { DisableProcessWindowsGhosting(); } catch (Exception e) { Debug.LogWarning(e.Message); }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void DisableProcessWindowsGhosting();

        void Start()
        {
            StartHelper();
            SceneManager.LoadScene(Has("-depth-preview") ? "DepthPreview" : "Depth");
        }

        static System.Diagnostics.Process _helper;

        /// <summary>
        /// 配布版: exe の隣の depthcast\depthcast.exe（取り込み・深度・専用 Chrome）を起動し、終わる時に止める。
        /// 開発中（tools\depthcast\start.ps1 で Python 版を動かしている時）は、すでに動いていれば何もしない。
        /// -depth-url &lt;URL&gt; で最初に開くページ、-depth-gpu &lt;n&gt; で深度に使う GPU（DXGI の順）、-depth-hand で手の操作。
        /// </summary>
        static void StartHelper()
        {
            if (Has("-depth-nohelper")) return;
            var dir = System.IO.Path.GetDirectoryName(Application.dataPath);
            var exe = System.IO.Path.Combine(dir, "depthcast", "depthcast.exe");
            if (!System.IO.File.Exists(exe)) return;
            if (System.Diagnostics.Process.GetProcessesByName("depthcast").Length > 0) return;
            // 最初に開くページ: -depth-url、なければ前回のサイト（DepthUI の操作バーで選んだもの）
            var url = Arg("-depth-url");
            if (url == null)
            {
                var site = DepthSurface.LoadConfig().site;
                foreach (var st in DepthUI.Sites)
                    if (st.key == site) url = st.cmd == "clips" ? "clips" : st.cmd.Substring(5);
            }
            var args = "--url \"" + (url ?? "https://www.tiktok.com/foryou") + "\"";
            if (Arg("-depth-gpu") != null) args += " --device " + Arg("-depth-gpu");
            if (Has("-depth-hand")) args += " --hand";   // 手の操作（ELF-MN1 のカメラ）。初めての時は練習が出る
            var log = System.IO.Path.Combine(Application.persistentDataPath, "depthcast.log");
            try
            {
                _helper = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"\"{exe}\" {args} > \"{log}\" 2>&1\"",
                    WorkingDirectory = System.IO.Path.GetDirectoryName(exe),
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
                Application.quitting += StopHelper;
                Debug.Log("[Depth] depthcast を起動: " + exe + " " + args);
            }
            catch (Exception e) { Debug.LogWarning("[Depth] depthcast を起動できない: " + e.Message); }
        }

        static void StopHelper()
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("depthcast"))
                try { p.Kill(); } catch { }
            try { if (_helper != null && !_helper.HasExited) _helper.Kill(); } catch { }
        }

        public static string Arg(string name)
        {
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }
        public static bool Has(string name) => Array.IndexOf(Environment.GetCommandLineArgs(), name) >= 0;
    }
}
