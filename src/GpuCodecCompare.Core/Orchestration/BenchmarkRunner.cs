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
                            PipelineMode = options.PipelineMode,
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
            cell.State = CellRunState.Running;
            cell.PipelineMode = options.PipelineMode;
            cell.HwEngineCount = target.GetEngineCount(cell.Direction);
            cell.ConcurrentStreams = options.ResolveConcurrentStreams(target, cell.Direction, cell.Width, cell.Height);
            cell.TargetStreamFps = options.TargetStreamFps;
            cell.Supported = false;
            cell.Fps = null;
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

            string detectedPowerSource = "";
            Func<IDisposable?>? beginSteadyPowerScope = options.EnablePowerSampling
                ? () => _powerService.StartScopedCellPowerSampling(target, cell.PowerSamples, src =>
                {
                    if (string.IsNullOrEmpty(detectedPowerSource)) detectedPowerSource = src;
                }, cell.PackagePowerSamples)
                : null;

            await engine.RunCellAsync(cell, options, sourceFile, msg => onLog?.Invoke(msg), ct, beginSteadyPowerScope);

            var combo = CodecCatalog.Combos[cell.ComboKey];
            cell.PowerSource = detectedPowerSource;
            cell.FinalizeDerivedMetrics(combo, cell.PowerIdleW, options.TargetStreamFps);
            onCellUpdated?.Invoke(cell);

            string fpsStr = cell.Supported
                ? (cell.Fps.HasValue ? $"{cell.Fps:F1} FPS{(cell.SmoothStreamCount.HasValue ? $" ({cell.SmoothStreamCount}路@{cell.TargetStreamFps}帧)" : "")}" : "支持")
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
            var (idleWatts, powerSource, powerReason) = await _powerService.MeasureIdleBaselineAsync(target, options.EnablePowerSampling, ct);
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
                cell.PipelineMode = options.PipelineMode;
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

                Func<IDisposable?>? beginSteadyPowerScope = options.EnablePowerSampling
                    ? () => _powerService.StartScopedCellPowerSampling(target, cell.PowerSamples, src =>
                    {
                        if (string.IsNullOrEmpty(detectedPowerSource)) detectedPowerSource = src;
                    }, cell.PackagePowerSamples)
                    : null;

                try
                {
                    await engine.RunCellAsync(cell, options, sourceFile, msg => onLog?.Invoke(msg), ct, beginSteadyPowerScope);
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
                cell.PowerSource = detectedPowerSource;
                cell.FinalizeDerivedMetrics(combo, idleWatts, options.TargetStreamFps);
                onCellUpdated?.Invoke(cell);

                string fpsStr = cell.Supported
                    ? (cell.Fps.HasValue ? $"{cell.Fps:F1} FPS{(cell.SmoothStreamCount.HasValue ? $" ({cell.SmoothStreamCount}路@{cell.TargetStreamFps}帧)" : "")}" : "支持")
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
