using System.Text;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed partial class SourceMediaManager
{
    internal static bool IsJm(string codec, PixelCombo combo) =>
        codec.Equals("h264", StringComparison.OrdinalIgnoreCase) && combo.BitDepth == 12;

    internal static bool ValidClip(ProbedVideoInfo info, string codec, PixelCombo combo, int width, int height, int fps, int frames) =>
        info.Codec == codec && combo.MatchesProbeFormat(info.PixFmt) && info.Width == width && info.Height == height &&
        info.Packets == frames && info.FrameRate is double rate && Math.Abs(rate - fps) < 0.1;

    // Persist the original GOP only. Expand outside the measured window to retain
    // the same seek frequency, timestamp sequence and staggered starts.
    private async Task<string> ExpandAsync(string seed, string fileName, int loops, int frames, CancellationToken ct)
    {
        string expanded = Path.Combine(RunDir, $"expanded_{Guid.NewGuid():N}_{fileName}");
        try
        {
            await CheckedProcessAsync(_locator.FfmpegPath!,
                ["-hide_banner", "-loglevel", "error", "-nostdin", "-stream_loop", loops.ToString(), "-i", seed, "-c", "copy", expanded],
                120_000, ct);
            if ((await ProbeVideoInfoAsync(expanded, ct, true)).Packets != frames)
                throw new InvalidOperationException($"展开后素材帧数不符，预期 {frames} 帧");
            return expanded;
        }
        catch { TryDelete(expanded); throw; }
    }

    private bool IsExpanded(string path) => Path.GetDirectoryName(path) == RunDir &&
        Path.GetFileName(path).StartsWith("expanded_", StringComparison.Ordinal);

    internal void ReleaseExpanded(string? path)
    {
        if (path == null || !IsExpanded(path)) return;
        TryDelete(Path.ChangeExtension(path, ".mp4"));
        TryDelete(Path.ChangeExtension(path, ".avi"));
        TryDelete(Path.ChangeExtension(path, ".ts"));
        TryDelete(path);
    }

    private static async Task CheckedProcessAsync(string exe, string[] args, int timeout, CancellationToken ct, string? dir = null)
    {
        var (code, stdout, stderr) = await RunProcessAsync(exe, args, timeout, ct, dir);
        if (code == 0 && !stdout.Contains("Parsing error", StringComparison.OrdinalIgnoreCase)) return;
        var lines = (stdout + "\n" + stderr).Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries);
        throw new InvalidOperationException($"{Path.GetFileName(exe)} 生成素材失败 ({code}) {string.Join(" ", lines.TakeLast(4))}");
    }

    private async Task EncodeJmAsync(string destination, int w, int h, int fps, PixelCombo combo, int frames, CancellationToken ct)
    {
        string bin = Path.Combine(AppContext.BaseDirectory, "JM");
        string exe = Path.Combine(bin, "lencod.exe");
        string defaults = Path.Combine(bin, "encoder.cfg");
        if (!File.Exists(exe) || !File.Exists(defaults))
            throw new InvalidOperationException("缺少 JM/lencod.exe 或 JM/encoder.cfg，请检查安装目录");
        int chroma = combo.ChromaKey switch { "420" => 1, "422" => 2, "444" => 3, _ => throw new ArgumentException(combo.Key) };
        long bytes = (long)w * h * frames * (chroma == 1 ? 3 : chroma == 2 ? 4 : 6);
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(RunDir))!);
        if (drive.IsReady && drive.AvailableFreeSpace < bytes + (256L << 20))
            throw new IOException($"JM 原始素材需要约 {bytes / 1048576} MiB，临时目录空间不足");
        int mb = ((w + 15) / 16) * ((h + 15) / 16);
        int rate = mb * fps;
        int level = mb <= 3600 && rate <= 108000 ? 31 : mb <= 8192 && rate <= 245760 ? 40 :
            mb <= 8704 && rate <= 522240 ? 42 : mb <= 36864 && rate <= 983040 ? 51 :
            mb <= 36864 && rate <= 2073600 ? 52 : rate <= 4177920 ? 60 : rate <= 8355840 ? 61 : 62;
        string dir = Directory.CreateDirectory(Path.Combine(RunDir, "jm_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // JM uses narrow paths and fixed-name log files. Keep all input/output names local.
            File.Copy(defaults, Path.Combine(dir, "encoder.cfg"));
            string config = $"""
                ProfileIDC = 244
                LevelIDC = {level}
                SourceBitDepthLuma = 12
                SourceBitDepthChroma = 12
                OutputBitDepthLuma = 12
                OutputBitDepthChroma = 12
                NumberBFrames = 0
                HierarchicalCoding = 0
                ReferenceReorder = 0
                PocMemoryManagement = 0
                NumberReferenceFrames = 1
                SearchRange = 8
                RDOptimization = 0
                PSliceSearch16x8 = 0
                PSliceSearch8x16 = 0
                PSliceSearch8x8 = 0
                PSliceSearch8x4 = 0
                PSliceSearch4x8 = 0
                PSliceSearch4x4 = 0
                InputFile = "raw.yuv"
                OutputFile = "out.264"
                ReconFile = ""
                QPISlice = 24
                QPPSlice = 24
                SourceWidth = {w}
                SourceHeight = {h}
                YUVFormat = {chroma}
                FramesToBeEncoded = {frames}
                FrameRate = {fps}
                """;
            await File.WriteAllTextAsync(Path.Combine(dir, "params.cfg"), config + "\n", Encoding.ASCII, ct);
            string pix = combo.FfmpegPixFmt;
            string pattern = $"testsrc2=s={w}x{h}:r={fps},noise=alls=6:allf=t:all_seed=42,format={pix}," +
                "geq=lum='clip(lum(X,Y)+mod(X+3*Y+N,16),0,4095)':cb='cb(X,Y)':cr='cr(X,Y)'";
            await CheckedProcessAsync(_locator.FfmpegPath!, ["-nostdin","-v","error","-f","lavfi","-i",pattern,
                "-frames:v",frames.ToString(),"-pix_fmt",pix,"-f","rawvideo","raw.yuv"], 600_000, ct, dir);
            if (new FileInfo(Path.Combine(dir, "raw.yuv")).Length != bytes)
                throw new InvalidOperationException("JM 原始视频长度不符");
            await CheckedProcessAsync(exe, ["-d","encoder.cfg","-f","params.cfg"], 7_200_000, ct, dir);
            await CheckedProcessAsync(_locator.FfmpegPath!, ["-nostdin","-v","error","-r",fps.ToString(),"-i","out.264","-c:v","copy","clip.mkv"], 120_000, ct, dir);
            string clip = Path.Combine(dir, "clip.mkv");
            var info = await ProbeVideoInfoAsync(clip, ct, true);
            if (!ValidClip(info, "h264", combo, w, h, fps, frames))
                throw new InvalidOperationException($"JM 输出校验失败，实际 {info}");
            await CheckedProcessAsync(_locator.FfmpegPath!, ["-nostdin","-v","error","-xerror","-i","clip.mkv","-f","null","-"], 180_000, ct, dir);
            File.Move(clip, destination, true);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
