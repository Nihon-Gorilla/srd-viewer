using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// 本体（local-companion）でメインのキャラが変わったら、そのキャラの VRM を本体から受け取って着せ替える。
    /// VRM は本体の /vrm-assets/... から落とし、persistentDataPath/vrm-cache に置く（リポジトリにもビルドにも入らない）。
    /// 大きさが同じなら落とし直さない。
    /// </summary>
    public class RikoCast : MonoBehaviour
    {
        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        string _want, _busy;

        string CacheDir => Path.Combine(Application.persistentDataPath, "vrm-cache");

        /// <summary>baseUrl: 本体（http://127.0.0.1:8795）、model: /vrm-assets/xxx.vrm、name: xxx.vrm、who: キャラの名前</summary>
        public async void Want(string baseUrl, string model, string name, string who)
        {
            if (string.IsNullOrEmpty(model) || string.IsNullOrEmpty(name)) return;
            // ファイル名は vrm-cache の中に置ける普通の名前だけ（../ や区切り文字は受けない）
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[^\\/:*?""<>|]{1,120}\.vrm$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) || name.StartsWith("."))
            { Debug.LogWarning($"[RikoCast] VRM の名前が変なので受け取らない: {name}"); return; }
            _want = name;
            if (_busy == name) return;
            var lib = FindAnyObjectByType<ModelLibrary>();
            var vm = FindAnyObjectByType<VrmModels>();
            if (lib == null || vm == null) return;
            if (lib.CurrentName == name) return;
            _busy = name;
            try
            {
                var path = await Fetch(baseUrl.TrimEnd('/') + model, name);
                if (path == null || _want != name) return;
                while (!lib.Listed) await Task.Yield();   // 一覧ができるのを待つ
                lib.AddExtra(vm, vm.AddFile(path));
                Debug.Log($"[RikoCast] {who} を呼ぶ（{name}）");
                await lib.Show(name);
            }
            finally { if (_busy == name) _busy = null; }
        }

        async Task<string> Fetch(string url, string name)
        {
            Directory.CreateDirectory(CacheDir);
            var path = Path.Combine(CacheDir, Path.GetFileName(name));
            try
            {
                using (var head = await Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url)))
                {
                    var len = head.Content.Headers.ContentLength;
                    if (File.Exists(path) && (len == null || new FileInfo(path).Length == len)) return path;
                }
                var bytes = await Http.GetByteArrayAsync(url);
                var tmp = path + ".part";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                Debug.Log($"[RikoCast] VRM を受け取った {name}（{bytes.Length / 1048576f:F1} MB）");
                return path;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[RikoCast] VRM を受け取れない {url}: {e.Message}");
                return File.Exists(path) ? path : null;
            }
        }
    }
}
