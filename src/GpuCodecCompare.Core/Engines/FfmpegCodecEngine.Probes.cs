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
        string? environment = lines.FirstOrDefault(line => Regex.IsMatch(line,
            @"timed out|cannot load|driver version|driver does not support|device creation failed|failed to (?:initiali[sz]e|create) (?:a |the )?(?:device|hardware device|MFX session)|no device available|no such device|out of memory|cannot allocate memory|unknown decoder|unrecognized option|device (?:lost|removed)|access denied", flags));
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

    private async Task<bool> CheckTinyDecodeAsync(BenchCellResult cell, BenchOptions options,
        Action<string> log, CancellationToken ct)
    {
        string key = $"{cell.Target.Key}|{cell.Target.LuidString}|{options.SourceFps}|{cell.CodecKey}|{cell.ComboKey}";
        if (_tinyDecodeCache.Contains(key)) return true;
        var source = await _sourceManager.EnsureSourceAsync(cell.CodecKey, 640, 360,
            options.SourceFps, cell.ComboKey, 12, log, ct);
        return await CheckDecodeProbeAsync(cell, source, true, key, log, ct);
    }

    private async Task<bool> CheckDecodeProbeAsync(BenchCellResult cell, string source, bool tiny,
        string key, Action<string> log, CancellationToken ct)
    {
        var passed = tiny ? _tinyDecodeCache : _resDecodeHwProbeCache;
        if (passed.Contains(key)) return true;

        int frames = tiny ? 8 : 2;
        var args = BuildDecodeArgs(cell.Target, cell.CodecKey, source, zeroCopy: true, maxFrames: frames);
        args.InsertRange(0, ["-progress", "pipe:1"]);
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
                ["-c:v", decoder], 6, 20_000, ct, pix, requireHwDownload: true);
            if (psnr == null || double.IsNaN(psnr.Value)) return new(CellRunState.Error, "PSNR 校验异常或超时");
            if (psnr < 32) return new(CellRunState.Error, $"硬解输出画面严重失真（PSNR {psnr:F1} dB）");
            return probe;
        }, log, ct);

        if (result.State == CellRunState.Supported)
        {
            passed.Add(key);
            return true;
        }
        cell.State = result.State;
        cell.Supported = false;
        string stage = tiny ? "微型预筛（640×360）" : $"{cell.ResolutionName} 分辨率预检";
        cell.Note = $"{stage}未通过。{result.Reason}";
        return false;
    }
}
