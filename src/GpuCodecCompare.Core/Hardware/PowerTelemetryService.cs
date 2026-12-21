using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Power;

namespace GpuCodecCompare.Core.Hardware;

public sealed class PowerTelemetryService : IDisposable
{
    private readonly Reader _reader = new();
    private readonly object _readerLock = new();
    private readonly LiveMonitor _liveMonitor = new();
    private bool _disposed;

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
        GpuTargetInfo target, bool enabled, CancellationToken ct)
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

            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(350, ct);
                var r = ReadOnce(target);
                if (r.Available)
                {
                    samples.Add(r.Watts);
                    if (string.IsNullOrEmpty(source)) source = r.Source;
                }
                else if (!string.IsNullOrEmpty(r.Reason))
                {
                    lastReason = r.Reason;
                }
            }

            if (samples.Count == 0)
                return (null, source, string.IsNullOrEmpty(lastReason) ? "待机功耗采样无有效读数" : lastReason);

            double avg = BenchCellResult.ComputeTrimmedAverage(samples);
            return (avg < 1.0 ? Math.Round(avg, 2) : Math.Round(avg, 1), source, "");
        }
        finally
        {
            _liveMonitor.SetPaused(false);
        }
    }

    private sealed class ScopedPowerSampler(CancellationTokenSource cts) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    public IDisposable StartScopedCellPowerSampling(
        GpuTargetInfo target,
        List<double> samples,
        Action<string>? onSourceDetected = null,
        List<double>? packageSamples = null)
    {
        return new ScopedPowerSampler(StartCellPowerSampling(target, samples, onSourceDetected, packageSamples));
    }

    public CancellationTokenSource StartCellPowerSampling(
        GpuTargetInfo target,
        List<double> samples,
        Action<string>? onSourceDetected = null,
        List<double>? packageSamples = null)
    {
        string detectedSource = "";
        var cts = new CancellationTokenSource();

        _ = Task.Run(async () =>
        {
            try
            {
                ResetReader();
                var first = ReadOnce(target);
                if (first.Available)
                {
                    lock (samples) { samples.Add(first.Watts); }
                    if (string.IsNullOrEmpty(detectedSource) && !string.IsNullOrEmpty(first.Source))
                    {
                        detectedSource = first.Source;
                        onSourceDetected?.Invoke(detectedSource);
                    }
                }
                if (packageSamples != null && !target.IsSoftware)
                {
                    var firstPkg = ReadCpuPackagePower();
                    if (firstPkg.Available)
                    {
                        lock (packageSamples) { packageSamples.Add(firstPkg.Watts); }
                    }
                }
                while (!cts.Token.IsCancellationRequested)
                {
                    await Task.Delay(200, cts.Token);
                    var r = ReadOnce(target);
                    if (r.Available)
                    {
                        lock (samples) { samples.Add(r.Watts); }
                        if (string.IsNullOrEmpty(detectedSource) && !string.IsNullOrEmpty(r.Source))
                        {
                            detectedSource = r.Source;
                            onSourceDetected?.Invoke(detectedSource);
                        }
                    }
                    if (packageSamples != null && !target.IsSoftware)
                    {
                        var pkg = ReadCpuPackagePower();
                        if (pkg.Available)
                        {
                            lock (packageSamples) { packageSamples.Add(pkg.Watts); }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, cts.Token);

        return cts;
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

    public void SetLivePaused(bool paused) => _liveMonitor.SetPaused(paused);

    public LiveReading GetLiveSnapshot() => _liveMonitor.Snapshot();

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
