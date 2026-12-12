using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UniVRM10;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// .vrm（VRM 0.x / 1.0）を ModelLibrary の N / P の一覧に足す。探す場所:
    ///   起動引数 -models のフォルダ。無ければ「ドキュメント\SRDViewer\Models」と StreamingAssets/Models（古いビルド用）。
    /// VRM はリポジトリにもビルドにも入れない。サンプルの 3 人は GitHub の Releases（tools/get-samples.ps1 で落とす）、
    /// ほかは自分で Models に置くか、本体（local-companion）から受け取る（RikoCast）。
    /// 読み込んだ体には VrmRig を付け、アバターの状態に合わせて骨・表情を動かす。
    /// VRM は +Z を向いているので、見ている人（-Z の側）の方へ 180° 回して置く。
    /// </summary>
    public class VrmModels : MonoBehaviour, IExtraModelsAsync
    {
        readonly List<string> _files = new List<string>();

        void Awake()
        {
            var args = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(args, "-models");
            var dirs = i >= 0 && i + 1 < args.Length ? new[] { args[i + 1] }
                     : new[] { UserDir, Path.Combine(Application.streamingAssetsPath, "Models") };
            foreach (var dir in dirs)
                if (Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "*.vrm").OrderBy(f => f)) AddFile(f);
            if (_files.Count == 0)
                Debug.Log($"[SRDViewer] VRM がありません。サンプルの 3 人は tools/get-samples.ps1 で {UserDir} に落とせます");
        }

        /// <summary>自分で VRM を足すフォルダ（ドキュメント\SRDViewer\Models）。</summary>
        public static string UserDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SRDViewer", "Models");

        public int Count => _files.Count;

        /// <summary>あとから .vrm を足す（本体から受け取ったキャラなど）。すでにあればその番号を返す。</summary>
        public int AddFile(string path)
        {
            var i = _files.FindIndex(f => string.Equals(Path.GetFileName(f), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase));
            if (i >= 0) { _files[i] = path; return i; }
            _files.Add(path);
            return _files.Count - 1;
        }
        public string Name(int index) => Path.GetFileName(_files[index]);
        public Bounds Create(int index, Transform parent) => throw new NotSupportedException("CreateAsync を使う");

        [Tooltip("箱に収める時の横幅（身長に対する割合）。T ポーズで広げた腕の幅で小さくならないように")]
        public float fitWidth = 0.4f;

        /// <summary>
        /// UniVRM は glTF の alphaMode MASK（切り抜き）を URP/Lit の「半透明＋切り抜き」で作る。
        /// 半透明は奥行きを書かないので、髪や顔の奥が透けて見える。three-vrm と同じく「不透明＋切り抜き」に直す。
        /// </summary>
        static void MaskToCutout(GameObject root)
        {
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            foreach (var m in r.sharedMaterials)
            {
                if (m == null || m.shader == null || m.shader.name != "Universal Render Pipeline/Lit") continue;
                if (!m.HasProperty("_AlphaClip") || m.GetFloat("_AlphaClip") < 0.5f || m.GetFloat("_Surface") < 0.5f) continue;
                m.SetFloat("_Surface", 0);
                m.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
                m.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                m.EnableKeyword("_ALPHATEST_ON");
                m.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
                m.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.Zero);
                if (m.HasProperty("_SrcBlendAlpha")) m.SetFloat("_SrcBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
                if (m.HasProperty("_DstBlendAlpha")) m.SetFloat("_DstBlendAlpha", (float)UnityEngine.Rendering.BlendMode.Zero);
                m.SetFloat("_ZWrite", 1);
                m.SetShaderPassEnabled("DepthOnly", true);
                m.SetShaderPassEnabled("ShadowCaster", true);
                m.SetOverrideTag("RenderType", "TransparentCutout");
                m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.AlphaTest;
            }
        }

        public async Task<Bounds?> CreateAsync(int index, Transform parent)
        {
            Vrm10Instance vrm;
            try
            {
                // ControlRig: 骨の向きをそろえた操作用の骨（VrmRig が動かす）
                vrm = await Vrm10.LoadPathAsync(_files[index], canLoadVrm0X: true,
                                                controlRigGenerationOption: ControlRigGenerationOption.Generate);
            }
            catch (Exception e)
            {
                Debug.LogError($"[SRDViewer] VRM を読めません: {_files[index]}: {e.Message}");
                return null;
            }
            if (vrm == null) return null;
            if (parent == null)  // 読み込み中に別のモデルに切り替わった
            {
                Destroy(vrm.gameObject);
                return null;
            }
            MaskToCutout(vrm.gameObject);
            vrm.transform.SetParent(parent, false);
            vrm.transform.localPosition = Vector3.zero;
            vrm.transform.localRotation = Quaternion.Euler(0, 180, 0);
            vrm.gameObject.AddComponent<VrmRig>();

            // 範囲（parent のローカル）: 高さで収める。T ポーズの腕の幅は数えない
            var rs = vrm.GetComponentsInChildren<Renderer>();
            if (rs.Length == 0) return null;
            var wb = rs[0].bounds;
            foreach (var r in rs) wb.Encapsulate(r.bounds);
            var lo = parent.InverseTransformPoint(wb.min);
            var hi = parent.InverseTransformPoint(wb.max);
            var b = new Bounds();
            b.SetMinMax(Vector3.Min(lo, hi), Vector3.Max(lo, hi));
            var height = b.size.y;
            var c = b.center;
            b.size = new Vector3(Mathf.Min(b.size.x, height * fitWidth), height, Mathf.Min(b.size.z, height * fitWidth));
            b.center = c;
            return b;
        }
    }
}
