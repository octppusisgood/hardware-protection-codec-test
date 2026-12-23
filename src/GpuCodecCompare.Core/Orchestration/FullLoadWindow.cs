using System.Diagnostics;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Orchestration;

// Each engine reports cumulative output frames on its own thread. Use one clock,
// one start barrier and one sampler, excluding startup and post-run validation.
internal sealed class FullLoadWindow(bool encode, bool decode, bool probe, bool precise,
    Func<IDisposable> sample, Action<string> progress, Func<double>? seconds = null) : IDisposable
{
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly long[] _frames = new long[2];
    private readonly double[] _last = [-1, -1];
    private readonly List<(double Time, long Enc, long Dec)> _points = [];
    private readonly System.Collections.Concurrent.ConcurrentQueue<double> _watts = new();
    private double? _ready;
    private double _nextUpdate;
    private IDisposable? _sampler;
    public bool Complete { get; private set; }
    public bool Stable { get; private set; }
    public double Seconds => _points.Count < 2 ? 0 : _points[^1].Time - _points[0].Time;
    public int Encoded => checked((int)(_points[^1].Enc - _points[0].Enc));
    public int Decoded => checked((int)(_points[^1].Dec - _points[0].Dec));

    public void RecordPower(double watts)
    {
        if (double.IsFinite(watts) && watts > 0) _watts.Enqueue(watts);
    }

    private bool IsStable()
    {
        var first = _points[0];
        var last = _points[^1];
        var middle = _points.MinBy(p => Math.Abs(p.Time - (first.Time + last.Time) / 2));
        double tolerance = precise ? 0.03 : 0.05;
        bool Steady(long a, long b, long c)
        {
            double before = (b - a) / (middle.Time - first.Time);
            double after = (c - b) / (last.Time - middle.Time);
            return before > 0 && Math.Abs(before - after) <= tolerance * before;
        }
        if (encode && !Steady(first.Enc, middle.Enc, last.Enc)) return false;
        if (decode && !Steady(first.Dec, middle.Dec, last.Dec)) return false;
        var w = _watts.ToArray();
        if (w.Length < 6) return true;
        double early = w.Take(w.Length / 2).Average();
        return Math.Abs(early - w.Skip(w.Length / 2).Average()) <= Math.Max(0.1, early * tolerance);
    }

    public bool Observe(bool encoder, long frames)
    {
        lock (_gate)
        {
            if (Complete) return true;
            int i = encoder ? 0 : 1;
            double now = seconds?.Invoke() ?? _clock.Elapsed.TotalSeconds;
            if (frames > _frames[i]) _last[i] = now;
            _frames[i] = frames;
            if ((encode && _frames[0] <= 0) || (decode && _frames[1] <= 0)) return false;
            _ready ??= now;
            int warmup = probe ? 1 : precise ? 10 : 5;
            int duration = probe ? (precise ? 5 : 3) : (precise ? 30 : 15);
            double sinceReady = now - _ready.Value;
            if (now >= _nextUpdate)
            {
                _nextUpdate = now + 1;
                progress(sinceReady < warmup ? $"共同预热 {sinceReady:F0}/{warmup} 秒"
                    : $"计时 {Seconds:F0}/{duration} 秒");
            }
            if (sinceReady < warmup) return false;
            // A stalled participant must never be credited with a completed joint run.
            if ((encode && now - _last[0] > 1.0) || (decode && now - _last[1] > 1.0)) return false;
            if (_points.Count == 0)
            {
                _points.Add((now, _frames[0], _frames[1]));
                _sampler = sample();
                return false;
            }
            if (now - _points[^1].Time < 0.25) return false;
            _points.Add((now, _frames[0], _frames[1]));
            if (Seconds < duration) return false;
            Stable = probe || IsStable();
            if (!Stable && Seconds < duration * 2) return false;
            Complete = true;
            Dispose();
            return true;
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _sampler, null)?.Dispose();
}

