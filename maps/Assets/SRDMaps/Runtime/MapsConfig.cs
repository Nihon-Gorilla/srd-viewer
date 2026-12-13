using System;
using System.IO;
using UnityEngine;

namespace SRDMaps
{
    /// <summary>
    /// 設定と前回の場所。ドキュメント\SRDViewer\maps.json に置く（API キーもここ。リポジトリ・ビルドには入れない）。
    /// </summary>
    [Serializable]
    public class MapsConfig
    {
        public string apiKey = "";
        public string source = "auto";       // auto（キーがあれば Google、無ければ PLATEAU）/ google / plateau
        public double lat = 35.681236;       // 東京駅
        public double lon = 139.767125;
        public double width = 450;           // 箱の幅に入れる範囲 [m]
        public double heading = 0;           // 画面の奥が向く方角（北から時計回り）[度]
        public float tilt = 45f;             // 地面の傾き（水平から手前へ起こす角度）[度]
        public float depth = 0.02f;          // 地面の中心を画面からどれだけ奥に置くか [m]
        public float exaggeration = 1f;      // 高さの倍率（1 = 実寸）
        public bool autoHeight = true;       // 場所を変えたら、高さの倍率を箱の奥行きに収まるよう自動で決める
        public float popLimit = 0.02f;       // 自動で決める時の、地面の低い所から高い所までの最大 [m]
        public float contrast = 0.9f;        // 1 = 写真のまま。下げると二重が目立ちにくい
        public bool clip = true;             // 箱の外を消す
        public float sse = 16f;              // タイルの細かさ（Cesium の maximumScreenSpaceError、小さいほど細かい）
        public int port = 8097;              // 外から場所を変える口（localhost のみ、0 で閉じる）
        public bool watchClipboard = true;   // Google マップの URL をコピーしたらそこへ移る

        /// <summary>環境変数 GOOGLE_MAPS_API_KEY か起動引数 -maps-key のキー（ファイルには書かない）。</summary>
        [NonSerialized] public string keyOverride;
        public string Key => string.IsNullOrEmpty(keyOverride) ? apiKey : keyOverride;

        public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SRDViewer");
        public static string FilePath => Path.Combine(Dir, "maps.json");

        public static MapsConfig Load()
        {
            var c = new MapsConfig();
            try
            {
                if (File.Exists(FilePath)) JsonUtility.FromJsonOverwrite(File.ReadAllText(FilePath), c);
            }
            catch (Exception e) { Debug.LogWarning("[Maps] maps.json を読めません: " + e.Message); }
            var env = Environment.GetEnvironmentVariable("GOOGLE_MAPS_API_KEY");
            if (!string.IsNullOrWhiteSpace(env)) c.keyOverride = env.Trim();
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, "-maps-key");
            if (i >= 0 && i + 1 < a.Length) c.keyOverride = a[i + 1].Trim();
            var si = Array.IndexOf(a, "-maps-source");
            if (si >= 0 && si + 1 < a.Length) c.source = a[si + 1].Trim();
            return c;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(FilePath, JsonUtility.ToJson(this, true));
            }
            catch (Exception e) { Debug.LogWarning("[Maps] maps.json を書けません: " + e.Message); }
        }
    }
}
