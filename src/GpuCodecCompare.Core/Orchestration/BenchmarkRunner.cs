using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Hardware;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Orchestration;

public sealed partial class BenchmarkRunner
{
    // Hints only select the next trial. No measurement or pass decision survives a rerun.
    private readonly Dictionary<string, int> _routeHints = new();

    internal static int NextRealtimeCount(int low, int high, int limit, int hint)
    {
        if (high <= limit) return low + (high - low) / 2;
        if (low == 1 && hint > 1) return Math.Min(limit, hint);
        if (low == hint) return low + 1;
        // Skip the two-stream probe on a wider search. If four fails, bisect back to two.
        if (low == 1 && limit >= 8) return 4;
        return Math.Min(limit, low >= 32 ? low + Math.Max(1, low / 2) : low * 2);
    }

    private readonly FfmpegLocator _locator;
    private readonly SourceMediaManager _sourceManager;
    private readonly PowerTelemetryService _powerService;
    private readonly FfmpegCodecEngine _ffmpegEngine;
    private readonly NativeMfCodecEngine _nativeEngine;

    public BenchmarkRunner(FfmpegLocator locator, SourceMediaManager sourceManager, PowerTelemetryService powerService)
    {
        _locator = locator;
        _sourceManager = sourceManager;
        _powerService = powerService;
        _ffmpegEngine = new FfmpegCodecEngine(locator, sourceManager);
        _nativeEngine = new NativeMfCodecEngine(sourceManager, locator);
    }

    public ICodecBenchEngine GetEngine(BenchEngineMode mode) =>
        mode == BenchEngineMode.NativeD3d11Mf ? _nativeEngine : _ffmpegEngine;

    public void RequestNativeStop(bool stop) => _nativeEngine.RequestStop(stop);

    public List<BenchCellResult> BuildMatrixPlan(GpuTargetInfo target, BenchOptions options)
    {
        var cells = new List<BenchCellResult>();
        var dirs = new List<CodecDirection>();
        if (options.IncludeDecode) dirs.Add(CodecDirection.Decode);
        if (options.IncludeEncode) dirs.Add(CodecDirection.Encode);
        if (options.RunCombined) dirs.Add(CodecDirection.Combined);

        foreach (var dir in dirs)
        {
            foreach (string codecKey in options.Codecs)
            {
                if (!CodecCatalog.Codecs.TryGetValue(codecKey, out var desc)) continue;
                foreach (string resName in options.Resolutions)
                {
                    if (!CodecCatalog.Resolutions.TryGetValue(resName, out var res)) continue;
                    foreach (string comboKey in options.Combos)
                    {
                        if (!CodecCatalog.Combos.TryGetValue(comboKey, out var combo)) continue;

                        string toolPreview = options.EngineMode == BenchEngineMode.NativeD3d11Mf
                            ? (dir == CodecDirection.Decode ? $"{desc.DisplayName} (D3D11/MF)" : $"{desc.DisplayName} (MF HW)")
                            : (dir == CodecDirection.Decode ? FfmpegCodecEngine.GetDecoderDisplayName(target, codecKey) : FfmpegCodecEngine.GetEncoderName(target, codecKey, comboKey));

                        cells.Add(new BenchCellResult
                        {
                            Id = $"{dir}|{codecKey}|{resName}|{comboKey}",
                            Target = target,
                            EngineMode = options.EngineMode,
                            PipelineMode = options.PipelineMode, StressTest = options.StressTest,
                            Direction = dir,
                            CodecKey = codecKey,
                            CodecTitle = desc.DisplayName,
                            ResolutionName = resName,
                            Width = res.Width,
                            Height = res.Height,
                            ComboKey = comboKey,
                            ChromaLabel = combo.ChromaLabel,
                            BitLabel = combo.BitLabel,
                            ToolName = dir == CodecDirection.Combined ? "编码 + 解码" : string.IsNullOrEmpty(toolPreview) ? "(无)" : toolPreview,
                            OfficialStatus = dir == CodecDirection.Combined ? "" : OfficialNvidiaMatrix.Lookup(target, dir, codecKey, comboKey, res.Width, res.Height),
                            HwEngineCount = target.GetDetectedEngineCount(dir),
                            ConcurrentStreams = options.ResolveConcurrentStreams(target, dir, res.Width, res.Height),
                            TargetStreamFps = options.TargetStreamFps,
                            State = CellRunState.Pending
                        });
                    }
                }
            }
        }
        return options.StressTest
            ? cells.GroupBy(c => (c.CodecKey, c.ResolutionName, c.ComboKey)).SelectMany(g => g).ToList()
            : cells;
    }

    public Task<List<NativeCapabilityEntry>> ProbeNativeCapabilitiesAsync(
        GpuTargetInfo target, BenchOptions options, CancellationToken ct)
    {
        return _nativeEngine.ProbeCapabilitiesAsync(target, options.Codecs, options.Resolutions, options.Combos, ct);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit;
        public ulong TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    private const ulong MiB = 1024 * 1024;
    internal readonly record struct StreamBudget(int Limit, string Reason);

    private static ulong? AvailableHostMemory()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var status = new MemoryStatus { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) return null;
        return Math.Min(status.AvailablePhysical, status.AvailableCommit);
    }

    internal static bool IsCriticalMemoryPressure() =>
        AvailableHostMemory() is ulong available && available < 512 * MiB;

    private static ulong? DedicatedUsage(GpuTargetInfo target)
    {
        if (target.IsLikelyIntegrated || target.IsSoftware || target.VideoMemoryBytes <= 0 || string.IsNullOrEmpty(target.LuidString))
            return null;
        try
        {
            var category = new System.Diagnostics.PerformanceCounterCategory("GPU Adapter Memory");
            var counter = category.ReadCategory()["Dedicated Usage"];
            if (counter == null) return null;
            ulong usage = 0;
            bool found = false;
            foreach (string instance in counter.Keys)
            {
                if (!instance.StartsWith(target.LuidString + "_phys_", StringComparison.OrdinalIgnoreCase)) continue;
                long bytes = counter[instance].RawValue;
                if (bytes < 0) continue;
                usage += (ulong)bytes;
                found = true;
            }
            return found ? usage : null;
        }
        catch { return null; }
    }

    // Native worker arrays impose real API ceilings. FFmpeg can expand farther, subject
    // to a bounded worker count and current RAM/commit and GPU memory budgets.
    internal static StreamBudget CalculateStreamBudget(BenchCellResult cell, ulong? hostAvailable, ulong? dedicatedUsed)
    {
        bool decode = cell.Direction == CodecDirection.Decode;
        int processLimit = cell.EngineMode == BenchEngineMode.NativeD3d11Mf
            ? cell.Combined ? 48 : decode ? 32 : 16
            : cell.Target.IsSoftware ? Math.Clamp(Environment.ProcessorCount * 2, 8, 64)
            : cell.Combined || decode ? 128 : 64;
        int limit = processLimit;
        string reason = cell.EngineMode == BenchEngineMode.NativeD3d11Mf ? "原生引擎会话上限" : "进程会话保护上限";
        var combo = CodecCatalog.Combos[cell.ComboKey];
        ulong frameBytes = (ulong)Math.Ceiling(Math.Max(1, cell.Width) * (double)Math.Max(1, cell.Height) * combo.RawBytesPerPixel);
        bool sharedMemory = cell.Target.IsSoftware || cell.Target.IsLikelyIntegrated || cell.Target.VideoMemoryBytes <= 0;
        // Account for per-session process/driver memory and frame and hardware surface pools.
        ulong baseBytes = (cell.EngineMode == BenchEngineMode.Ffmpeg ? 64UL : 16UL) * MiB;
        ulong surfaces = (decode ? 12UL : 16UL) * frameBytes;
        ulong hostPerStream = baseBytes + (sharedMemory ? surfaces : 3 * frameBytes);
        if (hostAvailable is ulong host)
        {
            ulong reserve = Math.Max(1024 * MiB, host / 5);
            int count = (int)Math.Min((ulong)processLimit, (host > reserve ? host - reserve : 0) / hostPerStream);
            if (count < limit)
            {
                limit = count;
                reason = $"主机内存或提交预算（可用 {host / MiB} MiB，保留 {reserve / MiB} MiB）";
            }
        }
        else
        {
            int fallback = cell.Height >= 4320 ? (decode ? 4 : 2) :
                cell.Height >= 2160 ? (decode ? 8 : 4) : (decode ? 32 : 16);
            if (fallback < limit) { limit = fallback; reason = "未取得系统内存余量，使用保守会话预算"; }
        }
        if (!sharedMemory)
        {
            ulong total = (ulong)cell.Target.VideoMemoryBytes;
            ulong free = dedicatedUsed.HasValue ? total - Math.Min(total, dedicatedUsed.Value) : total * 7 / 10;
            ulong reserve = Math.Max(256 * MiB, total / 10);
            ulong perStream = 16 * MiB + surfaces;
            int count = (int)Math.Min((ulong)processLimit, (free > reserve ? free - reserve : 0) / perStream);
            if (count < limit)
            {
                limit = count;
                reason = $"独立显存预算（{(dedicatedUsed.HasValue ? "实测余量" : "保守估计")} {free / MiB} MiB）";
            }
        }
        return new(Math.Max(1, limit), reason);
    }

    private static StreamBudget GetStreamBudget(BenchCellResult cell) =>
        CalculateStreamBudget(cell, AvailableHostMemory(), DedicatedUsage(cell.Target));

    private static int StreamLimit(BenchCellResult cell) => GetStreamBudget(cell).Limit;

    private static bool HasRoomForRound(BenchCellResult cell, int count, out string issue)
    {
        issue = "";
        if (count <= 1) return true;
        var budget = GetStreamBudget(cell);
        if (count <= budget.Limit) return true;
        issue = $"{budget.Reason}，当前最多计划 {budget.Limit} 路，未启动 {count} 路";
        return false;
    }

    private async Task MeasureAsync(ICodecBenchEngine engine, BenchCellResult cell,
        BenchOptions options, string? sourceFile, Action<string>? log, CancellationToken ct,
        Action<BenchCellResult>? onCellUpdated = null, IReadOnlyList<BenchCellResult>? suite = null)
    {
        if (cell.StressTest)
        {
            await MeasureFullLoadAsync(engine, cell, options, sourceFile, log, ct, onCellUpdated, suite);
            return;
        }
        bool multiStream = options.IsMultiStreamPipeline;
        var initialBudget = cell.IsRealtime || (multiStream && !cell.Target.IsSoftware) ? GetStreamBudget(cell) : new StreamBudget(1, "单路模式");
        int limit = initialBudget.Limit;
        string limitReason = initialBudget.Reason;
        bool precise = options.SpeedTier == BenchSpeedTier.Precision;
        int target = options.TargetStreamFps;
        async Task<BenchCellResult> Run(int n)
        {
            ct.ThrowIfCancellationRequested();
            var round = cell.NewRound(n);
            bool watts = options.EnablePowerSampling;
            string PhaseLabel() => cell.IsRealtime ? $"多路测试 · {n} 路" : cell.IsBasic ? "基准测试 · 单路帧率" : "单流";
            cell.ProgressText = $"{PhaseLabel()}\n预热中";
            onCellUpdated?.Invoke(cell);
            round.Measurement = new(precise, watts)
            {
                AdaptiveBasic = cell.IsBasic,
                RealtimeFps = cell.IsRealtime ? target : null,
                StopOnBacklog = cell.IsRealtime && n > 1,
                Progress = text => cell.ProgressText = $"{PhaseLabel()}\n{text}"
            };
            if (!watts && !cell.IsBasic) round.PowerIssue = "未开启";
            try
            {
                await engine.RunCellAsync(round, options.ForStreams(n), sourceFile, msg => log?.Invoke(msg), ct,
                    cell.IsBasic ? null : () => _powerService.StartScopedCellPowerSampling(round, watts));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                round.Supported = false;
                round.State = CellRunState.Error;
                round.Note = ex.Message;
            }
            ct.ThrowIfCancellationRequested();
            if (round.Supported && (!round.Measurement.Complete || round.Fps is not > 0 ||
                (multiStream && (round.ConcurrentStreams != n || (!cell.IsBasic && round.SlowestFps == null)))))
            {
                round.State = CellRunState.Error;
                round.Supported = false;
                round.Note = $"测量未完成（{(cell.IsBasic ? "单路稳态计时" : "并发会话")}未取得有效结果） · {round.Note}";
            }
            return round;
        }

        if (cell.IsRealtime)
        {
            if (cell.Direction == CodecDirection.Decode && sourceFile != null)
            {
                var info = await _sourceManager.ProbeVideoInfoAsync(sourceFile, ct);
                if (info.FrameRate is not double fps || Math.Abs(fps - target) > 0.01)
                {
                    cell.State = CellRunState.Error;
                    cell.Supported = false;
                    cell.Note = $"片源帧率 {info.FrameRate?.ToString("0.###") ?? "未知"}，无法验证每路 {target} FPS";
                    return;
                }
            }
            // Every candidate runs at the requested rate. Never extrapolate from total FPS.
            int low = 0, high = limit + 1;
            string hintKey = $"{cell.Target.Key}|{cell.Target.LuidString}|{options.EngineMode}|{options.CodecScope}|{options.SpeedTier}|{target}|{cell.Direction}|{cell.CodecKey}|{cell.Width}x{cell.Height}|{cell.ComboKey}";
            string groupHintKey = $"{cell.Target.Key}|{cell.Target.LuidString}|{options.EngineMode}|{options.CodecScope}|{options.SpeedTier}|{target}|{cell.Direction}|{cell.CodecKey}|{cell.Width}x{cell.Height}|group";
            if (!_routeHints.TryGetValue(hintKey, out int hint)) _routeHints.TryGetValue(groupHintKey, out hint);
            BenchCellResult? selected = null;
            bool verifiedFormat = false;
            string issue = "";
            async Task<bool> MeasureCount(int count)
            {
                if (!HasRoomForRound(cell, count, out var reason))
                {
                    issue = reason;
                    log?.Invoke(reason);
                    return false;
                }
                var result = await Run(count);
                verifiedFormat |= result.HardwareSupported;
                if (!result.Supported || result.SlowestFps is not double slowest)
                {
                    issue = $"{count} 路未完成（未取得所有会话的有效计时结果） · {result.Note}";
                    log?.Invoke(issue);
                    if (count == 1)
                    {
                        cell.CapacityPoints.Clear();
                        cell.TakeRound(result);
                    }
                    return false;
                }
                var point = new LoadPoint(count, result.Fps!.Value, slowest)
                {
                    IsCapacity = true, MissedDeadline = result.Measurement.MissedDeadline, Seconds = result.ElapsedSeconds,
                    PowerSampleCount = result.PowerSamples.Count,
                    MeanWatts = result.PowerIssue.Length == 0 && result.PowerSamples.Count >= 3
                        ? result.PowerSamples.Average() : null
                };
                cell.CapacityPoints.RemoveAll(p => p.Streams == count);
                cell.CapacityPoints.Add(point);
                cell.CapacityPoints.Sort((a, b) => a.Streams.CompareTo(b.Streams));
                bool pass = point.Meets(target);
                if (result.Measurement.EarlyStopSeconds is double stopped)
                    log?.Invoke($"  {count} 路持续积压，测量 {stopped:F2} 秒后提前结束该档");
                log?.Invoke($"  {count} 路 × {target} FPS · 最慢 {slowest:F2} FPS · {(pass ? "达标" : "未能稳定维持目标帧率")}");
                if (pass) selected = result;
                else if (count == 1) cell.TakeRound(result);
                return pass;
            }

            int next = 1;
            while (low + 1 < high)
            {
                if (await MeasureCount(next)) low = next;
                else high = next;
                if (low + 1 >= high && low == limit)
                {
                    var refreshed = GetStreamBudget(cell);
                    if (refreshed.Limit > limit)
                    {
                        limit = refreshed.Limit;
                        limitReason = refreshed.Reason;
                        high = limit + 1;
                    }
                }
                if (low + 1 >= high) break;
                next = NextRealtimeCount(low, high, limit, hint);
            }

            // Confirm the boundary with a fresh run, keeping telemetry from that run.
            while (low > 0)
            {
                if (await MeasureCount(low)) break;
                cell.CapacityPoints.RemoveAll(p => p.Streams >= low && p.Meets(target));
                selected = null;
                low--;
            }
            if (selected != null)
            {
                cell.TakeRound(selected);
                _routeHints[hintKey] = low;
                _routeHints[groupHintKey] = low;
            }
            else _routeHints.Remove(hintKey);
            cell.FormatVerified |= verifiedFormat;
            if (selected == null && verifiedFormat && cell.State == CellRunState.Running)
            {
                cell.State = CellRunState.Error;
                cell.Supported = false;
                cell.Note = $"测量未完成（达标档位复核失败） · {issue}";
            }
            cell.RecalculateSmoothStreams(target);
            if (cell.Supported && low == 0)
            {
                cell.PowerSamples.Clear();
                cell.PackagePowerSamples.Clear();
                cell.PowerIssue = "无达标轮次";
            }
            if (cell.Supported)
            {
                cell.Note = low == 0 ? $"单路实测 {cell.SingleRateLabel} · 目标 {target} FPS" :
                    $"实时输入 {target} FPS · {cell.StreamLabel} · 最慢 {cell.SlowestFps:F2} FPS";
                if (low == limit && low > 0) cell.Note += $" · 已达{limitReason}，仅确认下限";
                else if (cell.IsStreamLowerBound && issue.Length > 0) cell.Note += $" · {issue}";
            }
            return;
        }

        if (cell.IsBasic)
        {
            log?.Invoke("  基准测试 · 校验格式支持并测量单路稳态 FPS");
            var single = await Run(1);
            cell.TakeRound(single);
            if (single.Supported)
            {
                var measurement = single.Measurement;
                log?.Invoke($"  单路采样 {cell.TimingDetails} · {measurement.BatchCount} 批");
            }
            cell.SlowestFps = null;
            return;
        }

        cell.TakeRound(await Run(1));
    }

    public async Task RunSingleCellAsync(
        GpuTargetInfo target,
        BenchOptions options,
        BenchCellResult cell,
        Action<BenchCellResult>? onCellUpdated,
        Action<string>? onLog,
        CancellationToken ct)
    {
        await RequireDependenciesAsync(options, [cell], onLog, ct);
        await BenchmarkWorkers.CleanAsync(_sourceManager.WorkDir, onLog, ct);
        var engine = GetEngine(options.EngineMode);
        engine.RequestStop(false);
        _ffmpegEngine.ClearProbeCaches();
        ResetCrossChecks();
        PowerTelemetryService.SetSystemBusy(true);
        _powerService.SetLivePaused(true);

        try
        {
            using var context = cell.RunContext = new CellRunContext();
            cell.FullLoad = null;
            cell.LoadPoints.Clear();
            cell.CapacityPoints.Clear();
            cell.ProgressText = "";
            cell.EngineUsage = cell.EncodeUsage = cell.DecodeUsage = cell.SlowestFps = cell.PowerIdleW = null;
            cell.EngineUsageVerified = false;
            cell.EngineUsageSource = "";
            cell.PowerIssue = cell.PowerSource = "";
            cell.State = CellRunState.Running;
            cell.PipelineMode = options.PipelineMode;
            cell.StressTest = options.StressTest;
            cell.HwEngineCount = target.GetDetectedEngineCount(cell.Direction);
            cell.ConcurrentStreams = options.ResolveConcurrentStreams(target, cell.Direction, cell.Width, cell.Height);
            cell.TargetStreamFps = options.TargetStreamFps;
            cell.Supported = false;
            cell.Fps = null;
            cell.Frames = 0;
            cell.ElapsedSeconds = 0;
            cell.MegapixelsPerSec = cell.WeightedBandwidthMBps = null;
            cell.SmoothStreamCount = null;
            cell.BitrateMbps = null;
            cell.PsnrDb = null;
            cell.PowerSamples.Clear();
            cell.PackagePowerSamples.Clear();
            cell.PowerAvgW = null;
            cell.PowerMaxW = null;
            cell.PowerNetW = null;
            cell.PackagePowerAvgW = null;
            cell.PackagePowerMaxW = null;
            cell.EfficiencyFpsPerW = null;
            cell.Measurement = new(false, false);
            cell.FormatVerified = false;
            cell.FormatMismatch = false;
            cell.CrossCheck = CapabilityCrossCheck.None;
            cell.CrossCheckDetail = "";
            cell.OutputPixelFormat = cell.DataPath = "";
            cell.Note = "单格测试中...";
            onCellUpdated?.Invoke(cell);

            string ffTag = options.EngineMode == BenchEngineMode.Ffmpeg ? $" [{_locator.ShortVersionLabel}]" : "";
            onLog?.Invoke($"[单格测试] {target.ShortName} · {engine.DisplayName}{ffTag} · {cell.DirectionLabel} {cell.CodecTitle} {cell.ResolutionName} {cell.BitLabel} {cell.ChromaLabel}");

            string? sourceFile = null;
            try
            {
                bool ready = true;
                if (cell.Direction != CodecDirection.Encode)
                {
                    ready = await engine.PreCheckDecodeCellAsync(cell, options, [], msg => onLog?.Invoke(msg), ct);
                    if (ready)
                        sourceFile = await _sourceManager.EnsureSourceAsync(
                            cell.CodecKey, cell.Width, cell.Height, options.SourceFps, cell.ComboKey, 0, onLog, ct);
                }
                if (ready) await MeasureAsync(engine, cell, options, sourceFile, onLog, ct, onCellUpdated);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                cell.Supported = false;
                cell.State = CellRunState.Error;
                cell.Note = ex.Message;
            }
            finally
            {
                try
                {
                    if (!ct.IsCancellationRequested)
                        await CrossValidateAsync(cell, options, [], sourceFile, onLog, ct);
                }
                finally { _sourceManager.ReleaseExpanded(sourceFile); }
            }
            var combo = CodecCatalog.Combos[cell.ComboKey];
            cell.FinalizeDerivedMetrics(combo, cell.PowerIdleW, options.TargetStreamFps);
            onCellUpdated?.Invoke(cell);

            string fpsStr = cell.Supported
                ? (cell.Combined ? cell.FullLoad?.Rates ?? "—" : cell.Fps.HasValue ? $"{cell.Fps:F1} FPS{cell.LoadMarker}{(cell.SmoothStreamCount.HasValue ? $" ({cell.StreamLabel}@{cell.TargetStreamFps}帧)" : "")}" : "支持")
                : cell.MatrixStatusLabel.Replace("\n", " · ");
            onLog?.Invoke($"  -> [单格完成] {fpsStr} | {cell.Note}");
        }
        finally
        {
            engine.RequestStop(false);
            _powerService.SetLivePaused(false);
            PowerTelemetryService.SetSystemBusy(false);
        }
    }

    public async Task<BenchmarkSessionReport> RunSuiteAsync(
        GpuTargetInfo target,
        BenchOptions options,
        List<BenchCellResult> cells,
        Action<BenchCellResult>? onCellUpdated,
        Action<int, int, string>? onProgress,
        Action<string>? onLog,
        CancellationToken ct)
    {
        await RequireDependenciesAsync(options, cells, onLog, ct);
        await BenchmarkWorkers.CleanAsync(_sourceManager.WorkDir, onLog, ct);
        var engine = GetEngine(options.EngineMode);
        engine.RequestStop(false);
        _ffmpegEngine.ClearProbeCaches();
        ResetCrossChecks();
        _sourceManager.ResetRunDir();

        PowerTelemetryService.SetSystemBusy(true);
        _powerService.SetLivePaused(true);

        try
        {
            string ffVerTag = options.EngineMode == BenchEngineMode.Ffmpeg ? $"[{_locator.ShortVersionLabel}] " : "";
            string engineLogVer = options.EngineMode == BenchEngineMode.Ffmpeg
                ? $"{engine.DisplayName} ({_locator.VersionSummary})"
                : engine.DisplayName;
            string engCntInfo = target.IsSoftware ? "CPU多线程" : $"{target.EngineCountLabel} · {target.EngineCountSource}";
            onLog?.Invoke($"=== 开始测试: {target.FullName} ({engCntInfo}) | 引擎: {engineLogVer} | 模式: {options.PipelineModeLabel} ===");
            if (options.EngineMode == BenchEngineMode.Ffmpeg && !string.IsNullOrEmpty(_locator.FfmpegPath))
                onLog?.Invoke($"FFmpeg 路径: {_locator.FfmpegPath}");

            // 1. Probe Native D3D11/MF Hardware Capability snapshot upfront (fast, ~100ms, informs UI & report)
            List<NativeCapabilityEntry> nativeCaps = [];
            if (!target.IsSoftware)
            {
                onProgress?.Invoke(0, cells.Count, "正在查询 Windows 原生 D3D11/MF 硬件能力...");
                try
                {
                    nativeCaps = await _nativeEngine.ProbeCapabilitiesAsync(target, options.Codecs, options.Resolutions, options.Combos, ct);
                    int decSup = nativeCaps.Count(c => c.D3d11DecodeSupported);
                    int encSup = nativeCaps.Count(c => c.MfHwEncodeSupported);
                    onLog?.Invoke($"原生驱动能力探针完成: D3D11 解码支持 {decSup}/{nativeCaps.Count}, MF 硬件编码支持 {encSup}/{nativeCaps.Count}");
                }
                catch (Exception ex)
                {
                    onLog?.Invoke($"原生能力探针跳过: {ex.Message}");
                }
            }

            double? idleWatts = null;
            string powerSource = "", powerReason = "";
            if (!options.IsBasic)
            {
                onProgress?.Invoke(0, cells.Count, "正在测量显卡待机功耗基线...");
                (idleWatts, powerSource, powerReason) = await IdleAsync(target, options, ct);
                _powerService.SetLivePaused(true);
                if (idleWatts.HasValue)
                    onLog?.Invoke($"待机功耗基线: {idleWatts:F1}W ({powerSource})");
                else if (!string.IsNullOrEmpty(powerReason))
                    onLog?.Invoke($"功耗采样状态: {powerReason}");
            }

            string detectedPowerSource = powerSource;

            for (int i = 0; i < cells.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var cell = cells[i];
                using var context = cell.RunContext = new CellRunContext();
                cell.Supported = false;
                cell.Fps = cell.PsnrDb = null;
                cell.Frames = 0;
                cell.ElapsedSeconds = 0;
                cell.Note = "";
                cell.FullLoad = null;
                cell.EngineUsage = cell.EncodeUsage = cell.DecodeUsage = null;
                cell.EngineUsageVerified = false;
                cell.EngineUsageSource = "";
                cell.LoadPoints.Clear();
                cell.CapacityPoints.Clear();
                cell.PipelineMode = options.PipelineMode;
            cell.StressTest = options.StressTest;
                cell.HwEngineCount = target.GetDetectedEngineCount(cell.Direction);
                cell.ConcurrentStreams = options.ResolveConcurrentStreams(target, cell.Direction, cell.Width, cell.Height);
                cell.TargetStreamFps = options.TargetStreamFps;
                cell.State = CellRunState.Running;
                cell.Measurement = new(false, false);
                cell.FormatVerified = false;
                cell.FormatMismatch = false;
                cell.CrossCheck = CapabilityCrossCheck.None;
                cell.CrossCheckDetail = "";
                cell.OutputPixelFormat = cell.DataPath = "";
                onCellUpdated?.Invoke(cell);
                onProgress?.Invoke(i, cells.Count, $"{ffVerTag}[{i + 1}/{cells.Count}] {cell.DirectionLabel} {cell.CodecTitle} {cell.ResolutionName} {cell.BitLabel} {cell.ChromaLabel}");

                string? sourceFile = null;
                if (cell.Direction != CodecDirection.Encode)
                {
                    bool preOk;
                    try
                    {
                        preOk = await engine.PreCheckDecodeCellAsync(cell, options, nativeCaps, msg => onLog?.Invoke(msg), ct);
                    }
                    catch (OperationCanceledException)
                    {
                        cell.State = CellRunState.Skipped;
                        cell.Note = "已取消";
                        throw;
                    }
                    catch (Exception ex)
                    {
                        cell.Supported = false;
                        cell.State = CellRunState.Error;
                        cell.Note = $"预检异常: {ex.Message}";
                        preOk = false;
                    }

                    if (!preOk)
                    {
                        await CrossValidateAsync(cell, options, nativeCaps, null, onLog, ct, cells);
                        var preCombo = CodecCatalog.Combos[cell.ComboKey];
                        cell.FinalizeDerivedMetrics(preCombo, idleWatts, options.TargetStreamFps);
                        onCellUpdated?.Invoke(cell);
                        onLog?.Invoke($"  -> {cell.DirectionLabel} {cell.CodecTitle} {cell.ResolutionName} {cell.BitLabel} {cell.ChromaLabel}: {cell.MatrixStatusLabel.Replace("\n", " · ")} | {cell.Note}");
                        continue;
                    }

                    try
                    {
                        sourceFile = await _sourceManager.EnsureSourceAsync(
                            cell.CodecKey, cell.Width, cell.Height, options.SourceFps, cell.ComboKey, 0, onLog, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        cell.Supported = false;
                        cell.State = CellRunState.Error;
                        cell.Note = ex.Message;
                        await CrossValidateAsync(cell, options, nativeCaps, null, onLog, ct, cells);
                        onCellUpdated?.Invoke(cell);
                        continue;
                    }
                }

                try
                {
                    await MeasureAsync(engine, cell, options, sourceFile, onLog, ct, onCellUpdated, cells);
                }
                catch (OperationCanceledException)
                {
                    cell.State = CellRunState.Skipped;
                    cell.Note = "已取消";
                    throw;
                }
                catch (Exception ex)
                {
                    cell.Supported = false;
                    cell.State = CellRunState.Error;
                    cell.Note = $"执行异常: {ex.Message}";
                }
                finally
                {
                    try
                    {
                        if (!ct.IsCancellationRequested)
                            await CrossValidateAsync(cell, options, nativeCaps, sourceFile, onLog, ct, cells);
                    }
                    finally { _sourceManager.ReleaseExpanded(sourceFile); }
                }

                var combo = CodecCatalog.Combos[cell.ComboKey];
                if (cell.PowerSource.Length > 0) detectedPowerSource = cell.PowerSource;
                cell.FinalizeDerivedMetrics(combo, cell.StressTest ? cell.PowerIdleW : cell.PowerSource == powerSource ? idleWatts : null, options.TargetStreamFps);
                onCellUpdated?.Invoke(cell);

                string fpsStr = cell.Supported
                    ? (cell.Combined ? cell.FullLoad?.Rates ?? "—" : cell.Fps.HasValue ? $"{cell.Fps:F1} FPS{cell.LoadMarker}{(cell.SmoothStreamCount.HasValue ? $" ({cell.StreamLabel}@{cell.TargetStreamFps}帧)" : "")}" : "支持")
                : cell.MatrixStatusLabel.Replace("\n", " · ");
            onLog?.Invoke($"  -> {cell.DirectionLabel} {cell.CodecTitle} {cell.ResolutionName} {cell.BitLabel} {cell.ChromaLabel}: {fpsStr} | {cell.Note}");
            }

            onProgress?.Invoke(cells.Count, cells.Count, "测试完成");

            return new BenchmarkSessionReport
            {
                GeneratedAt = DateTime.Now,
                Target = target,
                Options = options,
                CpuModel = GpuDiscoveryService.GetCpuModelName(),
                OsVersion = GpuDiscoveryService.GetOsVersionSummary(),
                EngineVersionInfo = engine.GetVersionInfo(),
                IdleWatts = idleWatts,
                PowerSourceName = detectedPowerSource,
                PowerUnavailableReason = idleWatts.HasValue ? "" : powerReason,
                Rows = cells,
                NativeCapabilities = nativeCaps
            };
        }
        finally
        {
            engine.RequestStop(false);
            _powerService.SetLivePaused(false);
            PowerTelemetryService.SetSystemBusy(false);
        }
    }

}
