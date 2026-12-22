using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Hardware;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Orchestration;

public sealed class BenchmarkRunner
{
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
                            ToolName = string.IsNullOrEmpty(toolPreview) ? "(无)" : toolPreview,
                            OfficialStatus = OfficialNvidiaMatrix.Lookup(target, dir, codecKey, comboKey, res.Width, res.Height),
                            HwEngineCount = target.GetEngineCount(dir),
                            ConcurrentStreams = options.ResolveConcurrentStreams(target, dir, res.Width, res.Height),
                            TargetStreamFps = options.TargetStreamFps,
                            State = CellRunState.Pending
                        });
                    }
                }
            }
        }
        return cells;
    }

    public Task<List<NativeCapabilityEntry>> ProbeNativeCapabilitiesAsync(
        GpuTargetInfo target, BenchOptions options, CancellationToken ct)
    {
        return _nativeEngine.ProbeCapabilitiesAsync(target, options.Codecs, options.Resolutions, options.Combos, ct);
    }

    // Respect the native worker arrays, driver session limits and high-resolution surface costs.
    private static int StreamLimit(BenchCellResult cell)
    {
        bool decode = cell.Direction == CodecDirection.Decode;
        bool smallCard = !cell.Target.IsLikelyIntegrated && cell.Target.VideoMemoryBytes is > 0 and <= 4_600_000_000L;
        if (cell.Height >= 4320) return smallCard ? (decode ? 2 : 1) : (decode ? 4 : 2);
        if (cell.Height >= 2160)
        {
            if (smallCard) return decode ? 4 : 2;
            bool ampleMemory = cell.Target.IsLikelyIntegrated
                ? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >= 28L * 1024 * 1024 * 1024
                : cell.Target.VideoMemoryBytes >= 8L * 1024 * 1024 * 1024;
            if (ampleMemory && cell.ComboKey.StartsWith("420")) return decode ? 16 : 8;
            return decode ? 8 : 4;
        }
        bool lowMemory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes < 14L * 1024 * 1024 * 1024;
        if (smallCard || lowMemory || cell.ComboKey.StartsWith("444")) return decode ? 16 : 8;
        return decode ? 32 : 16;
    }

    private async Task MeasureAsync(ICodecBenchEngine engine, BenchCellResult cell,
        BenchOptions options, string? sourceFile, Action<string>? log, CancellationToken ct)
    {
        bool sweep = options.PipelineMode == BenchPipelineMode.RealPlayback && !cell.Target.IsSoftware;
        int limit = sweep ? StreamLimit(cell) : 1;
        bool precise = options.SpeedTier == BenchSpeedTier.Precision;
        int target = options.TargetStreamFps;
        int currentStreams = 1;

        bool CapacityStep(LoadPoint step)
        {
            bool pass = cell.AddCapacityStep(step);
            log?.Invoke($"  ① {step.Streams} 路 · 最慢 {step.SlowestFps:F2} FPS · {(pass ? "达标" : "未达标，停止加路")}");
            if (pass && step.Streams < limit)
            {
                currentStreams = step.Streams + 1;
                cell.ProgressText = $"① 路数 · {currentStreams} 路\n预热中";
            }
            return pass;
        }

        async Task<BenchCellResult> Run(int n, bool capacity, bool probe = false)
        {
            ct.ThrowIfCancellationRequested();
            var round = cell.NewRound(n);
            bool watts = !probe && !capacity && options.EnablePowerSampling;
            bool incremental = capacity && options.EngineMode == BenchEngineMode.Ffmpeg;
            currentStreams = incremental ? 1 : n;
            string phase = cell.StressTest ? (probe ? "探测压力" : "持续压测") : capacity ? "① 路数" : sweep ? $"① {cell.StreamLabel} · ② 负载" : "单流";
            cell.ProgressText = $"{phase} · {currentStreams} 路\n预热中";
            round.Measurement = new(precise, watts)
            {
                MinimumSeconds = cell.StressTest && !probe ? 30 : 0,
                CapacityTarget = capacity ? target : null,
                OnCapacityStep = incremental ? CapacityStep : null,
                Progress = text => cell.ProgressText = $"{phase} · {currentStreams} 路\n{text}"
            };
            if (!watts) round.PowerIssue = "未开启";
            try
            {
                await engine.RunCellAsync(round, options.ForStreams(n, capacity), sourceFile, msg => log?.Invoke(msg), ct,
                    capacity ? null : () => _powerService.StartScopedCellPowerSampling(round, watts));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                round.Supported = false;
                round.State = CellRunState.Error;
                round.Note = ex.Message;
            }
            ct.ThrowIfCancellationRequested();
            if (round.Supported && (!round.Measurement.Complete || round.Fps is not > 0 ||
                (sweep && !incremental && (round.ConcurrentStreams != n || round.SlowestFps == null))))
            {
                round.State = CellRunState.Error;
                round.Supported = false;
                round.Note = "并发会话不足或输出中断";
            }
            return round;
        }

        if (cell.StressTest)
        {
            // Probe without waiting for power, then measure a fresh sustained run.
            int chosen = 1;
            for (int n = Math.Min(2, limit); n < limit; n = Math.Min(limit, n * 2))
            {
                var test = await Run(n, false, true);
                log?.Invoke($"  压力探测 · {n} 路 · {(test.Supported ? test.LoadDescription : test.Note)}");
                if (!test.Supported) break;
                chosen = n;
                if (test.LoadVerified) break;
                if (n * 2 >= limit) chosen = limit;
            }
            if (limit <= 2) chosen = limit;
            while (true)
            {
                var stress = await Run(chosen, false);
                if (!stress.Supported && chosen > 1)
                {
                    log?.Invoke($"  {chosen} 路压力测试失败，降低并发 · {stress.Note}");
                    chosen /= 2;
                    continue;
                }
                cell.TakeRound(stress);
                if (!stress.Supported) return;
                RecordLoad(stress);
                cell.Note += $" · 极限压力 {chosen} 路 · {stress.LoadDescription}" +
                    (stress.LoadVerified ? "" : " · 未确认满载");
                return;
            }
        }

        if (!sweep)
        {
            cell.TakeRound(await Run(1, false));
            return;
        }

        void RecordLoad(BenchCellResult result)
        {
            cell.LoadPoints.Add(new(result.ConcurrentStreams, result.Fps!.Value, result.SlowestFps ?? result.Fps.Value)
            {
                Seconds = result.ElapsedSeconds, PowerSampleCount = result.PowerSamples.Count,
                MeanWatts = result.PowerIssue.Length == 0 && result.PowerSamples.Count >= 3
                    ? BenchCellResult.ComputeTrimmedAverage(result.PowerSamples) : null
            });
        }

        // 1. Only a contiguous sequence of passing worker counts establishes capacity.
        // FFmpeg can keep active decoders/encoders alive as a new one joins.
        log?.Invoke($"  ① 最大路数 · 每路至少 {target} FPS");
        string capacityIssue = "";
        bool reuse = options.EngineMode == BenchEngineMode.Ffmpeg;
        for (int n = 1; n <= limit; n++)
        {
            var trial = await Run(reuse ? limit : n, true);
            if (!trial.Supported)
            {
                if (cell.CapacityPoints.Count == 0)
                {
                    cell.TakeRound(trial);
                    return;
                }
                capacityIssue = $" · 路数测试中断：{trial.Note}";
                break;
            }
            if (reuse || !CapacityStep(new(n, trial.Fps!.Value, trial.SlowestFps!.Value)
                { Seconds = trial.ElapsedSeconds })) break;
        }

        // 2. Start a fresh, uncapped throughput measurement. The best trial only
        // selects the starting workload. Its FPS and power never enter the score.
        cell.RecalculateSmoothStreams(target);
        int maxLoad = capacityIssue.Length == 0 ? limit : cell.CapacityPoints.Count;
        int start = cell.CapacityPoints.MaxBy(p => p.Fps)!.Streams;
        BenchCellResult? best = null;
        log?.Invoke("  ② 满载性能 · 不按目标帧率限速");
        for (int n = start; ; n = Math.Min(maxLoad, n * 2))
        {
            var round = await Run(n, false);
            if (!round.Supported || round.SlowestFps is not > 0)
            {
                if (best != null) break;
                if (n > 1)
                {
                    // A session can fail to reopen after a capacity test.
                    maxLoad = n - 1;
                    n = 1;
                    round = await Run(1, false);
                }
                if (!round.Supported || round.SlowestFps is not > 0)
                {
                    cell.TakeRound(round);
                    cell.State = CellRunState.Error;
                    cell.Supported = false;
                    cell.Note = $"负载测试失败：{round.Note}";
                    return;
                }
            }
            RecordLoad(round);
            log?.Invoke($"  ② {n} 路 · 总计 {round.Fps:F1} FPS · {round.LoadDescription} · 功耗采样 {round.PowerSamples.Count} 次");
            bool plateau = best != null && round.Fps <= best.Fps * (precise ? 1.02 : 1.04);
            if (best == null || round.Fps > best.Fps) best = round;
            if (n == maxLoad || plateau) break;
        }
        cell.TakeRound(best!);
        cell.Note += $" · 负载测试 {cell.ConcurrentStreams} 路，{cell.LoadDescription}" +
            (cell.LoadVerified ? "" : " · 未确认满载") + capacityIssue;
    }

    public async Task RunSingleCellAsync(
        GpuTargetInfo target,
        BenchOptions options,
        BenchCellResult cell,
        Action<BenchCellResult>? onCellUpdated,
        Action<string>? onLog,
        CancellationToken ct)
    {
        var engine = GetEngine(options.EngineMode);
        engine.RequestStop(false);
        PowerTelemetryService.SetSystemBusy(true);
        _powerService.SetLivePaused(true);

        try
        {
            cell.LoadPoints.Clear();
            cell.CapacityPoints.Clear();
            cell.ProgressText = "";
            cell.EngineUsage = cell.SlowestFps = cell.PowerIdleW = null;
            cell.PowerIssue = cell.PowerSource = "";
            cell.State = CellRunState.Running;
            cell.PipelineMode = options.PipelineMode;
            cell.StressTest = options.StressTest;
            cell.HwEngineCount = target.GetEngineCount(cell.Direction);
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
            cell.Note = "单格测试中...";
            onCellUpdated?.Invoke(cell);

            string ffTag = options.EngineMode == BenchEngineMode.Ffmpeg ? $" [{_locator.ShortVersionLabel}]" : "";
            onLog?.Invoke($"[单格测试] {target.ShortName} · {engine.DisplayName}{ffTag} · {cell.DirectionLabel} {cell.CodecTitle} {cell.ResolutionName} {cell.BitLabel} {cell.ChromaLabel}");

            string? sourceFile = null;
            if (cell.Direction == CodecDirection.Decode)
            {
                bool preOk = await engine.PreCheckDecodeCellAsync(cell, options, [], msg => onLog?.Invoke(msg), ct);
                if (!preOk)
                {
                    var preCombo = CodecCatalog.Combos[cell.ComboKey];
                    cell.FinalizeDerivedMetrics(preCombo, cell.PowerIdleW, options.TargetStreamFps);
                    onCellUpdated?.Invoke(cell);
                    onLog?.Invoke($"  -> [单格完成] 不支持 | {cell.Note}");
                    return;
                }
                sourceFile = await _sourceManager.EnsureSourceAsync(
                    cell.CodecKey, cell.Width, cell.Height, options.SourceFps, cell.ComboKey, 0, onLog, ct);
            }

            await MeasureAsync(engine, cell, options, sourceFile, onLog, ct);
            var combo = CodecCatalog.Combos[cell.ComboKey];
            cell.FinalizeDerivedMetrics(combo, cell.PowerIdleW, options.TargetStreamFps);
            onCellUpdated?.Invoke(cell);

            string fpsStr = cell.Supported
                ? (cell.Fps.HasValue ? $"{cell.Fps:F1} FPS{(cell.SmoothStreamCount.HasValue ? $" ({cell.StreamLabel}@{cell.TargetStreamFps}帧)" : "")}" : "支持")
                : "不支持";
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
        var engine = GetEngine(options.EngineMode);
        engine.RequestStop(false);
        _ffmpegEngine.ClearProbeCaches();
        _sourceManager.ResetRunDir();

        PowerTelemetryService.SetSystemBusy(true);
        _powerService.SetLivePaused(true);

        try
        {
            string ffVerTag = options.EngineMode == BenchEngineMode.Ffmpeg ? $"[{_locator.ShortVersionLabel}] " : "";
            string engineLogVer = options.EngineMode == BenchEngineMode.Ffmpeg
                ? $"{engine.DisplayName} ({_locator.VersionSummary})"
                : engine.DisplayName;
            string engCntInfo = target.IsSoftware ? "CPU多线程" : $"硬解引擎×{target.DecodeEngineCount} / 硬编引擎×{target.EncodeEngineCount}";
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

            // 2. Measure Idle Power Baseline
            onProgress?.Invoke(0, cells.Count, "正在测量显卡待机功耗基线...");
            var (idleWatts, powerSource, powerReason) = await _powerService.MeasureIdleBaselineAsync(target, options.EnablePowerSampling, ct, options.SpeedTier == BenchSpeedTier.Precision);
            _powerService.SetLivePaused(true);
            if (idleWatts.HasValue)
                onLog?.Invoke($"待机功耗基线: {idleWatts:F1}W ({powerSource})");
            else if (!string.IsNullOrEmpty(powerReason))
                onLog?.Invoke($"功耗采样状态: {powerReason}");

            // 3. Execute cells sequentially with live power sampling
            var sourceCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string detectedPowerSource = powerSource;

            for (int i = 0; i < cells.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var cell = cells[i];
                cell.LoadPoints.Clear();
                cell.CapacityPoints.Clear();
                cell.PipelineMode = options.PipelineMode;
            cell.StressTest = options.StressTest;
                cell.HwEngineCount = target.GetEngineCount(cell.Direction);
                cell.ConcurrentStreams = options.ResolveConcurrentStreams(target, cell.Direction, cell.Width, cell.Height);
                cell.TargetStreamFps = options.TargetStreamFps;
                cell.State = CellRunState.Running;
                onCellUpdated?.Invoke(cell);
                onProgress?.Invoke(i, cells.Count, $"{ffVerTag}[{i + 1}/{cells.Count}] {cell.DirectionLabel} {cell.CodecTitle} {cell.ResolutionName} {cell.BitLabel} {cell.ChromaLabel}");

                string? sourceFile = null;
                if (cell.Direction == CodecDirection.Decode)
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
                        var preCombo = CodecCatalog.Combos[cell.ComboKey];
                        cell.FinalizeDerivedMetrics(preCombo, idleWatts, options.TargetStreamFps);
                        onCellUpdated?.Invoke(cell);
                        onLog?.Invoke($"  -> {cell.DirectionLabel} {cell.CodecTitle} {cell.ResolutionName} {cell.BitLabel} {cell.ChromaLabel}: {cell.SupportLabel} | {cell.Note}");
                        continue;
                    }

                    string srcKey = $"{cell.CodecKey}|{cell.Width}x{cell.Height}|{cell.ComboKey}";
                    if (!sourceCache.TryGetValue(srcKey, out sourceFile))
                    {
                        try
                        {
                            sourceFile = await _sourceManager.EnsureSourceAsync(
                                cell.CodecKey, cell.Width, cell.Height, options.SourceFps, cell.ComboKey, 0, onLog, ct);
                            sourceCache[srcKey] = sourceFile;
                        }
                        catch (Exception ex)
                        {
                            cell.Supported = false;
                            cell.State = CellRunState.Error;
                            cell.Note = ex.Message;
                            onCellUpdated?.Invoke(cell);
                            continue;
                        }
                    }
                }

                try
                {
                    await MeasureAsync(engine, cell, options, sourceFile, onLog, ct);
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

                var combo = CodecCatalog.Combos[cell.ComboKey];
                if (cell.PowerSource.Length > 0) detectedPowerSource = cell.PowerSource;
                cell.FinalizeDerivedMetrics(combo, cell.PowerSource == powerSource ? idleWatts : null, options.TargetStreamFps);
                onCellUpdated?.Invoke(cell);

                string fpsStr = cell.Supported
                    ? (cell.Fps.HasValue ? $"{cell.Fps:F1} FPS{(cell.SmoothStreamCount.HasValue ? $" ({cell.StreamLabel}@{cell.TargetStreamFps}帧)" : "")}" : "支持")
                    : "不支持";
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
