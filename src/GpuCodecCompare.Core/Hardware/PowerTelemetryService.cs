using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Power;

namespace GpuCodecCompare.Core.Hardware;

public sealed class PowerTelemetryService : IDisposable
{
    private readonly Reader _reader = new();
    private readonly LiveMonitor _liveMonitor = new();
    private bool _disposed;

    public Reading ReadOnce(GpuTargetInfo target)
    {
        if (target.IsSoftware) return new Reading();
        return _reader.Read(target.VendorKey, target.PnpDeviceId, target.PciBus, target.PciSlot, target.PciFunction);
    }

    public async Task<(double? IdleWatts, string Source, string Reason)> MeasureIdleBaselineAsync(
        GpuTargetInfo target, bool enabled, CancellationToken ct)
    {
        if (!enabled || target.IsSoftware)
            return (null, "", target.IsSoftware ? "CPU 软解无显卡功耗" : "功耗采样已关闭");

        _liveMonitor.SetPaused(true);
        try
        {
            _reader.Reset();
            // Warmup read (needed for energy-counter delta APIs such as Intel IGCL)
            var first = ReadOnce(target);
            if (!first.Available && !string.IsNullOrEmpty(first.Reason) &&
                !first.Reason.Contains("等待下一次采样", StringComparison.Ordinal))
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

            return (Math.Round(samples.Average(), 1), source, "");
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

    public IDisposable StartScopedCellPowerSampling(GpuTargetInfo target, List<double> samples, Action<string>? onSourceDetected = null)
    {
        return new ScopedPowerSampler(StartCellPowerSampling(target, samples, onSourceDetected));
    }

    public CancellationTokenSource StartCellPowerSampling(GpuTargetInfo target, List<double> samples, Action<string>? onSourceDetected = null)
    {
        string detectedSource = "";
        var cts = new CancellationTokenSource();
        if (target.IsSoftware) return cts;

        _ = Task.Run(async () =>
        {
            try
            {
                _reader.Reset();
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
        _reader.Dispose();
    }
}
