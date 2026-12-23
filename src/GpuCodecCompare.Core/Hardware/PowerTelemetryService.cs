using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Power;

namespace GpuCodecCompare.Core.Hardware;

public sealed class PowerTelemetryService : IDisposable
{
    private readonly Reader _reader = new();
    private readonly object _readerLock = new();
    private readonly LiveMonitor _liveMonitor = new();
    private bool _disposed;
    private volatile LiveReading? _benchmarkReading;

    public static bool IsWarmupReason(string? reason)
    {
        if (string.IsNullOrEmpty(reason)) return false;
        return reason.Contains("采样预热", StringComparison.Ordinal)
            || reason.Contains("等待 Intel 能量计数器更新", StringComparison.Ordinal)
            || reason.Contains("等待 Windows Energy Meter 更新", StringComparison.Ordinal)
            || reason.Contains("等待下一次采样", StringComparison.Ordinal);
    }

    public Reading ReadOnce(GpuTargetInfo target)
    {
        lock (_readerLock)
        {
            if (target.IsSoftware) return _reader.ReadCpuPackagePower();
            return _reader.Read(target.VendorKey, target.PnpDeviceId, target.PciBus, target.PciSlot, target.PciFunction, target.LuidString);
        }
    }

    public Reading ReadCpuPackagePower()
    {
        lock (_readerLock)
        {
            return _reader.ReadCpuPackagePower();
        }
    }

    private void ResetReader()
    {
        lock (_readerLock)
        {
            _reader.Reset();
        }
    }

    public async Task<(double? IdleWatts, string Source, string Reason)> MeasureIdleBaselineAsync(
        GpuTargetInfo target, bool enabled, CancellationToken ct, bool precise = false, int minimumSeconds = 0)
    {
        if (!enabled)
            return (null, "", "功耗采样已关闭");

        _liveMonitor.SetPaused(true);
        try
        {
            ResetReader();
            // Warmup read (needed for energy-counter delta APIs such as Intel IGCL)
            var first = ReadOnce(target);
            if (!first.Available && !string.IsNullOrEmpty(first.Reason) && !IsWarmupReason(first.Reason))
            {
                return (null, "", first.Reason);
            }

            var samples = new List<double>();
            string source = first.Available ? first.Source : "";
            string lastReason = first.Reason ?? "";

            var idle = new SteadyMeasurement(precise, watchPower: true, watchFrames: false) { MinimumSeconds = minimumSeconds };
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!idle.Complete)
            {
                await Task.Delay(200, ct);
                var r = ReadOnce(target);
                idle.RecordPower(r.Available ? r.Watts : double.NaN);
                if (r.Available && r.Watts > 0 && double.IsFinite(r.Watts))
                {
                    if (source.Length == 0) source = r.Source;
                    if (source != r.Source) return (null, "", "待机功耗采样来源发生变化");
                    samples.Add(r.Watts);
                }
                else if (!string.IsNullOrEmpty(r.Reason)) lastReason = r.Reason;
                if (idle.PowerUnavailable)
                    return (null, source, lastReason.Length > 0 ? lastReason : "待机功耗无有效读数");

                idle.Observe(timer.Elapsed.TotalSeconds, 0);
                if (idle.RestartRequested)
                {
                    samples.Clear();
                    idle.Restart();
                    timer.Restart();
                }
            }

            double avg = BenchCellResult.ComputeTrimmedAverage(samples);
            return (avg < 1.0 ? Math.Round(avg, 2) : Math.Round(avg, 1), source, "");
        }
        finally
        {
            _liveMonitor.SetPaused(false);
        }
    }

    private sealed class ScopedPowerSampler(CancellationTokenSource cts, Task worker) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            cts.Cancel();
            worker.GetAwaiter().GetResult();
            cts.Dispose();
        }
    }

    public IDisposable StartScopedCellPowerSampling(BenchCellResult round, bool readWatts)
    {
        round.PowerSamples.Clear();
        round.PackagePowerSamples.Clear();
        round.EngineUsage = null;
        if (round.Measurement.PowerUnavailable) readWatts = false;
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var worker = Task.Run(async () =>
        {
            try
            {
                var monitor = new MultiGpuEngineMonitor();
                var encUsage = new List<double>();
                var decUsage = new List<double>();
                int usageCount = 0;
                double usageSum = 0;
                var luid = round.Target.LuidString;
                if (readWatts) ResetReader();
                string reason = "";
                while (!token.IsCancellationRequested)
                {
                    var live = LiveReading.Pending(round.Target.Key);
                    live.AdapterLuid = luid;
                    if (!round.Target.IsSoftware && luid.Length > 0 &&
                        monitor.PollAll([luid]).TryGetValue(luid, out var snap))
                    {
                        live.DecodeAvailable = snap.DecodeAvailable;
                        live.DecodePercent = snap.DecodePercent;
                        live.EncodeAvailable = snap.EncodeAvailable;
                        live.EncodePercent = snap.EncodePercent;
                        if (round.StressTest)
                        {
                            static double? AverageMinimum(IEnumerable<double> loads, int expected, List<double> samples)
                            {
                                var values = loads.ToArray();
                                if (values.Length < expected || values.Any(v => !double.IsFinite(v) || v < 0))
                                {
                                    samples.Clear();
                                    return null;
                                }
                                samples.Add(values.Min());
                                return samples.Count >= 4 ? Math.Round(samples.Skip(1).Average(), 1) : null;
                            }
                            if (round.Direction != CodecDirection.Decode)
                                round.EncodeUsage = AverageMinimum(snap.EncodeLoads.Select(x => (double)x), Math.Max(1, round.Target.EncodeEngineCount), encUsage);
                            if (round.Direction != CodecDirection.Encode)
                                round.DecodeUsage = AverageMinimum(snap.DecodeLoads.Select(x => (double)x), Math.Max(1, round.Target.DecodeEngineCount), decUsage);
                            round.EngineUsage = round.Combined
                                ? round.EncodeUsage is double e && round.DecodeUsage is double d ? Math.Min(e, d) : null
                                : round.EncodeUsage ?? round.DecodeUsage;
                        }
                        else if (!round.IsBasic)
                        {
                            var loads = round.Direction == CodecDirection.Decode ? snap.DecodeLoads : snap.EncodeLoads;
                            if (loads.Length < Math.Max(1, round.HwEngineCount))
                            {
                                usageSum = 0;
                                usageCount = 0;
                                round.EngineUsage = null;
                            }
                            else if (++usageCount > 1)
                            {
                                usageSum += loads.Min();
                                if (usageCount >= 4) round.EngineUsage = Math.Round(usageSum / (usageCount - 1), 1);
                            }
                        }
                    }
                    if (!readWatts)
                    {
                        live.PowerReason = round.PowerIssue;
                        _benchmarkReading = live;
                        await Task.Delay(200, token).ConfigureAwait(false);
                        continue;
                    }
                    var r = ReadOnce(round.Target);
                    token.ThrowIfCancellationRequested();
                    round.Measurement.RecordPower(r.Available ? r.Watts : double.NaN);
                    if (round.Measurement.PowerUnavailable)
                    {
                        round.PowerIssue = reason.Length > 0 ? reason : "连续 15 次无有效读数";
                        readWatts = false;
                        continue;
                    }
                    if (r.Available && double.IsFinite(r.Watts) && r.Watts > 0)
                    {
                        if (round.PowerSamples.Count == 0) round.PowerSource = r.Source;
                        if (round.PowerSource != r.Source)
                        {
                            round.PowerIssue = "采样期间功耗来源发生变化";
                            round.Measurement.DisablePower();
                            return;
                        }
                        live.PowerAvailable = true;
                        live.PowerSource = r.Source;
                        live.Watts = r.Watts;
                        round.PowerSamples.Add(r.Watts);
                    }
                    else if (!string.IsNullOrWhiteSpace(r.Reason)) reason = r.Reason;
                    if (!live.PowerAvailable && reason.Length > 0) live.PowerReason = reason;
                    _benchmarkReading = live;
                    if (round.PowerSamples.Count == 0) round.PowerIssue = reason;
                    else round.PowerIssue = "";

                    if (!round.Target.IsSoftware)
                    {
                        var pkg = ReadCpuPackagePower();
                        token.ThrowIfCancellationRequested();
                        if (pkg.Available) round.PackagePowerSamples.Add(pkg.Watts);
                    }
                    await Task.Delay(200, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { round.PowerIssue = ex.Message; round.Measurement.DisablePower(); }
            finally { _benchmarkReading = LiveReading.Pending(round.Target.Key); }
        });
        return new ScopedPowerSampler(cts, worker);
    }

    public void SetLiveTarget(GpuTargetInfo? target, bool powerEnabled)
    {
        if (target == null || target.IsSoftware)
        {
            _liveMonitor.SetTarget("", "", -1, -1, -1, "", false);
            return;
        }
        _liveMonitor.SetTarget(target.VendorKey, target.PnpDeviceId, target.PciBus, target.PciSlot, target.PciFunction, target.Key, powerEnabled);
    }

    public void SetLivePaused(bool paused)
    {
        _liveMonitor.SetPaused(paused);
        _benchmarkReading = paused ? LiveReading.Pending("") : null;
    }

    public LiveReading GetLiveSnapshot() => _benchmarkReading ?? _liveMonitor.Snapshot();

    public static void SetSystemBusy(bool busy) => Reader.SetSystemBusy(busy);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _liveMonitor.Dispose();
        lock (_readerLock)
        {
            _reader.Dispose();
        }
    }
}
