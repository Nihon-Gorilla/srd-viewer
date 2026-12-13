using System.Collections.Generic;
using System.Linq;
using System.Text;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;

namespace SRDMaps
{
    /// <summary>
    /// 確認用（-maps-probe）: 遅いフレームで、どの処理が時間を食ったかを Player.log に出す。
    /// 使える計測点を全部記録し、1 フレームが閾値を超えたら上位を並べる（入れ子は重複して数える）。
    /// </summary>
    public class FrameProbe : MonoBehaviour
    {
        readonly List<(string name, ProfilerRecorder rec)> _recs = new List<(string, ProfilerRecorder)>();
        float _thresholdMs = 60;
        int _frames, _slow;
        double _sumMs;
        float _summaryAt;
        readonly Dictionary<string, double> _slowTotals = new Dictionary<string, double>();

        public static void Attach(GameObject go)
        {
            if (!MapsBoot.Has("-maps-probe")) return;
            go.AddComponent<FrameProbe>();
        }

        void Start()
        {
            Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            var handles = new List<ProfilerRecorderHandle>();
            ProfilerRecorderHandle.GetAvailable(handles);
            foreach (var h in handles)
            {
                var d = ProfilerRecorderHandle.GetDescription(h);
                if (d.UnitType != ProfilerMarkerDataUnit.TimeNanoseconds) continue;
                var cat = d.Category.Name;
                if (cat == "Profiler" || cat == "Editor") continue;
                var r = ProfilerRecorder.StartNew(d.Category, d.Name, 1);
                _recs.Add((cat + "/" + d.Name, r));
            }
            Debug.Log($"[Probe] 計測点 {_recs.Count} 個（{handles.Count} 個中）");
            _summaryAt = Time.unscaledTime + 10;
        }

        void LateUpdate()
        {
            var ms = Time.unscaledDeltaTime * 1000;
            _frames++; _sumMs += ms;
            if (ms > _thresholdMs && Time.frameCount > 30)
            {
                _slow++;
                var top = new List<(string, double)>();
                foreach (var (n, r) in _recs)
                {
                    if (!r.Valid) continue;
                    var v = r.LastValue / 1e6;
                    if (v < 2) continue;
                    top.Add((n, v));
                    _slowTotals[n] = (_slowTotals.TryGetValue(n, out var t) ? t : 0) + v;
                }
                var sb = new StringBuilder($"[Probe] 遅いフレーム {ms:F0}ms:");
                foreach (var (n, v) in top.OrderByDescending(x => x.Item2).Take(18)) sb.Append($"\n  {v,7:F1} {n}");
                Debug.Log(sb.ToString());
            }
            if (Time.unscaledTime >= _summaryAt)
            {
                _summaryAt = Time.unscaledTime + 10;
                var sb = new StringBuilder($"[Probe] 10 秒: {_frames} フレーム 平均 {_sumMs / Mathf.Max(1, _frames):F1}ms 遅い {_slow} 回");
                foreach (var kv in _slowTotals.OrderByDescending(k => k.Value).Take(15)) sb.Append($"\n  {kv.Value,8:F0} {kv.Key}");
                Debug.Log(sb.ToString());
                _frames = 0; _sumMs = 0; _slow = 0; _slowTotals.Clear();
            }
        }

        void OnDestroy() { foreach (var (_, r) in _recs) r.Dispose(); }
    }
}
