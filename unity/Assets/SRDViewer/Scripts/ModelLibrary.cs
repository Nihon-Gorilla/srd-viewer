using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GLTFast;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// StreamingAssets/Models（または起動引数 -models &lt;dir&gt;）の .glb / .gltf を読み込んで、
    /// N / P で切り替える。読み込んだモデルは ModelRoot の下に置き、DisplayVolume に収まる大きさにする。
    /// </summary>
    public class ModelLibrary : MonoBehaviour
    {
        [Tooltip("モデルを置く親。回転・拡大は TurntableController がこの Transform に掛ける")]
        public Transform modelRoot;
        [Tooltip("表示の箱（空間再現ディスプレイの見える範囲に合わせる）")]
        public DisplayVolume volume;
        [Tooltip("起動時に開くファイル名（空なら一覧の先頭）")]
        public string startModel = "";

        readonly List<string> _files = new List<string>();
        int _index = -1;
        GltfImport _current;
        bool _loading;

        public string CurrentName => _index >= 0 ? Path.GetFileName(_files[_index]) : "";
        public event Action<GameObject> ModelLoaded;

        async void Start()
        {
            var dir = ArgValue("-models") ?? Path.Combine(Application.streamingAssetsPath, "Models");
            if (Directory.Exists(dir))
            {
                _files.AddRange(Directory.GetFiles(dir)
                    .Where(f => f.EndsWith(".glb", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f));
            }
            if (_files.Count == 0)
            {
                Debug.LogWarning($"[SRDViewer] モデルがありません: {dir}");
                return;
            }
            var start = _files.FindIndex(f => Path.GetFileName(f) == startModel);
            await Show(Math.Max(start, 0));
        }

        async void Update()
        {
            if (_loading || _files.Count < 2) return;
            if (Input.GetKeyDown(KeyCode.N)) await Show((_index + 1) % _files.Count);
            if (Input.GetKeyDown(KeyCode.P)) await Show((_index - 1 + _files.Count) % _files.Count);
        }

        public async Task Show(int index)
        {
            _loading = true;
            try
            {
                foreach (Transform child in modelRoot) Destroy(child.gameObject);
                _current?.Dispose();

                var path = _files[index];
                var holder = new GameObject(Path.GetFileNameWithoutExtension(path)).transform;
                holder.SetParent(modelRoot, false);

                _current = new GltfImport();
                if (!await _current.Load(new Uri(path).AbsoluteUri) || !await _current.InstantiateMainSceneAsync(holder))
                {
                    Debug.LogError($"[SRDViewer] 読み込みに失敗: {path}");
                    return;
                }
                _index = index;
                volume.Fit(holder);
                ModelLoaded?.Invoke(holder.gameObject);
                Debug.Log($"[SRDViewer] {CurrentName}");
            }
            finally
            {
                _loading = false;
            }
        }

        static string ArgValue(string name)
        {
            var args = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }
}
