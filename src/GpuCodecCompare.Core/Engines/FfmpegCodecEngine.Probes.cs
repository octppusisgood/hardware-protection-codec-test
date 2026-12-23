using System.Text.RegularExpressions;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed partial class FfmpegCodecEngine
{
    internal readonly record struct DecodeProbeResult(CellRunState State, string Reason);

    // A failed process, a software fallback, or an unparseable log is not proof
    // that the selected GPU lacks the requested profile. Look for a precise limit.
    internal static DecodeProbeResult DecodeFailure(string stderr)
    {
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        string[] lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        string? environment = FindEnvironmentFailure(lines);
        if (environment != null) return new(CellRunState.Error, ShortReason(environment));

        // QSV can report Invalid argument downstream of an explicit IO-surface rejection.
        string? limit = lines.FirstOrDefault(line => Regex.IsMatch(line,
            @"(?:error querying IO surface|error during QSV decoding\.?|error initializing the MFX video decoder):\s*unsupported \(-3\)|no support for codec|unsupported (?:codec )?profile|(?:codec|profile|bit depth|chroma format|resolution) .*not supported by (?:the )?(?:hardware|device)|hardware does not support (?:the |this )?(?:codec|profile|format|resolution|decoding)|no valid decoder configuration|(?:video )?(?:width|height) \d+ not within range|(?:width|height|resolution) .*exceeds (?:the )?(?:maximum|hardware|supported)", flags));
        if (limit != null) return new(CellRunState.Unsupported, ShortReason(limit));
        var cause = lines.FirstOrDefault(line => Regex.IsMatch(line,
            @"invalid video parameters|error initializing|error creating|failed setup for format|failed to (?:get|open|initiali[sz]e)|falling back to software", flags));
        return new(CellRunState.Error, cause != null ? ShortReason(cause) : ExtractErrorReason(stderr, "未能验证硬件解码通路"));

        static string ShortReason(string line) => line.Length <= 180 ? line.Trim() : line[..180] + "…";
    }

    private static string? FindEnvironmentFailure(IEnumerable<string> lines) =>
        lines.FirstOrDefault(line => Regex.IsMatch(line,
            @"timed out|cannot load|driver version|driver does not support|device creation failed|failed to (?:initiali[sz]e|create) (?:a |the )?(?:device|hardware device|MFX session)|no device available|no such device|out of memory|cannot allocate memory|unknown (?:decoder|encoder)|unrecognized option|device (?:lost|removed)|access denied",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    internal static (CellRunState State, string Reason) EncodeFailure(string stderr, string stage)
    {
        if (IsDriverVersionMismatchError(stderr))
            return (CellRunState.Error, ExtractErrorReason(stderr, stage));
        var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var environment = FindEnvironmentFailure(lines);
        if (environment != null) return (CellRunState.Error, $"{stage} · {environment.Trim()}");

        var limit = lines.FirstOrDefault(line => Regex.IsMatch(line,
            @"unsupported (?:codec )?profile|(?:codec|profile|bit depth|chroma format|resolution) .*not supported by (?:the )?(?:hardware|device)|hardware does not support (?:the |this )?(?:codec|profile|format|resolution|encoding)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        if (limit != null) return (CellRunState.Unsupported, $"{stage} · {limit.Trim()}");

        string reason = ExtractErrorReason(stderr, "未取得有效编码输出");
        var parameters = lines.FirstOrDefault(line => line.Contains("encoding parameters are not supported by the QSV runtime",
            StringComparison.OrdinalIgnoreCase));
        if (parameters != null && !reason.Contains(parameters.Trim(), StringComparison.OrdinalIgnoreCase))
            reason += $"；{parameters.Trim()}";
        return (CellRunState.Error, $"{stage} · {reason}");
    }

    internal static DecodeProbeResult EvaluateProbe(int code, string progress, string stderr, int expectedFrames)
    {
        if (code != 0) return DecodeFailure(stderr);
        if (TestDecodeSwFallback(stderr, expectHwSurface: true))
        {
            var failure = DecodeFailure(stderr);
            return failure.State == CellRunState.Unsupported ? failure :
                new(CellRunState.Error, $"未确认硬件输出，可能回退软解。{failure.Reason}");
        }
        if (!Regex.IsMatch(stderr, @"Output\s+#0[\s\S]*?Video:\s*(?:wrapped_avframe|rawvideo),\s*(?:\d+\s+reference\s+frames?,\s*)?(?:cuda|d3d11|qsv|dxva2_vld)\b", RegexOptions.IgnoreCase))
            return new(CellRunState.Error, "缺少可验证的硬件输出格式");
        var counts = Regex.Matches(progress, @"(?m)^frame=\s*(\d+)");
        if (counts.Count == 0 || !int.TryParse(counts[^1].Groups[1].Value, out int frames) || frames < expectedFrames)
            return new(CellRunState.Error, $"未确认输出足够的帧（要求 {expectedFrames} 帧）");
        return new(CellRunState.Supported, "");
    }

    internal static async Task<DecodeProbeResult> VerifyProbeAsync(Func<Task<DecodeProbeResult>> attempt,
        Action<string> log, CancellationToken ct)
    {
        async Task<DecodeProbeResult> Run()
        {
            ct.ThrowIfCancellationRequested();
            try { return await attempt(); }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or TimeoutException)
            {
                return new(CellRunState.Error, ex.Message);
            }
        }

        var first = await Run();
        ct.ThrowIfCancellationRequested();
        if (first.State != CellRunState.Error) return first;
        log($"  解码预检未确认，复核一次。首次原因：{first.Reason}");
        var second = await Run();
        ct.ThrowIfCancellationRequested();
        if (second.State == CellRunState.Supported) return second;
        return second with { Reason = $"首次：{first.Reason}；复核：{second.Reason}" };
    }

    // Startup checks use real compressed frames and explicitly bound hardware devices.
    // They only establish a usable route for the sampled format; the benchmark verifies each full specification separately.
    public async Task<(bool Decode, bool Encode, string DecodeDetail, string EncodeDetail)> ProbeStartupFormatAsync(
        GpuTargetInfo target, string codecKey, string comboKey, CancellationToken ct)
    {
        if (target.IsSoftware || !_locator.HasCompatibleToolchain)
            return (false, false, "FFmpeg 硬件通路未检测（缺少兼容工具链）", "FFmpeg 硬件通路未检测（缺少兼容工具链）");

        const int width = 640, height = 360, frames = 8;
        var combo = CodecCatalog.Combos[comboKey];
        var options = new BenchOptions { SourceFps = 30 };
        bool decode = false, encode = false;
        string decodeDetail = "当前 FFmpeg 未提供硬件解码路径";
        string encodeDetail = "当前 FFmpeg 未提供硬件编码路径";

        var decCell = new BenchCellResult { Target = target, CodecKey = codecKey, ComboKey = comboKey,
            Width = width, Height = height, Direction = CodecDirection.Decode };
        if (!string.IsNullOrEmpty(GetDecoderDisplayName(target, codecKey)))
        {
            try
            {
                if (await CheckComponentAsync(decCell, ct))
                {
                    string source = await _sourceManager.EnsureSourceAsync(codecKey, width, height, 30, comboKey, 12, null, ct);
                    var args = BuildDecodeArgs(target, codecKey, source, true, frames);
                    args.InsertRange(0, ["-progress", "pipe:1"]);
                    var (exit, progress, error) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, args, 10_000, ct);
                    var result = EvaluateProbe(exit, progress, error, frames);
                    decode = result.State == CellRunState.Supported;
                    decodeDetail = decode ? "已输出硬件解码帧" : result.Reason;
                }
                else decodeDetail = decCell.Note;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { decodeDetail = ex.Message; }
        }

        var encCell = new BenchCellResult { Target = target, CodecKey = codecKey, ComboKey = comboKey,
            Width = width, Height = height, Direction = CodecDirection.Encode };
        if (!string.IsNullOrEmpty(GetEncoderName(target, codecKey, comboKey)))
        {
            string output = Path.Combine(_sourceManager.RunDir, $"startup_{Guid.NewGuid():N}.mkv");
            try
            {
                if (await CheckComponentAsync(encCell, ct))
                {
                    var args = new List<string> { "-hide_banner", "-y", "-nostdin", "-nostats" };
                    args.AddRange(BuildEncodeHwDeviceArgs(target));
                    args.AddRange(["-f", "lavfi", "-i", $"testsrc2=s={width}x{height}:r=30,format={combo.FfmpegPixFmt}", "-frames:v", frames.ToString()]);
                    var uploadPix = GetHwUploadPixFmt(target.Vendor, comboKey);
                    if (target.Vendor == GpuVendor.Amd && uploadPix != null)
                        args.AddRange(["-vf", BuildVramUploadFilter(target.Vendor, uploadPix)]);
                    else args.AddRange(["-pix_fmt", GetNonZeroCopyInputPixFmt(target.Vendor, combo)]);
                    args.AddRange(BuildEncoderCodecArgs(target, codecKey, comboKey, width, height, options));
                    args.AddRange(["-f", "matroska", output]);
                    var (exit, _, error) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, args, 10_000, ct);
                    var info = exit == 0 ? await _sourceManager.ProbeVideoInfoAsync(output, ct, true) : null;
                    encode = info != null && SourceMediaManager.ValidClip(info, codecKey, combo, width, height, 30, frames);
                    encodeDetail = encode ? "已验证硬件编码码流" : exit == 0 ? $"未验证请求输出格式（实测 {info?.PixFmt ?? "未知"}）" : ExtractErrorReason(error, "硬件编码探针失败");
                }
                else encodeDetail = encCell.Note;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { encodeDetail = ex.Message; }
            finally { try { File.Delete(output); } catch { } }
        }
        return (decode, encode, decodeDetail, encodeDetail);
    }

    public async Task SampleActiveEnginesAsync(GpuTargetInfo target, Action sample, CancellationToken ct)
    {
        if (target.IsSoftware || !_locator.HasCompatibleToolchain) return;
        var jobs = new List<Task<(int ExitCode, string StdOut, string StdErr)>>();
        var options = new BenchOptions { SourceFps = 30 };
        // Activate two sessions in an unresolved direction before reading performance-counter nodes.
        var decode = target.StartupCapabilities.FirstOrDefault(c => c.FfmpegDecodeSupported);
        var encode = target.StartupCapabilities.FirstOrDefault(c => c.FfmpegEncodeSupported);
        if (target.DecodeEngineCount <= 1 && decode != null)
        {
            string source = await _sourceManager.EnsureSourceAsync(decode.CodecKey, 640, 360, 30, decode.ComboKey, 12, null, ct);
            for (int i = 0; i < 2; i++)
            {
                var args = BuildDecodeArgs(target, decode.CodecKey, source, true, 90);
                args.InsertRange(args.IndexOf("-i"), ["-re", "-stream_loop", "-1"]);
                jobs.Add(SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, args, 8_000, ct));
            }
        }
        if (target.EncodeEngineCount <= 1 && encode != null)
        {
            var combo = CodecCatalog.Combos[encode.ComboKey];
            for (int i = 0; i < 2; i++)
            {
                var args = new List<string> { "-hide_banner", "-nostdin", "-nostats" };
                args.AddRange(BuildEncodeHwDeviceArgs(target));
                args.AddRange(["-re", "-f", "lavfi", "-i", $"testsrc2=s=640x360:r=30,format={combo.FfmpegPixFmt}", "-frames:v", "90"]);
                var uploadPix = GetHwUploadPixFmt(target.Vendor, encode.ComboKey);
                if (target.Vendor == GpuVendor.Amd && uploadPix != null)
                    args.AddRange(["-vf", BuildVramUploadFilter(target.Vendor, uploadPix)]);
                else args.AddRange(["-pix_fmt", GetNonZeroCopyInputPixFmt(target.Vendor, combo)]);
                args.AddRange(BuildEncoderCodecArgs(target, encode.CodecKey, encode.ComboKey, 640, 360, options));
                args.AddRange(["-f", "null", "-"]);
                jobs.Add(SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, args, 8_000, ct));
            }
        }
        if (jobs.Count == 0) return;
        try
        {
            await Task.Delay(750, ct);
            sample();
        }
        finally { await Task.WhenAll(jobs); }
    }

    internal static bool RepeatedQsvParameterRejection(DecodeProbeResult result) =>
        result.State == CellRunState.Error &&
        Regex.Matches(result.Reason, @"Error initializing the MFX video decoder:\s*invalid video parameters \(-15\)",
            RegexOptions.IgnoreCase).Count >= 2;

    internal static bool ConfirmsMissingDecodeProfile(NativeCapabilityEntry? capability) =>
        capability is { ProbeSkipped: false, D3d11DecodeSupported: false } &&
        capability.DecodeDetail.StartsWith("驱动未暴露 D3D11 解码 Profile (", StringComparison.Ordinal);

    private async Task<bool> CheckTinyDecodeAsync(BenchCellResult cell, BenchOptions options,
        Action<string> log, CancellationToken ct, IReadOnlyList<NativeCapabilityEntry>? nativeCaps = null)
    {
        string key = $"{cell.Target.Key}|{cell.Target.LuidString}|{options.SourceFps}|{cell.CodecKey}|{cell.ComboKey}";
        if (_tinyDecodeCache.Contains(key)) return true;
        var source = await _sourceManager.EnsureSourceAsync(cell.CodecKey, 640, 360,
            options.SourceFps, cell.ComboKey, 12, log, ct);
        return await CheckDecodeProbeAsync(cell, source, true, key, log, ct, nativeCaps);
    }

    private async Task<bool> CheckDecodeProbeAsync(BenchCellResult cell, string source, bool tiny,
        string key, Action<string> log, CancellationToken ct, IReadOnlyList<NativeCapabilityEntry>? nativeCaps = null)
    {
        var passed = tiny ? _tinyDecodeCache : _resDecodeHwProbeCache;
        if (passed.Contains(key)) return true;

        int frames = tiny ? 8 : 2;
        var args = BuildDecodeArgs(cell.Target, cell.CodecKey, source, zeroCopy: true, maxFrames: frames);
        args.InsertRange(0, ["-progress", "pipe:1"]);
        string? mismatchedOutput = null;
        var result = await VerifyProbeAsync(async () =>
        {
            var (exit, progress, stderr) = await SourceMediaManager.RunProcessAsync(
                _locator.FfmpegPath!, args, 20_000, ct);
            var probe = EvaluateProbe(exit, progress, stderr, frames);
            if (!tiny || probe.State != CellRunState.Supported) return probe;

            var hw = BuildHwDecodeRamArgs(cell.Target, cell.CodecKey);
            string decoder = CodecCatalog.Codecs[cell.CodecKey].SwDecoder;
            var pix = GetHwDecodeDownloadPixFmt(cell.Target.Vendor, cell.ComboKey);
            double? psnr = await MeasureDecodePairPsnrAsync(_locator.FfmpegPath!, source, hw,
                ["-c:v", decoder], 6, 20_000, ct, pix, requireHwDownload: true, jpegFullRange: cell.CodecKey == "mjpeg");
            if (psnr == null || double.IsNaN(psnr.Value))
            {
                // A JPEG hardware decoder may accept a 422/444 bitstream but expose only a 420 surface.
                // Confirm actual hardware download before recording a format downgrade.
                if (cell.CodecKey == "mjpeg" && CodecCatalog.Combos[cell.ComboKey].ChromaKey != "420")
                {
                    var formatProbe = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-progress", "pipe:1" };
                    formatProbe.AddRange(hw);
                    formatProbe.AddRange(["-i", source, "-vf", "hwdownload,format=nv12", "-frames:v", "6", "-an", "-f", "null", "-"]);
                    var (formatExit, formatProgress, _) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!, formatProbe, 20_000, ct);
                    var counts = Regex.Matches(formatProgress, @"(?m)^frame=\s*(\d+)");
                    if (formatExit == 0 && counts.Count > 0 && int.TryParse(counts[^1].Groups[1].Value, out int outputFrames) && outputFrames >= 6)
                    {
                        mismatchedOutput = "nv12";
                        return new(CellRunState.Unsupported, "硬件解码实际输出 NV12 (4:2:0 8-bit)，与请求色度不匹配");
                    }
                }
                return new(CellRunState.Error, "PSNR 校验异常或超时");
            }
            if (psnr < 32) return new(CellRunState.Error, $"硬解输出画面严重失真（PSNR {psnr:F1} dB）");
            return probe;
        }, log, ct);

        if (result.State == CellRunState.Supported)
        {
            passed.Add(key);
            return true;
        }
        // A QSV parameter rejection alone can be a driver or FFmpeg interoperability issue.
        // Confirm that the requested profile is absent in the same adapter's D3D11 capabilities.
        bool qsvCapabilityRejection = result.State == CellRunState.Unsupported &&
            result.Reason.Contains("unsupported (-3)", StringComparison.OrdinalIgnoreCase);
        if (cell.Target.Vendor == GpuVendor.Intel && (RepeatedQsvParameterRejection(result) || qsvCapabilityRejection))
        {
            var native = nativeCaps?.FirstOrDefault(c => c.CodecKey == cell.CodecKey &&
                c.ComboKey == cell.ComboKey && c.ResolutionName == cell.ResolutionName);
            if (native == null)
            {
                try
                {
                    var engine = new NativeMfCodecEngine(_sourceManager, _locator);
                    native = (await engine.ProbeCapabilitiesAsync(cell.Target, [cell.CodecKey],
                        [cell.ResolutionName], [cell.ComboKey], ct)).FirstOrDefault();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log($"  D3D11 能力交叉复核失败：{ex.Message}");
                }
            }
            if (ConfirmsMissingDecodeProfile(native) ||
                qsvCapabilityRejection && NativeMfCodecEngine.IsExplicitDecodeCapabilityRejection(native))
            {
                log($"  D3D11 能力交叉复核：{native!.DecodeDetail}");
                result = new(CellRunState.Unsupported, $"{result.Reason}；D3D11 交叉复核：{native.DecodeDetail}");
            }
            else if (qsvCapabilityRejection)
            {
                // The generic QSV status can also describe a failed surface negotiation.
                // Preserve the driver response without making an unsupported hardware verdict.
                result = new(CellRunState.Error, $"{result.Reason}；D3D11 交叉复核未确认硬件规格拒绝：{native?.DecodeDetail ?? "无有效能力记录"}");
            }
        }

        cell.State = result.State;
        cell.Supported = false;
        if (mismatchedOutput != null)
        {
            cell.FormatMismatch = true;
            cell.OutputPixelFormat = mismatchedOutput;
        }
        string stage = tiny ? "微型预筛（640×360）" : $"{cell.ResolutionName} 分辨率预检";
        cell.Note = $"{stage}未通过。{result.Reason}";
        return false;
    }
}
