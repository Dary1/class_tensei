using System;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Profiling;

namespace Tensei.Cabinet.App
{
    /// <summary>
    /// 24-hour-operation telemetry: frame time (avg/max/p99 per window), managed and native memory, GC counts.
    /// Sampled every 10 s into an optional CSV (--tensei-metrics) and snapshotted per wave for the soak test.
    /// </summary>
    public sealed class Metrics
    {
        readonly string _csv;
        readonly StringBuilder _pending = new StringBuilder();
        readonly float[] _window = new float[1200];
        int _n;
        float _sum, _max, _windowStart = -1;
        public float LastAvgMs, LastMaxMs, LastP99Ms;
        public readonly JArray Waves = new JArray();
        float _waveStart;
        double _waveSum; int _waveFrames; float _waveMax;

        public Metrics(string csvPath)
        {
            _csv = csvPath;
            if (!string.IsNullOrEmpty(_csv))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_csv)));
                File.WriteAllText(_csv, "t_s,frames,avg_ms,p99_ms,max_ms,mono_used_mb,mono_heap_mb,total_alloc_mb,total_reserved_mb,gc0,gc1,gc2\n");
            }
        }

        public void Frame(float dt, float now)
        {
            if (_windowStart < 0) _windowStart = now;
            float ms = dt * 1000f;
            if (_n < _window.Length) _window[_n++] = ms;
            _sum += ms; if (ms > _max) _max = ms;
            _waveSum += ms; _waveFrames++; if (ms > _waveMax) _waveMax = ms;
            if (now - _windowStart >= 10f) Sample(now);
        }

        void Sample(float now)
        {
            if (_n > 0)
            {
                LastAvgMs = _sum / _n; LastMaxMs = _max;
                Array.Sort(_window, 0, _n);
                LastP99Ms = _window[Math.Min(_n - 1, (int)(_n * 0.99f))];
            }
            if (!string.IsNullOrEmpty(_csv))
            {
                _pending.AppendFormat(CultureInfo.InvariantCulture, "{0:F1},{1},{2:F2},{3:F2},{4:F2},{5:F2},{6:F2},{7:F2},{8:F2},{9},{10},{11}\n",
                    now, _n, LastAvgMs, LastP99Ms, LastMaxMs, Mb(Profiler.GetMonoUsedSizeLong()), Mb(Profiler.GetMonoHeapSizeLong()),
                    Mb(Profiler.GetTotalAllocatedMemoryLong()), Mb(Profiler.GetTotalReservedMemoryLong()),
                    GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
                Flush();
            }
            _n = 0; _sum = 0; _max = 0; _windowStart = now;
        }

        static double Mb(long b) => b / (1024.0 * 1024.0);

        public void Flush()
        {
            if (string.IsNullOrEmpty(_csv) || _pending.Length == 0) return;
            try { File.AppendAllText(_csv, _pending.ToString()); } catch (Exception e) { Debug.LogWarning("[tensei] metrics: " + e.Message); }
            _pending.Clear();
        }

        public void WaveStart() { _waveStart = Time.unscaledTime; _waveSum = 0; _waveFrames = 0; _waveMax = 0; }

        public void WaveEnd(int index)
        {
            Waves.Add(Snapshot(index));
            if (Waves.Count > 2000) Waves.RemoveAt(0);
        }

        public JObject Snapshot(int index) => new JObject
        {
            ["wave"] = index,
            ["t_s"] = Math.Round(Time.unscaledTime, 2),
            ["wave_s"] = Math.Round(Time.unscaledTime - _waveStart, 2),
            ["frames"] = _waveFrames,
            ["avg_ms"] = _waveFrames > 0 ? Math.Round(_waveSum / _waveFrames, 3) : 0,
            ["max_ms"] = Math.Round(_waveMax, 2),
            ["mono_used_mb"] = Math.Round(Mb(Profiler.GetMonoUsedSizeLong()), 2),
            ["mono_heap_mb"] = Math.Round(Mb(Profiler.GetMonoHeapSizeLong()), 2),
            ["total_alloc_mb"] = Math.Round(Mb(Profiler.GetTotalAllocatedMemoryLong()), 2),
            ["total_reserved_mb"] = Math.Round(Mb(Profiler.GetTotalReservedMemoryLong()), 2),
            ["gc0"] = GC.CollectionCount(0),
            ["objects"] = UnityEngine.Object.FindObjectsByType<UnityEngine.GameObject>().Length,
        };

        public string Summary() =>
            $"frame avg {LastAvgMs:F1} ms p99 {LastP99Ms:F1} max {LastMaxMs:F1}  mono {Mb(Profiler.GetMonoUsedSizeLong()):F1} MB  native {Mb(Profiler.GetTotalAllocatedMemoryLong()):F1} MB  gc0 {GC.CollectionCount(0)}";
    }
}
