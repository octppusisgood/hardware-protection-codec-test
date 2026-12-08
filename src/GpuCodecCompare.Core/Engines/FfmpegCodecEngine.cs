using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed class FfmpegCodecEngine : ICodecBenchEngine
{
    private readonly FfmpegLocator _locator;
    private readonly SourceMediaManager _sourceManager;
    private readonly Dictionary<string, (bool Ok, double? Psnr, string Reason)> _tinyDecodeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (bool Ok, double? Psnr, string Reason)> _resDecodePsnrCache = new(StringComparer.OrdinalIgnoreCase);

    public FfmpegCodecEngine(FfmpegLocator locator, SourceMediaManager sourceManager)
    {
        _locator = locator;
        _sourceManager = sourceManager;
    }

    public BenchEngineMode Mode => BenchEngineMode.Ffmpeg;
    public string DisplayName => "FFmpeg 引擎 (NVDEC/NVENC · QSV · D3D11VA/AMF)";

    public string GetVersionInfo() => _locator.VersionSummary;

    public void RequestStop(bool stop) { /* CancellationToken terminates FFmpeg processes directly */ }

    public void ClearProbeCaches()
    {
        _tinyDecodeCache.Clear();
        _resDecodePsnrCache.Clear();
    }

    public Task<List<NativeCapabilityEntry>> ProbeCapabilitiesAsync(
        GpuTargetInfo target,
        IReadOnlyList<string> codecs,
        IReadOnlyList<string> resolutions,
        IReadOnlyList<string> combos,
        CancellationToken ct)
    {
        // Even when using FFmpeg mode, expose D3D11/MF native capability snapshot if native DLL is available
        var native = new NativeMfCodecEngine(_sourceManager, _locator);
        return native.ProbeCapabilitiesAsync(target, codecs, resolutions, combos, ct);
    }

    public static string GetDecoderDisplayName(GpuTargetInfo target, string codecKey)
    {
        if (!CodecCatalog.Codecs.TryGetValue(codecKey, out var d)) return "";
        return target.Vendor switch
        {
            GpuVendor.Nvidia => !string.IsNullOrEmpty(d.NvDecoder) && d.NvDecoder != "mjpeg_cuvid" ? $"{d.NvDecoder}_nvdec" : d.NvDecoder,
            GpuVendor.Intel => d.IntelDecoder,
            GpuVendor.Software => d.SwDecoder,
            _ => !string.IsNullOrEmpty(d.D3d11Decoder) ? $"{d.D3d11Decoder} (d3d11va)" : ""
        };
    }

    public static string GetEncoderName(GpuTargetInfo target, string codecKey, string comboKey = "420-8")
    {
        if (!CodecCatalog.Codecs.TryGetValue(codecKey, out var e)) return "";
        return target.Vendor switch
        {
            GpuVendor.Nvidia => e.NvEncoder,
            GpuVendor.Intel => e.IntelEncoder,
            GpuVendor.Amd => e.AmdEncoder,
            GpuVendor.Software => codecKey == "av1" && comboKey is not ("420-8" or "420-10") ? "libaom-av1" : e.SwEncoder,
            _ => ""
        };
    }

    public static List<string> BuildD3d11DeviceInitArgs(GpuTargetInfo target)
    {
        if (target.DxgiIndex >= 0)
            return ["-init_hw_device", $"d3d11va=d3d:{target.DxgiIndex}"];
        return ["-init_hw_device", "d3d11va=d3d"];
    }

    public static List<string> BuildDecodeArgs(
        GpuTargetInfo target,
        string codecKey,
        string inputFile,
        bool zeroCopy,
        int maxFrames = 0,
        string? concatFile = null)
    {
        var d = CodecCatalog.Codecs[codecKey];
        var args = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats", "-benchmark" };
        int nvIdx = Math.Max(0, target.NvIndex);

        switch (target.Vendor)
        {
            case GpuVendor.Nvidia:
                args.AddRange(["-init_hw_device", $"cuda=cu:{nvIdx}", "-hwaccel", "cuda", "-hwaccel_device", "cu"]);
                if (zeroCopy) args.AddRange(["-hwaccel_output_format", "cuda"]);
                args.AddRange(["-c:v", d.NvDecoder]);
                break;

            case GpuVendor.Intel:
                // Explicitly derive QSV from target DXGI adapter (both zero-copy & non-zero-copy)
                args.AddRange(BuildD3d11DeviceInitArgs(target));
                args.AddRange(["-init_hw_device", "qsv=hw@d3d", "-hwaccel", "qsv", "-hwaccel_device", "hw"]);
                if (zeroCopy) args.AddRange(["-hwaccel_output_format", "qsv"]);
                args.AddRange(["-c:v", d.IntelDecoder]);
                break;

            case GpuVendor.Software:
                args.AddRange(["-c:v", d.SwDecoder]);
                break;

            default:
                // AMD and other vendors: DXGI-locked D3D11VA (avoids *_amf silent spin bug on unsupported formats)
                args.AddRange(BuildD3d11DeviceInitArgs(target));
                args.AddRange(["-hwaccel", "d3d11va", "-hwaccel_device", "d3d"]);
                if (zeroCopy) args.AddRange(["-hwaccel_output_format", "d3d11"]);
                args.AddRange(["-c:v", d.D3d11Decoder]);
                break;
        }

        if (!string.IsNullOrEmpty(concatFile))
            args.AddRange(["-f", "concat", "-safe", "0", "-i", concatFile]);
        else
            args.AddRange(["-i", inputFile]);

        if (maxFrames > 0) args.AddRange(["-frames:v", maxFrames.ToString()]);
        args.AddRange(["-an", "-f", "null", "-"]);
        return args;
    }

    public static List<string> BuildHwDecodeRamArgs(GpuTargetInfo target, string codecKey)
    {
        var d = CodecCatalog.Codecs[codecKey];
        int nvIdx = Math.Max(0, target.NvIndex);
        return target.Vendor switch
        {
            GpuVendor.Nvidia => ["-init_hw_device", $"cuda=cu:{nvIdx}", "-hwaccel", "cuda", "-hwaccel_device", "cu", "-c:v", d.NvDecoder],
            GpuVendor.Intel => [.. BuildD3d11DeviceInitArgs(target), "-init_hw_device", "qsv=hw@d3d", "-hwaccel", "qsv", "-hwaccel_device", "hw", "-hwaccel_output_format", "qsv", "-c:v", d.IntelDecoder],
            GpuVendor.Software => ["-c:v", d.SwDecoder],
            _ => [.. BuildD3d11DeviceInitArgs(target), "-hwaccel", "d3d11va", "-hwaccel_device", "d3d", "-hwaccel_output_format", "d3d11", "-c:v", d.D3d11Decoder]
        };
    }

    public static string? GetHwDecodeDownloadPixFmt(GpuVendor vendor, string comboKey)
    {
        if (vendor is GpuVendor.Nvidia or GpuVendor.Software) return null;
        return comboKey switch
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

    public static List<string> BuildEncoderCodecArgs(
        GpuTargetInfo target,
        string codecKey,
        string comboKey,
        int width,
        int height,
        BenchOptions options)
    {
        string enc = GetEncoderName(target, codecKey, comboKey);
        var desc = CodecCatalog.Codecs[codecKey];
        string? br = options.UniformBitrate ? CodecCatalog.GetTargetBitrateString(width, height) : null;
        string preset = options.Preset;
        int q = options.Quality;
        var args = new List<string>();

        switch (target.Vendor)
        {
            case GpuVendor.Nvidia:
                args.AddRange(["-gpu", Math.Max(0, target.NvIndex).ToString()]);
                if (br != null)
                    args.AddRange(["-c:v", enc, "-preset", preset, "-rc", "vbr", "-b:v", br, "-maxrate", br]);
                else
                    args.AddRange(["-c:v", enc, "-preset", preset, "-rc", "vbr", "-cq", q.ToString(), "-b:v", "0"]);
                if (codecKey == "hevc") args.AddRange(["-tier", "high"]);
                break;

            case GpuVendor.Intel:
                string qsvPreset = CodecCatalog.QsvPresets.GetValueOrDefault(preset, "medium");
                if (br != null)
                {
                    args.AddRange(["-c:v", enc, "-preset", qsvPreset, "-b:v", br, "-maxrate", br]);
                }
                else if (codecKey == "vp9")
                {
                    // Intel oneVPL vp9_qsv ICQ suffers bitrate collapse after frame 15 -> use standard VBR
                    string vp9Br = CodecCatalog.GetTargetBitrateString(width, height);
                    args.AddRange(["-c:v", enc, "-preset", qsvPreset, "-b:v", vp9Br]);
                }
                else
                {
                    args.AddRange(["-c:v", enc, "-preset", qsvPreset, "-global_quality", q.ToString()]);
                }
                break;

            case GpuVendor.Amd:
                string amfQual = CodecCatalog.AmfQualities.GetValueOrDefault(preset, "balanced");
                if (br != null)
                {
                    args.AddRange(["-c:v", enc, "-rc", "vbr_peak", "-b:v", br, "-maxrate", br, "-quality", amfQual]);
                    if (codecKey == "av1")
                    {
                        args.AddRange(["-preanalysis", "false"]);
                        if (comboKey.EndsWith("-10", StringComparison.Ordinal)) args.AddRange(["-bitdepth", "10"]);
                    }
                }
                else if (codecKey == "hevc")
                {
                    args.AddRange(["-c:v", enc, "-rc", "cqp", "-qp_i", q.ToString(), "-qp_p", q.ToString(), "-quality", amfQual]);
                }
                else if (codecKey == "av1")
                {
                    // FIX (verified on Radeon 780M VCN 4.0): av1_amf -rc qvbr triggers 8-bit-only Pre-Analysis which fails 10-bit p010le
                    // and cuts 1080p throughput in half. Use CQP (0..255 Q-index mapped from 0..51 Q) + preanalysis false + explicit bitdepth.
                    int qAv1 = Math.Clamp((int)Math.Round(q * 5.0), 40, 230);
                    args.AddRange(["-c:v", enc, "-rc", "cqp", "-qp_i", qAv1.ToString(), "-qp_p", qAv1.ToString(), "-preanalysis", "false", "-quality", amfQual]);
                    if (comboKey.EndsWith("-10", StringComparison.Ordinal))
                        args.AddRange(["-bitdepth", "10"]);
                }
                else
                {
                    args.AddRange(["-c:v", enc, "-rc", "cqp", "-qp_i", q.ToString(), "-qp_p", q.ToString(), "-qp_b", q.ToString(), "-quality", amfQual]);
                }
                break;

            default: // Software
                string swPreset = CodecCatalog.SwPresets.GetValueOrDefault(preset, "medium");
                string svtPreset = CodecCatalog.SvtPresets.GetValueOrDefault(preset, "8");
                string vp9Cu = CodecCatalog.Vp9CpuUsed.GetValueOrDefault(preset, "5");
                if (br != null)
                {
                    if (enc == "libsvtav1") args.AddRange(["-c:v", enc, "-preset", svtPreset, "-rc", "1", "-b:v", br, "-svtav1-params", "tile-columns=1:tile-rows=1"]);
                    else if (enc == "libaom-av1") args.AddRange(["-c:v", enc, "-cpu-used", "8", "-row-mt", "1", "-tiles", "2x2", "-b:v", br]);
                    else if (codecKey is "vp9" or "vp8") args.AddRange(["-c:v", enc, "-deadline", "good", "-cpu-used", vp9Cu, "-row-mt", "1", "-tile-columns", "2", "-b:v", br]);
                    else args.AddRange(["-c:v", enc, "-preset", swPreset, "-b:v", br]);
                }
                else
                {
                    if (enc == "libsvtav1") args.AddRange(["-c:v", enc, "-preset", svtPreset, "-crf", q.ToString(), "-svtav1-params", "tile-columns=1:tile-rows=1"]);
                    else if (enc == "libaom-av1") args.AddRange(["-c:v", enc, "-cpu-used", "8", "-row-mt", "1", "-tiles", "2x2", "-crf", q.ToString(), "-b:v", "0"]);
                    else if (desc.SwQualityStyle == "vp9") args.AddRange(["-c:v", enc, "-deadline", "good", "-cpu-used", vp9Cu, "-row-mt", "1", "-tile-columns", "2", "-crf", q.ToString(), "-b:v", "0"]);
                    else if (desc.SwQualityStyle == "qv") args.AddRange(["-c:v", enc, "-q:v", ((int)Math.Round(q / 51.0 * 29.0) + 2).ToString()]);
                    else args.AddRange(["-c:v", enc, "-preset", swPreset, "-crf", q.ToString()]);
                }
                break;
        }
        return args;
    }

    public static string? GetHwUploadPixFmt(GpuVendor vendor, string comboKey) => vendor switch
    {
        GpuVendor.Nvidia => comboKey switch
        {
            "420-8" => "nv12", "420-10" => "p010le", "422-8" => "yuv422p", "422-10" => "yuv422p10le",
            "444-8" => "yuv444p", "444-10" => "yuv444p16le", _ => null
        },
        GpuVendor.Intel => comboKey switch
        {
            "420-8" => "nv12", "420-10" => "p010le", "422-8" => "yuyv422", "422-10" => "y210le",
            "444-8" => "vuyx", "444-10" => "xv30le", _ => null
        },
        GpuVendor.Amd => comboKey switch
        {
            "420-8" => "nv12", "420-10" => "p010le", _ => null
        },
        _ => null
    };

    public static string GetNonZeroCopyInputPixFmt(GpuVendor vendor, PixelCombo combo)
    {
        if (vendor is GpuVendor.Nvidia or GpuVendor.Intel or GpuVendor.Amd)
        {
            if (combo.Key == "420-8") return "nv12";
            if (combo.Key == "420-10") return "p010le";
        }
        return combo.FfmpegPixFmt;
    }

    public async Task RunCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        string? sourceFile,
        Action<string> log,
        CancellationToken ct)
    {
        if (!_locator.IsAvailable)
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "未找到可用的 FFmpeg 可执行文件";
            return;
        }

        if (cell.Direction == CodecDirection.Decode)
            await RunDecodeCellAsync(cell, options, sourceFile, log, ct);
        else
            await RunEncodeCellAsync(cell, options, log, ct);
    }

    private async Task RunDecodeCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        string? sourceFile,
        Action<string> log,
        CancellationToken ct)
    {
        string decName = GetDecoderDisplayName(cell.Target, cell.CodecKey);
        cell.ToolName = string.IsNullOrEmpty(decName) ? "(无)" : decName;
        if (string.IsNullOrEmpty(decName))
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = "该 GPU 无此解码器";
            return;
        }

        var combo = CodecCatalog.Combos[cell.ComboKey];

        // Step 1: Tiny 640x360 pre-screen (hardware only) to reject unsupported chroma/bitdepth fast
        if (!cell.Target.IsSoftware)
        {
            string tinyKey = $"{cell.Target.Key}|{cell.CodecKey}|{cell.ComboKey}";
            if (!_tinyDecodeCache.TryGetValue(tinyKey, out var tinyRes))
            {
                string tinySrc = await _sourceManager.EnsureSourceAsync(cell.CodecKey, 640, 360, options.SourceFps, cell.ComboKey, 12, null, ct);
                tinyRes = await RunTinyDecodeProbeAsync(cell.Target, cell.CodecKey, cell.ComboKey, tinySrc, ct);
                _tinyDecodeCache[tinyKey] = tinyRes;
            }
            if (!tinyRes.Ok)
            {
                cell.Supported = false;
                cell.State = CellRunState.Unsupported;
                cell.Note = $"微型预筛(640x360)不支持: {tinyRes.Reason}";
                return;
            }
        }

        if (string.IsNullOrEmpty(sourceFile) || !File.Exists(sourceFile))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "解码测试源素材不存在";
            return;
        }

        // Step 2: Run steady-state benchmark
        bool zeroCopy = options.PipelineMode == BenchPipelineMode.GpuOnly && !cell.Target.IsSoftware;
        string? concatFile = options.SpeedTier == BenchSpeedTier.Quick ? null : _sourceManager.CreateConcatLoopFile(sourceFile, 80);
        var args = BuildDecodeArgs(cell.Target, cell.CodecKey, sourceFile, zeroCopy,
            maxFrames: options.SpeedTier == BenchSpeedTier.Quick ? 16 : 0, concatFile: concatFile);

        var runRes = await ExecuteTimedFfmpegAsync(args, options.BenchDurationSeconds, options.SpeedTier == BenchSpeedTier.Quick, ct);

        if (!cell.Target.IsSoftware && TestDecodeSwFallback(runRes.StdErr, expectHwSurface: zeroCopy))
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.ElapsedSeconds = Math.Round(runRes.ElapsedSec, 2);
            cell.Note = "硬件解码失败并回退软解 (判定不支持)";
            return;
        }

        if (runRes.Frames <= 0)
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = ExtractErrorReason(runRes.StdErr, "解码失败");
            return;
        }

        // Step 3: Per-resolution Fail-Closed PSNR verification (hardware only)
        double? verifiedPsnr = null;
        if (!cell.Target.IsSoftware)
        {
            string resKey = $"{cell.Target.Key}|{cell.CodecKey}|{cell.ResolutionName}|{cell.ComboKey}";
            if (!_resDecodePsnrCache.TryGetValue(resKey, out var psnrRes))
            {
                int timeoutMs = (cell.Width >= 7680 || cell.Height >= 4320) ? 45_000 : 25_000;
                var hwArgs = BuildHwDecodeRamArgs(cell.Target, cell.CodecKey);
                var swDec = CodecCatalog.Codecs[cell.CodecKey].SwDecoder;
                string? hwDownloadPix = GetHwDecodeDownloadPixFmt(cell.Target.Vendor, cell.ComboKey);
                double? psnr = await MeasureDecodePairPsnrAsync(_locator.FfmpegPath!, sourceFile, hwArgs, ["-c:v", swDec], 8, timeoutMs, ct, hwDownloadPix);
                if (!psnr.HasValue)
                    psnrRes = (false, null, "硬解画面客观校验失败 (PSNR 校验异常/超时)");
                else if (psnr.Value < 32.0)
                    psnrRes = (false, psnr, $"硬解输出画面严重失真 (PSNR {psnr.Value:F1}dB < 32dB)");
                else
                    psnrRes = (true, psnr, "");
                _resDecodePsnrCache[resKey] = psnrRes;
            }

            if (!psnrRes.Ok)
            {
                cell.Supported = false;
                cell.State = CellRunState.Unsupported;
                cell.PsnrDb = psnrRes.Psnr.HasValue ? Math.Round(psnrRes.Psnr.Value, 1) : null;
                cell.Note = psnrRes.Reason;
                return;
            }
            verifiedPsnr = psnrRes.Psnr;
        }

        cell.Supported = true;
        cell.State = CellRunState.Supported;
        cell.Frames = runRes.Frames;
        cell.ElapsedSeconds = Math.Round(runRes.ElapsedSec, 2);
        cell.Fps = options.SpeedTier == BenchSpeedTier.Quick ? null : Math.Round(runRes.Fps, 1);
        cell.PsnrDb = verifiedPsnr.HasValue ? Math.Round(verifiedPsnr.Value, 1) : null;

        string modeTag = cell.Target.IsSoftware ? "CPU软解" : (zeroCopy ? "纯显卡·显存零拷回" : "平台综合·拷回内存");
        cell.Note = cell.PsnrDb.HasValue ? $"{modeTag} · 校验PSNR {cell.PsnrDb:F1}dB" : modeTag;
    }

    private async Task RunEncodeCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        Action<string> log,
        CancellationToken ct)
    {
        string encName = GetEncoderName(cell.Target, cell.CodecKey, cell.ComboKey);
        cell.ToolName = string.IsNullOrEmpty(encName) ? "(无)" : encName;
        if (string.IsNullOrEmpty(encName))
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = "该 GPU 无此编码器";
            return;
        }

        var combo = CodecCatalog.Combos[cell.ComboKey];
        var encArgs = BuildEncoderCodecArgs(cell.Target, cell.CodecKey, cell.ComboKey, cell.Width, cell.Height, options);
        var hwDevArgs = BuildEncodeHwDeviceArgs(cell.Target);
        bool wantVram = options.PipelineMode == BenchPipelineMode.GpuOnly && !cell.Target.IsSoftware;
        string? hwUploadPix = wantVram ? GetHwUploadPixFmt(cell.Target.Vendor, cell.ComboKey) : null;
        string ramPix = GetNonZeroCopyInputPixFmt(cell.Target.Vendor, combo);

        string probeExt = cell.CodecKey is "vp8" or "vp9" ? "webm" : "mkv";
        string probeMux = cell.CodecKey is "vp8" or "vp9" ? "webm" : "matroska";
        string probeOut = Path.Combine(_sourceManager.RunDir, $"enc_{cell.Target.Key}_{cell.CodecKey}_{cell.ComboKey}_{cell.Width}x{cell.Height}.{probeExt}");
        try { if (File.Exists(probeOut)) File.Delete(probeOut); } catch { }

        string probeLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},format={combo.FfmpegPixFmt},noise=alls=6:allf=t:all_seed=42,trim=end_frame=24";

        // Step 1: 24-frame Probe (matches VRAM hwupload pipeline when GpuOnly, clean fallback to ramloop)
        bool usedVram = false;
        string probeErr = "";
        bool probeOk = false;

        if (wantVram && hwUploadPix != null)
        {
            string uploadFilter = BuildVramUploadFilter(cell.Target.Vendor, hwUploadPix);
            var vramProbeArgs = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats" };
            vramProbeArgs.AddRange(hwDevArgs);
            vramProbeArgs.AddRange(["-f", "lavfi", "-i", probeLavfi, "-frames:v", "24", "-vf", uploadFilter]);
            vramProbeArgs.AddRange(encArgs);
            vramProbeArgs.AddRange(["-f", probeMux, probeOut]);

            var (_, _, err) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, vramProbeArgs, 45_000, ct);
            probeErr = err;
            if (File.Exists(probeOut) && new FileInfo(probeOut).Length > 1024)
            {
                probeOk = true;
                usedVram = true;
            }
        }

        if (!probeOk)
        {
            try { if (File.Exists(probeOut)) File.Delete(probeOut); } catch { }
            var ramProbeArgs = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats" };
            ramProbeArgs.AddRange(hwDevArgs);
            ramProbeArgs.AddRange(["-f", "lavfi", "-i", probeLavfi, "-frames:v", "24", "-pix_fmt", ramPix]);
            ramProbeArgs.AddRange(encArgs);
            ramProbeArgs.AddRange(["-f", probeMux, probeOut]);

            var (_, _, err) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, ramProbeArgs, 60_000, ct);
            probeErr = err;
            probeOk = File.Exists(probeOut) && new FileInfo(probeOut).Length > 1024;
        }

        if (!probeOk)
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = ExtractErrorReason(probeErr, "编码探针失败");
            return;
        }

        // Verify output pixel format matches requested bit depth & chroma
        var info = await _sourceManager.ProbeVideoInfoAsync(probeOut, ct);
        if (!combo.MatchesProbeFormat(info.PixFmt))
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = $"编码器不支持 {combo.FfmpegPixFmt}，实测输出 {info.PixFmt ?? "(空)"}";
            try { File.Delete(probeOut); } catch { }
            return;
        }

        double probeBitrateMbps = Math.Round((new FileInfo(probeOut).Length * 8.0) / (24.0 / Math.Max(1, options.SourceFps)) / 1_000_000.0, 2);

        // Objective PSNR verification of the 24-frame encoded clip against the reference lavfi input
        double? psnr = await MeasureEncodeProbePsnrAsync(_locator.FfmpegPath!, probeOut, probeLavfi, cell.Width, cell.Height, cell.Width >= 7680 ? 45_000 : 25_000, ct);
        try { File.Delete(probeOut); } catch { }

        if (psnr.HasValue && Math.Round(psnr.Value, 1) < 25.0)
        {
            double roundedPsnr = Math.Round(psnr.Value, 1);
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.BitrateMbps = probeBitrateMbps;
            cell.PsnrDb = roundedPsnr;
            cell.Note = $"编码器输出画面严重失真 (PSNR {roundedPsnr:F1}dB < 25dB)";
            return;
        }

        if (options.SpeedTier == BenchSpeedTier.Quick)
        {
            cell.Supported = true;
            cell.State = CellRunState.Supported;
            cell.Frames = 24;
            cell.BitrateMbps = probeBitrateMbps;
            cell.PsnrDb = psnr.HasValue ? Math.Round(psnr.Value, 1) : null;
            cell.Note = $"实测输出 {info.PixFmt} · 码率 {probeBitrateMbps:F2}Mbps" + (cell.PsnrDb.HasValue ? $" · PSNR {cell.PsnrDb:F1}dB" : "");
            return;
        }

        // Step 2: Steady-state encode speed benchmark
        int seedN = (cell.Width >= 7680 || cell.Height >= 4320) ? 6 : 12;
        var benchArgs = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats", "-benchmark" };
        benchArgs.AddRange(hwDevArgs);

        string feedLabel;
        if (usedVram && hwUploadPix != null)
        {
            string uploadFilter = BuildVramUploadFilter(cell.Target.Vendor, hwUploadPix);
            string vramLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},format={combo.FfmpegPixFmt},noise=alls=6:allf=t:all_seed=42,trim=end_frame={seedN},{uploadFilter},loop=loop=-1:size={seedN}:start=0";
            benchArgs.AddRange(["-f", "lavfi", "-i", vramLavfi]);
            feedLabel = "显存驻留零拷贝";
        }
        else if (wantVram)
        {
            string ramLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},format={ramPix},noise=alls=6:allf=t:all_seed=42,trim=end_frame={seedN},loop=loop=-1:size={seedN}:start=0";
            benchArgs.AddRange(["-f", "lavfi", "-i", ramLavfi, "-pix_fmt", ramPix]);
            feedLabel = "内存环驻留喂帧";
        }
        else
        {
            string cpuLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},format={ramPix},noise=alls=6:allf=t:all_seed=42";
            benchArgs.AddRange(["-f", "lavfi", "-i", cpuLavfi, "-pix_fmt", ramPix]);
            feedLabel = "全分辨率CPU喂帧";
        }

        benchArgs.AddRange(encArgs);
        benchArgs.AddRange(["-an", "-f", "null", "-"]);

        var runRes = await ExecuteTimedFfmpegAsync(benchArgs, options.BenchDurationSeconds, quickMode: false, ct);
        if (runRes.Frames <= 0)
        {
            cell.Supported = false;
            cell.State = CellRunState.Unsupported;
            cell.Note = ExtractErrorReason(runRes.StdErr, "编码测速失败");
            return;
        }

        cell.Supported = true;
        cell.State = CellRunState.Supported;
        cell.Frames = runRes.Frames;
        cell.ElapsedSeconds = Math.Round(runRes.ElapsedSec, 2);
        cell.Fps = Math.Round(runRes.Fps, 1);
        cell.BitrateMbps = probeBitrateMbps;
        cell.PsnrDb = psnr.HasValue ? Math.Round(psnr.Value, 1) : null;
        cell.Note = $"实测输出 {info.PixFmt} · {feedLabel} · 码率 {probeBitrateMbps:F2}Mbps" + (cell.PsnrDb.HasValue ? $" · PSNR {cell.PsnrDb:F1}dB" : "");
    }

    private List<string> BuildEncodeHwDeviceArgs(GpuTargetInfo target) => target.Vendor switch
    {
        GpuVendor.Nvidia => ["-init_hw_device", $"cuda=cu:{Math.Max(0, target.NvIndex)}"],
        GpuVendor.Intel => [.. BuildD3d11DeviceInitArgs(target), "-init_hw_device", "qsv=hw@d3d"],
        GpuVendor.Amd => BuildD3d11DeviceInitArgs(target),
        _ => []
    };

    private static string BuildVramUploadFilter(GpuVendor vendor, string uploadPix) => vendor switch
    {
        GpuVendor.Nvidia => $"format={uploadPix},hwupload_cuda=device=cu",
        GpuVendor.Intel => $"format={uploadPix},hwupload=derive_device=d3d,hwmap=derive_device=qsv:extra_hw_frames=16,format=qsv",
        GpuVendor.Amd => $"format={uploadPix},hwupload=derive_device=d3d",
        _ => $"format={uploadPix}"
    };

    private async Task<(bool Ok, double? Psnr, string Reason)> RunTinyDecodeProbeAsync(
        GpuTargetInfo target, string codecKey, string comboKey, string tinySrc, CancellationToken ct)
    {
        var decArgs = BuildDecodeArgs(target, codecKey, tinySrc, zeroCopy: true, maxFrames: 8);
        var (exitCode, _, stderr) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, decArgs, 20_000, ct);
        if (exitCode != 0 || TestDecodeSwFallback(stderr, expectHwSurface: true))
            return (false, null, "硬件解码不支持该规格 (拦截回退软解)");

        var hwArgs = BuildHwDecodeRamArgs(target, codecKey);
        var swDec = CodecCatalog.Codecs[codecKey].SwDecoder;
        string? hwDownloadPix = GetHwDecodeDownloadPixFmt(target.Vendor, comboKey);
        double? psnr = await MeasureDecodePairPsnrAsync(_locator.FfmpegPath!, tinySrc, hwArgs, ["-c:v", swDec], 6, 20_000, ct, hwDownloadPix);
        if (!psnr.HasValue)
            return (false, null, "硬解画面客观校验失败 (PSNR 校验异常/超时)");
        if (psnr.Value < 32.0)
            return (false, psnr, $"硬解输出画面严重失真 (PSNR {psnr.Value:F1}dB < 32dB)");
        return (true, psnr, "");
    }

    private sealed record TimedRunResult(int Frames, double ElapsedSec, double Fps, string StdErr);

    private async Task<TimedRunResult> ExecuteTimedFfmpegAsync(
        List<string> baseArgs, double targetDurationSec, bool quickMode, CancellationToken ct)
    {
        string progFile = Path.Combine(_sourceManager.RunDir, $"prog_{Guid.NewGuid():N}.txt");
        var args = new List<string>(baseArgs.Count + 2) { "-progress", progFile };
        args.AddRange(baseArgs);

        var psi = new ProcessStartInfo
        {
            FileName = _locator.FfmpegPath!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 FFmpeg");
        var errTask = proc.StandardError.ReadToEndAsync(ct);

        var sw = Stopwatch.StartNew();
        double warmupSec = quickMode ? 0.0 : 0.45;
        double hardTimeoutSec = Math.Max(18.0, targetDurationSec + 14.0);

        int baseFrames = -1;
        double baseTime = 0;
        int lastFrames = 0;
        double lastTime = 0;

        try
        {
            while (!proc.HasExited)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(80, ct);
                double nowSec = sw.Elapsed.TotalSeconds;
                int curFrames = ReadLatestProgressFrames(progFile);
                if (curFrames > 0)
                {
                    lastFrames = curFrames;
                    lastTime = nowSec;
                    if (!quickMode && baseFrames < 0 && nowSec >= warmupSec && curFrames >= 8)
                    {
                        baseFrames = curFrames;
                        baseTime = nowSec;
                    }
                }

                if (!quickMode && baseFrames >= 0 && (nowSec - baseTime) >= targetDurationSec)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    break;
                }
                if (nowSec >= hardTimeoutSec)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        try { await proc.WaitForExitAsync(CancellationToken.None); } catch { }
        string stderr = errTask.IsCompletedSuccessfully ? errTask.Result : "";
        int finalProgFrames = ReadLatestProgressFrames(progFile);
        if (finalProgFrames > lastFrames)
        {
            lastFrames = finalProgFrames;
            lastTime = sw.Elapsed.TotalSeconds;
        }
        try { if (File.Exists(progFile)) File.Delete(progFile); } catch { }

        int measuredFrames;
        double measuredElapsed;
        if (!quickMode && baseFrames >= 0 && lastFrames > baseFrames && (lastTime - baseTime) > 0.2)
        {
            measuredFrames = lastFrames - baseFrames;
            measuredElapsed = lastTime - baseTime;
        }
        else
        {
            measuredFrames = lastFrames;
            measuredElapsed = Math.Max(0.01, lastTime > 0 ? lastTime : sw.Elapsed.TotalSeconds);
            if (measuredFrames == 0)
            {
                var m = Regex.Match(stderr, @"frame=\s*(\d+)", RegexOptions.RightToLeft);
                if (m.Success) int.TryParse(m.Groups[1].Value, out measuredFrames);
            }
        }

        double fps = measuredElapsed > 0 ? (measuredFrames / measuredElapsed) : 0;
        return new(measuredFrames, measuredElapsed, fps, stderr);
    }

    private static int ReadLatestProgressFrames(string progFile)
    {
        if (!File.Exists(progFile)) return 0;
        try
        {
            using var fs = new FileStream(progFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            string text = sr.ReadToEnd();
            var m = Regex.Match(text, @"frame=(\d+)", RegexOptions.RightToLeft);
            return m.Success && int.TryParse(m.Groups[1].Value, out int f) ? f : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static bool TestDecodeSwFallback(string stderr, bool expectHwSurface)
    {
        if (string.IsNullOrEmpty(stderr)) return false;
        if (Regex.IsMatch(stderr, @"(Failed setup for format (cuda|d3d11|qsv|dxva2_vld)|No support for codec|not supported by hardware|Hardware does not support|falling back to software|Failed to get pixel format|Error creating a NVDEC|Cannot load nvcuvid|Could not create the decoder|Error initializing the MFX|Unsupported profile|invalid profile)", RegexOptions.IgnoreCase))
            return true;
        if (expectHwSurface)
        {
            // Inspect actual Output #0 stream pixel format (do NOT scan the entire stderr, because
            // "[D3D11VA @ ...] Using device ..." always contains "d3d11" even after silent CPU fallback!)
            var outMatch = Regex.Match(stderr, @"Output\s+#0[\s\S]*?Video:\s*(?:wrapped_avframe|rawvideo),\s*([a-z0-9_]+)", RegexOptions.IgnoreCase);
            if (outMatch.Success)
            {
                string outPix = outMatch.Groups[1].Value;
                if (!Regex.IsMatch(outPix, @"^(cuda|d3d11|qsv|dxva2_vld)$", RegexOptions.IgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public static async Task<double?> MeasureDecodePairPsnrAsync(
        string ffmpegExe, string srcFile, IReadOnlyList<string> hwDecArgs, IReadOnlyList<string> swDecArgs,
        int frames, int timeoutMs, CancellationToken ct, string? hwDownloadPixFmt = null)
    {
        string filterGraph = string.IsNullOrEmpty(hwDownloadPixFmt)
            ? $"[0:v]trim=end_frame={frames},setpts=PTS-STARTPTS[a];[1:v]trim=end_frame={frames},setpts=PTS-STARTPTS[b];[a][b]psnr"
            : $"[0:v]hwdownload,format={hwDownloadPixFmt},trim=end_frame={frames},setpts=PTS-STARTPTS[a];[1:v]format={hwDownloadPixFmt},trim=end_frame={frames},setpts=PTS-STARTPTS[b];[a][b]psnr";
        var args = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats" };
        args.AddRange(hwDecArgs);
        args.AddRange(["-i", srcFile]);
        args.AddRange(swDecArgs);
        args.AddRange(["-i", srcFile, "-filter_complex", filterGraph, "-f", "null", "-"]);
        var (code, _, stderr) = await SourceMediaManager.RunProcessAsync(ffmpegExe, args, timeoutMs, ct);
        return code == 0 ? ParsePsnrAverage(stderr) : null;
    }

    public static async Task<double?> MeasureEncodeProbePsnrAsync(
        string ffmpegExe, string encodedFile, string refLavfi, int width, int height, int timeoutMs, CancellationToken ct)
    {
        // Crop bottom/right hardware alignment padding (e.g. AMD VCN AV1 1080p -> 1920x1082/1088) before PSNR
        string cropExpr = $"crop=min(iw\\,{width}):min(ih\\,{height}):0:0";
        var args = new List<string>
        {
            "-hide_banner", "-y", "-nostdin", "-nostats",
            "-i", encodedFile,
            "-f", "lavfi", "-i", refLavfi,
            "-filter_complex", $"[0:v]{cropExpr},setpts=PTS-STARTPTS[a];[1:v]setpts=PTS-STARTPTS[b];[a][b]psnr",
            "-f", "null", "-"
        };
        var (code, _, stderr) = await SourceMediaManager.RunProcessAsync(ffmpegExe, args, timeoutMs, ct);
        return code == 0 ? ParsePsnrAverage(stderr) : null;
    }

    public static async Task<double?> MeasureRawDecodePsnrAsync(
        string ffmpegExe, string srcFile, string rawFile, string rawPixFmt, int width, int height, int frames, CancellationToken ct, string? comparePixFmt = null)
    {
        string cmpFmt = string.IsNullOrEmpty(comparePixFmt) ? rawPixFmt : comparePixFmt;
        string rawFilter = string.IsNullOrEmpty(comparePixFmt)
            ? $"[0:v]trim=end_frame={frames},setpts=PTS-STARTPTS[a]"
            : $"[0:v]trim=end_frame={frames},format={cmpFmt},setpts=PTS-STARTPTS[a]";
        var args = new List<string>
        {
            "-hide_banner", "-y", "-nostdin", "-nostats",
            "-f", "rawvideo", "-pix_fmt", rawPixFmt, "-s", $"{width}x{height}", "-r", "30", "-i", rawFile,
            "-i", srcFile,
            "-filter_complex",
            $"{rawFilter};[1:v]trim=end_frame={frames},format={cmpFmt},setpts=PTS-STARTPTS[b];[a][b]psnr",
            "-f", "null", "-"
        };
        var (code, _, stderr) = await SourceMediaManager.RunProcessAsync(ffmpegExe, args, 25_000, ct);
        return code == 0 ? ParsePsnrAverage(stderr) : null;
    }

    public static async Task<double?> MeasureNativeEncodePsnrAsync(
        string ffmpegExe, string encodedFile, string refRawFile, string rawPixFmt, int width, int height, int fps, int frames, CancellationToken ct)
    {
        int n = Math.Max(1, Math.Min(frames, 16));
        int timeoutMs = (width >= 7680 || height >= 4320) ? 45_000 : 25_000;
        // Crop bottom/right hardware alignment padding (e.g. AMD VCN AV1 1080p -> 1920x1082/1088) before PSNR
        string cropExpr = $"crop=min(iw\\,{width}):min(ih\\,{height}):0:0";
        var args = new List<string>
        {
            "-hide_banner", "-y", "-nostdin", "-nostats",
            "-i", encodedFile,
            "-f", "rawvideo", "-pix_fmt", rawPixFmt, "-s", $"{width}x{height}", "-r", Math.Max(1, fps).ToString(), "-i", refRawFile,
            "-filter_complex",
            $"[0:v]trim=end_frame={n},{cropExpr},format={rawPixFmt},setpts=PTS-STARTPTS[a];[1:v]trim=end_frame={n},setpts=PTS-STARTPTS[b];[a][b]psnr",
            "-f", "null", "-"
        };
        var (code, _, stderr) = await SourceMediaManager.RunProcessAsync(ffmpegExe, args, timeoutMs, ct);
        return code == 0 ? ParsePsnrAverage(stderr) : null;
    }

    public static double? ParsePsnrAverage(string stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return null;
        var m = Regex.Match(stderr, @"PSNR[^\r\n]*average:([0-9.]+|inf)", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);
        if (!m.Success) return null;
        string v = m.Groups[1].Value;
        if (v.Equals("inf", StringComparison.OrdinalIgnoreCase)) return 99.9;
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? Math.Min(99.9, d) : null;
    }

    private static string ExtractErrorReason(string stderr, string fallback)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return fallback;
        string[] lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        string? hit = lines.LastOrDefault(l => Regex.IsMatch(l, @"(Error|Invalid|Unsupported|Failed|Cannot|No capable|not supported)", RegexOptions.IgnoreCase));
        string raw = (hit ?? lines.LastOrDefault() ?? fallback).Trim();
        return raw.Length > 150 ? raw[..150] + "..." : raw;
    }
}
