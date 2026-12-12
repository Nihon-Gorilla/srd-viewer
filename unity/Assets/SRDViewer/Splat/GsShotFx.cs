using System.Globalization;
using GaussianSplatting.Runtime;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// GS ならではの見せ方（収録の台本 ShotDirector の "send": "GsFx:…" から使う。手で試すなら Inspector の右クリックメニュー）。
    ///
    ///   "GsFx:materialize:3"   粒が点から膨らんで、3 秒でキャラになる（最初は点の雲）
    ///   "GsFx:scan:3"          下から上へ 3 秒で組み上がる（切り抜きの箱を上へ伸ばす）
    ///   "GsFx:points:2"        2 秒だけ粒の中心を点で見せる（0 なら splats まで）
    ///   "GsFx:boxes:2"         2 秒だけ粒の楕円を箱で見せる（「中身は何十万個の粒」）
    ///   "GsFx:splats"          ふつうの表示に戻す
    ///   "GsFx:scale:0.3:1.5"   粒の大きさを 1.5 秒で 0.3 倍へ（1 で元。小さくすると点描、大きくするとふんわり）
    ///   "GsFx:opacity:0:1"     不透明度を 1 秒で 0 へ（消える）
    ///   "GsFx:reset"           全部元に戻す
    ///
    /// DisplayVolume に自動で付く（ShotDirector の BroadcastMessage が届くように同じ GameObject）。
    /// </summary>
    public class GsShotFx : MonoBehaviour
    {
        [Tooltip("materialize の始まりの粒の大きさ（元を 1 として）")]
        public float startScale = 0.02f;
        [Tooltip("boxes の間の粒の大きさ（縮めると箱が 1 つずつ離れて見える）")]
        public float boxScale = 0.45f;

        GaussianSplatRenderer _r;
        float _scale = 1f, _scaleFrom = 1f, _scaleTo = 1f, _scaleT0, _scaleDur;
        float _op = 1f, _opFrom = 1f, _opTo = 1f, _opT0, _opDur;
        float _modeUntil = -1;
        bool _restoreScale;
        float _scanT0 = -1, _scanDur;
        GaussianCutout _cut;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            var v = FindFirstObjectByType<DisplayVolume>();
            if (v != null && v.GetComponent<GsShotFx>() == null) v.gameObject.AddComponent<GsShotFx>();
        }

        void OnEnable() => SplatModels.Created += OnCreated;
        void OnDisable() => SplatModels.Created -= OnCreated;

        void OnCreated(GaussianSplatRenderer r, string name)
        {
            _r = r;
            Debug.Log($"[SRDViewer] GS: {name}（{(r.m_Asset != null ? r.m_Asset.splatCount : 0):N0} 個の粒）");
        }

        GaussianSplatRenderer Target()
        {
            if (_r != null && _r.isActiveAndEnabled) return _r;
            foreach (var r in GetComponentsInChildren<GaussianSplatRenderer>())
                if (r.isActiveAndEnabled) return _r = r;
            return _r = null;
        }

        /// <summary>ShotDirector の "send": "GsFx:命令:数:数" から呼ばれる。</summary>
        public void GsFx(string cmd)
        {
            var p = (cmd ?? "").Split(':');
            float N(int i, float d) =>
                i < p.Length && float.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : d;
            var r = Target();
            if (r == null) { Debug.LogWarning("[SRDViewer] GsFx: GS が表示されていません"); return; }
            var now = Time.time;
            switch (p[0].Trim().ToLowerInvariant())
            {
                case "materialize":
                {
                    var dur = N(1, 3f);
                    _scale = _scaleFrom = startScale; _scaleTo = 1f; _scaleT0 = now; _scaleDur = dur;
                    _op = _opFrom = 0.15f; _opTo = 1f; _opT0 = now; _opDur = dur * 0.5f;
                    r.m_RenderMode = GaussianSplatRenderer.RenderMode.Splats;
                    break;
                }
                case "scan":
                    _scanT0 = now;
                    _scanDur = Mathf.Max(0.1f, N(1, 3f));
                    break;
                case "points":
                    r.m_RenderMode = GaussianSplatRenderer.RenderMode.DebugPoints;
                    _modeUntil = N(1, 0f) > 0 ? now + N(1, 0f) : -1;
                    break;
                case "boxes":
                    r.m_RenderMode = GaussianSplatRenderer.RenderMode.DebugBoxes;
                    _modeUntil = N(1, 0f) > 0 ? now + N(1, 0f) : -1;
                    _scaleFrom = _scale; _scaleTo = boxScale; _scaleT0 = now; _scaleDur = 0.5f;
                    _restoreScale = true;
                    break;
                case "splats":
                    BackToSplats(r, now);
                    break;
                case "scale":
                    _scaleFrom = _scale; _scaleTo = N(1, 1f); _scaleT0 = now; _scaleDur = N(2, 0f);
                    break;
                case "opacity":
                    _opFrom = _op; _opTo = N(1, 1f); _opT0 = now; _opDur = N(2, 0f);
                    break;
                case "reset":
                    _scale = _scaleFrom = _scaleTo = 1f; _scaleDur = 0;
                    _op = _opFrom = _opTo = 1f; _opDur = 0;
                    _modeUntil = -1; _scanT0 = -1; _restoreScale = false;
                    r.m_RenderMode = GaussianSplatRenderer.RenderMode.Splats;
                    break;
                default:
                    Debug.LogWarning($"[SRDViewer] GsFx: 知らない命令 {cmd}");
                    return;
            }
            Apply(r);  // 同じコマから効かせる
        }

        static float Ease(float t0, float dur, float now)
        {
            if (dur <= 0) return 1f;
            var k = Mathf.Clamp01((now - t0) / dur);
            return k * k * (3 - 2 * k);
        }

        void Update()
        {
            var r = Target();
            if (r != null) Apply(r);
        }

        void Apply(GaussianSplatRenderer r)
        {
            var now = Time.time;
            // materialize は小さい所から急に膨らみすぎないよう、大きさは 2 乗で
            var ks = Ease(_scaleT0, _scaleDur, now);
            _scale = Mathf.Lerp(_scaleFrom, _scaleTo, _scaleFrom < _scaleTo ? ks * ks : ks);
            _op = Mathf.Lerp(_opFrom, _opTo, Ease(_opT0, _opDur, now));
            r.m_SplatScale = _scale;
            r.m_OpacityScale = _op;
            if (_modeUntil > 0 && now >= _modeUntil) BackToSplats(r, now);
            Scan(r, now);
        }

        void BackToSplats(GaussianSplatRenderer r, float now)
        {
            r.m_RenderMode = GaussianSplatRenderer.RenderMode.Splats;
            _modeUntil = -1;
            if (!_restoreScale) return;
            // 縮めた粒を元の大きさへ戻す（膨らみながらキャラに戻る）
            _restoreScale = false;
            _scaleFrom = _scale; _scaleTo = 1f; _scaleT0 = now; _scaleDur = 0.8f;
        }

        void Scan(GaussianSplatRenderer r, float now)
        {
            if (_scanT0 < 0)
            {
                if (_cut != null && _cut.gameObject.activeSelf) _cut.gameObject.SetActive(false);
                return;
            }
            if (r.m_Asset == null) return;
            if (_cut == null || _cut.transform.parent != r.transform)
            {
                if (_cut != null) Destroy(_cut.gameObject);
                var go = new GameObject("GsFx Scan");
                go.transform.SetParent(r.transform, false);
                _cut = go.AddComponent<GaussianCutout>();
                _cut.m_Type = GaussianCutout.Type.Box;
            }
            if (!_cut.gameObject.activeSelf) _cut.gameObject.SetActive(true);
            if (r.m_Cutouts == null || System.Array.IndexOf(r.m_Cutouts, _cut) < 0)
                r.m_Cutouts = new[] { _cut };

            // 粒の範囲（asset の座標）の下から k の高さまでを残す
            var min = r.m_Asset.boundsMin;
            var max = r.m_Asset.boundsMax;
            var size = max - min;
            var k = Mathf.Clamp01((now - _scanT0) / _scanDur);
            var h = Mathf.Max(size.y * k, 1e-4f);
            _cut.transform.localPosition = new Vector3((min.x + max.x) / 2, min.y + h / 2, (min.z + max.z) / 2);
            _cut.transform.localRotation = Quaternion.identity;
            _cut.transform.localScale = new Vector3(size.x * 0.75f, h / 2, size.z * 0.75f);  // 箱は -1〜1 なので半分の大きさ
            if (k >= 1f)
            {
                // 組み上がったら切り抜きを外す
                _scanT0 = -1;
                r.m_Cutouts = new GaussianCutout[0];
                _cut.gameObject.SetActive(false);
            }
        }

        [ContextMenu("試す: materialize")] void TryMaterialize() => GsFx("materialize:3");
        [ContextMenu("試す: scan")] void TryScan() => GsFx("scan:3");
        [ContextMenu("試す: boxes")] void TryBoxes() => GsFx("boxes:2");
        [ContextMenu("試す: reset")] void TryReset() => GsFx("reset");
    }
}
