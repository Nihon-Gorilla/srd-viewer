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
        [Tooltip("起動時に開くファイル名（空なら前回最後に見ていたモデル、無ければ一覧の先頭）")]
        public string startModel = "";

        readonly List<string> _files = new List<string>();
        readonly List<(IExtraModels src, int index)> _extras = new List<(IExtraModels, int)>();
        int Total => _files.Count + _extras.Count;
        int _index = -1;
        GltfImport _current;
        bool _loading;

        public string CurrentName => _index < 0 || _index >= Total ? ""
            : _index < _files.Count ? Path.GetFileName(_files[_index])
            : _extras[_index - _files.Count].src.Name(_extras[_index - _files.Count].index);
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
            foreach (var src in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None).OfType<IExtraModels>())
                for (var i = 0; i < src.Count; i++) _extras.Add((src, i));
            Listed = true;
            // 外からキャラが届く作り（RikoLink）なら、最初は何も出さずに少し待つ（別の子が一瞬立たないように）
            var until = Time.realtimeSinceStartup + HoldStartSeconds;
            while (_index < 0 && Time.realtimeSinceStartup < until) await Task.Yield();
            while (_loading) await Task.Yield();
            if (_index >= 0) { Started = true; return; }
            if (Total == 0)
            {
                Debug.LogWarning($"[SRDViewer] モデルがありません: {dir}");
                Started = true;   // あとから AddExtra で足せる
                return;
            }
            var want = ArgValue("-model") ?? (string.IsNullOrEmpty(startModel) ? PlayerPrefs.GetString(LastKey, "") : startModel); // -model <名前> で最初に出すモデルを選ぶ
            var start = _files.FindIndex(f => Path.GetFileName(f) == want);
            if (start < 0)
            {
                var e = _extras.FindIndex(x => x.src.Name(x.index) == want);
                if (e >= 0) start = _files.Count + e;
            }
            await Show(Math.Max(start, 0));
            Started = true;
        }

        /// <summary>起動時に、外からモデルが届くのを待つ秒数（RikoLink が本体につなぐ時に決める）。</summary>
        public static float HoldStartSeconds;

        /// <summary>一覧を作り終えたか（AddExtra・Show を呼んでよい）。</summary>
        public bool Listed { get; private set; }

        /// <summary>起動時の読み込みが済んだか（モデルが無くても済んだことにする）。</summary>
        public bool Started { get; private set; }

        async void Update()
        {
            if (_loading || Total < 2 || ViewerInput.Blocked) return;
            if (Input.GetKeyDown(KeyCode.N)) await Show((_index + 1) % Total);
            if (Input.GetKeyDown(KeyCode.P)) await Show((_index - 1 + Total) % Total);
        }

        public async Task Show(int index)
        {
            _loading = true;
            try
            {
                foreach (Transform child in modelRoot) Destroy(child.gameObject);
                _current?.Dispose();
                _current = null;

                if (index >= _files.Count)
                {
                    var (src, i) = _extras[index - _files.Count];
                    var h = new GameObject(src.Name(i)).transform;
                    h.SetParent(modelRoot, false);
                    if (src is IExtraModelsAsync async)
                    {
                        Bounds? b;
                        try { b = await async.CreateAsync(i, h); }
                        catch (Exception e)
                        {
                            Debug.LogError($"[SRDViewer] 読み込みに失敗: {src.Name(i)}: {e.Message}");
                            return;
                        }
                        if (h == null || h.childCount == 0)
                        {
                            Debug.LogError($"[SRDViewer] 読み込みに失敗: {src.Name(i)}");
                            return;
                        }
                        _index = index;
                        if (b.HasValue) volume.Fit(h, b.Value);
                        else volume.Fit(h);
                    }
                    else
                    {
                        var bounds = src.Create(i, h);
                        _index = index;
                        volume.Fit(h, bounds);
                    }
                    ModelLoaded?.Invoke(h.gameObject);
                    Remember();
                    return;
                }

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
                Remember();
            }
            finally
            {
                _loading = false;
            }
        }

        /// <summary>名前（ファイル名・拡張子なしの名前・GS などの名前）で探して表示する。見つからなければ false。</summary>
        public async Task<bool> Show(string name)
        {
            for (var i = 0; i < Total; i++)
            {
                var n = i < _files.Count ? Path.GetFileName(_files[i]) : _extras[i - _files.Count].src.Name(_extras[i - _files.Count].index);
                if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileNameWithoutExtension(n), name, StringComparison.OrdinalIgnoreCase))
                {
                    if (i != _index) await Show(i);
                    return true;
                }
            }
            Debug.LogWarning($"[SRDViewer] モデルが見つかりません: {name}");
            return false;
        }

        /// <summary>あとから足したモデルを一覧に入れる（すでにあれば何もしない）。</summary>
        public void AddExtra(IExtraModels src, int index)
        {
            if (!_extras.Contains((src, index))) _extras.Add((src, index));
        }

        /// <summary>起動時の読み込みが終わり、何か表示しているか。</summary>
        public bool Ready => _index >= 0 && !_loading;

        const string LastKey = "viewer.lastModel";

        void Remember()
        {
            Debug.Log($"[SRDViewer] {CurrentName}");
            PlayerPrefs.SetString(LastKey, CurrentName);
            PlayerPrefs.Save();
        }

        static string ArgValue(string name)
        {
            var args = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }
}
