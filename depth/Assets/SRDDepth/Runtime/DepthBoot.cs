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
        }

        void Start() => SceneManager.LoadScene(Has("-depth-preview") ? "DepthPreview" : "Depth");

        public static string Arg(string name)
        {
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }
        public static bool Has(string name) => Array.IndexOf(Environment.GetCommandLineArgs(), name) >= 0;
    }
}
