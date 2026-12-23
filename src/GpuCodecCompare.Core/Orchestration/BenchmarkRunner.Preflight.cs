using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Orchestration;

public enum BenchmarkDependencyKind { Ffmpeg, Jm, Native, Storage }

public sealed record BenchmarkDependencyIssue(BenchmarkDependencyKind Kind, string Detail);

public sealed partial class BenchmarkRunner
{
    private static bool Applicable(BenchOptions options, BenchCellResult cell) =>
        CodecCatalog.GetUnavailableTestReason(cell.CodecKey, cell.ComboKey, cell.Width, cell.Height) == null &&
        (options.EngineMode != BenchEngineMode.NativeD3d11Mf || cell.CodecKey != "vvc");

    private static bool NeedsSource(BenchOptions options, BenchCellResult cell) =>
        Applicable(options, cell) && cell.Direction != CodecDirection.Encode &&
        (options.EngineMode != BenchEngineMode.Ffmpeg ||
         !string.IsNullOrEmpty(FfmpegCodecEngine.GetDecoderComponentName(cell.Target, cell.CodecKey)));

    public static bool RequiresFfmpeg(BenchOptions options, IReadOnlyList<BenchCellResult> plan) =>
        options.EngineMode == BenchEngineMode.Ffmpeg ? plan.Count > 0 : plan.Any(cell => NeedsSource(options, cell));

    public async Task<IReadOnlyList<BenchmarkDependencyIssue>> CheckDependenciesAsync(
        BenchOptions options, IReadOnlyList<BenchCellResult> plan, CancellationToken ct, Action<string>? log = null)
    {
        var issues = new List<BenchmarkDependencyIssue>();
        if (plan.Count == 0) return issues;
        ct.ThrowIfCancellationRequested();
        var sources = plan.Where(cell => NeedsSource(options, cell))
            .DistinctBy(cell => (cell.CodecKey, cell.ComboKey)).ToArray();
        var jmCombos = sources.Where(cell => SourceMediaManager.IsJm(cell.CodecKey, CodecCatalog.Combos[cell.ComboKey]))
            .Select(cell => cell.ComboKey).Distinct().ToArray();

        if (options.EngineMode == BenchEngineMode.NativeD3d11Mf)
        {
            if (plan.Any(cell => cell.Target.IsSoftware))
                issues.Add(new(BenchmarkDependencyKind.Native, "CPU 软编解码需要使用 FFmpeg 引擎。"));
            else if (!NativeInterop.IsNativeDllAvailable(out string reason))
                issues.Add(new(BenchmarkDependencyKind.Native, reason));
        }

        foreach (string dir in new[] { _sourceManager.RunDir, _sourceManager.SrcDir, _sourceManager.NativeSrcDir })
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, $"preflight_{Guid.NewGuid():N}.tmp");
                using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    4096, FileOptions.DeleteOnClose);
                file.WriteByte(42);
                file.Position = 0;
                if (file.ReadByte() != 42) throw new IOException("读写校验失败");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(new(BenchmarkDependencyKind.Storage, $"工作目录不可读写：{dir}（{ex.Message}）"));
            }
        }

        if (RequiresFfmpeg(options, plan))
        {
            if (!_locator.HasCompleteToolchain)
                issues.Add(new(BenchmarkDependencyKind.Ffmpeg, "缺少 FFmpeg 或 ffprobe 可执行文件。"));
            else
            {
                try
                {
                    string ff = await CheckToolVersionAsync(_locator.FfmpegPath!, "ffmpeg", ct);
                    string probe = await CheckToolVersionAsync(_locator.FfprobePath!, "ffprobe", ct);
                    if (!string.Equals(ff, probe, StringComparison.OrdinalIgnoreCase))
                        issues.Add(new(BenchmarkDependencyKind.Ffmpeg, $"FFmpeg（{ff}）与 ffprobe（{probe}）版本不一致。"));

                    var encoders = await _ffmpegEngine.GetComponentsAsync("encoders", ct);
                    var decoders = await _ffmpegEngine.GetComponentsAsync("decoders", ct);
                    if (encoders == null || decoders == null)
                        issues.Add(new(BenchmarkDependencyKind.Ffmpeg, "无法读取 FFmpeg 编解码组件清单。"));
                    else
                    {
                        foreach (var cell in sources)
                        {
                            var candidates = SourceMediaManager.GetSourceEncoderCandidates(cell.CodecKey, cell.ComboKey);
                            if (candidates.Count > 0 && !candidates.Any(encoders.Contains))
                                issues.Add(new(BenchmarkDependencyKind.Ffmpeg,
                                    $"{cell.CodecTitle} {cell.ComboKey} 素材生成缺少 {string.Join(" / ", candidates)}。"));
                        }
                        if (options.EngineMode == BenchEngineMode.Ffmpeg)
                        {
                            foreach (var cell in plan.Where(cell => Applicable(options, cell))
                                         .DistinctBy(cell => (cell.Direction, cell.CodecKey, cell.ComboKey)))
                            {
                                if (cell.Direction != CodecDirection.Encode)
                                {
                                    string name = FfmpegCodecEngine.GetDecoderComponentName(cell.Target, cell.CodecKey);
                                    if (name.Length > 0 && !decoders.Contains(name))
                                        issues.Add(new(BenchmarkDependencyKind.Ffmpeg, $"缺少解码组件 {name}（{cell.CodecTitle}）。"));
                                    string sw = CodecCatalog.Codecs[cell.CodecKey].SwDecoder;
                                    if (name.Length > 0 && sw.Length > 0 && !decoders.Contains(sw))
                                        issues.Add(new(BenchmarkDependencyKind.Ffmpeg, $"缺少画质校验解码组件 {sw}。"));
                                }
                                if (cell.Direction != CodecDirection.Decode)
                                {
                                    string name = FfmpegCodecEngine.GetEncoderName(cell.Target, cell.CodecKey, cell.ComboKey);
                                    if (name.Length > 0 && !encoders.Contains(name))
                                        issues.Add(new(BenchmarkDependencyKind.Ffmpeg, $"缺少编码组件 {name}（{cell.CodecTitle}）。"));
                                    string sw = CodecCatalog.Codecs[cell.CodecKey].SwDecoder;
                                    if (name.Length > 0 && !decoders.Contains(cell.CodecKey) &&
                                        (sw.Length == 0 || !decoders.Contains(sw)))
                                        issues.Add(new(BenchmarkDependencyKind.Ffmpeg, $"缺少 {cell.CodecTitle} 编码输出的画质校验解码组件。"));
                                }
                            }
                            if (options.PipelineMode == BenchPipelineMode.RealtimeCapacity)
                                await _ffmpegEngine.GetOptionsAsync(ct);
                        }
                    }

                    // Exercise the shared synthetic-input and PSNR path before hardware timing.
                    var (exit, progress, error) = await SourceMediaManager.RunProcessAsync(_locator.FfmpegPath!,
                        ["-hide_banner", "-v", "error", "-nostdin", "-progress", "pipe:1", "-stats_period", "0.1",
                         "-f", "lavfi", "-i", "testsrc2=s=64x64:r=30", "-filter_complex", "[0:v]split[a][b];[a][b]psnr",
                         "-frames:v", "2", "-f", "null", "-"], 10000, ct);
                    if (exit != 0 || !progress.Contains("progress=end", StringComparison.Ordinal))
                        issues.Add(new(BenchmarkDependencyKind.Ffmpeg, $"FFmpeg 素材与画质校验组件启动失败：{error.Trim()}"));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    issues.Add(new(BenchmarkDependencyKind.Ffmpeg, $"FFmpeg 工具链启动失败：{ex.Message}"));
                }
            }
        }

        if (jmCombos.Length > 0)
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "JM");
            if (!File.Exists(Path.Combine(dir, "lencod.exe")) || !File.Exists(Path.Combine(dir, "encoder.cfg")))
                issues.Add(new(BenchmarkDependencyKind.Jm, "H.264 12-bit 解码素材需要 JM/lencod.exe 和 JM/encoder.cfg，请重新解压完整便携版。"));
            else if (issues.Count == 0)
            {
                try
                {
                    using (File.OpenRead(Path.Combine(dir, "encoder.cfg"))) { }
                    var (exit, output, error) = await SourceMediaManager.RunProcessAsync(
                        Path.Combine(dir, "lencod.exe"), ["-h"], 10000, ct, dir);
                    // JM 19.0 intentionally exits with -1 after displaying help.
                    if (exit is not (0 or -1) || error.Contains("Process timed out") ||
                        !(output + error).Contains("encoder.cfg", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("JM/lencod.exe 无法正常启动。");
                    foreach (string combo in jmCombos)
                        await _sourceManager.EnsureSourceAsync("h264", 640, 360, options.SourceFps, combo, 12, log, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    issues.Add(new(BenchmarkDependencyKind.Jm, $"JM 12-bit 素材生成预检失败：{ex.Message}"));
                }
            }
        }

        var result = issues.Distinct().ToArray();
        if (result.Length == 0)
            log?.Invoke("测试组件预检通过，所选测项的工具链和工作目录已就绪。");
        else
            foreach (var issue in result) log?.Invoke($"组件预检失败：{issue.Detail}");
        return result;
    }

    private static async Task<string> CheckToolVersionAsync(string path, string tool, CancellationToken ct)
    {
        var (exit, output, _) = await SourceMediaManager.RunProcessAsync(path, ["-version"], 10000, ct);
        string prefix = tool + " version ";
        string line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ?? "";
        if (exit != 0 || line.Length <= prefix.Length)
            throw new InvalidOperationException($"{tool} 无法正常执行 -version。");
        return FfmpegLocator.ParseVersionTag(line[prefix.Length..]) ?? "";
    }

    private async Task RequireDependenciesAsync(BenchOptions options, IReadOnlyList<BenchCellResult> plan,
        Action<string>? log, CancellationToken ct)
    {
        var issues = await CheckDependenciesAsync(options, plan, ct, log);
        if (issues.Count > 0)
            throw new InvalidOperationException("测试前组件检查未通过。\n" + string.Join("\n", issues.Select(issue => issue.Detail)));
    }
}
