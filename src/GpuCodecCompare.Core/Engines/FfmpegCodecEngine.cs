using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed partial class FfmpegCodecEngine : ICodecBenchEngine
{
    private readonly Dictionary<string, (bool Vram, ProbedVideoInfo Format, double Bitrate, double? Psnr)> _verifiedEncodeProbes = new();
    private readonly FfmpegLocator _locator;
    private readonly SourceMediaManager _sourceManager;
    private readonly HashSet<string> _tinyDecodeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _resDecodeHwProbeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (bool Ok, double? Psnr, string Reason)> _resDecodePsnrCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string? GpuFilter, bool ZeroCopy, string ModeLabel)> _realPlaybackDecodeFilterCache = new(StringComparer.OrdinalIgnoreCase);

    public FfmpegCodecEngine(FfmpegLocator locator, SourceMediaManager sourceManager)
    {
        _locator = locator;
        _sourceManager = sourceManager;
    }

    public BenchEngineMode Mode => BenchEngineMode.Ffmpeg;
    public string DisplayName => "FFmpeg 引擎 (NVDEC/NVENC · QSV · D3D11VA/AMF)";

    public string GetVersionInfo() => _locator.VersionSummary;

    public void RequestStop(bool stop) { /* CancellationToken terminates FFmpeg processes directly */ }

    // Cache by executable identity, not by GPU vendor or a guessed FFmpeg version.
    private (string Path, long Modified, long Size) _binary;
    private HashSet<string>? _options;
    private readonly Dictionary<string, HashSet<string>> _components = new();

    private void CheckBinary()
    {
        var file = new FileInfo(_locator.FfmpegPath!);
        var key = (file.FullName, file.LastWriteTimeUtc.Ticks, file.Length);
        if (key == _binary) return;
        _binary = key;
        _options = null;
        _components.Clear();
        ClearProbeCaches();
    }

    public static HashSet<string> ParseOptionNames(string help) =>
        Regex.Matches(help, @"(?m)^[ \t]*-([a-zA-Z0-9_]+)(?=[:\[\s]|$)")
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    internal async Task<HashSet<string>> GetOptionsAsync(CancellationToken ct)
    {
        CheckBinary();
        if (_options != null) return _options;
        var (exit, output, error) = await SourceMediaManager.RunProcessAsync(
            _locator.FfmpegPath!, ["-hide_banner", "-h", "full"], 15000, ct);
        var flags = ParseOptionNames(output + "\n" + error);
        if (exit != 0 || !flags.Contains("progress") || !flags.Contains("stats_period"))
            throw new InvalidOperationException("无法确认 FFmpeg 逐路计帧能力，请检查当前版本的 progress 和 stats_period 选项。");
        if ((!flags.Contains("readrate") && !flags.Contains("re")) ||
            (!flags.Contains("fps_mode") && !flags.Contains("vsync")))
            throw new InvalidOperationException("当前 FFmpeg 缺少实时输入或逐帧输出选项，无法执行多路测试。");
        return _options = flags;
    }

    private async Task<bool> CheckComponentAsync(BenchCellResult cell, CancellationToken ct)
    {
        if (cell.RejectUnavailableTestFormat()) return false;
        CheckBinary();
        bool decode = cell.Direction != CodecDirection.Encode;
        string name = decode ? GetDecoderComponentName(cell.Target, cell.CodecKey) :
            GetEncoderName(cell.Target, cell.CodecKey, cell.ComboKey);
        if (string.IsNullOrEmpty(name))
        {
            if (cell.CodecKey is "vvc" or "vp8" or "mpeg2video")
            {
                cell.Supported = false;
                cell.State = CellRunState.Error;
                cell.Note = "当前 FFmpeg 未提供此设备的硬件编解码路径，未判定硬件能力";
                return false;
            }
            return true;
        }
        var available = await GetComponentsAsync(decode ? "decoders" : "encoders", ct);
        if (available == null || available.Contains(name)) return true;
        cell.ToolName = name;
        cell.State = CellRunState.Error;
        cell.Supported = false;
        cell.Note = $"当前 FFmpeg 未包含 {name}，无法验证此设备的格式支持。";
        return false;
    }

    internal async Task<HashSet<string>?> GetComponentsAsync(string kind, CancellationToken ct)
    {
        CheckBinary();
        if (_components.TryGetValue(kind, out var cached)) return cached;
        var (exit, output, error) = await SourceMediaManager.RunProcessAsync(
            _locator.FfmpegPath!, ["-hide_banner", "-" + kind], 10000, ct);
        var available = Regex.Matches(output + "\n" + error, @"(?m)^[ \t]*V[A-Z.]{5}[ \t]+([\w-]+)")
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (exit != 0 || available.Count == 0) return null;
        return _components[kind] = available;
    }

    public void ClearProbeCaches()
    {
        _encoderInputs.Clear();
        _verifiedEncodeProbes.Clear();
        _tinyDecodeCache.Clear();
        _resDecodeHwProbeCache.Clear();
        _resDecodePsnrCache.Clear();
        _realPlaybackDecodeFilterCache.Clear();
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

    internal static string GetDecoderComponentName(GpuTargetInfo target, string codecKey)
    {
        var spec = CodecCatalog.Codecs[codecKey];
        return target.Vendor switch
        {
            GpuVendor.Nvidia => spec.NvDecoder,
            GpuVendor.Intel => spec.IntelDecoder,
            GpuVendor.Software => spec.SwDecoder,
            _ => spec.D3d11Decoder
        };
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

    public static string? GetCandidateGpuRenderFilter(GpuVendor vendor, int width, int height)
    {
        int vpW = Math.Min(1920, Math.Max(640, width));
        int vpH = Math.Min(1080, Math.Max(360, height));
        return vendor switch
        {
            GpuVendor.Intel => $"vpp_qsv=w={vpW}:h={vpH}:format=bgra",
            GpuVendor.Nvidia => $"scale_cuda={vpW}:{vpH}",
            GpuVendor.Amd => $"scale_d3d11=width={vpW}:height={vpH}",
            _ => null
        };
    }

    public static List<string> BuildRealPlaybackDecodeArgs(
        GpuTargetInfo target,
        string codecKey,
        string inputFile,
        bool zeroCopy,
        string? gpuFilter,
        double startOffsetSec = 0,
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
                if (!string.IsNullOrEmpty(gpuFilter)) args.AddRange(["-filter_hw_device", "cu"]);
                args.AddRange(["-c:v", d.NvDecoder]);
                break;

            case GpuVendor.Intel:
                args.AddRange(BuildD3d11DeviceInitArgs(target));
                args.AddRange(["-init_hw_device", "qsv=hw@d3d", "-hwaccel", "qsv", "-hwaccel_device", "hw"]);
                if (zeroCopy) args.AddRange(["-hwaccel_output_format", "qsv"]);
                if (!string.IsNullOrEmpty(gpuFilter)) args.AddRange(["-filter_hw_device", "hw"]);
                args.AddRange(["-c:v", d.IntelDecoder]);
                break;

            case GpuVendor.Software:
                args.AddRange(["-c:v", d.SwDecoder]);
                break;

            default:
                args.AddRange(BuildD3d11DeviceInitArgs(target));
                args.AddRange(["-hwaccel", "d3d11va", "-hwaccel_device", "d3d"]);
                if (zeroCopy) args.AddRange(["-hwaccel_output_format", "d3d11"]);
                if (!string.IsNullOrEmpty(gpuFilter)) args.AddRange(["-filter_hw_device", "d3d"]);
                args.AddRange(["-c:v", d.D3d11Decoder]);
                break;
        }

        if (startOffsetSec > 0.05)
            args.AddRange(["-ss", startOffsetSec.ToString("0.00", CultureInfo.InvariantCulture)]);

        if (!string.IsNullOrEmpty(concatFile))
            args.AddRange(["-f", "concat", "-safe", "0", "-i", concatFile]);
        else
            args.AddRange(["-i", inputFile]);

        if (!string.IsNullOrEmpty(gpuFilter))
            args.AddRange(["-vf", gpuFilter]);

        if (maxFrames > 0) args.AddRange(["-frames:v", maxFrames.ToString()]);
        args.AddRange(["-an", "-f", "null", "-"]);
        return args;
    }

    private async Task<(string? GpuFilter, bool ZeroCopy, string ModeLabel)> ResolveRealPlaybackDecodeFilterAsync(
        GpuTargetInfo target,
        string codecKey,
        string comboKey,
        int width,
        int height,
        string sourceFile,
        CancellationToken ct)
    {
        if (target.IsSoftware)
            return (null, false, "CPU软解");

        string cacheKey = $"{target.Key}|{codecKey}|{comboKey}|{width}x{height}";
        if (_realPlaybackDecodeFilterCache.TryGetValue(cacheKey, out var cached))
            return cached;

        string? candidate = GetCandidateGpuRenderFilter(target.Vendor, width, height);
        if (!string.IsNullOrEmpty(candidate))
        {
            var probeArgs = BuildRealPlaybackDecodeArgs(target, codecKey, sourceFile, zeroCopy: true, gpuFilter: candidate, startOffsetSec: 0, maxFrames: 2);
            var (code, _, stderr) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, probeArgs, 15_000, ct);
            if (code == 0 && !TestDecodeSwFallback(stderr, expectHwSurface: true))
            {
                var okPlan = (candidate, true, "GPU硬件缩放渲染");
                _realPlaybackDecodeFilterCache[cacheKey] = okPlan;
                return okPlan;
            }
        }

        var fallbackPlan = ((string?)null, false, "显存拷回内存合成");
        _realPlaybackDecodeFilterCache[cacheKey] = fallbackPlan;
        return fallbackPlan;
    }

    public static List<string> BuildHwDecodeRamArgs(GpuTargetInfo target, string codecKey)
    {
        var d = CodecCatalog.Codecs[codecKey];
        int nvIdx = Math.Max(0, target.NvIndex);
        return target.Vendor switch
        {
            GpuVendor.Nvidia => ["-init_hw_device", $"cuda=cu:{nvIdx}", "-hwaccel", "cuda", "-hwaccel_device", "cu", "-hwaccel_output_format", "cuda", "-c:v", d.NvDecoder],
            GpuVendor.Intel => [.. BuildD3d11DeviceInitArgs(target), "-init_hw_device", "qsv=hw@d3d", "-hwaccel", "qsv", "-hwaccel_device", "hw", "-hwaccel_output_format", "qsv", "-c:v", d.IntelDecoder],
            GpuVendor.Software => ["-c:v", d.SwDecoder],
            _ => [.. BuildD3d11DeviceInitArgs(target), "-hwaccel", "d3d11va", "-hwaccel_device", "d3d", "-hwaccel_output_format", "d3d11", "-c:v", d.D3d11Decoder]
        };
    }

    public static string? GetHwDecodeDownloadPixFmt(GpuVendor vendor, string comboKey)
    {
        if (vendor == GpuVendor.Software) return null;
        if (vendor == GpuVendor.Nvidia)
        {
            return comboKey switch
            {
                "420-8" => "nv12",
                "420-10" => "p010le",
                "420-12" => "p012le",
                "422-8" => "nv16",
                "422-10" => "p210le",
                "422-12" => "p212le",
                "444-8" => "yuv444p",
                "444-10" => "yuv444p10msble",
                "444-12" => "yuv444p12msble",
                _ => "nv12"
            };
        }
        return comboKey switch
        {
            "420-8" => "nv12",
            "420-10" => "p010le",
            "420-12" => "p012le",
            "422-8" => "yuyv422",
            "422-10" => "y210le",
            "422-12" => "y212le",
            "444-8" => "vuyx",
            "444-10" => "xv30le",
            "444-12" => "xv36le",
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
        double targetMbps = CodecCatalog.GetTargetBitrateMbps(width, height, comboKey);
        string? br = options.UniformBitrate ? CodecCatalog.FormatBitrateK(targetMbps) : null;
        string maxBr = CodecCatalog.FormatBitrateK(targetMbps * 1.25);
        string bufBr = CodecCatalog.FormatBitrateK(targetMbps * 1.50);
        string gopStr = Math.Max(30, options.SourceFps * 2).ToString();
        string preset = options.Preset;
        int q = options.Quality;
        var args = new List<string>();

        if (target.IsSoftware && codecKey == "vvc")
        {
            var vvcArgs = new List<string> { "-c:v", enc, "-preset", preset is "p1" or "p2" or "p3" ? "faster" : "fast",
                "-vvenc-params", $"internalbitdepth={(comboKey == "420-8" ? 8 : 10)}:poc0idr=1" };
            if (br != null) vvcArgs.AddRange(["-b:v", br]);
            else vvcArgs.AddRange(["-qp", Math.Clamp(q, 0, 63).ToString()]);
            return vvcArgs;
        }
        if (target.IsSoftware && codecKey == "mpeg2video")
        {
            var mpegArgs = new List<string> { "-c:v", enc, "-profile:v", comboKey == "422-8" ? "0" : "4", "-g", gopStr };
            if (br != null) mpegArgs.AddRange(["-b:v", br, "-maxrate", maxBr, "-bufsize", bufBr]);
            else mpegArgs.AddRange(["-q:v", ((int)Math.Round(q / 51.0 * 29.0) + 2).ToString()]);
            return mpegArgs;
        }
        if (target.IsSoftware && codecKey == "vp8")
        {
            var vp8Args = new List<string> { "-c:v", enc, "-deadline", "good", "-cpu-used", CodecCatalog.Vp9CpuUsed.GetValueOrDefault(preset, "5"), "-g", gopStr };
            if (br != null) vp8Args.AddRange(["-b:v", br, "-maxrate", maxBr, "-bufsize", bufBr]);
            else vp8Args.AddRange(["-crf", q.ToString(), "-b:v", "1M"]);
            return vp8Args;
        }

        if (codecKey == "mjpeg")
        {
            if (target.Vendor == GpuVendor.Intel)
            {
                // QSV JPEG uses a JPEG quality factor (1–100), independent of video rate control.
                int jpegQuality = Math.Clamp(100 - q, 1, 100);
                return ["-c:v", enc, "-global_quality", jpegQuality.ToString(), "-color_range", "pc"];
            }
            if (target.IsSoftware)
                return br != null
                    ? ["-c:v", enc, "-b:v", br, "-color_range", "pc"]
                    : ["-c:v", enc, "-q:v", (Math.Clamp((int)Math.Round(q / 51.0 * 29.0) + 2, 2, 31)).ToString(), "-color_range", "pc"];
        }

        switch (target.Vendor)
        {
            case GpuVendor.Nvidia:
                args.AddRange(["-gpu", Math.Max(0, target.NvIndex).ToString()]);
                if (br != null)
                    args.AddRange(["-c:v", enc, "-preset", preset, "-rc", "vbr", "-b:v", br, "-maxrate", maxBr, "-bufsize", bufBr, "-g", gopStr]);
                else
                    args.AddRange(["-c:v", enc, "-preset", preset, "-rc", "vbr", "-cq", q.ToString(), "-b:v", "0"]);
                if (codecKey == "hevc") args.AddRange(["-tier", "high"]);
                break;

            case GpuVendor.Intel:
                string qsvPreset = CodecCatalog.QsvPresets.GetValueOrDefault(preset, "medium");
                if (codecKey == "mpeg2video")
                {
                    // MPEG-2 QSV implementations commonly require explicit MPEG-2 profile and level.
                    int level = width > 720 || height > 576 || options.SourceFps > 30 ? 4 : 8;
                    args.AddRange(["-c:v", enc, "-preset", qsvPreset, "-profile:v", "main", "-level:v", level.ToString(), "-g", gopStr]);
                    if (br != null) args.AddRange(["-b:v", br, "-maxrate", maxBr, "-bufsize", bufBr]);
                    else args.AddRange(["-q:v", Math.Clamp((int)Math.Round(q / 51.0 * 29.0) + 2, 2, 31).ToString()]);
                }
                else if (br != null)
                {
                    args.AddRange(["-c:v", enc, "-preset", qsvPreset, "-b:v", br, "-maxrate", maxBr, "-bufsize", bufBr, "-g", gopStr]);
                }
                else if (codecKey == "vp9")
                {
                    // Intel oneVPL vp9_qsv ICQ suffers bitrate collapse after frame 15 -> use standard VBR
                    string vp9Br = CodecCatalog.GetTargetBitrateString(width, height, comboKey);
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
                    args.AddRange(["-c:v", enc, "-rc", "vbr_peak", "-b:v", br, "-maxrate", maxBr, "-bufsize", bufBr, "-g", gopStr, "-quality", amfQual]);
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
                    if (enc == "libsvtav1") args.AddRange(["-c:v", enc, "-preset", svtPreset, "-rc", "1", "-b:v", br, "-g", gopStr, "-svtav1-params", "tile-columns=1:tile-rows=1"]);
                    else if (enc == "libaom-av1") args.AddRange(["-c:v", enc, "-cpu-used", "8", "-row-mt", "1", "-tiles", "2x2", "-b:v", br, "-maxrate", maxBr, "-bufsize", bufBr, "-g", gopStr]);
                    else if (codecKey is "vp9" or "vp8") args.AddRange(["-c:v", enc, "-deadline", "good", "-cpu-used", vp9Cu, "-row-mt", "1", "-tile-columns", "2", "-b:v", br, "-maxrate", maxBr, "-bufsize", bufBr, "-g", gopStr]);
                    else args.AddRange(["-c:v", enc, "-preset", swPreset, "-b:v", br, "-maxrate", maxBr, "-bufsize", bufBr, "-g", gopStr]);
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
            "420-8" => "nv12", "420-10" => "p010le", "420-12" => "p016le",
            "422-8" => "yuv422p", "422-10" => "yuv422p10le", "422-12" => "yuv422p16le",
            "444-8" => "yuv444p", "444-10" => "yuv444p16le", "444-12" => "yuv444p16le", _ => null
        },
        GpuVendor.Intel => comboKey switch
        {
            "420-8" => "nv12", "420-10" => "p010le", "420-12" => "p012le",
            "422-8" => "yuyv422", "422-10" => "y210le", "422-12" => "y212le",
            "444-8" => "vuyx", "444-10" => "xv30le", "444-12" => "xv36le", _ => null
        },
        GpuVendor.Amd => comboKey switch
        {
            "420-8" => "nv12", "420-10" => "p010le", "420-12" => "p012le", _ => null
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

    public async Task<bool> PreCheckDecodeCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        IReadOnlyList<NativeCapabilityEntry> nativeCaps,
        Action<string> log,
        CancellationToken ct)
    {
        if (cell.RejectUnavailableTestFormat()) return false;
        if (!_locator.IsAvailable)
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "未找到可用的 FFmpeg 可执行文件";
            return false;
        }

        string decName = GetDecoderDisplayName(cell.Target, cell.CodecKey);
        cell.ToolName = string.IsNullOrEmpty(decName) ? "(无)" : decName;
        if (string.IsNullOrEmpty(decName))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "当前 FFmpeg 引擎未配置此设备的解码路径";
            return false;
        }

        if (!await CheckComponentAsync(cell, ct)) return false;
        if (cell.IsRealtime) await GetOptionsAsync(ct);
        if (cell.Target.IsSoftware) return true;

        if (!await CheckTinyDecodeAsync(cell, options, log, ct, nativeCaps)) return false;

        // For >1080p hardware cells, prune unsupported resolutions (e.g. 8K H.264) using cached source or 2-frame ephemeral clip
        if (cell.Width > 1920 || cell.Height > 1088)
        {
            string resProbeKey = $"{cell.Target.Key}|{cell.Target.LuidString}|{options.SourceFps}|{cell.CodecKey}|{cell.ResolutionName}|{cell.ComboKey}";
            if (!_resDecodeHwProbeCache.Contains(resProbeKey))
            {
                int seedFrames = SourceMediaManager.GetSeedFrames(cell.Width, cell.Height);
                string? existingSrc = _sourceManager.TryGetExistingSource(cell.CodecKey, cell.Width, cell.Height, options.SourceFps, cell.ComboKey);
                int expected = existingSrc == null ? seedFrames : SourceMediaManager.GetTotalFrames(cell.Width, cell.Height);
                existingSrc ??= _sourceManager.TryGetExistingSource(cell.CodecKey, cell.Width, cell.Height, options.SourceFps, cell.ComboKey, seedFrames);
                if (existingSrc != null && !SourceMediaManager.ValidClip(
                    await _sourceManager.ProbeVideoInfoAsync(existingSrc, ct, true), cell.CodecKey, CodecCatalog.Combos[cell.ComboKey],
                    cell.Width, cell.Height, options.SourceFps, expected)) existingSrc = null;
                string? ephemeral = null;
                string? probeSrc = existingSrc;
                if (probeSrc == null)
                {
                    ephemeral = await _sourceManager.EnsureEphemeralProbeClipAsync(cell.CodecKey, cell.Width, cell.Height, options.SourceFps, cell.ComboKey, ct);
                    probeSrc = ephemeral;
                }
                if (probeSrc != null)
                {
                    try
                    {
                        if (!await CheckDecodeProbeAsync(cell, probeSrc, false, resProbeKey, log, ct)) return false;
                    }
                    finally
                    {
                        if (ephemeral != null) { try { File.Delete(ephemeral); } catch { } }
                    }
                }
                // If no short clip can be generated, verify the actual clip before timing.
            }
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
        if (!_locator.IsAvailable)
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "未找到可用的 FFmpeg 可执行文件";
            return;
        }

        if (!await CheckComponentAsync(cell, ct)) return;
        if (cell.IsRealtime) await GetOptionsAsync(ct);
        if (cell.Direction == CodecDirection.Decode)
            await RunDecodeCellAsync(cell, options, sourceFile, log, ct, beginSteadyPowerScope);
        else
            await RunEncodeCellAsync(cell, options, log, ct, beginSteadyPowerScope);
    }

    private async Task RunDecodeCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        string? sourceFile,
        Action<string> log,
        CancellationToken ct,
        Func<IDisposable?>? beginSteadyPowerScope = null)
    {
        string decName = GetDecoderDisplayName(cell.Target, cell.CodecKey);
        cell.ToolName = string.IsNullOrEmpty(decName) ? "(无)" : decName;
        if (string.IsNullOrEmpty(decName))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "当前 FFmpeg 引擎未配置此设备的解码路径";
            return;
        }

        var combo = CodecCatalog.Combos[cell.ComboKey];

        if (!cell.Target.IsSoftware && !await CheckTinyDecodeAsync(cell, options, log, ct)) return;

        if (string.IsNullOrEmpty(sourceFile) || !File.Exists(sourceFile))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "解码测试源素材不存在";
            return;
        }

        // Step 1b: Per-resolution zero-copy hardware surface probe for >1080p (catches e.g. 8K H.264 > 4096px HW cap)
        if (!cell.Target.IsSoftware && (cell.Width > 1920 || cell.Height > 1088))
        {
            string resProbeKey = $"{cell.Target.Key}|{cell.Target.LuidString}|{options.SourceFps}|{cell.CodecKey}|{cell.ResolutionName}|{cell.ComboKey}";
            if (!await CheckDecodeProbeAsync(cell, sourceFile, false, resProbeKey, log, ct)) return;
        }

        // Step 2: Run steady-state benchmark
        string concatFile = _sourceManager.CreateConcatLoopFile(sourceFile, 80);
        TimedRunResult runRes;
        bool expectHwOutSurface;
        string modeTag;

        if (options.IsMultiStreamPipeline)
        {
            int targetStreams = options.ResolveConcurrentStreams(cell.Target, CodecDirection.Decode, cell.Width, cell.Height);
            var (gpuFilter, filterZeroCopy, renderLabel) = cell.StressTest && (!options.CodecScope || cell.Target.IsSoftware)
                ? ((string?)null, false, "原始帧输出")
                : options.CodecScope && !cell.Target.IsSoftware
                ? (null, true, "显存零拷回")
                : await ResolveRealPlaybackDecodeFilterAsync(
                cell.Target, cell.CodecKey, cell.ComboKey, cell.Width, cell.Height, sourceFile, ct);
            expectHwOutSurface = filterZeroCopy && !cell.Target.IsSoftware;

            double clipSec = Math.Max(2.0, SourceMediaManager.GetTotalFrames(cell.Width, cell.Height) / (double)Math.Max(1, options.SourceFps));
            double maxStaggerSec = Math.Min(6.0, clipSec * 0.5);
            var streamArgsList = new List<List<string>>(targetStreams);
            for (int s = 0; s < targetStreams; s++)
            {
                double offsetSec = !cell.IsRealtime && targetStreams > 1 ? Math.Round((maxStaggerSec * s) / targetStreams, 2) : 0;
                streamArgsList.Add(BuildRealPlaybackDecodeArgs(
                    cell.Target, cell.CodecKey, sourceFile,
                    zeroCopy: expectHwOutSurface,
                    gpuFilter: gpuFilter,
                    startOffsetSec: offsetSec,
                    maxFrames: 0,
                    concatFile: concatFile));
            }

            runRes = await ExecuteMultiTimedFfmpegAsync(
                streamArgsList, cell.Measurement, options.WarmupDurationSeconds, ct, beginSteadyPowerScope);
            cell.ConcurrentStreams = Math.Max(1, runRes.ActiveStreams);
            cell.SlowestFps = runRes.SlowestFps;
            modeTag = cell.Target.IsSoftware
                ? "CPU软解(长稳态)"
                : $"{cell.ConcurrentStreams}路错峰并发+{renderLabel}";
        }
        else
        {
            bool zeroCopy = (options.PipelineMode == BenchPipelineMode.GpuOnly || (options.IsBasic && options.CodecScope)) && !cell.Target.IsSoftware;
            expectHwOutSurface = zeroCopy;
            if (cell.IsBasic)
            {
                cell.Measurement.SourcePeriodFrames = SourceMediaManager.GetSeedFrames(cell.Width, cell.Height);
                cell.Measurement.SourceLoopFrames = SourceMediaManager.GetTotalFrames(cell.Width, cell.Height);
            }
            var args = BuildDecodeArgs(cell.Target, cell.CodecKey, sourceFile, zeroCopy,
                maxFrames: 0, concatFile: concatFile);

            runRes = await ExecuteTimedFfmpegAsync(args, cell.Measurement, ct, beginSteadyPowerScope, options);
            cell.ConcurrentStreams = 1;
            modeTag = cell.Target.IsSoftware ? "CPU软解" : (zeroCopy ? "纯显卡·单流显存零拷回" : "平台综合·单流拷回内存");
        }

        if (!cell.Target.IsSoftware && TestDecodeSwFallback(runRes.StdErr, expectHwSurface: expectHwOutSurface))
        {
            cell.Supported = false;
            var failure = DecodeFailure(runRes.StdErr);
            cell.State = CellRunState.Error;
            cell.ElapsedSeconds = Math.Round(runRes.ElapsedSec, 2);
            cell.Note = $"测速未确认硬件解码通路：{failure.Reason}";
            return;
        }

        if (runRes.Frames <= 0)
        {
            cell.Supported = false;
            var failure = DecodeFailure(runRes.StdErr);
            cell.State = CellRunState.Error;
            cell.Note = $"测速阶段未完成 · {failure.Reason}";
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
                double? psnr = await MeasureDecodePairPsnrAsync(_locator.FfmpegPath!, sourceFile, hwArgs, ["-c:v", swDec], 8, timeoutMs, ct, hwDownloadPix, requireHwDownload: !cell.Target.IsSoftware, jpegFullRange: cell.CodecKey == "mjpeg");
                if (!psnr.HasValue)
                    psnrRes = (false, null, "硬解画面客观校验失败 (PSNR 校验异常/超时)");
                else if (psnr.Value < 32.0)
                    psnrRes = (false, psnr, $"硬解输出画面严重失真 (PSNR {psnr.Value:F1}dB < 32dB)");
                else
                    psnrRes = (true, psnr, "");
                if (psnrRes.Psnr.HasValue) _resDecodePsnrCache[resKey] = psnrRes;
            }

            if (!psnrRes.Ok)
            {
                cell.Supported = false;
                cell.State = CellRunState.Error;
                cell.PsnrDb = psnrRes.Psnr.HasValue ? Math.Round(psnrRes.Psnr.Value, 1) : null;
                cell.Note = psnrRes.Reason;
                return;
            }
            verifiedPsnr = psnrRes.Psnr;
            cell.FormatVerified = verifiedPsnr >= 32;
        }

        cell.Supported = true;
        cell.State = CellRunState.Supported;
        cell.Frames = runRes.Frames;
        cell.ElapsedSeconds = Math.Round(runRes.ElapsedSec, 2);
        cell.Fps = Math.Round(runRes.Fps, 1);
        cell.PsnrDb = verifiedPsnr.HasValue ? Math.Round(verifiedPsnr.Value, 1) : null;

        cell.DataPath = modeTag;
        cell.Note = cell.PsnrDb.HasValue ? $"{modeTag} · 校验PSNR {cell.PsnrDb:F1}dB" : modeTag;
    }

    private async Task RunEncodeCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        Action<string> log,
        CancellationToken ct,
        Func<IDisposable?>? beginSteadyPowerScope = null)
    {
        string encName = GetEncoderName(cell.Target, cell.CodecKey, cell.ComboKey);
        cell.ToolName = string.IsNullOrEmpty(encName) ? "(无)" : encName;
        if (string.IsNullOrEmpty(encName))
        {
            cell.Supported = false;
            cell.State = CellRunState.Error;
            cell.Note = "当前 FFmpeg 引擎未配置此设备的编码路径";
            return;
        }

        var combo = CodecCatalog.Combos[cell.ComboKey];
        var encArgs = BuildEncoderCodecArgs(cell.Target, cell.CodecKey, cell.ComboKey, cell.Width, cell.Height, options);
        var hwDevArgs = BuildEncodeHwDeviceArgs(cell.Target);
        bool wantVram = (options.PipelineMode == BenchPipelineMode.GpuOnly || options.CodecScope) && !cell.Target.IsSoftware;
        string? hwUploadPix = wantVram ? GetHwUploadPixFmt(cell.Target.Vendor, cell.ComboKey) : null;
        string ramPix = GetNonZeroCopyInputPixFmt(cell.Target.Vendor, combo);
        bool jpeg = cell.CodecKey == "mjpeg";
        if (cell.Target.Vendor == GpuVendor.Intel && !jpeg)
        {
            // QSV may silently select a lower format when a planar input is not
            // accepted. Prefer the exact packed surface advertised by this build.
            string? nativePixel = GetHwUploadPixFmt(cell.Target.Vendor, cell.ComboKey);
            var inputFormats = await EncoderInputFormatsAsync(encName, ct);
            if (!inputFormats.Contains(ramPix) && nativePixel != null &&
                combo.MatchesProbeFormat(nativePixel) && inputFormats.Contains(nativePixel))
                ramPix = nativePixel;
        }
        if (cell.CodecKey == "vvc" && cell.Target.IsSoftware) ramPix = "yuv420p10le";
        if (jpeg)
        {
            if (cell.Target.IsSoftware) ramPix = $"yuvj{combo.ChromaKey}p";
            else if (cell.Target.Vendor == GpuVendor.Intel)
            {
                ramPix = combo.ChromaKey switch { "422" => "yuyv422", "444" => "bgra", _ => "nv12" };
                if (wantVram) hwUploadPix = ramPix;
            }
        }

        string JpegFullRangeFilter(string pix) => $"scale=in_range=tv:out_range=pc,format={pix},setparams=range=full";
        string UploadFilter(string pix)
        {
            string upload = BuildVramUploadFilter(cell.Target.Vendor, pix);
            if (jpeg) upload = upload.Replace($"format={pix},", JpegFullRangeFilter(pix) + ",");
            return upload;
        }
        string RamInputFormat(int seed) => jpeg
            ? $"format={combo.FfmpegPixFmt},noise=alls=6:allf=t:all_seed={seed},{JpegFullRangeFilter(ramPix)}"
            : $"format={ramPix},noise=alls=6:allf=t:all_seed={seed}";

        // Only reuse a verified probe for the exact same generated 24-frame source,
        // executable pair, device and encoder command. Timed output is always fresh.
        string? probeKey = null;
        if ((cell.Target.IsSoftware || !string.IsNullOrEmpty(cell.Target.DriverVersion) || !string.IsNullOrEmpty(cell.Target.LuidString))
            && _locator.FfprobePath is string tool && File.Exists(tool) &&
            _locator.FfmpegPath is string encoderTool && File.Exists(encoderTool))
        {
            var probeTool = new FileInfo(tool);
            var ffmpegTool = new FileInfo(encoderTool);
            probeKey = string.Join("|", cell.Target.Key, cell.Target.LuidString, cell.Target.PnpDeviceId,
                cell.Target.DriverVersion, probeTool.FullName, probeTool.LastWriteTimeUtc.Ticks, probeTool.Length,
                ffmpegTool.FullName, ffmpegTool.LastWriteTimeUtc.Ticks, ffmpegTool.Length,
                cell.CodecKey, cell.ComboKey, cell.Width, cell.Height, options.SourceFps, wantVram, hwUploadPix, ramPix,
                string.Join("\t", hwDevArgs), string.Join("\t", encArgs));
        }
        bool usedVram;
        ProbedVideoInfo info;
        double probeBitrateMbps;
        double? psnr;
        if (probeKey != null && _verifiedEncodeProbes.TryGetValue(probeKey, out var cached))
        {
            (usedVram, info, probeBitrateMbps, psnr) = cached;
            log("  复用本轮已验证的编码格式与画质，本次并发帧率和功耗重新实测");
        }
        else
        {
            string probeExt = cell.CodecKey is "vp8" or "vp9" ? "webm" : "mkv";
            string probeMux = cell.CodecKey is "vp8" or "vp9" ? "webm" : "matroska";
            string probeOut = Path.Combine(_sourceManager.RunDir, $"enc_{cell.Target.Key}_{cell.CodecKey}_{cell.ComboKey}_{cell.Width}x{cell.Height}.{probeExt}");
            try { if (File.Exists(probeOut)) File.Delete(probeOut); } catch { }

            string probeLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},format={combo.FfmpegPixFmt},noise=alls=6:allf=t:all_seed=42,trim=end_frame=24";

            // Step 1: 24-frame Probe (matches VRAM hwupload pipeline when GpuOnly, clean fallback to ramloop)
            usedVram = false;
            string probeErr = "";
            bool probeOk = false;

            if (wantVram && hwUploadPix != null)
            {
                string uploadFilter = UploadFilter(hwUploadPix);
                var vramProbeArgs = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats" };
                vramProbeArgs.AddRange(hwDevArgs);
                vramProbeArgs.AddRange(["-f", "lavfi", "-i", probeLavfi, "-frames:v", "24", "-vf", uploadFilter]);
                vramProbeArgs.AddRange(encArgs);
                vramProbeArgs.AddRange(["-f", probeMux, probeOut]);

                var (exit, _, err) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, vramProbeArgs, 45_000, ct);
                probeErr = err;
                if (exit == 0 && File.Exists(probeOut) && new FileInfo(probeOut).Length > 1024)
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
                if (jpeg) ramProbeArgs.AddRange(["-vf", JpegFullRangeFilter(ramPix)]);
                ramProbeArgs.AddRange(encArgs);
                ramProbeArgs.AddRange(["-f", probeMux, probeOut]);

                var (exit, _, err) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, ramProbeArgs, 60_000, ct);
                probeErr = err;
                probeOk = exit == 0 && File.Exists(probeOut) && new FileInfo(probeOut).Length > 1024;
            }

            if (!probeOk)
            {
                cell.Supported = false;
                var failure = EncodeFailure(probeErr, "编码探针失败");
                cell.State = failure.State;
                cell.Note = failure.Reason;
                return;
            }

            // Verify output pixel format matches requested bit depth & chroma
            info = await _sourceManager.ProbeVideoInfoAsync(probeOut, ct, true);
            cell.OutputPixelFormat = info.PixFmt ?? "";
            if (string.IsNullOrWhiteSpace(info.PixFmt) || info.Codec != cell.CodecKey ||
                info.Width != cell.Width || info.Height != cell.Height || info.Packets is null or < 24)
            {
                cell.Supported = false;
                cell.State = CellRunState.Error;
                cell.Note = "编码探针未确认完整 24 帧、分辨率及实际输出格式";
                try { File.Delete(probeOut); } catch { }
                return;
            }
            if (!combo.MatchesProbeFormat(info.PixFmt))
            {
                cell.Supported = false;
                cell.State = CellRunState.Unsupported;
                cell.FormatMismatch = true;
                cell.Note = $"请求 {combo.FfmpegPixFmt}，实测输出 {info.PixFmt ?? "(空)"}，当前编码配置未输出请求规格";
                try { File.Delete(probeOut); } catch { }
                return;
            }

            probeBitrateMbps = Math.Round((new FileInfo(probeOut).Length * 8.0) / (24.0 / Math.Max(1, options.SourceFps)) / 1_000_000.0, 2);

            // Objective PSNR verification of the 24-frame encoded clip against the reference lavfi input
            psnr = await MeasureEncodeProbePsnrAsync(_locator.FfmpegPath!, probeOut, probeLavfi, cell.Width, cell.Height, cell.Width >= 7680 ? 45_000 : 25_000, ct, jpeg ? combo.FfmpegPixFmt : null);
            try { File.Delete(probeOut); } catch { }

            if (psnr.HasValue && Math.Round(psnr.Value, 1) < 25.0)
            {
                double roundedPsnr = Math.Round(psnr.Value, 1);
                cell.Supported = false;
                cell.State = CellRunState.Error;
                cell.BitrateMbps = probeBitrateMbps;
                cell.PsnrDb = roundedPsnr;
                cell.Note = $"编码器输出画面严重失真 (PSNR {roundedPsnr:F1}dB < 25dB)";
                return;
            }
        }

        // The format probe is independent of concurrent capacity. Reuse it only after
        // complete codec, resolution, pixel format, packet count and PSNR verification.
        if (probeKey != null && psnr is >= 25 and <= 100 && (!wantVram || usedVram) &&
            info.Width == cell.Width && info.Height == cell.Height && info.Codec == cell.CodecKey &&
            info.Packets == 24)
            _verifiedEncodeProbes[probeKey] = (usedVram, info, probeBitrateMbps, psnr);

        // Preserve evidence of the actual output before starting the timing window.
        cell.OutputPixelFormat = info.PixFmt ?? "";
        cell.PsnrDb = psnr.HasValue ? Math.Round(psnr.Value, 1) : null;
        cell.FormatVerified = psnr is >= 25 && !cell.Target.IsSoftware;

        // Step 2: Steady-state encode speed benchmark
        int seedN = (cell.Width >= 7680 || cell.Height >= 4320) ? 6 : 12;
        string[] steadyNullOut = cell.CodecKey.ToLowerInvariant() switch
        {
            "h264" => ["-an", "-f", "h264", "NUL"],
            "hevc" => ["-an", "-f", "hevc", "NUL"],
            "av1" or "vp9" or "vp8" => ["-an", "-f", "ivf", "NUL"],
            "mjpeg" => ["-an", "-f", "mjpeg", "NUL"],
            "mpeg2video" => ["-an", "-f", "mpeg2video", "NUL"],
            "vvc" => ["-an", "-f", "vvc", "NUL"],
            _ => ["-an", "-f", "matroska", "-flush_packets", "1", "NUL"]
        };

        TimedRunResult runRes;
        string feedLabel;

        if (options.IsMultiStreamPipeline)
        {
            int targetStreams = options.ResolveConcurrentStreams(cell.Target, CodecDirection.Encode, cell.Width, cell.Height);
            var streamArgsList = new List<List<string>>(targetStreams);

            for (int s = 0; s < targetStreams; s++)
            {
                int seedVal = 42 + s * 17;
                var sArgs = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats", "-benchmark" };
                sArgs.AddRange(hwDevArgs);

                if (!cell.IsRealtime && options.CodecScope && !cell.Target.IsSoftware && usedVram && hwUploadPix != null)
                {
                    string uploadFilter = UploadFilter(hwUploadPix);
                    string vramSeedLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},format={combo.FfmpegPixFmt},noise=alls=6:all_seed={seedVal},trim=end_frame={seedN}";
                    sArgs.AddRange(["-f", "lavfi", "-i", vramSeedLavfi, "-vf", $"{uploadFilter},loop=loop=-1:size={seedN}:start=0"]);
                }
                else if (!cell.Target.IsSoftware && usedVram && hwUploadPix != null)
                {
                    // Loop dynamic frames in RAM first, then upload every frame across RAM->VRAM into each hardware encoder
                    string uploadFilter = UploadFilter(hwUploadPix);
                    string ramLoopLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},format={combo.FfmpegPixFmt},noise=alls=6:allf=t:all_seed={seedVal},trim=end_frame={seedN},loop=loop=-1:size={seedN}:start=0";
                    sArgs.AddRange(["-f", "lavfi", "-i", ramLoopLavfi, "-vf", uploadFilter]);
                }
                else
                {
                    string ramLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},{RamInputFormat(seedVal)},trim=end_frame={seedN},loop=loop=-1:size={seedN}:start=0";
                    sArgs.AddRange(["-f", "lavfi", "-i", ramLavfi, "-pix_fmt", ramPix]);
                }

                sArgs.AddRange(encArgs);
                sArgs.AddRange(steadyNullOut);
                streamArgsList.Add(sArgs);
            }

            runRes = await ExecuteMultiTimedFfmpegAsync(
                streamArgsList, cell.Measurement, options.WarmupDurationSeconds, ct, beginSteadyPowerScope);
            cell.ConcurrentStreams = Math.Max(1, runRes.ActiveStreams);
            cell.SlowestFps = runRes.SlowestFps;
            feedLabel = cell.Target.IsSoftware
                ? "CPU多线程编码(长稳态)"
                : !cell.IsRealtime && options.CodecScope && usedVram
                    ? $"{cell.ConcurrentStreams}路并发显存驻留硬编"
                    : options.CodecScope
                        ? $"{cell.ConcurrentStreams}路并发硬件编码器"
                        : $"{cell.ConcurrentStreams}路并发动态上传硬编";
        }
        else
        {
            var benchArgs = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats", "-benchmark" };
            benchArgs.AddRange(hwDevArgs);

            if (usedVram && hwUploadPix != null)
            {
                string uploadFilter = UploadFilter(hwUploadPix);
                string vramSeedLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},format={combo.FfmpegPixFmt},noise=alls=6:allf=t:all_seed=42,trim=end_frame={seedN}";
                benchArgs.AddRange(["-f", "lavfi", "-i", vramSeedLavfi, "-vf", $"{uploadFilter},loop=loop=-1:size={seedN}:start=0"]);
                feedLabel = "显存驻留零拷贝";
            }
            else if (wantVram)
            {
                string ramLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},{RamInputFormat(42)},trim=end_frame={seedN},loop=loop=-1:size={seedN}:start=0";
                benchArgs.AddRange(["-f", "lavfi", "-i", ramLavfi, "-pix_fmt", ramPix]);
                feedLabel = "内存环驻留喂帧";
            }
            else
            {
                string cpuLavfi = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},{RamInputFormat(42)}";
                benchArgs.AddRange(["-f", "lavfi", "-i", cpuLavfi, "-pix_fmt", ramPix]);
                feedLabel = "全分辨率CPU喂帧";
            }

            benchArgs.AddRange(encArgs);
            benchArgs.AddRange(steadyNullOut);

            runRes = await ExecuteTimedFfmpegAsync(benchArgs, cell.Measurement, ct, beginSteadyPowerScope, options);
            cell.ConcurrentStreams = 1;
        }

        if (runRes.Frames <= 0)
        {
            cell.Supported = false;
            var failure = EncodeFailure(runRes.StdErr, "编码测速失败");
            cell.State = CellRunState.Error;
            cell.Note = $"测速阶段未完成 · {failure.Reason}";
            return;
        }


        double finalBitrateMbps = probeBitrateMbps;
        if (runRes.MeasuredBytes > 0 && runRes.Frames > 0)
        {
            double streamDurSec = runRes.Frames / (double)Math.Max(1, options.SourceFps);
            finalBitrateMbps = Math.Round((runRes.MeasuredBytes * 8.0) / streamDurSec / 1_000_000.0, 2);
        }

        cell.Supported = true;
        cell.State = CellRunState.Supported;
        cell.Frames = runRes.Frames;
        cell.ElapsedSeconds = Math.Round(runRes.ElapsedSec, 2);
        cell.Fps = Math.Round(runRes.Fps, 1);
        cell.BitrateMbps = finalBitrateMbps;
        cell.PsnrDb = psnr.HasValue ? Math.Round(psnr.Value, 1) : null;
        cell.OutputPixelFormat = info.PixFmt ?? "";
        cell.DataPath = feedLabel;
        cell.Note = $"实测输出 {info.PixFmt} · {feedLabel} · 码率 {finalBitrateMbps:F2}Mbps" + (cell.PsnrDb.HasValue ? $" · PSNR {cell.PsnrDb:F1}dB" : "");
        if (cell.CodecKey == "mjpeg" && cell.Target.Vendor == GpuVendor.Intel)
            cell.Note += " · JPEG 固定质量";
    }

    public static List<string> BuildEncodeHwDeviceArgs(GpuTargetInfo target) => target.Vendor switch
    {
        GpuVendor.Nvidia => ["-init_hw_device", $"cuda=cu:{Math.Max(0, target.NvIndex)}", "-filter_hw_device", "cu"],
        GpuVendor.Intel => [.. BuildD3d11DeviceInitArgs(target), "-init_hw_device", "qsv=hw@d3d", "-filter_hw_device", "d3d"],
        GpuVendor.Amd => [.. BuildD3d11DeviceInitArgs(target), "-filter_hw_device", "d3d"],
        _ => []
    };

    public static string BuildVramUploadFilter(GpuVendor vendor, string uploadPix) => vendor switch
    {
        GpuVendor.Nvidia => $"format={uploadPix},hwupload_cuda",
        GpuVendor.Intel => $"format={uploadPix},hwupload,hwmap=derive_device=qsv:extra_hw_frames=16,format=qsv",
        GpuVendor.Amd => $"format={uploadPix},hwupload",
        _ => $"format={uploadPix}"
    };

    private sealed record TimedRunResult(int Frames, double ElapsedSec, double Fps, long MeasuredBytes, string StdErr, int ActiveStreams, double? SlowestFps);

    private Task<TimedRunResult> ExecuteTimedFfmpegAsync(
        List<string> baseArgs, SteadyMeasurement measurement, CancellationToken ct,
        Func<IDisposable?>? beginSteadyPowerScope, BenchOptions options)
    {
        double warmupSec = options.IsBasic ? options.WarmupDurationSeconds : 1.5;
        return ExecuteMultiTimedFfmpegAsync([baseArgs], measurement, warmupSec, ct, beginSteadyPowerScope);
    }

    private async Task<TimedRunResult> ExecuteMultiTimedFfmpegAsync(
        IReadOnlyList<List<string>> streamArgsList,
        SteadyMeasurement measurement,
        double warmupSec,
        CancellationToken ct,
        Func<IDisposable?>? beginSteadyPowerScope = null)
    {
        var flags = measurement.RealtimeFps.HasValue ? await GetOptionsAsync(ct) : null;
        int limit = streamArgsList.Count;
        int n = measurement.OnCapacityStep == null ? limit : 1;
        // Read progress directly from each worker, without polling files on disk.
        var progress = new WorkerProgress[limit];
        var readers = new Task[limit];
        var procs = new Process[limit];
        var errTasks = new Task<string>[limit];

        var sw = Stopwatch.StartNew();
        const double noProgressTimeoutSec = 22;

        int baseFrames = -1;
        double baseTime = 0;
        long baseBytes = 0;
        int lastFrames = 0;
        double lastTime = 0;
        long lastBytes = 0;
        var perStreamPeakFrames = new int[n];
        int[]? startingFrames = null;
        IDisposable? powerScope = null;

        void KillAllProcesses()
        {
            for (int i = 0; i < n; i++)
            {
                try { if (procs[i] is { HasExited: false }) procs[i].Kill(); } catch { }
            }
        }

        void StartWorker(int i)
        {
            var args = new List<string>(streamArgsList[i].Count + 4) { "-stats_period", measurement.RealtimeFps.HasValue ? "0.02" : "0.05", "-progress", "pipe:1" };
            if (limit > 1 && (flags == null || flags.Contains("filter_threads"))) args.AddRange(["-filter_threads", "1"]);
            args.AddRange(streamArgsList[i]);
            if (flags != null)
            {
                int input = args.IndexOf("-i");
                var pacing = flags.Contains("readrate") ? new List<string> { "-readrate", "1" } : new List<string> { "-re" };
                if (flags.Contains("readrate_initial_burst")) pacing.AddRange(["-readrate_initial_burst", "0.001"]);
                if (flags.Contains("readrate_catchup")) pacing.AddRange(["-readrate_catchup", "1"]);
                args.InsertRange(input, pacing);
                if (flags.Contains("fps_mode")) args.InsertRange(args.Count - 1, ["-fps_mode", "passthrough"]);
                else args.InsertRange(0, ["-vsync", "0"]);
            }
            args.InsertRange(args.Count - 1, ["-metadata", BenchmarkWorkers.Tag]);
            int concat = args.IndexOf("concat");
            if (concat > 0 && args[concat - 1] == "-f")
                args.InsertRange(concat - 1, ["-stream_loop", "-1"]);

            var psi = new ProcessStartInfo
            {
                FileName = _locator.FfmpegPath!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string a in args) psi.ArgumentList.Add(a);

            procs[i] = BenchmarkWorkers.Start(psi);
            measurement.WorkerPids.TryAdd(procs[i].Id, 0);
            // Windows process pipes can block worker threads. Keep the sampling
            // timer and power reader off the queue behind all pipe readers.
            var errorReader = procs[i].StandardError;
            var stdout = procs[i].StandardOutput;
            var counter = progress[i] = new WorkerProgress();
            errTasks[i] = Task.Factory.StartNew(errorReader.ReadToEnd, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            readers[i] = Task.Factory.StartNew(() => counter.Read(stdout), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        try
        {
            for (int i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                StartWorker(i);
                if (limit > 1 && (i + 1) % 8 == 0 && GpuCodecCompare.Core.Orchestration.BenchmarkRunner.IsCriticalMemoryPressure())
                    throw new InvalidOperationException("系统内存或提交余量不足，停止启动更多会话");
            }
            sw.Restart();
            double lastMemoryCheck = 0;
            long origin = Stopwatch.GetTimestamp();
            bool timedPackets = measurement.AdaptiveBasic && n == 1;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(measurement.RealtimeFps.HasValue ? 15 : 50, ct);
                double nowSec = sw.Elapsed.TotalSeconds;
                if (limit > 1 && nowSec - lastMemoryCheck >= 0.5)
                {
                    lastMemoryCheck = nowSec;
                    if (GpuCodecCompare.Core.Orchestration.BenchmarkRunner.IsCriticalMemoryPressure())
                        throw new InvalidOperationException("测量期间系统内存或提交余量不足，已停止此轮");
                }

                double outputTime = nowSec;
                int sumFrames = 0;
                long sumBytes = 0;
                for (int i = 0; i < n; i++)
                {
                    var (cf, cb, stamp) = progress[i].Latest;
                    if (timedPackets && stamp >= origin)
                        outputTime = Stopwatch.GetElapsedTime(origin, stamp).TotalSeconds;
                    if (cf > perStreamPeakFrames[i]) perStreamPeakFrames[i] = cf;
                    sumFrames += perStreamPeakFrames[i];
                    sumBytes += cb;
                }

                if (sumFrames > lastFrames)
                {
                    lastFrames = sumFrames;
                    lastTime = outputTime;
                    if (sumBytes > lastBytes) lastBytes = sumBytes;
                    if (baseFrames < 0 && outputTime >= warmupSec && perStreamPeakFrames.All(f => f >= 4))
                    {
                        startingFrames = (int[])perStreamPeakFrames.Clone();
                        baseFrames = sumFrames;
                        baseTime = outputTime;
                        if (timedPackets) measurement.WarmupSeconds = outputTime;
                        baseBytes = lastBytes;
                        powerScope = beginSteadyPowerScope?.Invoke();
                    }
                }

                bool interrupted = procs.Take(n).Any(p => p.HasExited) ||
                    (baseFrames < 0 && nowSec >= noProgressTimeoutSec && perStreamPeakFrames.Any(f => f < 4)) ||
                    nowSec - lastTime >= noProgressTimeoutSec;
                bool done = false;
                if (!interrupted && startingFrames != null && measurement.RealtimeFps.HasValue)
                {
                    int minimumFrames = Enumerable.Range(0, n).Min(i => perStreamPeakFrames[i] - startingFrames[i]);
                    done = measurement.Observe(nowSec - baseTime, lastFrames - baseFrames, realtimeMinimum: minimumFrames);
                    if (done)
                    {
                        lastTime = nowSec;
                        if (progress.Any(p => p.FrameLoss)) measurement.ReportFrameLoss();
                    }
                }
                else if (!interrupted && startingFrames != null && lastTime > baseTime)
                {
                    double elapsed = lastTime - baseTime;
                    int frames = lastFrames - baseFrames;
                    double? minimum = measurement.OnCapacityStep == null ? null :
                        Enumerable.Range(0, n).Min(i => perStreamPeakFrames[i] - startingFrames[i]) / elapsed;
                    done = measurement.Observe(elapsed, frames, minimum);
                    if (done && measurement.OnCapacityStep != null && minimum.HasValue)
                    {
                        var step = new LoadPoint(n, frames / elapsed, minimum.Value) { Seconds = elapsed };
                        if (measurement.OnCapacityStep(step) && n < limit)
                        {
                            // Keep the previous streams running. Reset all frame baselines
                            // after the new worker has warmed up, so every stream is timed together.
                            StartWorker(n++);
                            Array.Resize(ref perStreamPeakFrames, n);
                            measurement.Restart();
                            startingFrames = null;
                            baseFrames = -1;
                            lastTime = baseTime = 0;
                            sw.Restart();
                            continue;
                        }
                    }
                }
                if (done || interrupted)
                {
                    powerScope?.Dispose();
                    powerScope = null;
                    KillAllProcesses();
                    break;
                }
                if (measurement.RestartRequested)
                {
                    powerScope?.Dispose();
                    measurement.Restart();
                    startingFrames = (int[])perStreamPeakFrames.Clone();
                    baseTime = lastTime;
                    baseFrames = lastFrames;
                    baseBytes = lastBytes;
                    powerScope = beginSteadyPowerScope?.Invoke();
                }
            }
        }
        catch
        {
            KillAllProcesses();
            // Kill is asynchronous. Let workers release the concat and source files
            // before the caller cleans up, even when its token is already cancelled.
            try
            {
                await Task.WhenAll(procs.OfType<Process>().Select(p => p.WaitForExitAsync(CancellationToken.None)))
                    .WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch { /* Preserve the original failure, including a failed worker launch. */ }
            foreach (var proc in procs) proc?.Dispose();
            throw;
        }
        finally
        {
            powerScope?.Dispose();
        }

        var stderrs = new string[n];
        for (int i = 0; i < n; i++)
        {
            try { await procs[i].WaitForExitAsync(CancellationToken.None); } catch { }
            await readers[i];
            try { stderrs[i] = await errTasks[i].WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { stderrs[i] = errTasks[i].IsCompletedSuccessfully ? errTasks[i].Result : ""; }
        }

        if (baseFrames < 0 || lastFrames <= baseFrames)
        {
            int finalSumFrames = 0;
            long finalSumBytes = 0;
            for (int i = 0; i < n; i++)
            {
                var (ff, fb, _) = progress[i].Latest;
                if (ff > perStreamPeakFrames[i]) perStreamPeakFrames[i] = ff;
                finalSumFrames += perStreamPeakFrames[i];
                finalSumBytes += fb;
            }
            if (finalSumFrames > lastFrames)
            {
                lastFrames = finalSumFrames;
                lastTime = sw.Elapsed.TotalSeconds;
            }
            if (finalSumBytes > lastBytes) lastBytes = finalSumBytes;
        }

        for (int i = 0; i < n; i++)
        {
            try { procs[i].Dispose(); } catch { }
        }

        int measuredFrames;
        double measuredElapsed;
        long measuredBytes;
        if (baseFrames >= 0 && lastFrames > baseFrames && (lastTime - baseTime) > 0.2)
        {
            measuredFrames = lastFrames - baseFrames;
            measuredElapsed = lastTime - baseTime;
            measuredBytes = lastBytes > baseBytes ? (lastBytes - baseBytes) : 0;
        }
        else
        {
            measuredFrames = lastFrames;
            measuredElapsed = Math.Max(0.01, lastTime > 0 ? lastTime : sw.Elapsed.TotalSeconds);
            measuredBytes = lastBytes;
            if (measuredFrames == 0)
            {
                for (int i = 0; i < n; i++)
                {
                    var m = Regex.Match(stderrs[i], @"frame=\s*(\d+)", RegexOptions.RightToLeft);
                    if (m.Success && int.TryParse(m.Groups[1].Value, out int parsedF) && parsedF > 0)
                    {
                        perStreamPeakFrames[i] = parsedF;
                        measuredFrames += parsedF;
                    }
                }
            }
        }

        var active = Enumerable.Range(0, n).Where(i => perStreamPeakFrames[i] > 0).ToArray();
        // Diagnostics must include workers that failed before emitting their first frame.
        string stderr = string.Join("\n", stderrs.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (measurement.RealtimeFps.HasValue && measurement.Complete && startingFrames != null)
        {
            measuredFrames = active.Sum(i => (int)measurement.CountedFrames(perStreamPeakFrames[i] - startingFrames[i]));
            measuredElapsed = measurement.CountedSeconds(measuredElapsed);
        }
        double fps = measuredElapsed > 0 ? measuredFrames / measuredElapsed : 0;
        double? slowest = startingFrames != null && active.Length == n &&
                          lastFrames > baseFrames && measurement.Complete
            ? measurement.MinimumRate(active.Min(i => perStreamPeakFrames[i] - startingFrames[i]), measuredElapsed)
            : null;
        return new(measuredFrames, measuredElapsed, fps, measuredBytes, stderr, active.Length, slowest);
    }

    private sealed class WorkerProgress
    {
        public sealed record Sample(int Frames, long Bytes, long Timestamp = 0);
        public volatile Sample Latest = new(0, 0);
        public volatile bool FrameLoss;

        public void Read(StreamReader output)
        {
            int frames = 0;
            long bytes = 0;
            try
            {
                while (output.ReadLine() is string line)
                {
                    if (line.StartsWith("frame=", StringComparison.Ordinal))
                        int.TryParse(line.AsSpan(6), out frames);
                    else if (line.StartsWith("total_size=", StringComparison.Ordinal))
                        long.TryParse(line.AsSpan(11), out bytes);
                    else if ((line.StartsWith("drop_frames=", StringComparison.Ordinal) ||
                              line.StartsWith("dup_frames=", StringComparison.Ordinal)) &&
                             int.TryParse(line.AsSpan(line.IndexOf('=') + 1), out int changed) && changed > 0)
                        FrameLoss = true;
                    else if (line.StartsWith("progress=", StringComparison.Ordinal))
                        Latest = new(frames, bytes, Stopwatch.GetTimestamp());
                }
            }
            catch (IOException) { } // A cancelled worker can close the pipe mid-record.
            catch (ObjectDisposedException) { }
        }
    }

    public static bool TestDecodeSwFallback(string stderr, bool expectHwSurface)
    {
        if (string.IsNullOrEmpty(stderr)) return false;
        if (Regex.IsMatch(stderr, @"(Failed setup for format (cuda|d3d11|qsv|dxva2_vld)|No support for codec|not supported by hardware|Hardware does not support|falling back to software|Failed to get pixel format|Error creating a NVDEC|Cannot load nvcuvid|Could not create the decoder|Error initializing the MFX|Unsupported profile|invalid profile|not within range|No valid decoder configuration|exceeds)", RegexOptions.IgnoreCase))
            return true;
        if (expectHwSurface)
        {
            // Inspect actual Output #0 stream pixel format (do NOT scan the entire stderr, because
            // "[D3D11VA @ ...] Using device ..." always contains "d3d11" even after silent CPU fallback!)
            var outMatches = Regex.Matches(stderr, @"Output\s+#0[\s\S]*?Video:\s*(?:wrapped_avframe|rawvideo),\s*(?:\d+\s+reference\s+frames?,\s*)?([a-z0-9_]+)", RegexOptions.IgnoreCase);
            if (outMatches.Count == 0 && Regex.IsMatch(stderr, @"Output\s+#0[\s\S]*?Video:", RegexOptions.IgnoreCase)) return true;
            foreach (Match outMatch in outMatches)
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
        int frames, int timeoutMs, CancellationToken ct, string? hwDownloadPixFmt = null, bool requireHwDownload = false, bool jpegFullRange = false)
    {
        async Task<(int Code, string StdErr)> RunOnceAsync(string? dlFmt)
        {
            string filterGraph;
            if (!string.IsNullOrEmpty(dlFmt))
            {
                string cmpFmt = dlFmt.Equals("yuv444p10msble", StringComparison.OrdinalIgnoreCase) ? "yuv444p10le"
                              : dlFmt.Equals("yuv444p12msble", StringComparison.OrdinalIgnoreCase) ? "yuv444p12le"
                              : dlFmt;
                if (jpegFullRange)
                {
                    // JPEG samples are full range. Some hardware surfaces omit the range metadata.
                    // Compare at the original chroma sampling without a limited-range rescale.
                    cmpFmt = dlFmt switch
                    {
                        "nv12" => "yuv420p",
                        "yuyv422" or "nv16" or "yuv422p" => "yuv422p",
                        "vuyx" or "yuv444p" => "yuv444p",
                        _ => cmpFmt
                    };
                    filterGraph = $"[0:v]hwdownload,format={dlFmt},setparams=range=full,format={cmpFmt},trim=end_frame={frames},setpts=PTS-STARTPTS[a];[1:v]setparams=range=full,format={cmpFmt},trim=end_frame={frames},setpts=PTS-STARTPTS[b];[a][b]psnr";
                }
                else
                {
                    string extraCmp = cmpFmt != dlFmt ? $",format={cmpFmt}" : "";
                    filterGraph = $"[0:v]hwdownload,format={dlFmt}{extraCmp},trim=end_frame={frames},setpts=PTS-STARTPTS[a];[1:v]format={cmpFmt},trim=end_frame={frames},setpts=PTS-STARTPTS[b];[a][b]psnr";
                }
            }
            else if (requireHwDownload)
            {
                filterGraph = $"[0:v]hwdownload,trim=end_frame={frames},setpts=PTS-STARTPTS[a];[1:v]trim=end_frame={frames},setpts=PTS-STARTPTS[b];[a][b]psnr";
            }
            else
            {
                filterGraph = $"[0:v]trim=end_frame={frames},setpts=PTS-STARTPTS[a];[1:v]trim=end_frame={frames},setpts=PTS-STARTPTS[b];[a][b]psnr";
            }

            var args = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats" };
            args.AddRange(hwDecArgs);
            args.AddRange(["-i", srcFile]);
            args.AddRange(swDecArgs);
            args.AddRange(["-i", srcFile, "-filter_complex", filterGraph, "-f", "null", "-"]);
            var (code, _, stderr) = await SourceMediaManager.RunProcessAsync(ffmpegExe, args, timeoutMs, ct);
            return (code, stderr);
        }

        var (code, stderr) = await RunOnceAsync(hwDownloadPixFmt);

        // FFmpeg 7.x vs 8.0 NVDEC/D3D11 sw_format compatibility fallback (10/12-bit <-> 16-bit container surfaces)
        if (code != 0 && !string.IsNullOrEmpty(hwDownloadPixFmt) &&
            stderr.Contains("Invalid output format", StringComparison.OrdinalIgnoreCase))
        {
            string? altFmt = hwDownloadPixFmt switch
            {
                "p010le" => "p016le",
                "p012le" => "p016le",
                "yuv444p10msble" => "yuv444p16le",
                "yuv444p12msble" => "yuv444p16le",
                "p210le" => "p216le",
                "p212le" => "p216le",
                "y212le" => "y216le",
                "xv36le" => "xv48le",
                "nv16" => "yuv422p",
                _ => null
            };
            if (altFmt != null)
            {
                (code, stderr) = await RunOnceAsync(altFmt);
            }
        }

        if (code != 0) return null;
        if (requireHwDownload && TestDecodeSwFallback(stderr, expectHwSurface: false)) return null;
        return ParsePsnrAverage(stderr);
    }

    public static async Task<double?> MeasureEncodeProbePsnrAsync(
        string ffmpegExe, string encodedFile, string refLavfi, int width, int height, int timeoutMs, CancellationToken ct, string? jpegCompareFormat = null)
    {
        // Crop bottom/right hardware alignment padding (e.g. AMD VCN AV1 1080p -> 1920x1082/1088) and normalize
        // VUI colorspace/range + timebase so container 1/1000 vs lavfi 1/30 and hevc_amf bt709/tv tags never trigger bogus auto_scale
        string cropExpr = $"crop=min(iw\\,{width}):min(ih\\,{height}):0:0";
        var args = new List<string>
        {
            "-hide_banner", "-y", "-nostdin", "-nostats",
            "-i", encodedFile,
            "-f", "lavfi", "-i", refLavfi,
            "-filter_complex", jpegCompareFormat == null
                ? $"[0:v]{cropExpr},setparams=colorspace=unknown:range=unknown,settb=1/30,setpts=N[a];[1:v]setparams=colorspace=unknown:range=unknown,settb=1/30,setpts=N[b];[a][b]psnr"
                : $"[0:v]{cropExpr},setparams=range=full,format={jpegCompareFormat},settb=1/30,setpts=N[a];[1:v]scale=in_range=tv:out_range=pc,format={jpegCompareFormat},setparams=range=full,settb=1/30,setpts=N[b];[a][b]psnr",
            "-f", "null", "-"
        };
        var (code, _, stderr) = await SourceMediaManager.RunProcessAsync(ffmpegExe, args, timeoutMs, ct);
        double? psnr = code == 0 ? ParsePsnrAverage(stderr) : null;

        // Guard against transient 1-frame drop / B-frame reorder shifting multi-frame alignment:
        // verify Frame-0 IDR keyframe directly before rejecting as corrupted output.
        if (psnr.HasValue && Math.Round(psnr.Value, 1) < 25.0)
        {
            var idrArgs = new List<string>
            {
                "-hide_banner", "-y", "-nostdin", "-nostats",
                "-i", encodedFile,
                "-f", "lavfi", "-i", refLavfi,
                "-filter_complex", jpegCompareFormat == null
                    ? $"[0:v]trim=end_frame=1,{cropExpr},setparams=colorspace=unknown:range=unknown,settb=1/30,setpts=N[a];[1:v]trim=end_frame=1,setparams=colorspace=unknown:range=unknown,settb=1/30,setpts=N[b];[a][b]psnr"
                    : $"[0:v]trim=end_frame=1,{cropExpr},setparams=range=full,format={jpegCompareFormat},settb=1/30,setpts=N[a];[1:v]trim=end_frame=1,scale=in_range=tv:out_range=pc,format={jpegCompareFormat},setparams=range=full,settb=1/30,setpts=N[b];[a][b]psnr",
                "-f", "null", "-"
            };
            var (idrCode, _, idrErr) = await SourceMediaManager.RunProcessAsync(ffmpegExe, idrArgs, timeoutMs, ct);
            double? idrPsnr = idrCode == 0 ? ParsePsnrAverage(idrErr) : null;
            if (idrPsnr.HasValue && idrPsnr.Value >= 27.0)
                return idrPsnr;
        }
        return psnr;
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
            $"[0:v]trim=end_frame={n},{cropExpr},setparams=colorspace=unknown:range=unknown,format={rawPixFmt},settb=1/30,setpts=N[a];[1:v]trim=end_frame={n},setparams=colorspace=unknown:range=unknown,settb=1/30,setpts=N[b];[a][b]psnr",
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

    public static bool IsDriverVersionMismatchError(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return false;
        return stderr.Contains("Driver does not support the required nvenc API version", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("minimum required Nvidia driver for nvenc", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractErrorReason(string stderr, string fallback)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return fallback;
        if (IsDriverVersionMismatchError(stderr))
        {
            var req = Regex.Match(stderr, @"Required:\s*([0-9.]+)\s*Found:\s*([0-9.]+)", RegexOptions.IgnoreCase);
            var drv = Regex.Match(stderr, @"minimum required Nvidia driver for nvenc is\s*([0-9.]+)", RegexOptions.IgnoreCase);
            string apiPart = req.Success ? $"需要 NVENC {req.Groups[1].Value}，驱动仅支持 {req.Groups[2].Value}" : "当前 FFmpeg 与显卡驱动 NVENC 版本不兼容";
            string drvPart = drv.Success ? $"（需驱动 ≥ {drv.Groups[1].Value}）" : "";
            return $"FFmpeg 版本过高：{apiPart}{drvPart}，请下载兼容版 FFmpeg 或切原生引擎";
        }
        string[] lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        string? hit = lines.FirstOrDefault(l => Regex.IsMatch(l, @"\[[\w]+_(?:qsv|nvenc|amf) @[^\]]+\].*(unsupported|not supported|Error initializing|Error querying)", RegexOptions.IgnoreCase)) ?? lines.LastOrDefault(l =>
            !l.Trim().Equals("Conversion failed!", StringComparison.OrdinalIgnoreCase) &&
            !l.Contains("Nothing was written into output file", StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(l, @"(Error|Invalid|Unsupported|Failed|Cannot|No capable|not supported)", RegexOptions.IgnoreCase));
        string raw = (hit ?? lines.LastOrDefault() ?? fallback).Trim();
        return raw.Length > 150 ? raw[..150] + "..." : raw;
    }
}
