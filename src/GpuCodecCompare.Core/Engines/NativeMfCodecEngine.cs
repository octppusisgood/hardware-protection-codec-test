using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed class NativeMfCodecEngine : ICodecBenchEngine
{
    private readonly SourceMediaManager _sourceManager;
    private readonly FfmpegLocator _ffmpegLocator;

    public NativeMfCodecEngine(SourceMediaManager sourceManager, FfmpegLocator ffmpegLocator)
    {
        _sourceManager = sourceManager;
        _ffmpegLocator = ffmpegLocator;
    }

    public BenchEngineMode Mode => BenchEngineMode.NativeD3d11Mf;
    public string DisplayName => "Windows 原生引擎 (D3D11 Video + MF 硬件 MFT)";

    public string GetVersionInfo()
    {
        return NativeInterop.IsNativeDllAvailable(out string ver) ? ver : ver;
    }

    public void RequestStop(bool stop)
    {
        try { NativeInterop.NativeRequestStop(stop ? 1 : 0); } catch { }
    }

    public Task<List<NativeCapabilityEntry>> ProbeCapabilitiesAsync(
        GpuTargetInfo target,
        IReadOnlyList<string> codecs,
        IReadOnlyList<string> resolutions,
        IReadOnlyList<string> combos,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var results = new List<NativeCapabilityEntry>();
            if (target.IsSoftware || !NativeInterop.IsNativeDllAvailable(out _))
                return results;

            foreach (string codecKey in codecs)
            {
                int codecId = NativeInterop.ToNativeCodecId(codecKey);
                if (codecId == 0) continue;
                string codecTitle = CodecCatalog.Codecs.TryGetValue(codecKey, out var cd) ? cd.DisplayName : codecKey;

                foreach (string resName in resolutions)
                {
                    if (!CodecCatalog.Resolutions.TryGetValue(resName, out var resSpec)) continue;
                    foreach (string comboKey in combos)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!CodecCatalog.Combos.TryGetValue(comboKey, out var combo)) continue;

                        string? unavailable = CodecCatalog.GetUnavailableTestReason(codecKey, comboKey, resSpec.Width, resSpec.Height);
                        if (unavailable == null && codecKey == "vvc") unavailable = "当前原生 D3D11/MF 路径尚未接入 H.266";
                        if (unavailable != null)
                        {
                            results.Add(new NativeCapabilityEntry { CodecKey = codecKey, CodecTitle = codecTitle,
                                ResolutionName = resName, ComboKey = comboKey, ComboDisplay = combo.DisplayName,
                                ProbeSkipped = true, DecodeDetail = unavailable, EncodeDetail = unavailable });
                            continue;
                        }

                        var query = new NativeInterop.NativeCapQuery
                        {
                            LuidLow = target.LuidLow,
                            LuidHigh = target.LuidHigh,
                            DxgiIndex = target.DxgiIndex,
                            CodecId = codecId,
                            Width = resSpec.Width,
                            Height = resSpec.Height,
                            Chroma = NativeInterop.ToNativeChroma(combo.ChromaKey),
                            BitDepth = combo.BitDepth
                        };

                        NativeInterop.NativeProbeCapability(ref query, out var cap);
                        unsafe
                        {
                            results.Add(new NativeCapabilityEntry
                            {
                                CodecKey = codecKey,
                                CodecTitle = codecTitle,
                                ResolutionName = resName,
                                ComboKey = comboKey,
                                ComboDisplay = combo.DisplayName,
                                D3d11DecodeSupported = cap.D3d11DecodeSupported != 0,
                                D3d11ProfileName = NativeInterop.ReadUtf8(cap.D3d11ProfileName, 128),
                                MfHwEncodeSupported = cap.MfHwEncodeSupported != 0,
                                MfEncoderName = NativeInterop.ReadUtf8(cap.MfEncoderName, 128),
                                DecodeDetail = NativeInterop.ReadUtf8(cap.DecodeDetail, 256),
                                EncodeDetail = NativeInterop.ReadUtf8(cap.EncodeDetail, 256)
                            });
                        }
                    }
                }
            }
            return results;
        }, ct);
    }

    internal static bool IsExplicitDecodeCapabilityRejection(NativeCapabilityEntry? cap)
    {
        if (cap == null || cap.ProbeSkipped || cap.D3d11DecodeSupported) return false;
        return cap.DecodeDetail.StartsWith("驱动未暴露 D3D11 解码 Profile (", StringComparison.Ordinal) ||
            cap.DecodeDetail.StartsWith("Profile ", StringComparison.Ordinal) && cap.DecodeDetail.Contains("不支持");
    }

    public async Task<bool> PreCheckDecodeCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        IReadOnlyList<NativeCapabilityEntry> nativeCaps,
        Action<string> log,
        CancellationToken ct)
    {
        if (cell.Target.IsSoftware)
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "原生 D3D11/MF 通路不可用：仅用于物理 GPU；CPU 软编解请切换 FFmpeg 引擎";
            return false;
        }

        if (!NativeInterop.IsNativeDllAvailable(out string dllErr))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = dllErr;
            return false;
        }

        if (cell.RejectUnavailableTestFormat()) return false;
        if (cell.CodecKey == "vvc")
        {
            cell.State = CellRunState.Error;
            cell.Supported = false;
            cell.Note = "当前 D3D11/MF 路径尚未接入 H.266；请使用 FFmpeg/QSV";
            return false;
        }

        if (NativeInterop.ToNativeCodecId(cell.CodecKey) == 0)
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = $"原生 D3D11/MF 尚未接入格式 {cell.CodecKey}";
            return false;
        }

        var cap = nativeCaps.FirstOrDefault(c =>
            c.CodecKey.Equals(cell.CodecKey, StringComparison.OrdinalIgnoreCase) &&
            c.ResolutionName.Equals(cell.ResolutionName, StringComparison.OrdinalIgnoreCase) &&
            c.ComboKey.Equals(cell.ComboKey, StringComparison.OrdinalIgnoreCase));

        if (cap == null)
        {
            var single = await ProbeCapabilitiesAsync(cell.Target, [cell.CodecKey], [cell.ResolutionName], [cell.ComboKey], ct);
            cap = single.FirstOrDefault();
        }

        if (cap != null && !cap.D3d11DecodeSupported)
        {
            cell.Supported = false;
            cell.State = IsExplicitDecodeCapabilityRejection(cap) ? CellRunState.Unsupported : CellRunState.Error;
            cell.Note = $"D3D11 能力预检：{cap.DecodeDetail}";
            return false;
        }

        return true;
    }

    public async Task RunCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        string? sourceFile,
        Action<string> log,
        CancellationToken ct,
        Func<IDisposable?>? beginSteadyPowerScope = null)
    {
        if (cell.Target.IsSoftware)
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "原生 D3D11/MF 通路不可用：仅用于物理 GPU；CPU 软编解请切换 FFmpeg 引擎";
            return;
        }

        if (!NativeInterop.IsNativeDllAvailable(out string dllErr))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = dllErr;
            return;
        }

        if (cell.RejectUnavailableTestFormat()) return;
        if (cell.CodecKey == "vvc")
        {
            cell.State = CellRunState.Error;
            cell.Supported = false;
            cell.Note = "当前 D3D11/MF 路径尚未接入 H.266；请使用 FFmpeg/QSV";
            return;
        }

        int codecId = NativeInterop.ToNativeCodecId(cell.CodecKey);
        if (codecId == 0)
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = $"原生 D3D11/MF 尚未接入格式 {cell.CodecKey}";
            return;
        }

        var combo = CodecCatalog.Combos[cell.ComboKey];
        if (cell.Direction == CodecDirection.Decode)
        {
            await RunNativeDecodeAsync(cell, options, codecId, combo, sourceFile, log, ct, beginSteadyPowerScope);
        }
        else
        {
            await RunNativeEncodeAsync(cell, options, codecId, combo, log, ct, beginSteadyPowerScope);
        }
    }

    internal async Task<FfmpegCodecEngine.FormatRetest> RetestFormatAsync(BenchCellResult cell, BenchOptions options,
        string? source, CancellationToken ct)
    {
        if (!NativeInterop.IsNativeDllAvailable(out string error))
            return new(false, true, error);
        int codec = NativeInterop.ToNativeCodecId(cell.CodecKey);
        if (codec == 0 || cell.CodecKey == "vvc")
            return new(false, true, "Windows 原生引擎未接入该编码格式");
        var combo = CodecCatalog.Combos[cell.ComboKey];
        string? input = source;
        if (cell.Direction == CodecDirection.Decode)
        {
            if (source == null) return new(false, true, "原生复测缺少已验证的解码素材");
            input = await _sourceManager.EnsureMp4ForNativeDecodeAsync(source, cell.CodecKey, ct);
            if (string.IsNullOrEmpty(input)) return new(false, true, "原生复测素材封装失败");
        }
        using var stop = ct.Register(() => RequestStop(true));
        var result = await Task.Run(() =>
        {
            unsafe
            {
                if (cell.Direction == CodecDirection.Decode)
                {
                    var req = new NativeInterop.NativeDecodeRequest
                    {
                        LuidLow = cell.Target.LuidLow, LuidHigh = cell.Target.LuidHigh, DxgiIndex = cell.Target.DxgiIndex,
                        CodecId = codec, Width = cell.Width, Height = cell.Height, Chroma = NativeInterop.ToNativeChroma(combo.ChromaKey),
                        BitDepth = combo.BitDepth, QuickCheckOnly = 2, DumpRawFrames = 4,
                        PipelineMode = NativeInterop.PipePlatform, StreamCount = 1
                    };
                    NativeInterop.WriteUtf8(req.InputPathUtf8, 1024, input);
                    NativeInterop.NativeRunDecodeBench(ref req, out var decoded);
                    return decoded;
                }
                else
                {
                    var req = new NativeInterop.NativeEncodeRequest
                    {
                        LuidLow = cell.Target.LuidLow, LuidHigh = cell.Target.LuidHigh, DxgiIndex = cell.Target.DxgiIndex,
                        CodecId = codec, Width = cell.Width, Height = cell.Height, Fps = options.SourceFps,
                        Chroma = NativeInterop.ToNativeChroma(combo.ChromaKey), BitDepth = combo.BitDepth,
                        UniformBitrate = 1, TargetBitrateBps = CodecCatalog.GetTargetBitrateBps(cell.Width, cell.Height, cell.ComboKey),
                        Quality = options.Quality, QualityVsSpeed = 35, QuickCheckOnly = 2, ProbeFrames = 8,
                        PipelineMode = NativeInterop.PipePlatform, StreamCount = 1
                    };
                    NativeInterop.NativeRunEncodeBench(ref req, out var encoded);
                    return encoded;
                }
            }
        }, ct);
        ct.ThrowIfCancellationRequested();
        string reason;
        unsafe { reason = NativeInterop.ReadUtf8(result.ErrorMessage, 512); }
        bool verified = result.Supported != 0 && result.HardwareVerified != 0 && result.Frames >= 6 &&
            result.PsnrVerified != 0 && result.PsnrDb >= (cell.Direction == CodecDirection.Decode ? 32 : 25);
        return verified
            ? new(true, false, $"Windows 原生实际硬件输出及 PSNR {result.PsnrDb:F1} dB 已验证")
            : new(false, false, $"Windows 原生复测：{(reason.Length > 0 ? reason : "未取得可验证的完整输出与画质")}");
    }

    private static Task<NativeInterop.NativeBenchResult> RunNativeWithScopedPowerAsync(
        BenchCellResult cell, Func<IDisposable?>? beginSteadyPowerScope,
        Func<NativeInterop.NativeBenchResult> nativeCall, CancellationToken ct)
        => Task.Run(() =>
        {
            IDisposable? sampler = null;
            long? minFrames = null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            bool memoryAborted = false;
            double lastMemoryCheck = 0;
            NativeInterop.MeasurementObserver observer = (phase, frames, seconds) =>
            {
                // Never let a telemetry exception unwind through native worker code.
                try
                {
                    if (phase == 3)
                    {
                        double now = clock.Elapsed.TotalSeconds;
                        if (cell.ConcurrentStreams > 1 && now - lastMemoryCheck >= 0.5)
                        {
                            lastMemoryCheck = now;
                            if (GpuCodecCompare.Core.Orchestration.BenchmarkRunner.IsCriticalMemoryPressure())
                            {
                                memoryAborted = true;
                                return 1;
                            }
                        }
                        if (ct.IsCancellationRequested || cell.Measurement.Observe(seconds, frames, realtimeMinimum: minFrames)) return 1;
                        return cell.Measurement.RestartRequested ? 2 : 0;
                    }
                    if (phase == 1)
                    {
                        if (cell.IsBasic) cell.Measurement.WarmupSeconds ??= clock.Elapsed.TotalSeconds;
                        sampler = beginSteadyPowerScope?.Invoke();
                    }
                    if (phase == 0)
                    {
                        sampler?.Dispose();
                        sampler = null;
                        if (cell.Measurement.RestartRequested) cell.Measurement.Restart();
                    }
                    if (phase == 2 || phase == 4) minFrames = frames;
                }
                catch (Exception ex)
                {
                    cell.PowerIssue = ex.Message;
                    cell.Measurement.DisablePower();
                    if (phase == 3) return 1;
                }
                return 0;
            };
            cell.Measurement.WorkerPids.TryAdd(Environment.ProcessId, 0);
            NativeInterop.NativeSetMeasurementObserver(observer);
            try
            {
                if (cell.Measurement.RealtimeFps is int fps) NativeInterop.NativeSetRealtimeFps(fps);
                using var registration = ct.Register(() => NativeInterop.NativeRequestStop(1));
                var result = nativeCall();
                ct.ThrowIfCancellationRequested();
                if (memoryAborted) throw new InvalidOperationException("测量期间系统内存或提交余量不足，已停止此轮");
                if (minFrames.HasValue && result.ElapsedSec > 0)
                    cell.SlowestFps = cell.Measurement.MinimumRate(minFrames.Value, result.ElapsedSec);
                if (cell.IsRealtime && cell.Measurement.Complete && result.ActiveStreams > 0)
                {
                    result.Frames = (int)cell.Measurement.CountedFrames(result.Frames, result.ActiveStreams);
                    result.ElapsedSec = cell.Measurement.CountedSeconds(result.ElapsedSec);
                    result.Fps = result.Frames / result.ElapsedSec;
                }
                return result;
            }
            finally
            {
                NativeInterop.NativeSetMeasurementObserver(null);
                GC.KeepAlive(observer);
                sampler?.Dispose();
            }
        }, ct);

    private async Task RunNativeDecodeAsync(
        BenchCellResult cell,
        BenchOptions options,
        int codecId,
        PixelCombo combo,
        string? sourceFile,
        Action<string> log,
        CancellationToken ct,
        Func<IDisposable?>? beginSteadyPowerScope = null)
    {
        if (string.IsNullOrEmpty(sourceFile) || !File.Exists(sourceFile))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "缺少解码测试源素材";
            return;
        }

        // Remux without re-encoding to a Media Foundation-compatible container.
        string mp4Source = await _sourceManager.EnsureMp4ForNativeDecodeAsync(sourceFile, cell.CodecKey, ct);
        if (string.IsNullOrEmpty(mp4Source) || !File.Exists(mp4Source))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "素材封装失败：无法封装为 MF 原生可读的码流容器";
            return;
        }

        int targetStreams = options.ResolveConcurrentStreams(cell.Target, CodecDirection.Decode, cell.Width, cell.Height);
        int pipeMode = options.PipelineMode switch
        {
            BenchPipelineMode.Basic when options.IsBasic => options.CodecScope ? NativeInterop.PipeGpuOnly : NativeInterop.PipePlatform,
            BenchPipelineMode.Basic => NativeInterop.PipeRealPlayback,
            BenchPipelineMode.RealPlayback or BenchPipelineMode.RealtimeCapacity => NativeInterop.PipeRealPlayback,
            BenchPipelineMode.Platform => NativeInterop.PipePlatform,
            _ => NativeInterop.PipeGpuOnly
        };
        double warmupSec = options.IsBasic || options.IsMultiStreamPipeline
            ? options.WarmupDurationSeconds
            : (options.EnablePowerSampling ? 1.5 : 0.45);

        var nativeRes = await RunNativeWithScopedPowerAsync(cell, beginSteadyPowerScope, () =>
        {
            var req = new NativeInterop.NativeDecodeRequest
            {
                LuidLow = cell.Target.LuidLow,
                LuidHigh = cell.Target.LuidHigh,
                DxgiIndex = cell.Target.DxgiIndex,
                CodecId = codecId,
                Width = cell.Width,
                Height = cell.Height,
                Chroma = NativeInterop.ToNativeChroma(combo.ChromaKey),
                BitDepth = combo.BitDepth,
                ZeroCopy = options.PipelineMode == BenchPipelineMode.GpuOnly || options.CodecScope || (options.IsLoadRound && !cell.IsRealtime && !cell.StressTest) ? 1 : 0,
                QuickCheckOnly = 0,
                DumpRawFrames = 4,
                PipelineMode = pipeMode,
                StreamCount = targetStreams,
                DurationSec = 0, // observer controls steady-state completion
                WarmupSec = warmupSec
            };
            unsafe
            {
                NativeInterop.WriteUtf8(req.InputPathUtf8, 1024, mp4Source);
                NativeInterop.WriteUtf8(req.DumpOutPathUtf8, 1024, "");
            }
            NativeInterop.NativeRunDecodeBench(ref req, out var res);
            return res;
        }, ct);

        string decTool, decErr, decNote;
        unsafe
        {
            decTool = NativeInterop.ReadUtf8(nativeRes.ToolName, 128);
            decErr = NativeInterop.ReadUtf8(nativeRes.ErrorMessage, 512);
            decNote = NativeInterop.ReadUtf8(nativeRes.Note, 512);
        }

        cell.ToolName = decTool;
        if (nativeRes.Supported == 0 || nativeRes.HardwareVerified == 0)
        {
            cell.Supported = false;
            // SourceReader failures can be missing extensions, configuration errors or
            // driver failures. Only the separate capability query can establish rejection.
            cell.FormatMismatch = decErr.Contains("输出格式与请求位深/色度不匹配", StringComparison.Ordinal);
            cell.State = cell.FormatMismatch ? CellRunState.Unsupported : CellRunState.Error;
            cell.Note = string.IsNullOrEmpty(decErr) ? "原生 D3D11/MF 未确认解码输出" : decErr;
            return;
        }

        cell.Supported = true;
        cell.State = CellRunState.Supported;
        cell.Frames = nativeRes.Frames;
        cell.ConcurrentStreams = Math.Max(1, nativeRes.ActiveStreams);
        cell.ElapsedSeconds = Math.Round(nativeRes.ElapsedSec, 2);
        cell.Fps = Math.Round(nativeRes.Fps, 1);
        cell.Note = decNote;
        cell.DataPath = decNote;

        // In-process in-memory/GPU PSNR result computed directly by GpuCodecNative.dll (zero .raw disk files)
        if (nativeRes.PsnrVerified != 0)
        {
            double psnr = nativeRes.PsnrDb;
            cell.PsnrDb = Math.Round(psnr, 1);
            if (psnr < 32.0)
            {
                cell.Supported = false;
                cell.State = CellRunState.Error;
                cell.Fps = null;
                cell.Note = $"原生解码画面客观校验失败 (PSNR {psnr:F1}dB < 32dB)";
            }
            else
            {
                cell.FormatVerified = true;
                cell.Note = $"{cell.Note} · 校验PSNR {cell.PsnrDb:F1}dB";
            }
        }
    }

    private async Task RunNativeEncodeAsync(
        BenchCellResult cell,
        BenchOptions options,
        int codecId,
        PixelCombo combo,
        Action<string> log,
        CancellationToken ct,
        Func<IDisposable?>? beginSteadyPowerScope = null)
    {
        // Keep QualityVsSpeed balanced toward throughput (p4 -> 35) so MF MFT matches FFmpeg balanced presets
        int qvs = options.Preset.ToLowerInvariant() switch
        {
            "p1" => 10, "p2" => 20, "p3" => 30, "p4" => 35, "p5" => 55, "p6" => 75, "p7" => 90,
            _ => 35
        };

        int targetStreams = options.ResolveConcurrentStreams(cell.Target, CodecDirection.Encode, cell.Width, cell.Height);
        int pipeMode = options.PipelineMode switch
        {
            BenchPipelineMode.Basic when options.IsBasic => options.CodecScope ? NativeInterop.PipeGpuOnly : NativeInterop.PipePlatform,
            BenchPipelineMode.Basic => NativeInterop.PipeRealPlayback,
            BenchPipelineMode.RealPlayback or BenchPipelineMode.RealtimeCapacity => NativeInterop.PipeRealPlayback,
            BenchPipelineMode.Platform => NativeInterop.PipePlatform,
            _ => NativeInterop.PipeGpuOnly
        };
        double warmupSec = options.IsBasic || options.IsMultiStreamPipeline
            ? options.WarmupDurationSeconds
            : (options.EnablePowerSampling ? 1.5 : 0.45);

        var nativeRes = await RunNativeWithScopedPowerAsync(cell, beginSteadyPowerScope, () =>
        {
            var req = new NativeInterop.NativeEncodeRequest
            {
                LuidLow = cell.Target.LuidLow,
                LuidHigh = cell.Target.LuidHigh,
                DxgiIndex = cell.Target.DxgiIndex,
                CodecId = codecId,
                Width = cell.Width,
                Height = cell.Height,
                Fps = options.SourceFps,
                Chroma = NativeInterop.ToNativeChroma(combo.ChromaKey),
                BitDepth = combo.BitDepth,
                ZeroCopy = options.PipelineMode == BenchPipelineMode.GpuOnly || options.CodecScope || (options.IsLoadRound && !cell.IsRealtime && !cell.StressTest) ? 1 : 0,
                UniformBitrate = options.UniformBitrate ? 1 : 0,
                TargetBitrateBps = CodecCatalog.GetTargetBitrateBps(cell.Width, cell.Height, cell.ComboKey),
                Quality = options.Quality,
                QualityVsSpeed = qvs,
                QuickCheckOnly = 0,
                ProbeFrames = 8,
                PipelineMode = pipeMode,
                StreamCount = targetStreams,
                DurationSec = 0, // observer controls steady-state completion
                WarmupSec = warmupSec
            };
            unsafe
            {
                NativeInterop.WriteUtf8(req.ProbeOutPathUtf8, 1024, "");
                NativeInterop.WriteUtf8(req.RefRawOutPathUtf8, 1024, "");
            }
            NativeInterop.NativeRunEncodeBench(ref req, out var res);
            return res;
        }, ct);

        string toolName, err, note;
        unsafe
        {
            toolName = NativeInterop.ReadUtf8(nativeRes.ToolName, 128);
            err = NativeInterop.ReadUtf8(nativeRes.ErrorMessage, 512);
            note = NativeInterop.ReadUtf8(nativeRes.Note, 512);
        }

        cell.ToolName = toolName;
        if (nativeRes.Supported == 0 || nativeRes.HardwareVerified == 0)
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = string.IsNullOrEmpty(err) ? "原生 MF 未确认硬件编码输出" : err;
            var mismatch = System.Text.RegularExpressions.Regex.Match(err, @"实测码流\s+4:([024]):([024])\s+(8|10|12)-bit");
            if (mismatch.Success)
            {
                string actual = $"4{mismatch.Groups[1].Value}{mismatch.Groups[2].Value}-{mismatch.Groups[3].Value}";
                if (CodecCatalog.Combos.TryGetValue(actual, out var actualCombo) && actual != cell.ComboKey)
                {
                    cell.FormatMismatch = true;
                    cell.State = CellRunState.Unsupported;
                    cell.OutputPixelFormat = actualCombo.FfmpegPixFmt;
                }
            }
            return;
        }

        // Bitstream chroma/bit-depth & objective PSNR verified in-process by GpuCodecNative.dll (zero .raw / probe disk files)
        double? verifiedPsnr = nativeRes.PsnrVerified != 0 ? nativeRes.PsnrDb : null;
        if (verifiedPsnr.HasValue && Math.Round(verifiedPsnr.Value, 1) < 25.0)
        {
            double roundedPsnr = Math.Round(verifiedPsnr.Value, 1);
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.PsnrDb = roundedPsnr;
            cell.Note = $"原生硬件 MFT 输出画面严重失真 (PSNR {roundedPsnr:F1}dB < 25dB)";
            return;
        }

        cell.Supported = true;
        cell.State = CellRunState.Supported;
        cell.Frames = nativeRes.Frames;
        cell.ConcurrentStreams = Math.Max(1, nativeRes.ActiveStreams);
        cell.ElapsedSeconds = Math.Round(nativeRes.ElapsedSec, 2);
        cell.Fps = Math.Round(nativeRes.Fps, 1);
        cell.BitrateMbps = nativeRes.BitrateMbps > 0 ? Math.Round(nativeRes.BitrateMbps, 2) : null;
        cell.PsnrDb = verifiedPsnr.HasValue ? Math.Round(verifiedPsnr.Value, 1) : null;
        cell.FormatVerified = verifiedPsnr is >= 25;
        cell.DataPath = note;
        cell.OutputPixelFormat = combo.FfmpegPixFmt;
        note = $"实测输出 {combo.FfmpegPixFmt} · {note}";
        if (cell.BitrateMbps.HasValue) note = $"{note} · 码率 {cell.BitrateMbps:F2}Mbps";
        if (cell.PsnrDb.HasValue) note = $"{note} · PSNR {cell.PsnrDb:F1}dB";
        cell.Note = note;
    }
}
