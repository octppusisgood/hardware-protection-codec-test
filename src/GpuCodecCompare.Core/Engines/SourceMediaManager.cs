using System.Diagnostics;
using System.Text.RegularExpressions;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed record SourceBitrateSpec(double TargetMbps, string Br, string Max, string Buf, int TargetFrames);
public sealed record ProbedVideoInfo(string? PixFmt, int Width, int Height, double? FrameRate = null, string? Codec = null, int? Packets = null);

public sealed partial class SourceMediaManager
{
    private readonly FfmpegLocator _locator;

    public string WorkDir { get; }
    public string SrcDir { get; }
    public string NativeSrcDir { get; }
    public string RunDir { get; }
    public string SharedSamplesDir { get; }

    public SourceMediaManager(FfmpegLocator locator, string? workRoot = null)
    {
        _locator = locator;
        WorkDir = workRoot ?? Path.Combine(Path.GetTempPath(), "gpu-codec-compare");
        SrcDir = Path.Combine(WorkDir, "src");
        NativeSrcDir = Path.Combine(WorkDir, "native_src");
        RunDir = Path.Combine(WorkDir, $"run_{Environment.ProcessId}");
        SharedSamplesDir = Path.Combine(AppContext.BaseDirectory, "samples");

        Directory.CreateDirectory(SrcDir);
        Directory.CreateDirectory(NativeSrcDir);
        ResetRunDir();
    }

    public void ResetRunDir()
    {
        try
        {
            if (Directory.Exists(RunDir))
                Directory.Delete(RunDir, recursive: true);
        }
        catch { }
        Directory.CreateDirectory(RunDir);
    }

    public int ClearSourceCache()
    {
        int removed = 0;
        foreach (string dir in new[] { SrcDir, NativeSrcDir })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string f in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(f); removed++; } catch { }
            }
        }
        return removed;
    }

    public static int GetSeedFrames(int w, int h) => (w > 3840 || h > 2160) ? 45 : 60;

    public static SourceBitrateSpec GetSourceBitrateSpec(int w, int h, string comboKey = "420-8")
    {
        double targetMbps = CodecCatalog.GetTargetBitrateMbps(w, h, comboKey);
        int targetFrames = (w > 3840 || h > 2160) ? 360
                         : (w > 1920 || h > 1080) ? 960
                         : (w > 1280 || h > 720)  ? 1800
                         : (w <= 640 && h <= 384) ? 0
                         : 2400;
        return new(
            targetMbps,
            CodecCatalog.FormatBitrateK(targetMbps),
            CodecCatalog.FormatBitrateK(targetMbps * 1.25),
            CodecCatalog.FormatBitrateK(targetMbps * 1.50),
            targetFrames);
    }

    public static int GetTotalFrames(int w, int h, int seedFrames = 0)
    {
        if (seedFrames <= 0) seedFrames = GetSeedFrames(w, h);
        var spec = GetSourceBitrateSpec(w, h);
        if (spec.TargetFrames <= seedFrames) return seedFrames;
        return (int)(Math.Ceiling(spec.TargetFrames / (double)seedFrames) * seedFrames);
    }

    public string? TryGetExistingSource(string codecKey, int w, int h, int fps, string comboKey, int customFrames = 0)
    {
        if (!CodecCatalog.Codecs.TryGetValue(codecKey, out var codec)) return null;
        int seedFrames = customFrames > 0 ? customFrames : GetSeedFrames(w, h);
        var spec = GetSourceBitrateSpec(w, h, comboKey);
        int totalFrames = (customFrames > 0 || spec.TargetFrames <= seedFrames)
            ? seedFrames
            : (int)(Math.Ceiling(spec.TargetFrames / (double)seedFrames) * seedFrames);
        string fileName = $"src_v{(codecKey == "mjpeg" ? 7 : 6)}_{codecKey}_{w}x{h}_{fps}_{totalFrames}_{comboKey}.{codec.ContainerExt}";

        if (Directory.Exists(SharedSamplesDir))
        {
            string shared = Path.Combine(SharedSamplesDir, fileName);
            if (File.Exists(shared) && new FileInfo(shared).Length > 4096)
                return shared;
        }
        string file = Path.Combine(SrcDir, fileName);
        if (File.Exists(file) && new FileInfo(file).Length > 4096)
            return file;
        return null;
    }

    public async Task<string?> EnsureEphemeralProbeClipAsync(
        string codecKey,
        int w,
        int h,
        int fps,
        string comboKey,
        CancellationToken ct = default)
    {
        if (!_locator.IsAvailable) return null;
        var codec = CodecCatalog.Codecs[codecKey];
        var combo = CodecCatalog.Combos[comboKey];
        if (IsJm(codecKey, combo))
        {
            string shortClip = Path.Combine(RunDir, $"jm_probe_{Guid.NewGuid():N}.mkv");
            await EncodeJmAsync(shortClip, w, h, fps, combo, 2, ct);
            return shortClip;
        }
        string mux = codec.ContainerExt == "webm" ? "webm" : "matroska";
        string probePath = Path.Combine(RunDir, $"ephemeral_probe_{codecKey}_{w}x{h}_{comboKey}_{Guid.NewGuid():N}.{codec.ContainerExt}");
        double reqMbps = CodecCatalog.GetTargetBitrateMbps(w, h, comboKey);
        var (enc, extra, altEnc, altExtra) = GetSourceEncPlan(codecKey, comboKey, reqMbps);
        string lavfi = $"testsrc2=s={w}x{h}:r={fps},format={combo.FfmpegPixFmt},noise=alls=6:allf=t:all_seed=42,trim=end_frame=2";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            TryDelete(probePath);
            var args = new List<string>
            {
                "-hide_banner", "-y", "-nostdin", "-nostats",
                "-f", "lavfi", "-i", lavfi,
                "-frames:v", "2",
                "-pix_fmt", codecKey == "mjpeg" ? $"yuvj{combo.ChromaKey}p" : codecKey == "vvc" ? "yuv420p10le" : combo.FfmpegPixFmt,
                "-g", "2",
                "-c:v", enc
            };
            args.AddRange(extra);
            args.AddRange(["-f", mux, probePath]);

            await RunProcessAsync(_locator.FfmpegPath!, args, timeoutMs: 45_000, ct);
            if (File.Exists(probePath) && new FileInfo(probePath).Length > 512)
            {
                if (codecKey is not ("vvc" or "vp8" or "mpeg2video") ||
                    ValidClip(await ProbeVideoInfoAsync(probePath, ct, true), codecKey, combo, w, h, fps, 2))
                    return probePath;
            }

            TryDelete(probePath);
            if (attempt == 0 && !string.IsNullOrEmpty(altEnc) && altEnc != enc)
            {
                enc = altEnc;
                extra = altExtra;
                continue;
            }
            break;
        }
        return null;
    }

    public async Task<ProbedVideoInfo> ProbeVideoInfoAsync(string path, CancellationToken ct, bool count = false)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path) || string.IsNullOrEmpty(_locator.FfprobePath))
            return new(null, 0, 0);

        var (exitCode, stdout, _) = await RunProcessAsync(
            _locator.FfprobePath!,
            ["-v", "error", ..(count ? new[] { "-count_packets" } : Array.Empty<string>()), "-select_streams", "v:0", "-show_entries", "stream=codec_name,nb_read_packets,pix_fmt,width,height,avg_frame_rate,r_frame_rate", "-of", "default=nw=1", path],
            timeoutMs: 10_000, ct);

        if (exitCode != 0 && string.IsNullOrWhiteSpace(stdout))
            return new(null, 0, 0);

        string? pix = null, codecName = null;
        int? packets = null;
        int w = 0, h = 0;
        double? average = null, nominal = null;
        foreach (string line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("codec_name=")) codecName = line["codec_name=".Length..].Trim();
            else if (line.StartsWith("nb_read_packets=") && int.TryParse(line["nb_read_packets=".Length..], out int n)) packets = n;
            else if (line.StartsWith("pix_fmt=", StringComparison.OrdinalIgnoreCase))
                pix = line["pix_fmt=".Length..].Trim();
            else if (line.StartsWith("width=", StringComparison.OrdinalIgnoreCase))
                int.TryParse(line["width=".Length..].Trim(), out w);
            else if (line.StartsWith("height=", StringComparison.OrdinalIgnoreCase))
                int.TryParse(line["height=".Length..].Trim(), out h);
            else if (line.StartsWith("avg_frame_rate=") || line.StartsWith("r_frame_rate="))
            {
                var rate = line[(line.IndexOf('=') + 1)..].Split('/');
                if (rate.Length == 2 && int.TryParse(rate[0], out int num) && num > 0 &&
                    int.TryParse(rate[1], out int den) && den > 0)
                {
                    if (line.StartsWith("avg_")) average = (double)num / den;
                    else nominal = (double)num / den;
                }
            }
        }
        return new(pix, w, h, average ?? nominal, codecName, packets);
    }

    public async Task<string> EnsureSourceAsync(
        string codecKey,
        int w,
        int h,
        int fps,
        string comboKey,
        int customFrames = 0,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (!_locator.IsAvailable)
            throw new InvalidOperationException("缺少 FFmpeg，无法自动生成测试源素材（可先放置预生成素材到 samples\\ 目录）");

        var codec = CodecCatalog.Codecs[codecKey];
        var combo = CodecCatalog.Combos[comboKey];
        int seedFrames = customFrames > 0 ? customFrames : GetSeedFrames(w, h);
        var spec = GetSourceBitrateSpec(w, h, comboKey);
        int totalFrames = (customFrames > 0 || spec.TargetFrames <= seedFrames)
            ? seedFrames
            : (int)(Math.Ceiling(spec.TargetFrames / (double)seedFrames) * seedFrames);
        int loopCount = Math.Max(0, (totalFrames / Math.Max(1, seedFrames)) - 1);

        string fileName = $"src_v{(codecKey == "mjpeg" ? 7 : 6)}_{codecKey}_{w}x{h}_{fps}_{totalFrames}_{comboKey}.{codec.ContainerExt}";

        // Check shared samples folder first
        if (Directory.Exists(SharedSamplesDir))
        {
            string shared = Path.Combine(SharedSamplesDir, fileName);
            if (File.Exists(shared) && new FileInfo(shared).Length > 4096)
            {
                var info = await ProbeVideoInfoAsync(shared, ct, true);
                if (ValidClip(info, codecKey, combo, w, h, fps, totalFrames))
                    return shared;
            }
        }

        string file = Path.Combine(SrcDir, fileName);
        if (File.Exists(file) && new FileInfo(file).Length > 4096)
        {
            var info = await ProbeVideoInfoAsync(file, ct, true);
            if (ValidClip(info, codecKey, combo, w, h, fps, totalFrames))
                return file;
            if (loopCount == 0) TryDelete(file);
        }

        if (loopCount > 0)
        {
            string seed = await EnsureSourceAsync(codecKey, w, h, fps, comboKey, seedFrames, log, ct);
            return await ExpandAsync(seed, fileName, loopCount, totalFrames, ct);
        }
        if (IsJm(codecKey, combo))
        {
            log?.Invoke($"JM 19.0 正在生成 H.264 {w}x{h} {combo.DisplayName}，共 {seedFrames} 帧，首次生成可能较慢");
            await EncodeJmAsync(file, w, h, fps, combo, seedFrames, ct);
            return file;
        }

        log?.Invoke($"正在生成测试源: {codec.DisplayName} {w}x{h} {combo.DisplayName} ({totalFrames}帧)...");

        string mux = codec.ContainerExt == "webm" ? "webm" : "matroska";
        double reqMbps = spec.TargetMbps;
        var (enc, extra, altEnc, altExtra) = GetSourceEncPlan(codecKey, comboKey, reqMbps);
        string seedFile = file;
        string lavfi = $"testsrc2=s={w}x{h}:r={fps},format={combo.FfmpegPixFmt},noise=alls=6:allf=t:all_seed=42,trim=end_frame={seedFrames}";
        bool doCalib = seedFrames >= 30 && codecKey is "h264" or "hevc" or "vp9" or "av1" or "mjpeg" or "vp8" or "mpeg2video" or "vvc" && spec.TargetMbps > 0;
        double seedDurSec = seedFrames / (double)Math.Max(1, fps);

        string lastErr = "";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            TryDelete(seedFile);

            var args = new List<string>
            {
                "-hide_banner", "-y", "-nostdin", "-nostats",
                "-f", "lavfi", "-i", lavfi,
                "-frames:v", seedFrames.ToString(),
                "-pix_fmt", codecKey == "mjpeg" ? $"yuvj{combo.ChromaKey}p" : codecKey == "vvc" ? "yuv420p10le" : combo.FfmpegPixFmt,
                "-g", seedFrames.ToString(),
                "-c:v", enc
            };
            args.AddRange(extra);
            args.AddRange(["-f", mux, seedFile]);

            var (_, _, stderr) = await RunProcessAsync(_locator.FfmpegPath!, args, timeoutMs: 180_000, ct);
            lastErr = stderr;

            bool ok = File.Exists(seedFile) && new FileInfo(seedFile).Length > 2048;
            var probed = ok ? await ProbeVideoInfoAsync(seedFile, ct, true) : new ProbedVideoInfo(null, 0, 0);

            if (ok && ValidClip(probed, codecKey, combo, w, h, fps, seedFrames))
            {
                // Closed-loop bitrate calibration if first pass drifts > 15% from target
                if (doCalib)
                {
                    double actualMbps = (new FileInfo(seedFile).Length * 8.0) / seedDurSec / 1_000_000.0;
                    if (Math.Abs(actualMbps - spec.TargetMbps) / spec.TargetMbps > 0.15)
                    {
                        double calMbps = Math.Clamp(reqMbps * (spec.TargetMbps / Math.Max(0.5, actualMbps)),
                            spec.TargetMbps * 0.35, spec.TargetMbps * 2.2);
                        var calPlan = GetSourceEncPlan(codecKey, comboKey, calMbps);
                        string[] calExtra = (enc == calPlan.AltEnc && calPlan.AltExtra.Length > 0) ? calPlan.AltExtra : calPlan.Extra;
                        string calSeed = $"{seedFile}.cal.{codec.ContainerExt}";
                        TryDelete(calSeed);

                        var calArgs = new List<string>
                        {
                            "-hide_banner", "-y", "-nostdin", "-nostats",
                            "-f", "lavfi", "-i", lavfi,
                            "-frames:v", seedFrames.ToString(),
                            "-pix_fmt", codecKey == "mjpeg" ? $"yuvj{combo.ChromaKey}p" : codecKey == "vvc" ? "yuv420p10le" : combo.FfmpegPixFmt,
                            "-g", seedFrames.ToString(),
                            "-c:v", enc
                        };
                        calArgs.AddRange(calExtra);
                        calArgs.AddRange(["-f", mux, calSeed]);

                        await RunProcessAsync(_locator.FfmpegPath!, calArgs, timeoutMs: 180_000, ct);
                        if (File.Exists(calSeed) && new FileInfo(calSeed).Length > 2048)
                        {
                            var calProbe = await ProbeVideoInfoAsync(calSeed, ct, true);
                            if (ValidClip(calProbe, codecKey, combo, w, h, fps, seedFrames))
                                File.Move(calSeed, seedFile, overwrite: true);
                            else
                                TryDelete(calSeed);
                        }
                        else
                        {
                            TryDelete(calSeed);
                        }
                    }
                }

                return file;
            }

            TryDelete(seedFile);
            if (ok && combo.MatchesProbeFormat(probed.PixFmt)) lastErr = $"素材规格校验失败 {probed}";
            if (ok && !combo.MatchesProbeFormat(probed.PixFmt))
                throw new InvalidOperationException($"编码器 {enc} 无法生成 {combo.FfmpegPixFmt} 样本 (实际输出 {probed.PixFmt})");

            if (attempt == 0 && !string.IsNullOrEmpty(altEnc) && altEnc != enc)
            {
                enc = altEnc;
                extra = altExtra;
                continue;
            }
            break;
        }

        string tail = string.Join(" | ", lastErr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).TakeLast(3));
        throw new InvalidOperationException($"素材生成失败 ({codecKey} {w}x{h} {combo.DisplayName}): {tail}");
    }

    public async Task<string> EnsureMp4ForNativeDecodeAsync(string sourcePath, string codecKey, CancellationToken ct)
    {
        // AVI preserves the standard MJPG subtype for Media Foundation.
        string extension = codecKey switch { "mjpeg" => ".avi", "vp8" => ".webm", "mpeg2video" => ".ts", _ => ".mp4" };
        if (sourcePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            return sourcePath;

        string mp4Name = Path.GetFileNameWithoutExtension(sourcePath) + extension;
        string mp4Path = Path.Combine(IsExpanded(sourcePath) ? RunDir : NativeSrcDir, mp4Name);
        if (File.Exists(mp4Path) && new FileInfo(mp4Path).Length > 4096)
            return mp4Path;

        if (!_locator.IsAvailable)
            return "";

        string tmpMp4 = $"{mp4Path}.tmp.{Environment.ProcessId}{extension}";
        TryDelete(tmpMp4);

        var args = new List<string>
        {
            "-hide_banner", "-y", "-nostdin", "-nostats",
            "-i", sourcePath, "-an", "-c:v", "copy"
        };
        if (codecKey.Equals("hevc", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-tag:v", "hvc1"]);
        if (codecKey == "mjpeg") args.AddRange(["-tag:v", "MJPG", "-f", "avi", tmpMp4]);
        else if (codecKey == "mpeg2video") args.AddRange(["-f", "mpegts", tmpMp4]);
        else if (codecKey == "vp8") args.AddRange(["-f", "webm", tmpMp4]);
        else args.AddRange(["-movflags", "+faststart", "-f", "mp4", tmpMp4]);

        await RunProcessAsync(_locator.FfmpegPath!, args, timeoutMs: 45_000, ct);
        if (File.Exists(tmpMp4) && new FileInfo(tmpMp4).Length > 4096)
        {
            File.Move(tmpMp4, mp4Path, overwrite: true);
            return mp4Path;
        }
        TryDelete(tmpMp4);
        return "";
    }

    public string CreateConcatLoopFile(string srcFile, int repeat = 80)
    {
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(srcFile)))[..12];
        string listPath = Path.Combine(RunDir, $"concat_{hash}_{repeat}.txt");
        if (!File.Exists(listPath))
        {
            string escaped = srcFile.Replace("\\", "/").Replace("'", "'\\''");
            string line = $"file '{escaped}'";
            File.WriteAllLines(listPath, Enumerable.Repeat(line, Math.Max(2, repeat)));
        }
        return listPath;
    }

    internal static IReadOnlyList<string> GetSourceEncoderCandidates(string codecKey, string comboKey)
    {
        if (IsJm(codecKey, CodecCatalog.Combos[comboKey])) return [];
        var plan = GetSourceEncPlan(codecKey, comboKey, 6);
        return string.IsNullOrEmpty(plan.AltEnc) ? [plan.Enc] : [plan.Enc, plan.AltEnc];
    }

    private static (string Enc, string[] Extra, string AltEnc, string[] AltExtra) GetSourceEncPlan(string codecKey, string comboKey, double reqMbps)
    {
        int brK = Math.Max(500, (int)Math.Round(reqMbps * 1000.0));
        int mxK = (int)Math.Round(brK * 1.25);
        int bfK = (int)Math.Round(brK * 1.50);
        int aomMxK = (int)Math.Round(brK * 1.25);

        return codecKey.ToLowerInvariant() switch
        {
            "h264" => ("libx264", ["-preset", "superfast", "-b:v", $"{brK}k", "-maxrate", $"{mxK}k", "-bufsize", $"{bfK}k"], "", []),
            "hevc" => ("libx265", ["-preset", "ultrafast", "-b:v", $"{brK}k", "-maxrate", $"{mxK}k", "-bufsize", $"{bfK}k"], "", []),
            "vp9"  => ("libvpx-vp9", ["-deadline", "realtime", "-cpu-used", "8", "-row-mt", "1", "-tile-columns", "2", "-b:v", $"{brK}k", "-maxrate", $"{mxK}k", "-bufsize", $"{bfK}k"], "", []),
            "av1"  => comboKey is "420-8" or "420-10"
                ? ("libsvtav1", ["-preset", "12", "-rc", "1", "-b:v", $"{brK}k", "-svtav1-params", "tile-columns=1:tile-rows=1"],
                   "libaom-av1", ["-usage", "realtime", "-cpu-used", "8", "-row-mt", "1", "-tiles", "2x2", "-b:v", $"{brK}k", "-maxrate", $"{aomMxK}k", "-bufsize", $"{bfK}k"])
                : ("libaom-av1", ["-usage", "realtime", "-cpu-used", "8", "-row-mt", "1", "-tiles", "2x2", "-b:v", $"{brK}k", "-maxrate", $"{aomMxK}k", "-bufsize", $"{bfK}k"], "", []),
            "mjpeg" => ("mjpeg", ["-b:v", $"{brK}k", "-g", "1"], "", []),
            "vp8" => ("libvpx", ["-deadline", "realtime", "-cpu-used", "8", "-b:v", $"{brK}k", "-maxrate", $"{mxK}k", "-bufsize", $"{bfK}k"], "", []),
            "mpeg2video" => ("mpeg2video", ["-b:v", $"{brK}k", "-maxrate", $"{mxK}k", "-bufsize", $"{bfK}k", "-profile:v", comboKey == "422-8" ? "0" : "4"], "", []),
            "vvc" => ("libvvenc", ["-preset", "faster", "-b:v", $"{brK}k", "-g", "0", "-vvenc-params", $"internalbitdepth={(comboKey == "420-8" ? 8 : 10)}:poc0idr=1"], "", []),
            _ => ("libx264", ["-preset", "superfast", "-crf", "22"], "", [])
        };
    }

    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string exe, IReadOnlyList<string> args, int timeoutMs, CancellationToken ct, string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workingDirectory ?? "",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = BenchmarkWorkers.Start(psi);
        var outTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeoutMs);
        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }

        ct.ThrowIfCancellationRequested();
        string stdout;
        try { stdout = await outTask.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch { stdout = outTask.IsCompletedSuccessfully ? outTask.Result : ""; }

        string stderr;
        try { stderr = await errTask.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch { stderr = errTask.IsCompletedSuccessfully ? errTask.Result : ""; }

        if (timedOut) return (-1, stdout, $"Process timed out ({timeoutMs} ms)\n{stderr}");
        return (proc.HasExited ? proc.ExitCode : -1, stdout, stderr);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
