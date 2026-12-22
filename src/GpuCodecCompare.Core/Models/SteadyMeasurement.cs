namespace GpuCodecCompare.Core.Models;

/// <summary>Decide when to stop a running workload, without a fixed measurement deadline.</summary>
public sealed class SteadyMeasurement(bool precise, bool watchPower, bool watchFrames = true)
{
    private readonly object _sync = new();
    private readonly List<double> _fps = [];
    private readonly List<double> _watts = [];
    private long _frames;
    private double _seconds;
    private double _sum;
    private int _count;
    private int _missing;
    private int _passes;
    private bool _powerUnavailable;
    // In the capacity phase only the per-stream target matters.
    public double MinimumSeconds { get; init; }
    public int? CapacityTarget { get; init; }
    internal Func<LoadPoint, bool>? OnCapacityStep { get; init; }
    private bool? _lastPass;
    public Action<string>? Progress { get; init; }
    public bool RestartRequested { get; private set; }
    public int Restarts { get; private set; }
    public void Restart()
    {
        lock (_sync)
        {
            _watts.Clear();
            _count = 0;
            _sum = 0;
        }
        _fps.Clear();
        _frames = 0;
        _seconds = 0;
        _passes = 0;
        Complete = false;
        _lastPass = null;
        RestartRequested = false;
        Restarts++;
    }

    // A sustained step after warm-up should not bias the final mean.
    private static bool Shifted(List<double> values)
    {
        if (values.Count < 8) return false;
        double recent = values.TakeLast(4).Average();
        double early = values.Take(4).Average();
        return recent > 0 && Math.Abs(early - recent) > recent * 0.10 &&
            values.TakeLast(4).All(v => Math.Abs(v - recent) < recent * 0.1);
    }

    public bool Complete { get; private set; }
    public bool PowerUnavailable { get { lock (_sync) return _powerUnavailable; } }

    // Called by the sampler, once per read. Missing sensors must not block frame measurement.
    public void RecordPower(double watts)
    {
        lock (_sync)
        {
            if (_powerUnavailable) return;
            if (!double.IsFinite(watts) || watts <= 0)
            {
                if (++_missing >= 15) _powerUnavailable = true;
                return;
            }
            _missing = 0;
            _sum += watts;
            _count++;
        }
    }

    public void DisablePower()
    {
        lock (_sync) _powerUnavailable = true;
    }

    // A bucket is at least one second long. Compare successive halves and the
    // dispersion of bucket means. More buckets reduce the effect of short bursts.
    private static bool Stable(List<double> values, double relative, double floor)
    {
        int n = values.Count;
        double mean = values.Average();
        double tolerance = Math.Max(floor, mean * relative);
        double drift = Math.Abs(values.Take(n / 2).Average() - values.Skip(n / 2).Average());
        double scatter = Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (n * (n - 1.0)));
        return mean > 0 && drift <= tolerance && scatter <= tolerance;
    }

    public bool Observe(double elapsed, long frames, double? slowestFps = null)
    {
        if (Complete || elapsed - _seconds < 1) return Complete;
        if (watchFrames) _fps.Add((frames - _frames) / (elapsed - _seconds));
        _seconds = elapsed;
        _frames = frames;
        int min = precise ? 6 : 4;
        if (CapacityTarget is int target && slowestFps is double rate)
        {
            bool pass = rate >= target;
            _passes = _lastPass == pass ? _passes + 1 : 1;
            _lastPass = pass;
            Progress?.Invoke($"最慢 {rate:F1} FPS\n目标 {target} FPS");
            // Recheck near the boundary. Do not wait for watts at each step.
            int confirmations = precise || Math.Abs(rate - target) < target * 0.05 ? 4 : 2;
            return Complete = _passes >= confirmations;
        }
        bool powerReady;
        bool sampled;
        lock (_sync)
        {
            sampled = _count >= 1;
            if (sampled) _watts.Add(_sum / _count);
            _sum = 0;
            _count = 0;
            RestartRequested = Shifted(_fps) || (watchPower && !_powerUnavailable && Shifted(_watts));
            if (RestartRequested) return false;
            powerReady = !watchPower || _powerUnavailable ||
                (sampled && _watts.Count >= min &&
                 Stable(_watts, precise ? 0.025 : 0.05, precise ? 0.05 : 0.1));
        }
        bool fpsReady = !watchFrames || _fps.Count >= min && frames > 0 && _fps[^1] > 0 &&
            Stable(_fps, precise ? 0.02 : 0.04, 0);
        // A slow sensor may emit a good reading only every few seconds.
        if (fpsReady && powerReady) _passes++;
        else if (!fpsReady || sampled) _passes = 0;
        Progress?.Invoke($"{elapsed:F0} 秒 · {frames / elapsed:F0} FPS\n" +
            (!powerReady ? "功耗采样中" : !fpsReady ? "帧率采样中" : "复核稳定性"));
        return Complete = elapsed >= MinimumSeconds && _passes >= 2;
    }
}
