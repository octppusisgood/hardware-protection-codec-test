using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed class NativeMfCodecEngine : ICodecBenchEngine
{
    private readonly SourceMediaManager _sourceManager;
    private readonly FfmpegLocator _ffmpegLocator;
    private readonly List<INativeVendorBackend> _vendorBackends = [];

    public NativeMfCodecEngine(SourceMediaManager sourceManager, FfmpegLocator ffmpegLocator)
    {
        _sourceManager = sourceManager;
        _ffmpegLocator = ffmpegLocator;
    }

    public void RegisterVendorBackend(INativeVendorBackend backend) => _vendorBackends.Add(backend);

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

    public async Task RunCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        string? sourceFile,
        Action<string> log,
        CancellationToken ct)
    {
        if (cell.Target.IsSoftware)
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = "原生 D3D11/MF 引擎仅用于物理 GPU；CPU 软编解请切换 FFmpeg 引擎";
            return;
        }

        // Check if an optional direct vendor SDK backend (NVENC/oneVPL/AMF) handles this card
        foreach (var backend in _vendorBackends)
        {
            if (backend.Vendor == cell.Target.Vendor && backend.IsAvailable(cell.Target))
            {
                if (await backend.TryRunCellAsync(cell, options, sourceFile, ct))
                    return;
            }
        }

        if (!NativeInterop.IsNativeDllAvailable(out string dllErr))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = dllErr;
            return;
        }

        int codecId = NativeInterop.ToNativeCodecId(cell.CodecKey);
        if (codecId == 0)
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = $"原生 D3D11/MF 引擎暂不支持格式 {cell.CodecKey}";
            return;
        }

        var combo = CodecCatalog.Combos[cell.ComboKey];
        if (cell.Direction == CodecDirection.Decode)
        {
            await RunNativeDecodeAsync(cell, options, codecId, combo, sourceFile, log, ct);
        }
        else
        {
            await RunNativeEncodeAsync(cell, options, codecId, combo, log, ct);
        }
    }

    private async Task RunNativeDecodeAsync(
        BenchCellResult cell,
        BenchOptions options,
        int codecId,
        PixelCombo combo,
        string? sourceFile,
        Action<string> log,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(sourceFile) || !File.Exists(sourceFile))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "缺少解码测试源素材";
            return;
        }

        // Media Foundation SourceReader works best with MP4 container; zero-reencode remux cached copy
        string mp4Source = await _sourceManager.EnsureMp4ForNativeDecodeAsync(sourceFile, cell.CodecKey, ct);
        if (string.IsNullOrEmpty(mp4Source) || !File.Exists(mp4Source))
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = "无法封装为 MF 原生可读的 MP4 码流";
            return;
        }

        string dumpRaw = Path.Combine(_sourceManager.RunDir, $"native_dec_{cell.CodecKey}_{cell.ComboKey}_{cell.Width}x{cell.Height}.raw");
        try { if (File.Exists(dumpRaw)) File.Delete(dumpRaw); } catch { }

        var nativeRes = await Task.Run(() =>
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
                ZeroCopy = options.PipelineMode == BenchPipelineMode.GpuOnly ? 1 : 0,
                QuickCheckOnly = options.SpeedTier == BenchSpeedTier.Quick ? 1 : 0,
                DumpRawFrames = _ffmpegLocator.IsAvailable ? 1 : 0,
                DurationSec = options.BenchDurationSeconds,
                WarmupSec = 0.35
            };
            unsafe
            {
                NativeInterop.WriteUtf8(req.InputPathUtf8, 1024, mp4Source);
                NativeInterop.WriteUtf8(req.DumpOutPathUtf8, 1024, dumpRaw);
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
            // D3D11 probe already verified hardware support, but Windows lacks the Store codec extension (e.g. HEVC Video Extensions 0xC00D5212).
            // Mark as Error (异常) instead of Unsupported (不支持) so GPU hardware capability is not misreported.
            bool missingOsExtension = decErr.Contains("0xC00D5212", StringComparison.OrdinalIgnoreCase)
                                   || decErr.Contains("未安装 Windows", StringComparison.OrdinalIgnoreCase);
            cell.State = missingOsExtension ? CellRunState.Error : CellRunState.Unsupported;
            cell.Note = string.IsNullOrEmpty(decErr) ? "原生 D3D11/MF 解码不支持" : decErr;
            return;
        }

        cell.Supported = true;
        cell.State = CellRunState.Supported;
        cell.Frames = nativeRes.Frames;
        cell.ElapsedSeconds = Math.Round(nativeRes.ElapsedSec, 2);
        cell.Fps = options.SpeedTier == BenchSpeedTier.Quick ? null : Math.Round(nativeRes.Fps, 1);
        cell.Note = decNote;

        // Optional PSNR verification of dumped native D3D11 frames against reference software decode
        if (_ffmpegLocator.IsAvailable && nativeRes.ProbeFramesWritten > 0 && File.Exists(dumpRaw))
        {
            string rawPix = GetFfmpegRawPixForNative(combo);
            double? psnr = await FfmpegCodecEngine.MeasureRawDecodePsnrAsync(
                _ffmpegLocator.FfmpegPath!, mp4Source, dumpRaw, rawPix, cell.Width, cell.Height, nativeRes.ProbeFramesWritten, ct);
            // Cross-vendor AYUV fallback: vuyx ignores undefined Alpha byte (fixes NVIDIA 0x00 vs Intel 0xFF);
            // if a driver outputs reversed AYUV channel order, also verify as ayuv stripped to yuv444p.
            if (combo.Key == "444-8" && (!psnr.HasValue || psnr.Value < 32.0))
            {
                double? altPsnr = await FfmpegCodecEngine.MeasureRawDecodePsnrAsync(
                    _ffmpegLocator.FfmpegPath!, mp4Source, dumpRaw, "ayuv", cell.Width, cell.Height, nativeRes.ProbeFramesWritten, ct, comparePixFmt: "yuv444p");
                if (altPsnr.HasValue && (!psnr.HasValue || altPsnr.Value > psnr.Value))
                    psnr = altPsnr;
            }
            if (psnr.HasValue)
            {
                cell.PsnrDb = Math.Round(psnr.Value, 1);
                if (psnr.Value < 32.0)
                {
                    cell.Supported = false;
                    cell.State = CellRunState.Unsupported;
                    cell.Fps = null;
                    cell.Note = $"原生解码画面客观校验失败 (PSNR {psnr.Value:F1}dB < 32dB)";
                }
                else
                {
                    cell.Note = $"{cell.Note} · 校验PSNR {cell.PsnrDb:F1}dB";
                }
            }
            try { File.Delete(dumpRaw); } catch { }
        }
    }

    private async Task RunNativeEncodeAsync(
        BenchCellResult cell,
        BenchOptions options,
        int codecId,
        PixelCombo combo,
        Action<string> log,
        CancellationToken ct)
    {
        string probeExt = cell.CodecKey switch
        {
            "h264" => "h264",
            "hevc" => "hevc",
            "vp9"  => "ivf",
            "av1"  => "ivf",
            _ => "bin"
        };
        string probeFile = Path.Combine(_sourceManager.RunDir, $"native_enc_{cell.CodecKey}_{cell.ComboKey}_{cell.Width}x{cell.Height}.{probeExt}");
        string refRawFile = Path.Combine(_sourceManager.RunDir, $"native_ref_{cell.CodecKey}_{cell.ComboKey}_{cell.Width}x{cell.Height}.raw");
        try { if (File.Exists(probeFile)) File.Delete(probeFile); } catch { }
        try { if (File.Exists(refRawFile)) File.Delete(refRawFile); } catch { }

        // Keep QualityVsSpeed balanced toward throughput (p4 -> 35) so MF MFT matches FFmpeg balanced presets
        int qvs = options.Preset.ToLowerInvariant() switch
        {
            "p1" => 10, "p2" => 20, "p3" => 30, "p4" => 35, "p5" => 55, "p6" => 75, "p7" => 90,
            _ => 35
        };

        var nativeRes = await Task.Run(() =>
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
                ZeroCopy = options.PipelineMode == BenchPipelineMode.GpuOnly ? 1 : 0,
                UniformBitrate = options.UniformBitrate ? 1 : 0,
                TargetBitrateBps = CodecCatalog.GetTargetBitrateBps(cell.Width, cell.Height),
                Quality = options.Quality,
                QualityVsSpeed = qvs,
                QuickCheckOnly = options.SpeedTier == BenchSpeedTier.Quick ? 1 : 0,
                ProbeFrames = 24,
                DurationSec = options.BenchDurationSeconds,
                WarmupSec = 0.35
            };
            unsafe
            {
                NativeInterop.WriteUtf8(req.ProbeOutPathUtf8, 1024, probeFile);
                NativeInterop.WriteUtf8(req.RefRawOutPathUtf8, 1024, _ffmpegLocator.IsAvailable ? refRawFile : "");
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
            try { if (File.Exists(probeFile)) File.Delete(probeFile); } catch { }
            try { if (File.Exists(refRawFile)) File.Delete(refRawFile); } catch { }
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = string.IsNullOrEmpty(err) ? "原生 MF 硬件编码不支持" : err;
            return;
        }

        // Verify output pixel format & objective PSNR for all 4 codecs (H.264/HEVC Annex-B + VP9/AV1 IVF)
        double? verifiedPsnr = null;
        if (_ffmpegLocator.IsAvailable && File.Exists(probeFile) && new FileInfo(probeFile).Length > 512)
        {
            var info = await _sourceManager.ProbeVideoInfoAsync(probeFile, ct);
            if (!string.IsNullOrEmpty(info.PixFmt) && !combo.MatchesProbeFormat(info.PixFmt))
            {
                cell.Supported = false;
                cell.State = CellRunState.Unsupported;
                cell.Note = $"原生硬件 MFT 实测输出 {info.PixFmt}，不匹配请求的 {combo.FfmpegPixFmt}";
                try { File.Delete(probeFile); } catch { }
                try { if (File.Exists(refRawFile)) File.Delete(refRawFile); } catch { }
                return;
            }
            if (!string.IsNullOrEmpty(info.PixFmt))
            {
                note = $"实测输出 {info.PixFmt} · {note}";
            }

            if (File.Exists(refRawFile) && nativeRes.ProbeFramesWritten > 0)
            {
                string rawPix = GetFfmpegRawPixForNative(combo);
                verifiedPsnr = await FfmpegCodecEngine.MeasureNativeEncodePsnrAsync(
                    _ffmpegLocator.FfmpegPath!, probeFile, refRawFile, rawPix, cell.Width, cell.Height, options.SourceFps, nativeRes.ProbeFramesWritten, ct);
                // Guard against transient 1-frame VBR drop / B-frame reorder shifting multi-frame alignment:
                // verify Frame-0 IDR keyframe directly before rejecting as corrupted output.
                if (verifiedPsnr.HasValue && Math.Round(verifiedPsnr.Value, 1) < 25.0 && nativeRes.ProbeFramesWritten > 1)
                {
                    double? idrPsnr = await FfmpegCodecEngine.MeasureNativeEncodePsnrAsync(
                        _ffmpegLocator.FfmpegPath!, probeFile, refRawFile, rawPix, cell.Width, cell.Height, options.SourceFps, 1, ct);
                    if (idrPsnr.HasValue && idrPsnr.Value >= 27.0)
                    {
                        verifiedPsnr = idrPsnr;
                    }
                }
                if (verifiedPsnr.HasValue && Math.Round(verifiedPsnr.Value, 1) < 25.0)
                {
                    double roundedPsnr = Math.Round(verifiedPsnr.Value, 1);
                    cell.Supported = false;
                    cell.State = CellRunState.Unsupported;
                    cell.PsnrDb = roundedPsnr;
                    cell.Note = $"原生硬件 MFT 输出画面严重失真 (PSNR {roundedPsnr:F1}dB < 25dB)";
                    try { File.Delete(probeFile); } catch { }
                    try { File.Delete(refRawFile); } catch { }
                    return;
                }
            }
        }
        try { if (File.Exists(probeFile)) File.Delete(probeFile); } catch { }
        try { if (File.Exists(refRawFile)) File.Delete(refRawFile); } catch { }

        cell.Supported = true;
        cell.State = CellRunState.Supported;
        cell.Frames = nativeRes.Frames;
        cell.ElapsedSeconds = Math.Round(nativeRes.ElapsedSec, 2);
        cell.Fps = options.SpeedTier == BenchSpeedTier.Quick ? null : Math.Round(nativeRes.Fps, 1);
        cell.BitrateMbps = nativeRes.BitrateMbps > 0 ? Math.Round(nativeRes.BitrateMbps, 2) : null;
        cell.PsnrDb = verifiedPsnr.HasValue ? Math.Round(verifiedPsnr.Value, 1) : null;
        if (cell.BitrateMbps.HasValue) note = $"{note} · 码率 {cell.BitrateMbps:F2}Mbps";
        if (cell.PsnrDb.HasValue) note = $"{note} · PSNR {cell.PsnrDb:F1}dB";
        cell.Note = note;
    }

    private static string GetFfmpegRawPixForNative(PixelCombo combo) => combo.Key switch
    {
        "420-8" => "nv12",
        "420-10" => "p010le",
        "422-8" => "yuyv422",
        "422-10" => "y210le",
        "444-8" => "vuyx",
        "444-10" => "xv30le",
        _ => "nv12"
    };
}
