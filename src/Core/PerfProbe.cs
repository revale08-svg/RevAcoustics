using System;
using System.Diagnostics;
using System.Globalization;

namespace Revale.Acoustics
{
    /// <summary>Zero-alloc stopwatch probe (Begin/End) with EMA, peak, and a 64-sample ring for p95.</summary>
    public sealed class PerfProbe
    {
        public const int RingSize = 64;
        static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

        readonly float[] _ring = new float[RingSize];
        readonly float[] _sortScratch = new float[RingSize];
        int _ringCount;
        int _ringPos;
        long _start;

        public string Name { get; private set; }
        public long Samples { get; private set; }
        public float LastMs { get; private set; }
        public float AvgMs { get; private set; }
        public float PeakMs { get; private set; }

        public PerfProbe(string name)
        {
            Name = name ?? "probe";
        }

        public void Begin()
        {
            _start = Stopwatch.GetTimestamp();
        }

        public void End()
        {
            if (_start == 0L) return;
            float ms = (float)((Stopwatch.GetTimestamp() - _start) * TicksToMs);
            _start = 0L;
            Record(ms);
        }

        public void Record(float ms)
        {
            if (float.IsNaN(ms) || float.IsInfinity(ms) || ms < 0f) return;
            LastMs = ms;
            AvgMs = Samples == 0L ? ms : AvgMs + (ms - AvgMs) * 0.05f;
            if (ms > PeakMs) PeakMs = ms;
            Samples++;
            _ring[_ringPos] = ms;
            _ringPos = (_ringPos + 1) % RingSize;
            if (_ringCount < RingSize) _ringCount++;
        }

        public float P95Ms
        {
            get
            {
                int n = _ringCount;
                if (n == 0) return 0f;
                Array.Copy(_ring, _sortScratch, n);
                // insertion sort (n <= 64, no allocation)
                for (int i = 1; i < n; i++)
                {
                    float key = _sortScratch[i];
                    int j = i - 1;
                    while (j >= 0 && _sortScratch[j] > key)
                    {
                        _sortScratch[j + 1] = _sortScratch[j];
                        j--;
                    }

                    _sortScratch[j + 1] = key;
                }

                int idx = (int)Math.Ceiling(0.95 * n) - 1;
                if (idx < 0) idx = 0;
                if (idx >= n) idx = n - 1;
                return _sortScratch[idx];
            }
        }

        public void Reset()
        {
            Samples = 0L;
            LastMs = AvgMs = PeakMs = 0f;
            _ringCount = 0;
            _ringPos = 0;
            _start = 0L;
        }

        /// <summary>Diagnostic string (allocates; call from /ra status or the 60 s log flush only).</summary>
        public string FormatSummary()
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            return Name + ": n=" + Samples.ToString(ci) + " last=" + LastMs.ToString("0.000", ci)
                + "ms avg=" + AvgMs.ToString("0.000", ci) + "ms p95=" + P95Ms.ToString("0.000", ci)
                + "ms peak=" + PeakMs.ToString("0.000", ci) + "ms";
        }
    }
}
