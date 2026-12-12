using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// フォルダに置かれた指示のファイル（*.json）を読んでアバターを動かし、読んだら消す。
    /// HTTP が届かない所（クラウドの Claude がファイルだけ書ける時など）から動かすための口。
    ///
    ///   {"state": "nod", "say": "直しました", "speak": true}    （中身は POST /state と同じ）
    ///
    /// 既定のフォルダはプロジェクトの data/avatar/inbox。名前の順に 1 つずつ、前のせりふを読み終えてから次を出す。
    /// </summary>
    public class AvatarInbox : MonoBehaviour
    {
        public AvatarController avatar;
        public AvatarVoice voice;
        [Tooltip("空ならプロジェクト（Assets の 1 つ上）の data/avatar/inbox")]
        public string folder = "";
        public float pollSeconds = 0.5f;

        [Serializable]
        class Command
        {
            public string state;
            public string say;
            public float duration;
            public bool speak;
        }

        string _dir;
        float _next;

        void Awake()
        {
            if (avatar == null) avatar = GetComponent<AvatarController>();
            if (voice == null) voice = GetComponent<AvatarVoice>();
            _dir = !string.IsNullOrEmpty(folder) ? folder : DefaultFolder();
            try { Directory.CreateDirectory(_dir); }
            catch (Exception e) { Debug.LogWarning($"[SRDViewer] 指示のフォルダを作れません: {_dir}: {e.Message}"); }
        }

        /// <summary>
        /// エディタ: プロジェクト/data/avatar/inbox。ビルド（プロジェクト/Builds/SRDAvatar/SRDAvatar.exe）: 同じ場所を探す。
        /// 起動引数 -inbox で指定もできる。
        /// </summary>
        static string DefaultFolder()
        {
            var args = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(args, "-inbox");
            if (i >= 0 && i + 1 < args.Length) return args[i + 1];
            var d = new DirectoryInfo(Application.dataPath).Parent;  // エディタ = プロジェクト、ビルド = exe の場所
            for (var up = 0; up < 4 && d != null; up++, d = d.Parent)
            {
                if (Directory.Exists(Path.Combine(d.FullName, "Assets")) || Directory.Exists(Path.Combine(d.FullName, "data")))
                    return Path.Combine(d.FullName, "data", "avatar", "inbox");
            }
            return Path.GetFullPath(Path.Combine(Application.dataPath, "..", "data", "avatar", "inbox"));
        }

        void Update()
        {
            if (Time.time < _next) return;
            _next = Time.time + pollSeconds;
            if (voice != null && voice.Busy) return;  // 読み上げ中は次を待つ
            string file;
            try
            {
                file = Directory.Exists(_dir)
                    ? Directory.GetFiles(_dir, "*.json").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).FirstOrDefault()
                    : null;
            }
            catch (Exception) { return; }
            if (file == null) return;

            Command c = null;
            try
            {
                c = JsonUtility.FromJson<Command>(File.ReadAllText(file, System.Text.Encoding.UTF8));
            }
            catch (IOException) { return; }  // 書き込み中なら次の回に
            catch (Exception e) { Debug.LogWarning($"[SRDViewer] 指示のファイルが読めません: {file}: {e.Message}"); }
            try { File.Delete(file); } catch (Exception) { }
            if (c == null || avatar == null) return;
            var say = string.IsNullOrEmpty(c.say) ? null : c.say;
            avatar.Apply(c.state, say, c.duration);
            if (c.speak && say != null && voice != null) voice.Speak(say);
            _next = Time.time + 1f;  // 吹き出しを読む間を空ける
        }
    }
}
