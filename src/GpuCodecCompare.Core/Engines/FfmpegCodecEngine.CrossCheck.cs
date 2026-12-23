using System.Text.RegularExpressions;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed partial class FfmpegCodecEngine
{
    internal sealed record FormatRetest(bool Verified, bool SoftwareLimited, string Detail, bool DriverRejected = false);
    private readonly Dictionary<string, HashSet<string>> _encoderInputs = new(StringComparer.OrdinalIgnoreCase);

    internal async Task<bool> VerifyReferenceClipAsync(string source, BenchCellResult cell, int width, int height, CancellationToken ct)
    {
        var expected = CodecCatalog.Combos[cell.ComboKey];
        var info = await _sourceManager.ProbeVideoInfoAsync(source, ct);
        if (info.Codec != cell.CodecKey || !expected.MatchesProbeFormat(info.PixFmt) ||
            info.Width != width || info.Height != height) return false;
        string decoder = CodecCatalog.Codecs[cell.CodecKey].SwDecoder;
        if (decoder.Length == 0) return false;
        var (exit, progress, _) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!,
            ["-hide_banner", "-v", "error", "-xerror", "-nostdin", "-progress", "pipe:1",
             "-c:v", decoder, "-i", source, "-frames:v", "6", "-an", "-f", "null", "-"], 20000, ct);
        return exit == 0 && Regex.Matches(progress, @"(?m)^frame=\s*(\d+)")
            .Cast<Match>().Any(m => int.TryParse(m.Groups[1].Value, out int frames) && frames >= 6);
    }

    internal async Task<FormatRetest> RetestDecodeFormatAsync(BenchCellResult cell, string source,
        bool useD3d11, CancellationToken ct)
    {
        if (!_locator.HasCompleteToolchain) return new(false, true, "FFmpeg 工具链不可用");
        var codec = CodecCatalog.Codecs[cell.CodecKey];
        if (useD3d11 && (cell.Target.DxgiIndex < 0 || codec.D3d11Decoder.Length == 0))
            return new(false, true, "无可绑定到目标 GPU 的备用 D3D11VA 解码通路");
        if (!useD3d11 && GetDecoderComponentName(cell.Target, cell.CodecKey).Length == 0)
            return new(false, true, "FFmpeg 未接入该硬件解码通路");

        List<string> hardware = useD3d11
            ? [.. BuildD3d11DeviceInitArgs(cell.Target), "-hwaccel", "d3d11va", "-hwaccel_device", "d3d",
               "-hwaccel_output_format", "d3d11", "-c:v", codec.D3d11Decoder]
            : BuildHwDecodeRamArgs(cell.Target, cell.CodecKey);
        string route = useD3d11 ? "D3D11VA" : GetDecoderComponentName(cell.Target, cell.CodecKey);
        var args = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-progress", "pipe:1" };
        args.AddRange(hardware);
        args.AddRange(["-i", source, "-frames:v", "6", "-an", "-f", "null", "-"]);
        var (exit, progress, error) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, args, 15000, ct);
        var probe = EvaluateProbe(exit, progress, error, 6);
        if (probe.State != CellRunState.Supported) return new(false, false, $"{route} 复测：{probe.Reason}",
            probe.State == CellRunState.Unsupported || probe.Reason.Contains("invalid video parameters", StringComparison.OrdinalIgnoreCase));

        string? pix = GetHwDecodeDownloadPixFmt(useD3d11 ? GpuVendor.Amd : cell.Target.Vendor, cell.ComboKey);
        double? psnr = await MeasureDecodePairPsnrAsync(_locator.FfmpegPath!, source, hardware,
            ["-c:v", codec.SwDecoder], 6, 20000, ct, pix, requireHwDownload: true, jpegFullRange: cell.CodecKey == "mjpeg");
        return psnr is >= 32
            ? new(true, false, $"{route} 实际硬解 6 帧、硬件表面及 PSNR {psnr:F1} dB 已验证")
            : new(false, false, $"{route} 已输出硬件帧，画质或输出表面尚未验证");
    }

    private async Task<HashSet<string>> EncoderInputFormatsAsync(string encoder, CancellationToken ct)
    {
        CheckBinary();
        if (_encoderInputs.TryGetValue(encoder, out var cached)) return cached;
        var (exit, output, error) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!,
            ["-hide_banner", "-h", $"encoder={encoder}"], 10000, ct);
        var match = Regex.Match(output + "\n" + error, @"(?m)^\s*Supported pixel formats:\s*([^\r\n]+)");
        var formats = exit == 0 && match.Success
            ? match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>();
        return _encoderInputs[encoder] = formats;
    }

    internal async Task<FormatRetest> RetestEncodeFormatAsync(BenchCellResult cell, BenchOptions options,
        bool allowHardwareUpload, CancellationToken ct)
    {
        if (!_locator.HasCompleteToolchain) return new(false, true, "FFmpeg 工具链不可用");
        if (cell.Target.Vendor == GpuVendor.Nvidia ? cell.Target.NvIndex < 0 : cell.Target.DxgiIndex < 0)
            return new(false, true, "无法将严格编码复测绑定到目标 GPU");
        string encoder = GetEncoderName(cell.Target, cell.CodecKey, cell.ComboKey);
        if (encoder.Length == 0) return new(false, true, "FFmpeg 未提供该设备的硬件编码器");
        var combo = CodecCatalog.Combos[cell.ComboKey];
        var formats = await EncoderInputFormatsAsync(encoder, ct);
        var preferred = GetHwUploadPixFmt(cell.Target.Vendor, cell.ComboKey);
        string? ramPixel = new[] { preferred, GetNonZeroCopyInputPixFmt(cell.Target.Vendor, combo), combo.FfmpegPixFmt }
            .Concat(combo.AcceptedProbeFormats).FirstOrDefault(p => p != null && combo.MatchesProbeFormat(p) && formats.Contains(p));
        bool hwUpload = cell.Target.Vendor == GpuVendor.Amd ||
            ramPixel == null && allowHardwareUpload && preferred != null &&
            formats.Contains(cell.Target.Vendor == GpuVendor.Intel ? "qsv" : "cuda");
        if (hwUpload && !allowHardwareUpload) hwUpload = false;
        if (ramPixel == null && !hwUpload)
        {
            string reason = formats.Count == 0 ? "未能取得输入格式清单" : $"输入格式清单无请求规格（{string.Join(", ", formats)}）";
            return new(false, formats.Count > 0, $"{encoder}：{reason}");
        }
        if (hwUpload && preferred == null)
            return new(false, true, $"{encoder} 无请求像素格式的已知硬件上传路径");

        const int frames = 12;
        bool jpeg = cell.CodecKey == "mjpeg";
        string reference = $"testsrc2=s={cell.Width}x{cell.Height}:r={options.SourceFps},format={combo.FfmpegPixFmt},noise=alls=6:allf=t:all_seed=42,trim=end_frame={frames}";
        string file = Path.Combine(_sourceManager.RunDir, $"strict_{Guid.NewGuid():N}.mkv");
        try
        {
            var args = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats" };
            args.AddRange(BuildEncodeHwDeviceArgs(cell.Target));
            string input = reference;
            if (!hwUpload)
                input += jpeg ? $",scale=in_range=tv:out_range=pc,format={ramPixel},setparams=range=full" : $",format={ramPixel}";
            args.AddRange(["-f", "lavfi", "-i", input, "-frames:v", frames.ToString()]);
            if (hwUpload)
            {
                string filter = BuildVramUploadFilter(cell.Target.Vendor, preferred!);
                if (jpeg) filter = filter.Replace($"format={preferred},",
                    $"scale=in_range=tv:out_range=pc,format={preferred},setparams=range=full,");
                args.AddRange(["-vf", filter]);
            }
            else args.AddRange(["-pix_fmt", "+" + ramPixel]);

            // Keep only the fundamental encoding settings for the independent capability probe.
            // In particular, no preset-dependent, lookahead or low-power flags can reject this trial.
            args.AddRange(["-c:v", encoder]);
            if (cell.Target.Vendor == GpuVendor.Nvidia) args.AddRange(["-gpu", Math.Max(0, cell.Target.NvIndex).ToString()]);
            if (!jpeg)
                args.AddRange(["-b:v", CodecCatalog.FormatBitrateK(CodecCatalog.GetTargetBitrateMbps(cell.Width, cell.Height, cell.ComboKey)),
                    "-g", frames.ToString()]);
            if (cell.Target.Vendor == GpuVendor.Intel && cell.CodecKey == "vp9")
            {
                int profile = combo.ChromaKey == "420" ? (combo.BitDepth == 8 ? 0 : 2) : (combo.BitDepth == 8 ? 1 : 3);
                args.AddRange(["-profile:v", $"profile{profile}"]);
            }
            if (jpeg) args.AddRange(["-color_range", "pc"]);
            args.AddRange(["-f", "matroska", file]);

            var (exit, _, error) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, args, 25000, ct);
            if (exit != 0 || !File.Exists(file))
            {
                var failure = EncodeFailure(error, "严格输入复测");
                return new(false, false, $"{encoder} {failure.Reason}",
                    failure.State == CellRunState.Unsupported || failure.Reason.Contains("encoding parameters are not supported", StringComparison.OrdinalIgnoreCase));
            }
            var info = await _sourceManager.ProbeVideoInfoAsync(file, ct, true);
            if (!SourceMediaManager.ValidClip(info, cell.CodecKey, combo, cell.Width, cell.Height, options.SourceFps, frames))
                return new(false, false, $"{encoder} 严格输入复测：实测 {info.PixFmt ?? "未知格式"}，未验证请求码流");
            double? psnr = await MeasureEncodeProbePsnrAsync(_locator.FfmpegPath!, file, reference, cell.Width, cell.Height,
                25000, ct, jpeg ? combo.FfmpegPixFmt : null);
            return psnr is >= 25
                ? new(true, false, $"{encoder} 严格输入复测：实际 {info.PixFmt}、12 帧及 PSNR {psnr:F1} dB 已验证")
                : new(false, false, $"{encoder} 严格输入复测：码流格式相符，画质尚未验证");
        }
        finally { try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
