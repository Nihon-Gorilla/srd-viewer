using System;
using System.Collections;
using System.Globalization;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SRDMaps
{
    /// <summary>
    /// 最初のシーン。起動引数で開くシーンを選ぶ:
    ///   （なし）       Maps        ELF-MN1 に表示
    ///   -maps-preview  MapsPreview SRD に接続しない確認用（Riko.exe など別の SRD アプリが動いていても使える）。
    ///                  見る人の位置に置いた普通のカメラで、同じ置き方の地図を窓に出す。
    /// 確認用の引数（どちらのシーンでも）:
    ///   -maps-goto &lt;URL|緯度,経度|地名&gt;   起動したらそこへ
    ///   -maps-shot &lt;png&gt;                  読み込みが終わったらプレビューのカメラで撮って保存（-maps-preview のみ）
    ///   -maps-quit                        撮ったら終わる
    /// </summary>
    public class MapsBoot : MonoBehaviour
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Init()
        {
            // SrdTuner（SRD の機種の読み直しなど）は使うが、調整キー（矢印・W/S と重なる R・S など）と 2D のパネルは使わない
            SRDViewer.Calibration.SrdTuner.HotkeysEnabled = false;
            SRDViewer.Calibration.SrdTuner.ShowPanelAtStart = false;
        }

        void Start()
        {
            var preview = Array.IndexOf(Environment.GetCommandLineArgs(), "-maps-preview") >= 0;
            SceneManager.LoadScene(preview ? "MapsPreview" : "Maps");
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
