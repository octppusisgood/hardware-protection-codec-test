namespace GpuCodecCompare.Core.Models;

/// <summary>Decide when a workload has enough samples to report throughput.</summary>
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
    internal Action<double>? FullLoadPower { get; init; }
    internal System.Collections.Concurrent.ConcurrentDictionary<int, byte> WorkerPids { get; init; } = new();
    internal Func<long, bool>? FullLoadObserver { get; init; }
    public int? RealtimeFps { get; init; }
    internal bool StopOnBacklog { get; init; }
    internal double? EarlyStopSeconds { get; private set; }
    public int WindowSeconds => precise ? 9 : 5;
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
        _batches.Clear();
        _checkpoints.Clear();
        ReachedLimit = false;
        VariationPercent = null;
        _batchBlocked = false;
        _batchStart = 0;
        _batchBase = 0;
        BatchFrames = _batchPasses = 0;
        FinishedEarly = false;
        Complete = false;
        MissedDeadline = false;
        _behindSince = EarlyStopSeconds = null;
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
            FullLoadPower?.Invoke(watts);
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

    // Basic throughput uses completed output frames, never the requested input rate.
    // Keep independent one-second statistics running for the conservative fallback.
    internal bool AdaptiveBasic { get; init; }
    internal bool FinishedEarly { get; private set; }
    internal double DiscardedSeconds { get; private set; }
    internal int BatchFrames { get; private set; }
    internal int BatchCount => _batches.Count;
    private readonly List<(double Seconds, long Frames)> _batches = [];
    // Only this early rebase may resume adaptive sampling. An ordinary
    // restart from the long-window check must keep using the full check.
    private bool _warmupShift;
    private double _batchStart;
    private long _batchBase;
    private int _batchPasses;
    private bool _batchBlocked;
    internal bool ReachedLimit { get; private set; }
    internal double? WarmupSeconds { get; set; }
    internal double? VariationPercent { get; private set; }
    internal int SourcePeriodFrames { get; set; }
    internal int SourceLoopFrames { get; set; }
    internal bool Periodic { get; private set; }
    internal string Outcome => !Complete ? "未完成" : ReachedLimit ? "达到上限，未确认稳定" :
        Periodic ? "整周期复核" : FinishedEarly ? "动态分批" : "完整稳态复核";
    private bool BasicOnly => AdaptiveBasic && watchFrames && !watchPower && CapacityTarget == null;
    private double BasicLimit => Math.Max(precise ? 20 : 10, MinimumSeconds + DiscardedSeconds);
    private double _lastOutput;
    private long _lastFrames;
    private int _gaps;
    private readonly HashSet<long> _checkpoints = [];

    // Some decoders deliver a burst at each repeated GOP. Use the source length
    // as a hint only after observing the same phase on three consecutive cycles.
    private bool FoundPeriod(double elapsed, long frames)
    {
        int period = SourcePeriodFrames;
        if (period <= 0 || Restarts != 0 || elapsed > 3.5 || frames <= _lastFrames) return false;
        double gap = elapsed - _lastOutput;
        long delta = frames - _lastFrames;
        _lastOutput = elapsed;
        _lastFrames = frames;
        if (gap >= 0.18) _gaps++;
        if (gap >= 0.18 && delta < period / 4) return false;
        _checkpoints.Add(frames);
        return _gaps >= 2 && elapsed >= 1.3 && _checkpoints.Contains(frames - period) &&
            _checkpoints.Contains(frames - 2 * period);
    }

    // A file boundary can introduce a pause every N bursts. Compare two equal
    // spans including that pause, and check the corresponding halves for drift.
    private bool MatchingLoops(long frames, double tolerance)
    {
        if (SourceLoopFrames <= 0 || frames != 2L * SourceLoopFrames) return false;
        long count = 0;
        double time = 0, firstHalf = 0, firstLoop = 0, thirdHalf = 0;
        foreach (var batch in _batches)
        {
            time += batch.Seconds;
            count += batch.Frames;
            if (2 * count == SourceLoopFrames) firstHalf = time;
            if (count == SourceLoopFrames) firstLoop = time;
            if (2 * count == 3L * SourceLoopFrames) thirdHalf = time;
        }
        static double Difference(double a, double b) => 2 * Math.Abs(a - b) / (a + b);
        return firstHalf > 0 && firstLoop > firstHalf && thirdHalf > firstLoop &&
            Difference(firstLoop, time - firstLoop) <= tolerance &&
            Difference(firstHalf, thirdHalf - firstLoop) <= 2 * tolerance &&
            Difference(firstLoop - firstHalf, time - thirdHalf) <= 2 * tolerance;
    }

    private bool PeriodReady(double elapsed, long frames)
    {
        if (frames <= _batchBase || frames % SourcePeriodFrames != 0 || elapsed <= _batchStart) return false;
        _batches.Add((elapsed - _batchStart, frames - _batchBase));
        _batchStart = elapsed;
        _batchBase = frames;
        BatchFrames = SourcePeriodFrames;
        int cycles = precise ? 9 : 6;
        double tolerance = precise ? 0.02 : 0.04;
        bool steady = BatchCount >= cycles - 1 && BatchesStable(elapsed, frames, tolerance);
        _batchPasses = steady ? _batchPasses + 1 : 0;
        Progress?.Invoke($"已测 {frames} 帧 · {frames / elapsed:F1} FPS\n整周期复核 · {BatchCount} 批");
        // With a short repeated clip, avoid finishing between two file boundaries.
        if (SourceLoopFrames > 0 && frames < 2L * SourceLoopFrames &&
            DiscardedSeconds + elapsed * (2L * SourceLoopFrames) / frames <= (precise ? 20 : 16))
            return false;
        return elapsed >= Math.Max(MinimumSeconds, precise ? 5 : 3) && BatchCount >= cycles &&
            (_batchPasses >= 2 || MatchingLoops(frames, tolerance));
    }

    private void RecordVariation(IEnumerable<double> rates)
    {
        var values = rates.ToArray();
        if (values.Length < 2) return;
        double mean = values.Average();
        if (mean > 0) VariationPercent = 100 * Math.Sqrt(values.Average(v => (v - mean) * (v - mean))) / mean;
    }

    private bool FinishBasic(bool timedOut)
    {
        ReachedLimit = timedOut;
        if (Periodic || (!timedOut && FinishedEarly) || _fps.Count < 2)
            RecordVariation(_batches.Select(b => b.Frames / b.Seconds));
        else RecordVariation(_fps);
        return Complete = true;
    }


    // A device may still be changing clocks after warm-up. Require three
    // consecutive batches at the new level before resetting both engine counters.
    private bool WarmupShifted(double elapsed, long frames)
    {
        if (Restarts != 0 || BatchCount < 5 || elapsed > 3) return false;
        double seconds = 0;
        long count = 0;
        foreach (var batch in _batches.TakeLast(3))
        {
            seconds += batch.Seconds;
            count += batch.Frames;
        }
        double recent = count / seconds;
        double earlier = (frames - count) / (elapsed - seconds);
        return Math.Abs(earlier - recent) > recent * 0.12 &&
            Math.Abs(frames / elapsed - recent) > recent * 0.04 &&
            _batches.TakeLast(3).All(b => Math.Abs(b.Frames / b.Seconds - recent) <= recent * 0.08);
    }

    // Progress packets have uneven durations. Compare throughput over actual
    // intervals and estimate scatter from each batch's excess or missing frames.
    private bool BatchesStable(double elapsed, long frames, double tolerance)
    {
        double rate = frames / elapsed;
        double firstSeconds = 0, squaredError = 0;
        long firstFrames = 0;
        double position = 0;
        foreach (var batch in _batches)
        {
            double error = batch.Frames - rate * batch.Seconds;
            squaredError += error * error;
            // Split at the batch boundary closest to half the elapsed time.
            if (position + batch.Seconds * 0.5 <= elapsed * 0.5)
            {
                firstSeconds += batch.Seconds;
                firstFrames += batch.Frames;
            }
            position += batch.Seconds;
        }
        double drift = Math.Abs(firstFrames / firstSeconds - (frames - firstFrames) / (elapsed - firstSeconds));
        double scatter = Math.Sqrt(squaredError * BatchCount / (BatchCount - 1)) / elapsed;
        var a = _batches[^2];
        var b = _batches[^1];
        double tail = (a.Frames + b.Frames) / (a.Seconds + b.Seconds);
        return drift <= rate * tolerance && scatter <= rate * tolerance &&
            Math.Abs(tail - rate) <= rate * tolerance * 2;
    }

    private bool BasicReady(double elapsed, long frames)
    {
        if (RestartRequested || watchPower || _batchBlocked || Restarts > (_warmupShift ? 1 : 0) ||
            elapsed >= (precise ? 7 : 5)) return false;
        double seconds = elapsed - _batchStart;
        long count = frames - _batchBase;
        if (seconds < 0.14 || count < 4) return false;

        // The first native callback may include the entire first second.
        bool nativeStart = BatchCount == 0 && seconds >= 1 && seconds <= 1.15;
        if (seconds > 0.75 && !nativeStart)
        {
            _batchBlocked = true;
            return false;
        }

        // About 150 ms of work plus four frames of headroom per batch.
        // Re-estimate only at boundaries; never move the goal during a batch.
        if (BatchFrames == 0) BatchFrames = FramesPerBatch(frames / elapsed);
        if (count < BatchFrames) return false;
        _batches.Add((seconds, count));
        _batchBase = frames;
        _batchStart = elapsed;
        double rate = frames / elapsed;
        BatchFrames = FramesPerBatch(rate);
        // A cold device can remain at a very steady low rate for the first second.
        // Require a further confirmation interval even without a detected shift.
        int batches = precise ? 15 : 8;
        double tolerance = precise ? 0.01 : 0.02;
        Progress?.Invoke($"已测 {frames} 帧 · {rate:F1} FPS\n{BatchCount} 批 · 每批约 {BatchFrames} 帧");

        if (WarmupShifted(elapsed, frames))
        {
            DiscardedSeconds += elapsed;
            _warmupShift = RestartRequested = true;
            return false;
        }
        bool steady = BatchCount >= batches - 2 && BatchesStable(elapsed, frames, tolerance);
        _batchPasses = steady ? _batchPasses + 1 : 0;
        return _batchPasses >= 3 && frames >= batches * 6 &&
            elapsed >= Math.Max(MinimumSeconds, precise ? 3.0 : 1.6);
    }

    private static int FramesPerBatch(double fps) =>
        Math.Max(6, (int)Math.Ceiling(0.15 * fps + 3.6 - 1e-8));

    private double? _behindSince;
    public bool MissedDeadline { get; private set; }
    public void ReportFrameLoss() => MissedDeadline = true;
    // A timed input window contains exactly target × seconds frame slots per stream.
    // A final progress packet may include frames belonging to the next window.
    public double CountedSeconds(double elapsed) => RealtimeFps.HasValue && Complete ? (EarlyStopSeconds ?? WindowSeconds) : elapsed;
    public long CountedFrames(long frames, int streams = 1) =>
        RealtimeFps is int fps && Complete && EarlyStopSeconds == null ? Math.Min(frames, (long)fps * WindowSeconds * streams) : frames;
    public double MinimumRate(long minimum, double elapsed) => CountedFrames(minimum) / CountedSeconds(elapsed);

    public bool Observe(double elapsed, long frames, double? slowestFps = null, long? realtimeMinimum = null)
    {
        if (FullLoadObserver != null) return Complete = FullLoadObserver(frames);
        if (RealtimeFps is int fps)
        {
            // Progress arrives in batches. Reject sustained backlog even if a later burst catches up.
            if (realtimeMinimum is long minimum && elapsed - minimum / (double)fps > 0.25)
            {
                _behindSince ??= elapsed;
                if (elapsed - _behindSince.Value >= 0.5) MissedDeadline = true;
            }
            else _behindSince = null;
            // A sustained backlog already disqualifies this candidate, even if it
            // catches up later. Never truncate single-stream or passing measurements.
            if (StopOnBacklog && MissedDeadline && frames > 0 && elapsed < WindowSeconds)
            {
                EarlyStopSeconds = elapsed;
                return Complete = true;
            }
            if (elapsed - _seconds >= 1)
            {
                _seconds = elapsed;
                Progress?.Invoke($"每路 {fps} FPS · {elapsed:F0}/{WindowSeconds} 秒");
            }
            // An unusually late poll cannot prove the requested real-time delivery.
            if (elapsed > WindowSeconds + 0.25) MissedDeadline = true;
            // Allow one progress report to deliver the last frame, never waive a missing frame.
            return Complete = elapsed >= WindowSeconds &&
                (realtimeMinimum >= fps * WindowSeconds || elapsed >= WindowSeconds + 0.05);
        }
        if (Complete) return true;
        if (BasicOnly)
        {
            if (RestartRequested) return false;
            if (FoundPeriod(elapsed, frames))
            {
                Periodic = RestartRequested = true;
                DiscardedSeconds = elapsed;
                return false;
            }
            if (Periodic ? PeriodReady(elapsed, frames) : BasicReady(elapsed, frames))
            {
                FinishedEarly = true;
                return FinishBasic(false);
            }
            if (RestartRequested) return false;
            // Include discarded time. Never turn the deadline into a stability pass.
            // Prefer the last whole cycle when another cycle would exceed the budget.
            double limit = BasicLimit;
            // Allow a slow periodic decoder to finish a second loop only if
            // the observed rate predicts it will fit within 16 seconds.
            if (!precise && Periodic && _batchBase >= SourceLoopFrames && _batchBase < 2L * SourceLoopFrames &&
                DiscardedSeconds + _batchStart * (2L * SourceLoopFrames) / _batchBase <= 16)
                limit = Math.Max(limit, 16);
            bool lastCycle = Periodic && elapsed >= MinimumSeconds && BatchCount >= 3 && frames == _batchBase &&
                elapsed + DiscardedSeconds + elapsed * SourcePeriodFrames / frames >= limit;
            if ((lastCycle || elapsed + DiscardedSeconds >= limit) && frames > 0)
                return FinishBasic(true);
            if (Periodic) return false;
        }
        if (elapsed - _seconds < 1) return false;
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
            // Repeated changes on a power-limited device are part of sustained
            // throughput. Rebase a basic run at most once (including warm-up).
            // Later changes must still pass both full-window stability checks.
            bool allowRestart = !BasicOnly || Restarts == 0 && BasicLimit - elapsed >= (precise ? 7 : 5);
            RestartRequested = allowRestart && Shifted(_fps) ||
                (watchPower && !_powerUnavailable && Shifted(_watts));
            if (RestartRequested)
            {
                if (AdaptiveBasic) DiscardedSeconds += elapsed;
                return false;
            }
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
        if (elapsed < MinimumSeconds || _passes < 2) return false;
        if (BasicOnly) return FinishBasic(false);
        return Complete = true;
    }
}
