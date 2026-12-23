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

    internal sealed record UsageSample(double Percent, string Source, bool Verified);

    // Only a single-direction workload may attribute shared or differently named media
    // nodes. An unrelated process using the decoder is never evidence of encoder activity.
    internal static UsageSample? SelectMediaUsage(IReadOnlyList<MediaEngineNode> nodes, CodecDirection direction,
        int expected, IReadOnlySet<int> workerPids, bool isolated)
    {
        var directKind = direction == CodecDirection.Encode ? MediaEngineKind.Encode : MediaEngineKind.Decode;
        string directionName = direction == CodecDirection.Encode ? "编码" : "解码";
        bool Owned(MediaEngineNode node) => node.ByPid.Any(p => workerPids.Contains(p.Key) && p.Value >= 0.5);
        bool Associated(MediaEngineNode node) => node.ByPid.Keys.Any(workerPids.Contains);
        var direct = nodes.Where(n => n.Kind == directKind).ToArray();
        if (direct.Length > 0 && (!isolated || workerPids.Count == 0 || direct.Any(Owned)))
        {
            bool allKnown = expected > 0 && direct.Length >= expected;
            return new(direct.Min(n => n.TotalPercent), allKnown
                ? $"独立{directionName}节点（含其他进程）"
                : $"已读取{directionName}节点，数量未完全确认", allKnown);
        }
        if (!isolated || workerPids.Count == 0) return null;
        var linked = nodes.Where(n => n.Kind == MediaEngineKind.Shared && Associated(n)).ToArray();
        string source = directionName + "进程关联的共享媒体节点（含其他进程）";
        if (!linked.Any(Owned))
        {
            linked = nodes.Where(n => n.Kind != directKind && n.Kind != MediaEngineKind.Shared && Associated(n)).ToArray();
            source = directionName + "进程关联的" + (directKind == MediaEngineKind.Encode ? "VideoDecode" : "VideoEncode") + "节点（驱动分类，含其他进程）";
        }
        return linked.Any(Owned) ? new(linked.Min(n => n.TotalPercent), source, false) : null;
    }

    private sealed class UsageAccumulator
    {
        private readonly List<double> _samples = [];
        public string Source { get; private set; } = "占用率未确认";
        public bool Verified { get; private set; }
        public double? Observe(UsageSample? sample)
        {
            if (sample == null)
            {
                _samples.Clear();
                Source = "占用率未确认";
                Verified = false;
                return null;
            }
            if (Source != sample.Source)
            {
                _samples.Clear();
                Source = sample.Source;
            }
            _samples.Add(sample.Percent);
            Verified = sample.Verified && _samples.Count >= 4;
            return _samples.Count >= 4 ? Math.Round(_samples.Skip(1).Average(), 1) : null;
        }
    }

    public IDisposable StartScopedCellPowerSampling(BenchCellResult round, bool readWatts)
    {
        round.PowerSamples.Clear();
        round.PackagePowerSamples.Clear();
        round.EngineUsage = round.EncodeUsage = round.DecodeUsage = null;
        round.EngineUsageSource = "";
        round.EngineUsageVerified = false;
        if (round.Measurement.PowerUnavailable) readWatts = false;
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var worker = Task.Run(async () =>
        {
            try
            {
                var monitor = new MultiGpuEngineMonitor();
                var encUsage = new UsageAccumulator();
                var decUsage = new UsageAccumulator();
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
                        if (!round.IsBasic)
                        {
                            bool isolated = !round.Combined;
                            var pids = round.Measurement.WorkerPids.Keys.ToHashSet();
                            if (round.Direction != CodecDirection.Decode)
                            {
                                var sample = SelectMediaUsage(snap.MediaNodes, CodecDirection.Encode,
                                    round.Target.EncodeEngineCount, pids, isolated);
                                round.EncodeUsage = encUsage.Observe(sample);
                                if (sample != null)
                                {
                                    live.EncodeAvailable = true;
                                    live.EncodePercent = sample.Percent;
                                    live.EncodeReason = sample.Source;
                                }
                            }
                            if (round.Direction != CodecDirection.Encode)
                            {
                                var sample = SelectMediaUsage(snap.MediaNodes, CodecDirection.Decode,
                                    round.Target.DecodeEngineCount, pids, isolated);
                                round.DecodeUsage = decUsage.Observe(sample);
                                if (sample != null)
                                {
                                    live.DecodeAvailable = true;
                                    live.DecodePercent = sample.Percent;
                                    live.DecodeReason = sample.Source;
                                }
                            }
                            round.EngineUsage = round.Combined
                                ? round.EncodeUsage is double e && round.DecodeUsage is double d ? Math.Min(e, d) : null
                                : round.EncodeUsage ?? round.DecodeUsage;
                            round.EngineUsageSource = round.Combined
                                ? $"编码 {encUsage.Source}；解码 {decUsage.Source}"
                                : round.Direction == CodecDirection.Encode ? encUsage.Source : decUsage.Source;
                            round.EngineUsageVerified = round.Combined
                                ? encUsage.Verified && decUsage.Verified
                                : round.Direction == CodecDirection.Encode ? encUsage.Verified : decUsage.Verified;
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
