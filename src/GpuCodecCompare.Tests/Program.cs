using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Hardware;
using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Core.Orchestration;
using GpuCodecCompare.Core.Reporting;

if (args.Length == 3 && args[0] == "--worker-fixture")
{
    var info = new System.Diagnostics.ProcessStartInfo(new FfmpegLocator().FfmpegPath!)
    {
        CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true
    };
    foreach (var s in new[] { "-stats_period", "0.05", "-progress", "pipe:1", "-nostdin", "-benchmark",
        "-re", "-f", "lavfi", "-i", "color=size=32x32:rate=1", "-t", "45", "-f", "null", "-metadata", BenchmarkWorkers.Tag, "-" })
        info.ArgumentList.Add(s);
    using var fixture = args[1] != "orphan" ? BenchmarkWorkers.Start(info) : System.Diagnostics.Process.Start(info)!;
    File.WriteAllText(args[2], fixture.Id.ToString());
    await Task.Delay(args[1] == "active" ? 8000 : 400);
    return 0;
}
if (args.Contains("--worker-test"))
{
    foreach (string kind in new[] { "orphan", "job", "active" })
    {
        string record = Path.GetTempFileName();
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var s in new[] { "--worker-fixture", kind, record }) start.ArgumentList.Add(s);
            using var helper = System.Diagnostics.Process.Start(start)!;
            for (int i=0; i<200 && new FileInfo(record).Length == 0 && !helper.HasExited; i++) await Task.Delay(50);
            using var child = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(record)));
            try
            {
                if (kind == "active")
                {
                    string status = BenchmarkWorkers.Scan(Path.GetTempPath(), default, child.Id);
                    if (child.HasExited || !status.Contains("保留其他窗口的 1 个活动任务")) throw new Exception(status);
                    Console.WriteLine("Worker test passed: active parent preserved");
                }
                if (!helper.WaitForExit(12000)) throw new Exception("fixture timeout");
                if (kind == "orphan")
                {
                    if (child.HasExited) throw new Exception("orphan fixture exited early");
                    Console.WriteLine(BenchmarkWorkers.Scan(Path.GetTempPath(), default, child.Id));
                }
                if (!child.WaitForExit(2000)) throw new Exception("worker cleanup failed: " + kind);
                Console.WriteLine("Worker test passed: " + kind);
            }
            finally { if (!child.HasExited) child.Kill(); }
        }
        finally { File.Delete(record); }
    }
    return 0;
}

if (args.Contains("--basic-smoke"))
{
    var loc = new FfmpegLocator();
    var sm = new SourceMediaManager(loc, Path.Combine(Path.GetTempPath(), "basic-validation-" + Guid.NewGuid().ToString("N")));
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
    try
    {
        var engine = new FfmpegCodecEngine(loc, sm);
        var target = new GpuTargetInfo { Key = "cpu", Vendor = GpuVendor.Software, FullName = "CPU", ShortName = "CPU" };
        var opts = new BenchOptions { EngineMode = BenchEngineMode.Ffmpeg, EnablePowerSampling = true };
        var sample = await sm.EnsureSourceAsync("h264", 320, 180, 30, "420-8", 60, null, timeout.Token);
        bool bounded = args.Contains("--bounded-reference");
        foreach (var dir in new[] {CodecDirection.Decode, CodecDirection.Encode})
        foreach (bool fast in new[] {false, true})
        {
            var row = new BenchCellResult { Target = target, Direction = dir, CodecKey = "h264", ComboKey = "420-8",
                Width = 320, Height = 180, ConcurrentStreams = 1, Measurement = new(false, false)
                { AdaptiveBasic = fast || bounded, MinimumSeconds = !fast && bounded ? 5 : 0 } };
            bool reused = false;
            await engine.RunCellAsync(row, opts, dir == CodecDirection.Decode ? sample : null,
                msg => { if (msg.Contains("复用本轮")) reused = true; }, timeout.Token);
            Console.WriteLine($"{dir} adaptive={fast || bounded} minimum={row.Measurement.MinimumSeconds} elapsed={row.ElapsedSeconds}s fps={row.Fps} early={row.Measurement.FinishedEarly} batches={row.Measurement.BatchCount} reused={reused} {row.Note}");
            if (!row.Supported || !row.Measurement.Complete || row.Fps is not > 0 || row.ConcurrentStreams != 1 ||
                row.ElapsedSeconds < (fast ? 1.6 : 5) || (dir == CodecDirection.Encode && fast && row.PsnrDb >= 25 && !reused))
                throw new Exception("Basic smoke failed");
        }
        using var meter = new PowerTelemetryService();
        var bench = new BenchmarkRunner(loc, sm, meter);
        opts.Codecs = ["h264"]; opts.Resolutions = ["720p"]; opts.Combos = ["420-8"];
        opts.IncludeEncode = false;
        opts.IncludeDecode = true;
        var rows = bench.BuildMatrixPlan(target, opts);
        var result = await bench.RunSuiteAsync(target, opts, rows, null, null, Console.WriteLine, timeout.Token);
        var measured = result.Rows.Single();
        if (result.IdleWatts != null || measured.PowerSamples.Count != 0 || measured.PowerAvgW != null ||
            measured.PackagePowerSamples.Count != 0 || measured.PowerIssue.Length != 0 || measured.Fps is not > 0)
            throw new Exception("Unexpected benchmark telemetry or missing FPS");
        Console.WriteLine("Basic suite produced FPS with no telemetry");
    }
    finally { Directory.Delete(sm.WorkDir, true); }
    return 0;
}

if (args.Contains("--dependency-preflight"))
{
    var preflightLocator = new FfmpegLocator();
    var sources = new SourceMediaManager(preflightLocator);
    using var power = new PowerTelemetryService();
    var runner = new BenchmarkRunner(preflightLocator, sources, power);
    var target = GpuDiscoveryService.DiscoverTargets(includeSoftwareFallback: false).First();
    preflightLocator.LocateForTarget(target);
    var opts = new BenchOptions { Resolutions = ["720p"], EngineMode = BenchEngineMode.Ffmpeg };
    var plan = runner.BuildMatrixPlan(target, opts);
    var issues = await runner.CheckDependenciesAsync(opts, plan, default, Console.WriteLine);
    bool expectMissingJm = args.Contains("--expect-missing-jm");
    if (expectMissingJm)
    {
        if (!issues.Any(issue => issue.Kind == BenchmarkDependencyKind.Jm))
            throw new Exception("Missing JM was not detected.");
        var row = plan.First(cell => cell.Direction == CodecDirection.Decode && cell.CodecKey == "h264" && cell.ComboKey == "420-12");
        row.State = CellRunState.Supported;
        row.Fps = 123;
        try
        {
            await runner.RunSingleCellAsync(target, opts, row, _ => throw new Exception("Unexpected measurement callback"), null, default);
            throw new Exception("Single-cell benchmark started without JM.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("JM"))
        {
            if (row.State != CellRunState.Supported || row.Fps != 123)
                throw new Exception("Existing measurement changed during dependency failure.");
        }
        try
        {
            await runner.RunSuiteAsync(target, opts, [row], _ => throw new Exception("Unexpected measurement callback"), null, null, default);
            throw new Exception("Suite started without JM.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("JM"))
        {
            if (row.State != CellRunState.Supported || row.Fps != 123)
                throw new Exception("Existing result changed during dependency failure.");
        }
        opts.IncludeDecode = false;
        var encodePlan = runner.BuildMatrixPlan(target, opts);
        if ((await runner.CheckDependenciesAsync(opts, encodePlan, default)).Any(issue => issue.Kind == BenchmarkDependencyKind.Jm))
            throw new Exception("JM must not be required for encode-only benchmarks.");
    }
    else if (issues.Count != 0) throw new Exception("Full selection preflight did not pass.");

    opts.EngineMode = BenchEngineMode.NativeD3d11Mf;
    opts.IncludeDecode = false;
    opts.IncludeEncode = true;
    var nativeEncode = runner.BuildMatrixPlan(target, opts);
    if (BenchmarkRunner.RequiresFfmpeg(opts, nativeEncode))
        throw new Exception("Native encode-only should not require FFmpeg.");
    opts.IncludeDecode = true;
    if (!BenchmarkRunner.RequiresFfmpeg(opts, runner.BuildMatrixPlan(target, opts)))
        throw new Exception("Native decode should require FFmpeg.");
    Console.WriteLine("Dependency preflight passed.");
    return 0;
}

if (args.Contains("--jm"))
{
    var jmLocator = new FfmpegLocator();
    async Task<string[]> PacketHashes(string path)
    {
        var (code, output, err) = await SourceMediaManager.RunProcessAsync(jmLocator.FfprobePath!,
            ["-v", "error", "-select_streams", "v:0", "-show_packets", "-show_data_hash", "sha256",
             "-show_entries", "packet=data_hash", "-of", "default=nw=1:nk=1", path], 90_000, default);
        if (code != 0) throw new Exception(err);
        return output.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries).Where(s => s.StartsWith("SHA256:")).ToArray();
    }
    var jm = new SourceMediaManager(jmLocator, Path.Combine(Path.GetTempPath(), "jm-validation-" + Guid.NewGuid().ToString("N")));
    try
    {
        foreach (string key in new[] { "420-12", "422-12", "444-12", "420-8", "420-10" })
        {
            var path = await jm.EnsureSourceAsync("h264", 640, 360, 30, key, 12, Console.WriteLine);
            var video = await jm.ProbeVideoInfoAsync(path, default, true);
            Console.WriteLine($"{key} {video} {new FileInfo(path).Length} bytes");
            if (video.Packets != 12 || !CodecCatalog.Combos[key].MatchesProbeFormat(video.PixFmt)) throw new Exception("Invalid seed");
        }
        var jmHighRate = await jm.EnsureEphemeralProbeClipAsync("h264", 640, 360, 120, "420-12");
        if (jmHighRate == null || (await jm.ProbeVideoInfoAsync(jmHighRate, default, true)).Packets != 2)
            throw new Exception("120 fps probe failed");
        foreach (var (format, key) in new[] { ("h264","420-8"), ("hevc","420-8"), ("vp9","420-8"), ("av1","420-8"), ("h264","420-12") })
        {
            var path = await jm.EnsureSourceAsync(format, 1280, 720, 30, key, 0, Console.WriteLine);
            var video = await jm.ProbeVideoInfoAsync(path, default, true);
            var seed = jm.TryGetExistingSource(format, 1280, 720, 30, key, 60)!;
            Console.WriteLine($"{format} {key} {video} {new FileInfo(seed).Length} -> {new FileInfo(path).Length} bytes");
            if (video.Packets != 2400 || !CodecCatalog.Combos[key].MatchesProbeFormat(video.PixFmt)) throw new Exception("Invalid expansion");
            var original = await PacketHashes(seed);
            var expanded = await PacketHashes(path);
            if (original.Length != 60 || expanded.Length != 2400 || expanded.Where((hash, i) => hash != original[i % 60]).Any())
                throw new Exception("Repeated compressed video packets changed");
            Console.WriteLine($"{format} {key} verified identical packet data over 40 repeats");
            var before = File.GetLastWriteTimeUtc(seed);
            jm.ReleaseExpanded(path);
            if (File.Exists(path)) throw new Exception("Temporary file not released");
            var again = await jm.EnsureSourceAsync(format, 1280, 720, 30, key);
            if (before != File.GetLastWriteTimeUtc(seed)) throw new Exception("Seed not reused");
            jm.ReleaseExpanded(again);
        }
    }
    finally { Directory.Delete(jm.WorkDir, true); }
    Console.WriteLine("JM smoke passed");
    return 0;
}

if (args.Contains("--startup-scan"))
{
    var startupLocator = new FfmpegLocator();
    var source = new SourceMediaManager(startupLocator);
    var timer = System.Diagnostics.Stopwatch.StartNew();
    var progress = new Progress<string>(Console.WriteLine);
    var targets = await StartupHardwareScanner.ScanAsync(startupLocator, source, progress, CancellationToken.None);
    foreach (var target in targets.Where(t => !t.IsSoftware))
    {
        Console.WriteLine($"{target.FullName} {target.EngineCountLabel} [{target.EngineCountSource}]");
        foreach (var cap in target.StartupCapabilities)
            Console.WriteLine($"{cap.CodecKey} {cap.ComboKey}: FFmpeg D={cap.FfmpegDecodeSupported} E={cap.FfmpegEncodeSupported}; Native D={cap.NativeDecodeSupported} E={cap.NativeEncodeSupported} | {cap.DecodeDetail} | {cap.EncodeDetail}");
        if (target.StartupCapabilities.Count != CodecCatalog.DefaultSoloCodecs.Count) return 1;
    }
    Console.WriteLine($"Startup scan completed in {timer.Elapsed.TotalSeconds:F1}s");
    return 0;
}

if (args.Length >= 2 && (args[0].Equals("--run", StringComparison.OrdinalIgnoreCase) || args[0] == "--sweep"))
{
    bool isNative = args[1].Equals("native", StringComparison.OrdinalIgnoreCase);
    string outDir = args.Length >= 3 ? args[2] : Path.Combine(AppContext.BaseDirectory, "results");
    var gpu = args[1].Equals("cpu", StringComparison.OrdinalIgnoreCase)
        ? new GpuTargetInfo { Key = "cpu", Vendor = GpuVendor.Software, FullName = "CPU", ShortName = "CPU" }
        : GpuDiscoveryService.DiscoverTargets(includeSoftwareFallback: false).FirstOrDefault()
            ?? throw new InvalidOperationException("未检测到物理 GPU");
    var loc = new FfmpegLocator();
    var sm = new SourceMediaManager(loc);
    using var pwr = new PowerTelemetryService();
    var br = new BenchmarkRunner(loc, sm, pwr);
    var opts = new BenchOptions
    {
        EngineMode = isNative ? BenchEngineMode.NativeD3d11Mf : BenchEngineMode.Ffmpeg,
        PipelineMode = BenchPipelineMode.GpuOnly,
        SpeedTier = BenchSpeedTier.Standard,
        EnablePowerSampling = true,
        UniformBitrate = true
    };
    if (args[0] == "--sweep")
    {
        opts.CodecScope = args.Contains("--codec");
        if (args.Contains("--precise")) opts.SpeedTier = BenchSpeedTier.Precision;
        opts.PipelineMode = args.Contains("--stress") ? BenchPipelineMode.RealPlayback :
            args.Contains("--realtime") ? BenchPipelineMode.RealtimeCapacity : BenchPipelineMode.Basic;
        opts.StressTest = args.Contains("--stress");
        if (args.Contains("--realtime") && args.Contains("--120fps")) opts.TargetStreamFps = 120;
        else if (args.Contains("--60fps")) opts.TargetStreamFps = 60;
        opts.Codecs = args.Contains("--new-codecs") ? ["vvc", "vp8", "mpeg2video"] : args.Contains("--mjpeg") ? ["mjpeg"] : ["h264"];
        opts.Resolutions = [args.Length > 3 ? args[3] : "1080p"];
        opts.Combos = args.Contains("--new-codecs") ? ["420-8", "422-8", "420-10", "420-12"] : args.Contains("--mjpeg") ? ["420-8", "422-8", "444-8", "420-10", "420-12"] : ["420-8"];
        opts.IncludeDecode = !args.Contains("--encode-only");
        opts.IncludeEncode = !args.Contains("--decode-only");
    }
    bool capacityAudit = args[0] == "--sweep" && args.Contains("--capacity-audit");
    if (capacityAudit)
    {
        opts.Codecs = ["vp9", "h264"];
        opts.Combos = ["420-8", "422-8"];
        opts.Resolutions = [args.Length > 3 ? args[3] : "720p"];
        opts.PipelineMode = BenchPipelineMode.RealtimeCapacity;
        opts.CodecScope = true;
        opts.IncludeDecode = opts.IncludeEncode = true;
    }
    bool audit = args[0] == "--sweep" && args.Contains("--timing-audit");
    if (audit)
    {
        opts.Codecs = ["h264", "hevc", "vp9"];
        opts.Resolutions = ["1080p", "8K"];
        opts.Combos = ["420-8", "420-10", "444-8", "444-10"];
    }
    bool verdictAudit = args[0] == "--sweep" && args.Contains("--verdict-audit");
    if (verdictAudit)
    {
        opts.Codecs = ["av1", "hevc", "h264", "vp9"];
        opts.Combos = ["420-10", "420-12", "422-8"];
        opts.CodecScope = true;
        opts.PipelineMode = BenchPipelineMode.Basic;
    }
    bool crossAudit = args[0] == "--sweep" && args.Contains("--crosscheck-audit");
    if (crossAudit)
    {
        opts.Codecs = ["h264", "av1", "vp9", "hevc"];
        opts.Combos = ["420-10", "420-12", "422-8", "422-10", "444-10", "444-8"];
        opts.Resolutions = [args.Length > 3 ? args[3] : "720p"];
        opts.IncludeEncode = opts.IncludeDecode = true;
    }
    var plan = br.BuildMatrixPlan(gpu, opts);
    if (crossAudit)
        plan = plan.Where(c =>
            c.CodecKey == "h264" && (c.ComboKey is "420-10" or "444-10" || c.Direction == CodecDirection.Decode && c.ComboKey == "420-12") ||
            c.CodecKey == "vp9" && (c.ComboKey == "422-8" || c.Direction == CodecDirection.Encode && c.ComboKey == "444-10") ||
            c.CodecKey == "av1" && c.Direction == CodecDirection.Encode && c.ComboKey is "444-8" or "420-12" ||
            c.CodecKey == "hevc" && (c.Direction == CodecDirection.Decode && c.ComboKey == "420-10" || c.Direction == CodecDirection.Encode && c.ComboKey == "422-10")).ToList();
    if (crossAudit && isNative)
        plan = br.BuildMatrixPlan(gpu, opts).Where(c => c.Direction == CodecDirection.Decode &&
            (c.CodecKey == "vp9" && c.ComboKey == "444-10" ||
             c.CodecKey == "h264" && c.ComboKey == "420-10")).ToList();
    if (verdictAudit)
        plan = plan.Where(c => c.Direction == CodecDirection.Decode &&
                (c.CodecKey == "av1" && c.ComboKey is "420-10" or "420-12" ||
                 c.CodecKey == "h264" && c.ComboKey == "420-12" ||
                 c.CodecKey == "vp9" && c.ComboKey == "422-8") ||
            c.CodecKey == "hevc" && c.Direction == CodecDirection.Encode && c.ComboKey == "420-12").ToList();
    if (capacityAudit) plan = plan.Where(c => c.Direction == CodecDirection.Decode ? c.CodecKey == "vp9" && c.ComboKey == "420-8" : c.CodecKey == "h264" || c.ComboKey == "422-8").ToList();
    if (audit)
        plan = plan.Where(c => c.ResolutionName == "1080p"
            ? c.Direction == CodecDirection.Encode && c.CodecKey is "h264" or "hevc" && c.ComboKey == "420-8" ||
              c.Direction == CodecDirection.Decode && c.CodecKey == "hevc" && c.ComboKey == "444-8"
            : c.CodecKey == "vp9" && (c.Direction == CodecDirection.Decode || c.ComboKey == "420-8")).ToList();
    Console.WriteLine($"=== {plan.Count}-CELL BENCHMARK: {gpu.FullName} | Engine={opts.EngineMode} ===");
    if (crossAudit && args.Contains("--single"))
    {
        foreach (var cell in plan)
        {
            await br.RunSingleCellAsync(gpu, opts, cell, null, Console.WriteLine, CancellationToken.None);
            Console.WriteLine($"SINGLE CROSS CHECK: {cell.CodecTitle} {cell.ComboKey} {cell.CapabilityLabel} / {cell.TestResultLabel} / {cell.CrossCheckDetail}");
        }
        return 0;
    }
    var rep = await br.RunSuiteAsync(gpu, opts, plan, null, null, msg => Console.WriteLine(msg), CancellationToken.None);
    var exp = ReportExportService.ExportAll(outDir, rep);
    Console.WriteLine($"EXPORTED_CSV={exp.CsvPath}");
    Console.WriteLine($"EXPORTED_HTML={exp.HtmlPath}");
    return 0;
}

int passed = 0;
int failed = 0;

void Assert(bool cond, string name)
{
    if (cond)
    {
        Console.WriteLine($"  [PASS] {name}");
        passed++;
    }
    else
    {
        Console.Error.WriteLine($"  [FAIL] {name}");
        failed++;
    }
}

Console.WriteLine("=== GpuCodecCompare .NET 10 Automated Verification Suite ===");
var crossFailure = new BenchCellResult
{
    Target = new GpuTargetInfo { Vendor = GpuVendor.Intel }, State = CellRunState.Unsupported,
    CodecKey = "h264", ComboKey = "420-10", FormatMismatch = true, OutputPixelFormat = "yuv420p"
};
Assert(BenchmarkRunner.NeedsCrossCheck(crossFailure) && !crossFailure.HasVerdict,
    "Mismatched output requires an independent capability check");
BenchmarkRunner.ApplyCrossCheck(crossFailure, CapabilityCrossCheck.HardwareRejected, "Driver profile absent and real route rejected");
Assert(crossFailure.HardwareUnsupported && !crossFailure.FormatDowngraded && crossFailure.FormatMismatch &&
    crossFailure.MatrixStatusLabel == "不支持" && !crossFailure.Supported && crossFailure.Fps == null,
    "Confirmed hardware rejection is red while preserving originally mismatched output");
var crossSupported = new BenchCellResult { State = CellRunState.Error, CodecKey = "vp9", FormatMismatch = true };
BenchmarkRunner.ApplyCrossCheck(crossSupported, CapabilityCrossCheck.AlternateVerified, "Independent hardware output verified");
Assert(crossSupported.HardwareSupported && !crossSupported.HardwareUnsupported && !crossSupported.Supported &&
    crossSupported.Fps == null && crossSupported.MatrixStatusLabel.Contains("测试通路失败"),
    "Alternative hardware verification confirms support without inventing benchmark performance");
var crossSoftware = new BenchCellResult { State = CellRunState.Error, CodecKey = "av1" };
BenchmarkRunner.ApplyCrossCheck(crossSoftware, CapabilityCrossCheck.SoftwarePathIssue, "Software input format absent");
Assert(!crossSoftware.HasVerdict && crossSoftware.SupportLabel == "软件通路受限",
    "Software path limitation keeps hardware capability indeterminate");
var crossCpu = new BenchCellResult { Target = new GpuTargetInfo { Vendor = GpuVendor.Software }, State = CellRunState.Error };
Assert(!BenchmarkRunner.NeedsCrossCheck(crossCpu), "CPU failures do not become GPU capability verdicts");
Assert(!BenchmarkRunner.CanConfirmHardwareRejection(false, true, 2, false, false, BenchEngineMode.Ffmpeg) &&
    !BenchmarkRunner.CanConfirmHardwareRejection(true, false, 2, false, false, BenchEngineMode.Ffmpeg) &&
    !BenchmarkRunner.CanConfirmHardwareRejection(true, true, 0, false, false, BenchEngineMode.Ffmpeg) &&
    !BenchmarkRunner.CanConfirmHardwareRejection(true, true, 2, true, false, BenchEngineMode.Ffmpeg) &&
    BenchmarkRunner.CanConfirmHardwareRejection(true, true, 2, false, false, BenchEngineMode.Ffmpeg),
    "Driver rejection requires validated reference, actual rejection and independent capability agreement");
Assert(BenchmarkRunner.CanConfirmHardwareRejection(true, true, 0, false, true, BenchEngineMode.Ffmpeg) &&
    !BenchmarkRunner.CanConfirmHardwareRejection(true, true, 1, false, true, BenchEngineMode.Ffmpeg) &&
    !BenchmarkRunner.CanConfirmHardwareRejection(true, true, 0, false, true, BenchEngineMode.NativeD3d11Mf),
    "Cross-vendor D3D11 explicit rejection requires independent primary route and no conflicting vendor record");
Assert(new BenchOptions().Codecs.SequenceEqual(CodecCatalog.DefaultSoloCodecs) && CodecCatalog.DefaultSoloCodecs.Contains("mjpeg"),
    "MJPEG is enabled in the default test matrix");
Assert(CodecCatalog.DefaultSoloCodecs.Count == 8 && new[] { "vvc", "vp8", "mpeg2video" }.All(CodecCatalog.DefaultSoloCodecs.Contains),
    "H.266, VP8 and MPEG-2 are enabled in the default matrix");
Assert(CodecCatalog.GetUnavailableTestReason("vp8", "420-8", 1280, 720) == null &&
    CodecCatalog.GetUnavailableTestReason("vp8", "420-10", 1280, 720) != null &&
    CodecCatalog.GetUnavailableTestReason("mpeg2video", "422-8", 1920, 1080) == null &&
    CodecCatalog.GetUnavailableTestReason("mpeg2video", "420-8", 3840, 2160) != null &&
    CodecCatalog.GetUnavailableTestReason("vvc", "420-10", 3840, 2160) == null,
    "Test format constraints preserve genuine VP8, MPEG-2 and VVC samples");
Assert(new GpuTargetInfo { Vendor = GpuVendor.Intel }.EngineCountLabel.Contains("?") &&
    new GpuTargetInfo { Vendor = GpuVendor.Intel }.GetEngineCount(CodecDirection.Decode) == 1,
    "Unknown hardware node count is displayed separately from scheduling fallback");
Assert(NativeInterop.ToNativeCodecId("mjpeg") == NativeInterop.CodecMjpeg,
    "MJPEG has its own native codec ID");
var mjpegHighDepth = new BenchCellResult { CodecKey = "mjpeg", ComboKey = "420-12" };
Assert(mjpegHighDepth.RejectUnavailableTestFormat() && mjpegHighDepth.State == CellRunState.Skipped && !mjpegHighDepth.Supported,
    "MJPEG 12-bit is not measured using an 8-bit sample");

// 1. GPU Short Name preservation for generic iGPUs
Assert(CodecCatalog.GetGpuShortName("Intel(R) Graphics") == "Intel Graphics", "GetGpuShortName preserves Intel Graphics");
Assert(CodecCatalog.GetGpuShortName("Intel(R) Arc(TM) Graphics") == "Intel Arc Graphics", "GetGpuShortName preserves Intel Arc Graphics");
Assert(CodecCatalog.GetGpuShortName("AMD Radeon(TM) Graphics") == "AMD Radeon Graphics", "GetGpuShortName preserves AMD Radeon Graphics");
Assert(CodecCatalog.GetGpuShortName("AMD Radeon(TM) 780M Graphics") == "Radeon 780M Graphics", "GetGpuShortName trims AMD Radeon 780M");
Assert(CodecCatalog.GetGpuShortName("NVIDIA GeForce RTX 5090") == "RTX 5090", "GetGpuShortName trims RTX 5090");

// 2. Official NVIDIA Matrix checks
var rtx5090 = new GpuTargetInfo { Key = "nv", FullName = "NVIDIA GeForce RTX 5090", ShortName = "RTX 5090", Vendor = GpuVendor.Nvidia, OfficialArch = "Blackwell" };
Assert(OfficialNvidiaMatrix.Lookup(rtx5090, CodecDirection.Decode, "h264", "422-10", 3840, 2160) == "支持", "Blackwell H.264 4:2:2 10-bit decode official=支持");
Assert(OfficialNvidiaMatrix.Lookup(rtx5090, CodecDirection.Decode, "h264", "420-8", 7680, 4320) == "不支持", "Blackwell H.264 8K decode official=不支持");
Assert(OfficialNvidiaMatrix.Lookup(rtx5090, CodecDirection.Encode, "av1", "420-10", 3840, 2160) == "支持", "Blackwell AV1 10-bit encode official=支持");

// 3. FFmpeg Args checks (Intel QSV binding, AMD D3D11VA decode, AMD av1_amf CQP + 10-bit fix, non-zero-copy nv12/p010le)
var intelGpu = new GpuTargetInfo { Key = "intel", FullName = "Intel(R) Graphics", ShortName = "Intel Graphics", Vendor = GpuVendor.Intel, DxgiIndex = 1 };
var intelDecNonZc = FfmpegCodecEngine.BuildDecodeArgs(intelGpu, "hevc", "in.mkv", zeroCopy: false);
Assert(string.Join(" ", intelDecNonZc).Contains("-init_hw_device d3d11va=d3d:1 -init_hw_device qsv=hw@d3d -hwaccel qsv -hwaccel_device hw"), "Intel non-ZeroCopy decode explicitly binds QSV to DXGI adapter");

var amdGpu = new GpuTargetInfo { Key = "amd", FullName = "AMD Radeon 780M", ShortName = "Radeon 780M", Vendor = GpuVendor.Amd, DxgiIndex = 0 };
Assert(FfmpegCodecEngine.GetDecoderDisplayName(amdGpu, "hevc") == "hevc (d3d11va)", "AMD decode uses d3d11va instead of hevc_amf");
var amdAv1_10 = FfmpegCodecEngine.BuildEncoderCodecArgs(amdGpu, "av1", "420-10", 3840, 2160, new BenchOptions { UniformBitrate = false, Quality = 23, Preset = "p4" });
string amdAv1Str = string.Join(" ", amdAv1_10);
Assert(amdAv1Str.Contains("-rc cqp") && amdAv1Str.Contains("-preanalysis false") && amdAv1Str.Contains("-bitdepth 10") && !amdAv1Str.Contains("qvbr"),
    "AMD av1_amf 10-bit uses CQP + preanalysis=false + bitdepth=10 (fixes VCN 4.0 10-bit bug)");
Assert(FfmpegCodecEngine.GetNonZeroCopyInputPixFmt(GpuVendor.Amd, CodecCatalog.Combos["420-8"]) == "nv12", "AMD non-ZeroCopy 4:2:0 8-bit uses nv12");
Assert(FfmpegCodecEngine.GetNonZeroCopyInputPixFmt(GpuVendor.Amd, CodecCatalog.Combos["420-10"]) == "p010le", "AMD non-ZeroCopy 4:2:0 10-bit uses p010le");
Assert(string.Join(" ", FfmpegCodecEngine.BuildHwDecodeRamArgs(amdGpu, "h264")).Contains("-hwaccel_output_format d3d11"), "AMD D3D11VA PSNR verification enforces hardware d3d11 surface output");
var nvGpu = new GpuTargetInfo { Key = "nv0", FullName = "NVIDIA GeForce RTX 4070 SUPER", ShortName = "RTX 4070 SUPER", Vendor = GpuVendor.Nvidia, NvIndex = 0, DxgiIndex = 0 };
Assert(string.Join(" ", FfmpegCodecEngine.BuildHwDecodeRamArgs(nvGpu, "h264")).Contains("-hwaccel_output_format cuda"), "NVIDIA CUDA PSNR verification enforces hardware cuda surface output");
Assert(string.Join(" ", FfmpegCodecEngine.BuildEncodeHwDeviceArgs(nvGpu)).Contains("-filter_hw_device cu"), "NVIDIA encode device args bind -filter_hw_device cu");
Assert(string.Join(" ", FfmpegCodecEngine.BuildEncodeHwDeviceArgs(amdGpu)).Contains("-filter_hw_device d3d"), "AMD encode device args bind -filter_hw_device d3d");
Assert(string.Join(" ", FfmpegCodecEngine.BuildEncodeHwDeviceArgs(intelGpu)).Contains("-filter_hw_device d3d"), "Intel encode device args bind -filter_hw_device d3d");
Assert(FfmpegCodecEngine.BuildVramUploadFilter(GpuVendor.Nvidia, "nv12") == "format=nv12,hwupload_cuda", "NVIDIA VRAM upload filter uses valid hwupload_cuda syntax");
Assert(FfmpegCodecEngine.BuildVramUploadFilter(GpuVendor.Amd, "nv12") == "format=nv12,hwupload", "AMD VRAM upload filter uses valid hwupload syntax");
Assert(FfmpegCodecEngine.BuildVramUploadFilter(GpuVendor.Intel, "nv12") == "format=nv12,hwupload,hwmap=derive_device=qsv:extra_hw_frames=16,format=qsv", "Intel VRAM upload filter uses valid hwupload + hwmap syntax");
string d3d11SilentSwFallbackStderr =
    "[D3D11VA @ 000001] Using device 1002:15bf (AMD Radeon 780M Graphics).\n" +
    "Stream mapping:\n  Stream #0:0 -> #0:0 (h264 (native) -> wrapped_avframe (native))\n" +
    "Output #0, null, to 'pipe:':\n  Stream #0:0(und): Video: wrapped_avframe, yuv420p10le(progressive), 640x360";
Assert(FfmpegCodecEngine.TestDecodeSwFallback(d3d11SilentSwFallbackStderr, expectHwSurface: true), "TestDecodeSwFallback catches silent D3D11VA CPU fallback despite D3D11VA device header");
Assert(FfmpegCodecEngine.TestDecodeSwFallback("[h264 @ 0x1] Video width 7680 not within range from 48 to 4096", expectHwSurface: false), "TestDecodeSwFallback catches NVDEC not within range");
Assert(FfmpegCodecEngine.TestDecodeSwFallback("[d3d11va @ 0x1] No valid decoder configuration available", expectHwSurface: false), "TestDecodeSwFallback catches D3D11VA No valid decoder configuration");
string d3d11GenuineHwStderr =
    "[D3D11VA @ 000001] Using device 1002:15bf (AMD Radeon 780M Graphics).\n" +
    "Stream mapping:\n  Stream #0:0 -> #0:0 (h264 (native) -> wrapped_avframe (native))\n" +
    "Output #0, null, to 'pipe:':\n  Stream #0:0(und): Video: wrapped_avframe, d3d11(progressive), 640x360";
Assert(!FfmpegCodecEngine.TestDecodeSwFallback(d3d11GenuineHwStderr, expectHwSurface: true), "TestDecodeSwFallback accepts genuine D3D11VA d3d11 hardware surface output");

// 4. Source Bitrate Spec lengths (2400 / 1800 / 960 / 360) & Resolution×Chroma×BitDepth formula (incl. 720p & 12-bit) & RealPlayback multi-stream model
Assert(new BenchOptions().UniformBitrate, "BenchOptions.UniformBitrate defaults to true");
Assert(new BenchOptions().PipelineMode == BenchPipelineMode.Basic && new BenchOptions().TargetStreamFps == 30,
    "BenchOptions defaults to the single-stream benchmark with a separate 30 FPS capacity target");
Assert(BenchCellResult.ComputeSmoothStreamCount(40.2, 30) == 1 &&
       BenchCellResult.ComputeSmoothStreamCount(98.4, 30) == 3 &&
       BenchCellResult.ComputeSmoothStreamCount(98.4, 60) == 1 &&
       BenchCellResult.ComputeSmoothStreamCount(25.0, 30) == 0,
    "ComputeSmoothStreamCount maps 6W (~40 FPS -> 1路@30) vs 30W (~98 FPS -> 3路@30 / 1路@60) accurately");
var arc140vSim = new GpuTargetInfo
{
    Key = "intel", FullName = "Intel(R) Arc(TM) 140V GPU", ShortName = "Arc 140V GPU",
    Vendor = GpuVendor.Intel, PnpDeviceId = @"PCI\VEN_8086&DEV_64A0",
    PciBus = 0, PciSlot = 2, PciFunction = 0, DecodeEngineCount = 2, EncodeEngineCount = 2
};
string oldRoot = Path.Combine(Path.GetTempPath(), "gpu-codec-compare");
string oldCmd = $"ffmpeg.exe -stats_period 0.05 -progress pipe:1 -nostdin -benchmark -stream_loop -1 -f concat -safe 0 -i \"{Path.Combine(oldRoot, "run", "concat_A779D10C4256_80.txt")}\" -an -f null -";
Assert(BenchmarkWorkers.Matches(oldCmd, oldRoot) && !BenchmarkWorkers.Matches(oldCmd, Path.GetTempPath())
    && !BenchmarkWorkers.Matches(oldCmd.Replace("-f null -", "movie.mp4"), oldRoot)
    && !BenchmarkWorkers.Matches("ffmpeg.exe -i video.mp4 -f null -", oldRoot), "Worker signature ignores unrelated FFmpeg processes");
var samplingOptions = new BenchOptions { EnablePowerSampling = true };
Assert(!samplingOptions.EnablePowerSampling, "Basic cannot enable sampling even with the shared toggle on");
samplingOptions.PipelineMode = BenchPipelineMode.RealtimeCapacity;
Assert(samplingOptions.EnablePowerSampling, "Changing modes preserves the requested power setting");
foreach (bool fine in new[] { false, true })
{
    double minimum = fine ? 3.0 : 1.6;
    int fallback = fine ? 7 : 5;
    foreach (int rate in new[] { 8, 10, 15, 24, 30, 60, 100, 200, 500, 1000, 2000 })
    {
        var check = new SteadyMeasurement(fine, false) { AdaptiveBasic = true };
        var reference = new SteadyMeasurement(fine, false);
        double elapsed = 0, baseline = 0;
        long frames = 0;
        for (int i = 1; i <= rate * 10; i++)
        {
            double now = i / (double)rate;
            if (!check.Complete && check.Observe(now, i)) { elapsed = now; frames = i; }
            if (reference.Observe(now, i)) { baseline = now; break; }
        }
        int minimumFrames = fine ? 90 : 48;
        bool canFinishEarly = minimumFrames < rate * baseline;
        bool timingOk = canFinishEarly
            ? check.FinishedEarly && elapsed >= minimum && elapsed < baseline &&
                check.BatchCount >= (fine ? 15 : 8) && check.BatchFrames >= 6 && frames >= minimumFrames
            : !check.FinishedEarly && elapsed == baseline;
        Assert(timingOk && Math.Abs(frames / elapsed - rate) < 0.0001,
            $"Dynamic FPS {rate} precise={fine} {frames} frames / {elapsed:F3}s vs {baseline:F2}s");
    }
    foreach (var scenario in new[] { "stable", "native", "slow", "burst", "sparse", "restart" })
    {
        var check = new SteadyMeasurement(fine, false) { AdaptiveBasic = true };
        if (scenario == "restart") check.Restart();
        double seconds = 0;
        for (int i = 1; i <= 40; i++)
        {
            if (scenario == "native" && i < 4 || scenario == "sparse" && i % 4 != 0) continue;
            long frames = scenario switch { "slow" => i * 5, "burst" => i * 50 + i % 2 * 18, _ => i * 50 };
            if (check.Observe(i / 4.0, frames)) { seconds = i / 4.0; break; }
        }
        // At 20 FPS each batch requires two reports. The full 7s check wins before 15 batches.
        bool eligible = scenario is "stable" or "native" || scenario == "slow" && !fine;
        Assert((eligible ? seconds >= minimum && seconds < fallback : seconds == fallback) && check.FinishedEarly == eligible,
            $"Basic timing {scenario} precise={fine}: {seconds}s");
    }
}

var underSampled = new SteadyMeasurement(false, false) { AdaptiveBasic = true };
for (int i = 1; i <= 25; i++) underSampled.Observe(i * 0.2, i);
Assert(underSampled.Complete && !underSampled.FinishedEarly, "Very low frame counts use the full timing window");
var noFastPower = new SteadyMeasurement(false, true) { AdaptiveBasic = true };
for (int i = 1; i <= 16; i++)
{
    noFastPower.RecordPower(20);
    noFastPower.Observe(i * 0.25, i * 150);
}
Assert(!noFastPower.Complete && noFastPower.BatchCount == 0, "Power measurements never take the fast path");

// Replays use cumulative output counters at uneven FFmpeg report boundaries.
var jitter = new SteadyMeasurement(false, false) { AdaptiveBasic = true };
double jitterFps = 0;
foreach (var (ms, frames) in new[] { (164,51), (381,116), (598,180), (822,241), (1054,308),
    (1226,356), (1392,404), (1573,456), (1732,504), (1899,552), (2081,605), (2257,658) })
{
    if (!jitter.Observe(ms / 1000.0, frames)) continue;
    jitterFps = frames * 1000.0 / ms;
    break;
}
Assert(jitter.FinishedEarly && Math.Abs(jitterFps / (1517 / 5.156059) - 1) < 0.02,
    "Uneven progress with one noisy batch agrees with the full CPU encode trace within 2%");

foreach (bool precise in new[] { false, true })
foreach (int initial in new[] { 20, 80 })
{
    var shifted = new SteadyMeasurement(precise, false) { AdaptiveBasic = true };
    for (int i = 1; i <= 10 && !shifted.RestartRequested; i++)
        shifted.Observe(i * 0.2, Math.Min(i, 3) * initial + Math.Max(i - 3, 0) * 40);
    Assert(shifted.RestartRequested && shifted.DiscardedSeconds > 0 && !shifted.Complete,
        $"Sustained change from {initial * 5} to 200 FPS resets the clock once, precise={precise}");
    shifted.Restart();
    double sampled = 0;
    for (int i = 1; i <= 25; i++)
        if (shifted.Observe(i * 0.2, i * 40)) { sampled = i * 0.2; break; }
    Assert(shifted.FinishedEarly && shifted.Restarts == 1 && sampled >= (precise ? 2.4 : 1.6) && sampled < 5,
        $"Recheck a new plateau before accepting it, precise={precise}");
}
var boost = new SteadyMeasurement(false, false) { AdaptiveBasic = true };
for (int i = 1; i <= 6; i++) boost.Observe(i * 0.2, Math.Min(i, 3) * 20 + Math.Max(i - 3, 0) * 40);
if (boost.RestartRequested) boost.Restart();
for (int i = 1; i <= 15; i++) boost.Observe(i * 0.2, Math.Min(i, 6) * 40 + Math.Max(i - 6, 0) * 30);
Assert(boost.Restarts == 1 && !boost.Complete && !boost.RestartRequested,
    "A short boost after a clock change cannot trigger early completion or repeated warm-up");

var cold = new SteadyMeasurement(false, false) { AdaptiveBasic = true };
for (int i = 1; i <= 12 && !cold.RestartRequested; i++)
    cold.Observe(i * 0.2, Math.Min(i, 7) * 34 + Math.Max(0, i - 7) * 98);
Assert(!cold.Complete && cold.RestartRequested && cold.DiscardedSeconds >= 1.4,
    "A flat 170 FPS first 1.4s must not hide the subsequent rise to 490 FPS");
cold.Restart();
for (int i = 1; i <= 10 && !cold.Complete; i++) cold.Observe(i * 0.2, i * 98);
Assert(cold.FinishedEarly && cold.Restarts == 1 && cold.BatchCount >= 8 && !cold.ReachedLimit,
    "Only the confirmed new plateau contributes to the early result");

foreach (bool fine in new[] { false, true })
{
    var burstCheck = new SteadyMeasurement(fine, false) { AdaptiveBasic = true, SourcePeriodFrames = 45 };
    for (int i = 1; i <= 4; i++) burstCheck.Observe(i * 0.4, i * 45);
    Assert(burstCheck.Periodic && burstCheck.RestartRequested, $"Repeated output phase detected, precise={fine}");
    burstCheck.Restart();
    for (int i = 1; i <= 16 && !burstCheck.Complete; i++)
    {
        burstCheck.Observe(i * 0.4 - 0.1, i * 45 - 2);
        Assert(!burstCheck.Complete, $"Never truncate a stable burst, cycle={i}, precise={fine}");
        burstCheck.Observe(i * 0.4, i * 45);
    }
    Assert(burstCheck.FinishedEarly && burstCheck.BatchCount == (fine ? 13 : 8) &&
        burstCheck.VariationPercent < 0.001 && !burstCheck.ReachedLimit,
        $"Use complete cycles for periodic output, precise={fine}");

    var oscillating = new SteadyMeasurement(fine, false) { AdaptiveBasic = true };
    for (int i = 1; i <= 6; i++) oscillating.Observe(i * 0.2, Math.Min(i, 3) * 20 + Math.Max(i - 3, 0) * 40);
    if (oscillating.RestartRequested) oscillating.Restart();
    int total = fine ? 20 : 10;
    int ticks = 0;
    while (!oscillating.Complete && ticks < total * 5)
    {
        ticks++;
        oscillating.Observe(ticks * 0.2, 20 * ticks + (ticks / 5 % 2) * 16);
    }
    Assert(oscillating.ReachedLimit && oscillating.Restarts == 1 &&
        Math.Abs(ticks * 0.2 + oscillating.DiscardedSeconds - total) < 0.001,
        $"Repeated clock changes include the discarded interval in the budget, precise={fine}");
}
// A pause at each file boundary must count in both halves of the comparison.
// Each 360-frame replay contains eight 45-frame bursts.
foreach (bool drifting in new[] { false, true })
{
    var repeated = new SteadyMeasurement(false, false)
        { AdaptiveBasic = true, SourcePeriodFrames = 45, SourceLoopFrames = 360 };
    for (int i = 1; i <= 3; i++) repeated.Observe(i * 0.65, i * 45);
    if (repeated.RestartRequested) repeated.Restart();
    double clock = 0;
    for (int i = 1; i <= 16 && !repeated.Complete; i++)
    {
        clock += (i % 8 == 0 ? 1.1 : 0.7) + (drifting && i > 8 ? 0.1 : 0);
        repeated.Observe(clock, 45 * i);
    }
    Assert(repeated.Complete && repeated.ReachedLimit == drifting && repeated.FinishedEarly != drifting &&
        repeated.BatchCount == 16 && clock + repeated.DiscardedSeconds <= 16,
        $"Compare two whole loops including the stall without accepting drift={drifting}");
}
var cycling = new SteadyMeasurement(false, false) { AdaptiveBasic = true };
for (int i = 1; i <= 8; i++) cycling.Observe(i, 100 * i + 100 * Math.Min(i, 4));
Assert(!cycling.RestartRequested && !cycling.Complete, "No late restart with insufficient time to recheck");
for (int i = 9; i <= 10; i++) cycling.Observe(i, 100 * i + 400);
Assert(cycling.Complete && cycling.ReachedLimit && !cycling.FinishedEarly && cycling.Restarts == 0,
    "Changing throughput ends as unconfirmed at the standard budget");
var uncertain = new BenchCellResult { ResolutionName = "1080p", State = CellRunState.Supported, Supported = true, Fps = 140, Measurement = cycling };
var mixed = SummaryCalculator.SummarizeDirection([uncertain, new BenchCellResult
    { ResolutionName = "1080p", State = CellRunState.Supported, Supported = true, Fps = 300 }]);
Assert(uncertain.LoadMarker == "†" && mixed.Supported == 2 && mixed.Valid == 1 && mixed.CoreGeoFps == 300,
    "Report support but exclude uncertain throughput from the steady geometric mean");

var frameStep = new SteadyMeasurement(false, false) { AdaptiveBasic = true };
for (int i=1; i<=16; i++) frameStep.Observe(i / 4.0, 50 * Math.Min(i,3) + Math.Max(i-3,0)*25);
Assert(!frameStep.Complete, "Basic FPS drift prevents early exit");
var minimumHold = new SteadyMeasurement(false, false) { AdaptiveBasic = true, MinimumSeconds = 3 };
for (int i=1; i<60; i++) minimumHold.Observe(i * 0.05, i * 20);
Assert(!minimumHold.Complete, "Dynamic sampling respects caller minimum duration");
var convergence = new SteadyMeasurement(false, true);
for (int i = 1; i <= 12; i++)
{
    for (int sample = 0; sample < 4; sample++) convergence.RecordPower(i % 2 == 0 ? 15 : 5);
    convergence.Observe(i, i * 300);
}
Assert(!convergence.Complete, "Variable power holds a steady FPS run open beyond 5 seconds");
for (int i = 13; i < 200 && !convergence.Complete; i++)
{
    for (int sample = 0; sample < 4; sample++) convergence.RecordPower(10);
    convergence.Observe(i, i * 300);
}
Assert(convergence.Complete, "Stable power eventually releases the adaptive measurement");
var missing = new SteadyMeasurement(false, true);
for (int i = 0; i < 15; i++) missing.RecordPower(double.NaN);
for (int i = 1; i <= 5; i++) missing.Observe(i, i * 100);
Assert(missing.PowerUnavailable && missing.Complete, "Missing telemetry does not block throughput");
var varying = new SteadyMeasurement(false, false);
for (int i = 1; i <= 8; i++) varying.Observe(i, i * 100 + (i % 2) * 60);
Assert(!varying.Complete, "Unstable throughput keeps measuring when power is disabled");
var flagsModern = FfmpegCodecEngine.ParseOptionNames("-fps_mode[:<stream_spec>]  mode\r\n-readrate <speed>\n-readrate_initial_burst <seconds>");
var flagsLegacy = FfmpegCodecEngine.ParseOptionNames("  -vsync mode\n-re   realtime\n-progress <url>\n-stats_period <time>");
Assert(flagsModern.SetEquals(["fps_mode","readrate","readrate_initial_burst"]) &&
       flagsLegacy.SetEquals(["vsync","re","progress","stats_period"]), "FFmpeg option detection accepts stream specifiers and legacy flags");
var paced = new BenchOptions { PipelineMode = BenchPipelineMode.RealtimeCapacity, TargetStreamFps = 60 };
Assert(paced.SourceFps == 60, "Realtime source matches the requested 60 Hz clock");
paced.TargetStreamFps = 120;
var highRate = new SteadyMeasurement(false, false) { RealtimeFps = paced.SourceFps };
Assert(paced.SourceFps == 120 && highRate.Observe(5, 1200, realtimeMinimum: 600) &&
       highRate.MinimumRate(600, 5) == 120 && highRate.MinimumRate(599, 5) < 120,
       "120 FPS per stream needs 600 frames in the standard five-second window");
var realtimeSparse = new BenchCellResult { PipelineMode = BenchPipelineMode.RealtimeCapacity, Supported = true };
realtimeSparse.CapacityPoints.AddRange([new(1,60,60),new(4,240,60),new(5,300,60){MissedDeadline=true},new(8,470,55)]);
realtimeSparse.RecalculateSmoothStreams(60);
Assert(realtimeSparse.SmoothStreamCount == 4 && !realtimeSparse.IsStreamLowerBound, "Sparse realtime search uses actual passing count and rejects missed deadlines");
var timedWindow = new SteadyMeasurement(false, false) { RealtimeFps = 30 };
Assert(timedWindow.Observe(5.019, 301, realtimeMinimum: 150) &&
       timedWindow.CountedFrames(301, 2) / timedWindow.CountedSeconds(5.019) == 60 &&
       timedWindow.MinimumRate(150, 5.019) == 30 && timedWindow.MinimumRate(149, 5.019) < 30,
       "Realtime totals and slowest worker use the same window without filling missing frames");
var tracked = new SteadyMeasurement(false, false){RealtimeFps = 30};
tracked.Observe(1, 60, realtimeMinimum: 15);
tracked.Observe(2, 120, realtimeMinimum: 30);
Assert(tracked.Observe(5,300,realtimeMinimum:150) && tracked.MissedDeadline, "Later catch-up cannot hide sustained backlog");
foreach (bool preciseWindow in new[] { false, true })
{
    var overloaded = new SteadyMeasurement(preciseWindow, false) { RealtimeFps = 60, StopOnBacklog = true };
    Assert(!overloaded.Observe(1,80,realtimeMinimum:39) && !overloaded.Observe(1.49,110,realtimeMinimum:60)
        && overloaded.Observe(1.5,120,realtimeMinimum:60) && overloaded.MissedDeadline
        && overloaded.CountedSeconds(1.51) == 1.5 && overloaded.MinimumRate(60,1.51) == 40,
        "Backlog stops only after sustained failure and uses actual elapsed time");
    var recovered = new SteadyMeasurement(preciseWindow, false) { RealtimeFps = 60, StopOnBacklog = true };
    int duration = recovered.WindowSeconds;
    Assert(!recovered.Observe(1,90,realtimeMinimum:40) && !recovered.Observe(1.45,174,realtimeMinimum:87)
        && !recovered.Observe(duration - 0.01,120*duration,realtimeMinimum:60*duration)
        && recovered.Observe(duration,120*duration,realtimeMinimum:60*duration) && !recovered.MissedDeadline,
        "Transient lag can recover and passes require the full realtime window");
}
bool exactBoundary = true;
foreach (int cap in new[] { 1, 2, 4, 8, 16, 32, 64, 128 })
for (int previous = 0; previous <= 128; previous++)
for (int actual = 0; actual <= cap; actual++)
{
    int lo = 0, hi = cap + 1, candidate = 1;
    while (hi > lo + 1)
    {
        if (candidate <= lo || candidate >= hi) throw new Exception("Invalid search step");
        if (candidate <= actual) lo = candidate; else hi = candidate;
        if (hi > lo + 1) candidate = BenchmarkRunner.NextRealtimeCount(lo, hi, cap, previous);
    }
    exactBoundary &= lo == actual;
}
Assert(exactBoundary, "Realtime search finds the exact boundary with cold, stale and current hints");
var budget1080 = new BenchCellResult { Target = arc140vSim, Direction = CodecDirection.Decode, Width = 1920, Height = 1080, ComboKey = "420-8" };
var budget4k = new BenchCellResult { Target = arc140vSim, Direction = CodecDirection.Decode, Width = 3840, Height = 2160, ComboKey = "420-8" };
const ulong gib = 1024UL * 1024 * 1024;
Assert(BenchmarkRunner.CalculateStreamBudget(budget1080, 6 * gib, null).Limit > 32 &&
       BenchmarkRunner.CalculateStreamBudget(budget4k, 6 * gib, null).Limit > 8,
    "Shared-memory budgets can expand beyond the previous fixed 1080p and 4K limits");
Assert(BenchmarkRunner.CalculateStreamBudget(budget4k, gib, null).Limit == 1,
    "Low memory safely restricts additional concurrent sessions");
var nativeBudget = new BenchCellResult { Target = arc140vSim, EngineMode = BenchEngineMode.NativeD3d11Mf, Direction = CodecDirection.Encode, Width = 1920, Height = 1080 };
Assert(BenchmarkRunner.CalculateStreamBudget(nativeBudget, 64 * gib, null).Limit == 16,
    "Native engine worker array ceiling is preserved");
var discreteBudget = new BenchCellResult { Target = new GpuTargetInfo { Vendor = GpuVendor.Nvidia, VideoMemoryBytes = 4L * 1024 * 1024 * 1024 },
    Direction = CodecDirection.Decode, Width = 3840, Height = 2160, ComboKey = "420-8" };
Assert(BenchmarkRunner.CalculateStreamBudget(discreteBudget, 32 * gib, 4 * gib - 128 * 1024 * 1024).Limit == 1,
    "Dedicated memory usage constrains session expansion");
var relatedDecode = new GpuCodecCompare.Power.MediaEngineNode { Id = "0:1", Kind = GpuCodecCompare.Power.MediaEngineKind.Decode, TotalPercent = 83, ByPid = new() { [123] = 81, [321] = 2 } };
var unrelatedDecode = new GpuCodecCompare.Power.MediaEngineNode { Id = "0:2", Kind = GpuCodecCompare.Power.MediaEngineKind.Decode, TotalPercent = 97, ByPid = new() { [999] = 97 } };
var directEncode = new GpuCodecCompare.Power.MediaEngineNode { Id = "0:3", Kind = GpuCodecCompare.Power.MediaEngineKind.Encode, TotalPercent = 76, ByPid = new() { [123] = 76 } };
var shared = new GpuCodecCompare.Power.MediaEngineNode { Id = "0:4", Kind = GpuCodecCompare.Power.MediaEngineKind.Shared, TotalPercent = 66, ByPid = new() { [123] = 66 } };
var workerPids = new HashSet<int> { 123 };
var mapped = PowerTelemetryService.SelectMediaUsage([relatedDecode, unrelatedDecode], CodecDirection.Encode, 0, workerPids, true);
Assert(mapped is { Percent: 83, Verified: false } && mapped.Source.Contains("VideoDecode"),
    "An encode-only process may identify a driver-mislabeled media node without claiming full engine verification");
Assert(PowerTelemetryService.SelectMediaUsage([unrelatedDecode], CodecDirection.Encode, 0, workerPids, true) == null &&
       PowerTelemetryService.SelectMediaUsage([relatedDecode], CodecDirection.Encode, 0, workerPids, false) == null,
    "Unrelated decode activity and simultaneous encode/decode cannot be assigned to encoding");
Assert(PowerTelemetryService.SelectMediaUsage([shared, relatedDecode], CodecDirection.Encode, 0, workerPids, true)?.Percent == 66 &&
       PowerTelemetryService.SelectMediaUsage([directEncode, relatedDecode], CodecDirection.Encode, 1, workerPids, true) is { Percent: 76, Verified: true },
    "Explicit shared and independent encode counters take priority over differently named nodes");
var dualLabelNodes = GpuCodecCompare.Power.EngineSampler.Aggregate([
    new() { Name = "pid_123_luid_123_phys_0_eng_1_engtype_VideoDecode", Ready = true, Percent = 76 },
    new() { Name = "pid_123_luid_123_phys_0_eng_1_engtype_VideoEncode", Ready = true, Percent = 76 }
], "luid_123").MediaNodes;
Assert(dualLabelNodes.Count == 1 && dualLabelNodes[0].Kind == GpuCodecCompare.Power.MediaEngineKind.Shared &&
    PowerTelemetryService.SelectMediaUsage(dualLabelNodes, CodecDirection.Encode, 1, workerPids, false) == null,
    "Duplicate labels on a physical node cannot verify simultaneous independent engine occupancy");
foreach (var mode in new[] { BenchPipelineMode.Basic, BenchPipelineMode.RealtimeCapacity, BenchPipelineMode.RealPlayback })
{
    var mismatch = new BenchCellResult { PipelineMode = mode, Direction = CodecDirection.Encode, ComboKey = "422-8",
        State = CellRunState.Unsupported, FormatMismatch = true, OutputPixelFormat = "yuv420p" };
    Assert(mismatch.SupportLabel == "格式降级", $"Format downgrade is reported in {mode}");
    mismatch.OutputPixelFormat = "yuv444p";
    Assert(mismatch.SupportLabel == "格式不符", $"Format mismatch is reported in {mode}");
}
var singleBenchmark = new BenchOptions { MultiStream = true };
Assert(singleBenchmark.ResolveConcurrentStreams(arc140vSim, CodecDirection.Decode, 1280, 720) == 1 &&
       singleBenchmark.ResolveConcurrentStreams(arc140vSim, CodecDirection.Encode, 3840, 2160) == 1 &&
       singleBenchmark.StreamModeLabel == "单流", "Basic always uses one stream even on dual-engine hardware");
var basicCell = new BenchCellResult { Supported = true, Target = arc140vSim, Fps = 400 };
basicCell.PowerSamples.AddRange([10, 12, 14]);
basicCell.FinalizeDerivedMetrics(CodecCatalog.Combos["420-8"], null, 30);
basicCell.RecalculateSmoothStreams(60);
Assert(basicCell.SmoothStreamCount == null && basicCell.LoadMarker == "" && basicCell.PowerAvgW == null && basicCell.PowerSamples.Count == 0 && basicCell.PowerIssue.Length == 0 && basicCell.Fps == 400,
    "Basic retains FPS and removes power data and capacity");
var measuredCell = new BenchCellResult { PipelineMode = BenchPipelineMode.RealPlayback, Supported = true, Fps = 400, Target = arc140vSim };
measuredCell.AddCapacityStep(new(1, 200, 200));
measuredCell.AddCapacityStep(new(2, 360, 170));
measuredCell.PowerSamples.AddRange([0, double.NaN, -3, 8]);
measuredCell.FinalizeDerivedMetrics(CodecCatalog.Combos["420-8"], null, 30);
Assert(measuredCell.StreamLabel == "≥2 路" && measuredCell.PowerAvgW == null,
    "Sparse rounds and invalid telemetry give a lower bound and no wattage");
measuredCell.AddCapacityStep(new(3, 390, 31));
measuredCell.AddCapacityStep(new(4, 400, 25));
measuredCell.RecalculateSmoothStreams(30);
Assert(measuredCell.StreamLabel == "3 路", "Slowest worker determines passing streams independently of peak FPS");
measuredCell.RecalculateSmoothStreams(60);
Assert(measuredCell.StreamLabel == "2 路", "Switching target reuses measured workers");
var shift = new SteadyMeasurement(false, false);
for (int i = 1; i <= 8; i++) shift.Observe(i, i <= 4 ? 200 * i : 800 + 100 * (i - 4));
Assert(shift.RestartRequested && !shift.Complete, "Frequency step requests synchronized reset");
shift.Restart();
for (int i = 1; i <= 5; i++) shift.Observe(i, 100 * i);
Assert(shift.Complete, "Clean window after a frequency step can converge");
var idleStability = new SteadyMeasurement(true, true, watchFrames: false);
for (int i = 1; i <= 7; i++)
{
    idleStability.RecordPower(5);
    idleStability.Observe(i, 0);
}
Assert(idleStability.Complete, "Idle baseline reaches precision threshold without frame output");
var sparse = new SteadyMeasurement(false, true);
for (int i = 1; i <= 10; i++)
{
    if (i % 2 == 0) sparse.RecordPower(6.5);
    sparse.Observe(i, 60 * i);
}
Assert(sparse.Complete && !sparse.PowerUnavailable, "Intermittent sensor can converge on valid buckets");
var example = new BenchCellResult { PipelineMode = BenchPipelineMode.RealPlayback, Supported = true, Fps = 500, TargetStreamFps = 30 };
Assert(example.AddCapacityStep(new(1, 80, 80)) && example.AddCapacityStep(new(2, 70, 30)) &&
    !example.AddCapacityStep(new(3, 105, 29.99)) && !example.AddCapacityStep(new(4, 150, 33)),
    "Capacity stops at the first stream below target, even with surplus aggregate FPS");
example.LoadPoints.Add(new(8, 500, 50));
example.FinalizeDerivedMetrics(CodecCatalog.Combos["420-8"], null, 30);
Assert(example.StreamLabel == "2 路" && example.Fps == 500 && example.CapacityPoints.Count == 3,
    "2 streams at 30 FPS are independent of the full-load measurement");
var failedRealtime = new BenchCellResult { PipelineMode = BenchPipelineMode.RealtimeCapacity,
    State = CellRunState.Supported, Supported = true, Fps = 29 };
failedRealtime.CapacityPoints.Add(new(1, 29, 29));
failedRealtime.RecalculateSmoothStreams(30);
Assert(failedRealtime.BelowTarget && failedRealtime.SupportLabel == $"{29:F2} FPS" && failedRealtime.StreamLabel == failedRealtime.SupportLabel,
    "Realtime single stream below target is not displayed as zero streams");
failedRealtime.Fps = 30;
failedRealtime.CapacityPoints.Clear();
failedRealtime.CapacityPoints.Add(new(1, 30, 30){ MissedDeadline = true });
failedRealtime.RecalculateSmoothStreams(30);
Assert(failedRealtime.BelowTarget && failedRealtime.StreamLabel == $"{30:F2} FPS", "Realtime deadline miss is below target even at nominal FPS");
failedRealtime.State = CellRunState.Unsupported;
failedRealtime.Supported = false;
Assert(!failedRealtime.BelowTarget && failedRealtime.SupportLabel == "不支持", "Unsupported remains distinct from below target");
var tooSlow = new BenchCellResult { PipelineMode = BenchPipelineMode.RealPlayback, Supported = true, Fps = 120 };
Assert(!tooSlow.AddCapacityStep(new(1, 29, 29)), "Stop at first stream when it misses target");
tooSlow.RecalculateSmoothStreams(30);
Assert(tooSlow.StreamLabel == "0 路", "No stream met the threshold");
var boundary = new SteadyMeasurement(false, false) { CapacityTarget = 30 };
Assert(!boundary.Observe(1, 90, 30.1) && !boundary.Observe(2, 180, 29.8) &&
       !boundary.Observe(3, 270, 29.8) && !boundary.Observe(4, 360, 29.8) && boundary.Observe(5, 450, 29.8),
       "Recheck a borderline stream before finalizing the capacity step");
var sustained = new SteadyMeasurement(false, false) { MinimumSeconds = 30 };
for (int i = 1; i < 30; i++) sustained.Observe(i, i * 100);
Assert(!sustained.Complete && sustained.Observe(30, 3000), "Stress requires at least 30 seconds of sustained measurement");
var realOpts = new BenchOptions { PipelineMode = BenchPipelineMode.RealPlayback };
Assert(arc140vSim.PciBadge.Contains("2解/2编") && arc140vSim.IsLikelyIntegrated &&
       realOpts.ResolveConcurrentStreams(arc140vSim, CodecDirection.Decode, 7680, 4320) == 4 &&
       realOpts.ResolveConcurrentStreams(arc140vSim, CodecDirection.Encode, 3840, 2160) >= 2,
    $"Dual-VDBox Arc 140V exposes 2解/2编 badge & resolves multi-stream concurrency ({arc140vSim.PciBadge})");
Assert(!Enum.GetNames<BenchSpeedTier>().Contains("Quick"), "Both fast search and precision use adaptive measurement");
Assert(CodecCatalog.Resolutions.ContainsKey("720p") && CodecCatalog.Resolutions["720p"].Width == 1280 && CodecCatalog.Resolutions["720p"].Height == 720 && CodecCatalog.GetResolutionRank("720p") == 0,
    "720p (1280x720) resolution registered with Rank 0");
Assert(CodecCatalog.Combos["420-12"].RawBytesPerPixel == 2.25 && CodecCatalog.Combos["422-12"].RawBytesPerPixel == 3.0 && CodecCatalog.Combos["444-12"].RawBytesPerPixel == 4.5,
    "12-bit RawBytesPerPixel weighted bandwidth factors = 2.25 / 3.0 / 4.5");
Assert(FfmpegCodecEngine.GetHwDecodeDownloadPixFmt(GpuVendor.Intel, "420-12") == "p012le" &&
       FfmpegCodecEngine.GetHwDecodeDownloadPixFmt(GpuVendor.Intel, "422-12") == "y212le" &&
       FfmpegCodecEngine.GetHwDecodeDownloadPixFmt(GpuVendor.Intel, "444-12") == "xv36le" &&
       FfmpegCodecEngine.GetHwDecodeDownloadPixFmt(GpuVendor.Nvidia, "420-12") == "p012le" &&
       FfmpegCodecEngine.GetHwDecodeDownloadPixFmt(GpuVendor.Nvidia, "422-12") == "p212le" &&
       FfmpegCodecEngine.GetHwDecodeDownloadPixFmt(GpuVendor.Nvidia, "444-12") == "yuv444p12msble",
    "12-bit GetHwDecodeDownloadPixFmt maps to genuine 12-bit surfaces (never 8-bit nv12)");
Assert(OfficialNvidiaMatrix.Lookup(rtx5090, CodecDirection.Decode, "hevc", "420-12", 3840, 2160) == "支持" &&
       OfficialNvidiaMatrix.Lookup(rtx5090, CodecDirection.Decode, "hevc", "422-12", 3840, 2160) == "支持" &&
       OfficialNvidiaMatrix.Lookup(rtx5090, CodecDirection.Decode, "hevc", "444-12", 3840, 2160) == "支持" &&
       OfficialNvidiaMatrix.Lookup(rtx5090, CodecDirection.Decode, "vp9", "420-12", 3840, 2160) == "支持" &&
       OfficialNvidiaMatrix.Lookup(rtx5090, CodecDirection.Decode, "av1", "420-12", 3840, 2160) == "不支持" &&
       OfficialNvidiaMatrix.Lookup(rtx5090, CodecDirection.Encode, "hevc", "420-12", 3840, 2160) == "不支持",
    "OfficialNvidiaMatrix accurately reflects 12-bit NVDEC support and 12-bit NVENC non-support");
Assert(CodecCatalog.GetTargetBitrateMbps(640, 360, "420-8") == 6.0, "640x360 pre-screen bitrate = 6.0 Mbps");
Assert(CodecCatalog.GetTargetBitrateMbps(1280, 720, "420-8") == 8.0 &&
       CodecCatalog.GetTargetBitrateMbps(1280, 720, "420-10") == 9.6 &&
       CodecCatalog.GetTargetBitrateMbps(1280, 720, "420-12") == 11.2 &&
       CodecCatalog.GetTargetBitrateMbps(1280, 720, "444-12") == 16.8,
    "720p calibrated bitrate formula = 8.0/9.6/11.2/.../16.8 Mbps");
Assert(CodecCatalog.GetTargetBitrateMbps(1920, 1080, "420-8") == 15.0 &&
       CodecCatalog.GetTargetBitrateMbps(1920, 1080, "420-10") == 18.0 &&
       CodecCatalog.GetTargetBitrateMbps(1920, 1080, "420-12") == 21.0 &&
       CodecCatalog.GetTargetBitrateMbps(1920, 1080, "422-8") == 18.75 &&
       CodecCatalog.GetTargetBitrateMbps(1920, 1080, "422-10") == 22.5 &&
       CodecCatalog.GetTargetBitrateMbps(1920, 1080, "444-8") == 22.5 &&
       CodecCatalog.GetTargetBitrateMbps(1920, 1080, "444-10") == 27.0 &&
       CodecCatalog.GetTargetBitrateMbps(1920, 1080, "444-12") == 31.5,
    "1080p calibrated bitrate formula = 15/18/21/.../31.5 Mbps");
Assert(CodecCatalog.GetTargetBitrateMbps(3840, 2160, "420-8") == 50.0 &&
       CodecCatalog.GetTargetBitrateMbps(3840, 2160, "420-10") == 60.0 &&
       CodecCatalog.GetTargetBitrateMbps(3840, 2160, "444-10") == 90.0,
    "4K calibrated bitrate formula = 50/60/.../90 Mbps");
Assert(CodecCatalog.GetTargetBitrateMbps(7680, 4320, "420-8") == 150.0 &&
       CodecCatalog.GetTargetBitrateMbps(7680, 4320, "420-10") == 180.0 &&
       CodecCatalog.GetTargetBitrateMbps(7680, 4320, "444-10") == 270.0,
    "8K calibrated bitrate formula = 150/180/.../270 Mbps");
var spec4k444 = SourceMediaManager.GetSourceBitrateSpec(3840, 2160, "444-10");
Assert(spec4k444.TargetMbps == 90.0 && spec4k444.Max == "112500k" && spec4k444.Buf == "135000k",
    "SourceBitrateSpec applies 1.25x maxrate and 1.5x bufsize");
var nvFairArgs = string.Join(" ", FfmpegCodecEngine.BuildEncoderCodecArgs(nvGpu, "hevc", "420-10", 1920, 1080, new BenchOptions { UniformBitrate = true }));
Assert(nvFairArgs.Contains("-b:v 18000k") && nvFairArgs.Contains("-maxrate 22500k") && nvFairArgs.Contains("-bufsize 27000k") && nvFairArgs.Contains("-g 60"),
    "NVIDIA UniformBitrate aligns VBR + 1.25x maxrate + 1.5x bufsize + GOP 60");
var amdFairArgs = string.Join(" ", FfmpegCodecEngine.BuildEncoderCodecArgs(amdGpu, "hevc", "420-10", 1920, 1080, new BenchOptions { UniformBitrate = true }));
Assert(amdFairArgs.Contains("-rc vbr_peak") && amdFairArgs.Contains("-b:v 18000k") && amdFairArgs.Contains("-maxrate 22500k") && amdFairArgs.Contains("-bufsize 27000k") && amdFairArgs.Contains("-g 60"),
    "AMD UniformBitrate aligns vbr_peak + 1.25x maxrate + 1.5x bufsize + GOP 60");
Assert(SourceMediaManager.GetSourceBitrateSpec(1280, 720).TargetFrames == 2400, "720p single-file target frames = 2400");
Assert(SourceMediaManager.GetSourceBitrateSpec(1920, 1080).TargetFrames == 1800, "1080p single-file target frames = 1800");
Assert(SourceMediaManager.GetSourceBitrateSpec(3840, 2160).TargetFrames == 960, "4K single-file target frames = 960");
Assert(SourceMediaManager.GetSourceBitrateSpec(7680, 4320).TargetFrames == 360, "8K single-file target frames = 360");

// 5. Native DLL P/Invoke smoke test & GPU discovery + live D3D11/MF probe
var gpus = GpuDiscoveryService.DiscoverTargets(includeSoftwareFallback: true);
Console.WriteLine($"  [INFO] Discovered targets ({gpus.Count}): {string.Join(", ", gpus.Select(g => $"{g.FullName} [{g.PciBadge} | dec×{g.DecodeEngineCount}/enc×{g.EncodeEngineCount}]"))}");
Assert(gpus.Any(g => g.IsSoftware), "GPU discovery includes CPU software target");
Assert(gpus.Where(g => !g.IsSoftware).All(g => g.GetEngineCount(CodecDirection.Decode) >= 1 && g.GetEngineCount(CodecDirection.Encode) >= 1),
    "Hardware scheduling has a safe minimum stream count when node enumeration is unavailable");

var locator = new FfmpegLocator();
var srcMgr = new SourceMediaManager(locator);
using (var meter = new PowerTelemetryService())
{
    var runner = new BenchmarkRunner(locator, srcMgr, meter);
    var fullOpts = new BenchOptions { StressTest = true, PipelineMode = BenchPipelineMode.RealPlayback,
        IncludeEncode = true, IncludeDecode = true, Codecs = ["h264"], Resolutions = ["720p"], Combos = ["420-8"] };
    var plan = runner.BuildMatrixPlan(arc140vSim, fullOpts);
    Assert(plan.Count == 3 && plan.Last().Combined, "Full load schedules both single directions before joint measurement");
    fullOpts.IncludeEncode = fullOpts.IncludeDecode = false;
    fullOpts.IncludeCombined = true;
    var joint = runner.BuildMatrixPlan(arc140vSim, fullOpts).Single();
    Assert(joint.Combined, "Full load allows joint-only selection");
    joint.Supported = true;
    joint.State = CellRunState.Supported;
    joint.PowerSamples.AddRange([10,12,14]);
    joint.FinalizeDerivedMetrics(CodecCatalog.Combos["420-8"], 5, 30);
    Assert(joint.Fps == null && joint.PowerAvgW == 12 && joint.PowerMaxW == 14 && joint.PowerNetW == 7,
        "Full load joint power uses a single sample series and no summed FPS");
    joint.FullLoad = new(2,3,123.4,234.5,95,90,"测量未稳定",false);
    var saved = ReportExportService.ExportAll(Path.Combine(Path.GetTempPath(), "codec-joint-" + Guid.NewGuid()),
        new BenchmarkSessionReport { Target = arc140vSim, Options = fullOpts, Rows = [joint] });
    Assert(new[] {saved.CsvPath, saved.HtmlPath}.All(p => File.ReadAllText(p).Contains("123.4") &&
        File.ReadAllText(p).Contains("234.5")), "Full load joint export preserves separate frame rates");
}
{
    double now = 0;
    int starts = 0, stops = 0;
    using var win = new FullLoadWindow(true,true,false,false,() => { starts++; return new ActionDisposable(() => stops++); }, _ => {}, () => now);
    for(int j = 0; j <= 250 && !win.Complete; j++)
    {
        now = j / 10.0;
        win.Observe(true, j * 10 + 10);
        if(j >= 20) win.Observe(false, (j-20)*20+20);
    }
    Assert(win.Complete && win.Stable && Math.Abs(win.Encoded/win.Seconds-100)<2 &&
        Math.Abs(win.Decoded/win.Seconds-200)<3 && starts==1 && stops==1 && now >= 22,
        "Full load joint clock excludes staggered startup and samples power once");
    using var stalled = new FullLoadWindow(true,true,true,false,() => new ActionDisposable(() => {}), _ => {}, () => now);
    for(int j=0; j<100; j++)
    {
        now=j/10.0;
        stalled.Observe(true, j+1);
        stalled.Observe(false, Math.Min(20,j+1));
    }
    Assert(!stalled.Complete, "Full load joint test rejects a stalled participant");
}
var nativeEngine = new NativeMfCodecEngine(srcMgr, locator);
string nativeVer = nativeEngine.GetVersionInfo();
Console.WriteLine($"  [INFO] Native DLL status: {nativeVer}");
Assert(nativeVer.Contains("Windows Native D3D11 Video", StringComparison.OrdinalIgnoreCase), "GpuCodecNative.dll loaded via P/Invoke cleanly");

var firstHwGpu = gpus.FirstOrDefault(g => !g.IsSoftware);
if (firstHwGpu != null)
{
    var caps = await nativeEngine.ProbeCapabilitiesAsync(firstHwGpu, ["h264", "hevc", "av1"], ["1080p", "4K"], ["420-8", "420-10"], CancellationToken.None);
    Console.WriteLine($"  [INFO] Native D3D11/MF Probe on {firstHwGpu.ShortName}: {caps.Count} entries, D3D11 dec={caps.Count(c => c.D3d11DecodeSupported)}, MF enc={caps.Count(c => c.MfHwEncodeSupported)}");
    Assert(caps.Count == 12, "Native capability probe returned all 12 queried entries");
}
else
{
    Console.WriteLine("  [INFO] No physical GPU exposed in this environment; skipped live hardware cap probe.");
}

// 6. Summary Calculator + End-to-End Report Export (CSV + HTML + XLSX + PNG)
var swTarget = gpus.First(g => g.IsSoftware);
var syntheticRows = new List<BenchCellResult>
{
    new() { Id = "dec1", Target = arc140vSim, EngineMode = BenchEngineMode.NativeD3d11Mf, PipelineMode = BenchPipelineMode.RealPlayback, Direction = CodecDirection.Decode, CodecKey = "av1", CodecTitle = "AV1", ResolutionName = "1080p", Width = 1920, Height = 1080, ComboKey = "420-8", ChromaLabel = "4:2:0", BitLabel = "8-bit", ToolName = "AV1 (AV1_VLD_PROFILE0)", HwEngineCount = 2, ConcurrentStreams = 4, TargetStreamFps = 30, Supported = true, State = CellRunState.Supported, Frames = 1200, ElapsedSeconds = 2.0, Fps = 600.0, PsnrDb = 99.9, Note = "原生D3D11/MF·4路错峰并发+VP硬件缩放渲染合成" },
    new() { Id = "enc1", Target = arc140vSim, EngineMode = BenchEngineMode.NativeD3d11Mf, PipelineMode = BenchPipelineMode.RealPlayback, Direction = CodecDirection.Encode, CodecKey = "av1", CodecTitle = "AV1", ResolutionName = "1080p", Width = 1920, Height = 1080, ComboKey = "420-8", ChromaLabel = "4:2:0", BitLabel = "8-bit", ToolName = "AV1 HW MFT", HwEngineCount = 2, ConcurrentStreams = 2, TargetStreamFps = 30, Supported = true, State = CellRunState.Supported, Frames = 900, ElapsedSeconds = 2.0, Fps = 450.0, BitrateMbps = 15.2, PsnrDb = 39.1, Note = "原生MF硬件MFT·2路并发动态上传" }
};
foreach (var r in syntheticRows) r.FinalizeDerivedMetrics(CodecCatalog.Combos[r.ComboKey], null, 30);
Assert(syntheticRows[0].SmoothStreamCount == null && syntheticRows[0].HwEngineCount == 2,
    "Peak FPS alone does not imply concurrency");

var sumDec = SummaryCalculator.SummarizeDirection(syntheticRows.Where(r => r.Direction == CodecDirection.Decode));
Assert(sumDec.CoreGeoFps == 600.0 && sumDec.EffMpix > 0 && sumDec.EffBw > 0, "SummaryCalculator computes GeoMean/MPix/BW accurately");

var unsupportedLeakCell = new BenchCellResult
{
    Id = "unsup1", Target = swTarget, EngineMode = BenchEngineMode.NativeD3d11Mf, Direction = CodecDirection.Encode,
    CodecKey = "hevc", CodecTitle = "HEVC", ResolutionName = "1080p", Width = 1920, Height = 1080,
    ComboKey = "444-8", Supported = false, Frames = 123, ElapsedSeconds = 2.0, Fps = 61.5, BitrateMbps = 15.0, PsnrDb = 10.6
};
unsupportedLeakCell.PowerSamples.AddRange([44.0, 46.0]);
unsupportedLeakCell.FinalizeDerivedMetrics(CodecCatalog.Combos["444-8"], 26.2);
Assert(unsupportedLeakCell.Frames == 0 && unsupportedLeakCell.Fps is null && unsupportedLeakCell.PowerAvgW is null && unsupportedLeakCell.PowerNetW is null && unsupportedLeakCell.PsnrDb == 10.6,
    "FinalizeDerivedMetrics clears leaked power/frame fields on unsupported cells while preserving diagnostic PSNR");
{
    const string surface = "Output #0, null, to 'pipe:':\n Stream #0:0: Video: wrapped_avframe, qsv(tv, progressive)";
    var success = FfmpegCodecEngine.EvaluateProbe(0, "frame=8\nprogress=end", surface, 8);
    Assert(success.State == CellRunState.Supported, "Hardware probe requires a surface and completed frames");
    foreach (string pix in new[] { "cuda", "d3d11", "dxva2_vld" })
        Assert(FfmpegCodecEngine.EvaluateProbe(0, "frame=8", surface.Replace("qsv", pix), 8).State == CellRunState.Supported,
            $"Recognize hardware output surface {pix}");
    Assert(FfmpegCodecEngine.EvaluateProbe(0, "frame=0", surface, 8).State == CellRunState.Error &&
        FfmpegCodecEngine.EvaluateProbe(0, "frame=8", "", 8).State == CellRunState.Error &&
        FfmpegCodecEngine.EvaluateProbe(0, "frame=8", surface.Replace("qsv", "nv12"), 8).State == CellRunState.Error,
        "Empty output and software fallback never count as hardware verdicts");
    string qsvLimit = "Error querying IO surface: unsupported (-3)\nDecoding error: Invalid argument";
    foreach (string diagnostic in new[] { qsvLimit, "Error during QSV decoding.: unsupported (-3)",
        "Error initializing the MFX video decoder: unsupported (-3)", "Video width 7680 not within range from 48 to 4096",
        "No valid decoder configuration available", "Unsupported profile" })
        Assert(FfmpegCodecEngine.DecodeFailure(diagnostic).State == CellRunState.Unsupported,
            $"Explicit capability rejection: {diagnostic.Split('\n')[0]}");
    foreach (string diagnostic in new[] { "Invalid argument", "Process timed out (20000 ms)\n" + qsvLimit,
        "Cannot load nvcuvid.dll", "GPU driver version mismatch", "Error initializing the MFX session",
        "Error initializing the MFX video decoder: invalid video parameters (-15)",
        "Device creation failed", "Unknown decoder", "out of memory", "" })
        Assert(FfmpegCodecEngine.DecodeFailure(diagnostic).State == CellRunState.Error,
            $"Inconclusive probe remains an error: {diagnostic.Split('\n')[0]}");
    int calls = 0;
    var recovered = await FfmpegCodecEngine.VerifyProbeAsync(() =>
        Task.FromResult(++calls == 1 ? FfmpegCodecEngine.DecodeFailure("Invalid argument") : success), _ => {}, default);
    Assert(calls == 2 && recovered.State == CellRunState.Supported, "Transient failure is verified once and can recover");
    calls = 0;
    var inconclusive = await FfmpegCodecEngine.VerifyProbeAsync(() =>
    {
        calls++;
        throw new IOException("missing tool");
    }, _ => {}, default);
    Assert(calls == 2 && inconclusive.State == CellRunState.Error && inconclusive.Reason.Contains("复核"),
        "Persistent environment failure is bounded and preserves both diagnostics");
    calls = 0;
    var rejected = await FfmpegCodecEngine.VerifyProbeAsync(() =>
    {
        calls++;
        return Task.FromResult(FfmpegCodecEngine.DecodeFailure(qsvLimit));
    }, _ => {}, default);
    Assert(calls == 1 && rejected.State == CellRunState.Unsupported, "Explicit hardware rejection needs no retry");
    using var stopProbe = new CancellationTokenSource();
    calls = 0;
    try
    {
        await FfmpegCodecEngine.VerifyProbeAsync(() =>
        {
            calls++;
            stopProbe.Cancel();
            return Task.FromResult(FfmpegCodecEngine.DecodeFailure("Invalid argument"));
        }, _ => {}, stopProbe.Token);
        Assert(false, "Probe cancellation must propagate");
    }
    catch (OperationCanceledException) { Assert(calls == 1, "Cancelled probes are never retried"); }
}

var downgrade = new BenchCellResult { State = CellRunState.Unsupported, Direction = CodecDirection.Encode,
    ComboKey = "444-10", FormatMismatch = true, OutputPixelFormat = "yuv444p" };
Assert(downgrade.SupportLabel == "格式降级" && !downgrade.Supported, "Lower output bit depth is a downgrade, not support");
downgrade.OutputPixelFormat = "p010le";
Assert(downgrade.FormatDowngraded, "Recognize chroma downgrade even with equivalent bit depth");
downgrade.OutputPixelFormat = "";
Assert(!downgrade.FormatDowngraded && downgrade.SupportLabel == "格式不符", "Missing output format cannot prove a downgrade");
downgrade.OutputPixelFormat = "yuv420p";
downgrade.State = CellRunState.Error;
Assert(!downgrade.FormatDowngraded && downgrade.SupportLabel == "测试失败", "Error has priority over stale probe metadata");
var errCell = new BenchCellResult { State = CellRunState.Error, Supported = false };
Assert(errCell.SupportLabel == "测试失败" && !errCell.HasVerdict, "Unclassified failure remains outside confirmed support verdicts");
foreach (var (diagnostic, label) in new[]
{
    ("Process timed out (20000 ms)", "测试超时"),
    ("out of memory", "资源不足"),
    ("当前 FFmpeg 未包含 av1_qsv", "缺少组件"),
    ("素材生成失败 (av1)", "素材失败"),
    ("PSNR 校验失败", "画质校验失败"),
    ("缺少可验证的硬件输出格式", "输出校验失败"),
    ("Error initializing the MFX video decoder: invalid video parameters (-15)", "参数被拒绝"),
    ("编码探针失败", "编码失败"),
    ("[hevc_qsv] Low power mode is unsupported", "编码模式被拒绝"),
    ("FFmpeg 版本过高", "驱动不兼容")
})
{
    errCell.Note = diagnostic;
    Assert(errCell.SupportLabel == label && !errCell.HasVerdict, $"Detailed test failure: {label}");
}
const string qsvInvalid = "Error initializing the MFX video decoder: invalid video parameters (-15)";
Assert(FfmpegCodecEngine.RepeatedQsvParameterRejection(new(CellRunState.Error, $"首次：{qsvInvalid}；复核：{qsvInvalid}")) &&
    !FfmpegCodecEngine.RepeatedQsvParameterRejection(new(CellRunState.Error, qsvInvalid)),
    "Cross-check requires repeated explicit QSV parameter rejection");
Assert(FfmpegCodecEngine.ConfirmsMissingDecodeProfile(new() { DecodeDetail = "驱动未暴露 D3D11 解码 Profile (AV1_VLD_12BIT_PROFILE2_420)" }) &&
    !FfmpegCodecEngine.ConfirmsMissingDecodeProfile(new() { DecodeDetail = "未能通过 LUID/DXGI 索引匹配到目标物理显卡" }) &&
    !FfmpegCodecEngine.ConfirmsMissingDecodeProfile(null),
    "A missing hardware profile confirms rejection but device failure does not");
Assert(FfmpegCodecEngine.EncodeFailure("Error initializing the MFX video encoder: unsupported (-3)", "编码探针失败").State == CellRunState.Error &&
    FfmpegCodecEngine.EncodeFailure("Hardware does not support this codec", "编码探针失败").State == CellRunState.Unsupported &&
    FfmpegCodecEngine.EncodeFailure("Invalid argument", "编码探针失败").State == CellRunState.Error &&
    FfmpegCodecEngine.EncodeFailure("out of memory", "编码探针失败").State == CellRunState.Error,
    "Encoding uses explicit capability rejection and preserves environmental errors");

var missingJm = new BenchCellResult { State = CellRunState.Error, Note = "缺少 JM/lencod.exe" };
var outputMismatch = new BenchCellResult { State = CellRunState.Unsupported, FormatMismatch = true,
    ComboKey = "420-12", OutputPixelFormat = "yuv420p10le" };
var rejectedHardware = new BenchCellResult { State = CellRunState.Unsupported, Note = "已确认缺少请求 Profile" };
var measurementFailure = new BenchCellResult { State = CellRunState.Error, FormatVerified = true,
    Note = "测量未完成 · 校验PSNR 99.9dB", PsnrDb = 99.9 };
Assert(missingJm.CapabilityLabel == "未判定" && missingJm.TestResultLabel == "缺少组件" &&
    !missingJm.HasVerdict && missingJm.MatrixStatusLabel.Contains("未判定"),
    "Missing test components do not imply hardware rejection");
Assert(outputMismatch.CapabilityLabel == "未判定" && outputMismatch.TestResultLabel == "格式降级" &&
    !outputMismatch.HasVerdict && rejectedHardware.HardwareUnsupported && rejectedHardware.CapabilityLabel == "不支持",
    "Actual format downgrade is distinguished from confirmed hardware rejection");
Assert(measurementFailure.CapabilityLabel == "支持" && measurementFailure.TestResultLabel == "测量未完成" &&
    measurementFailure.HasVerdict && !measurementFailure.Supported && measurementFailure.Fps == null,
    "Verified output proves format support even when timing fails");
var distinctionSummary = SummaryCalculator.SummarizeDirection([missingJm, outputMismatch, rejectedHardware, measurementFailure]);
Assert(distinctionSummary.Total == 2 && distinctionSummary.Supported == 1 && distinctionSummary.Valid == 0 &&
    distinctionSummary.CompactText.Contains("支持但测速未完成"),
    "Support coverage excludes unconfirmed results and performance excludes incomplete timing");
var scored = new BenchCellResult { State = CellRunState.Supported, Supported = true, Fps = 100,
    ResolutionName = "1080p", ComboKey = "420-8", MegapixelsPerSec = 200, WeightedBandwidthMBps = 300 };
var unscored = new BenchCellResult { State = CellRunState.Error, FormatVerified = true,
    ResolutionName = "1080p", ComboKey = "420-8" };
var noHardware = new BenchCellResult { State = CellRunState.Unsupported, ResolutionName = "1080p", ComboKey = "420-8" };
var scoredSummary = SummaryCalculator.SummarizeDirection([scored, unscored, noHardware]);
Assert(scoredSummary.Total == 3 && scoredSummary.Supported == 2 && scoredSummary.CoreAdjFps == 50 &&
    scoredSummary.EffMpix == 100 && scoredSummary.EffBw == 150,
    "Unmeasured support does not become zero throughput in adjusted scoring");
var copiedFailure = new BenchCellResult();
copiedFailure.TakeRound(measurementFailure);
Assert(copiedFailure.CapabilityLabel == "支持" && copiedFailure.Fps == null,
    "Copying the measured round preserves evidence of support without a score");
Assert(!NativeMfCodecEngine.IsExplicitDecodeCapabilityRejection(new() { DecodeDetail = "D3D11 查询解码配置失败: 0x8007000E" }) &&
    !NativeMfCodecEngine.IsExplicitDecodeCapabilityRejection(new() { DecodeDetail = "D3D11 Video 无 VP9 4:2:2/4:4:4 硬件解码 Profile" }) &&
    NativeMfCodecEngine.IsExplicitDecodeCapabilityRejection(new() { DecodeDetail = "Profile HEVC_VLD_MAIN 不支持 7680x4320" }),
    "Native query failure, unavailable API profiles and a confirmed configuration limit remain distinct");
Assert(PowerTelemetryService.IsWarmupReason("Intel 能量计数器采样预热中") &&
       PowerTelemetryService.IsWarmupReason("等待 Intel 能量计数器更新") &&
       PowerTelemetryService.IsWarmupReason("Windows Energy Meter 采样预热中") &&
       PowerTelemetryService.IsWarmupReason("等待 Windows Energy Meter 更新") &&
       PowerTelemetryService.IsWarmupReason("等待下一次采样") &&
       !PowerTelemetryService.IsWarmupReason("未找到 NVIDIA 驱动的 NVML 接口"),
    "PowerTelemetryService.IsWarmupReason recognizes Intel IGCL & Windows Energy Meter warmup states");
Assert(FfmpegLocator.ParseVersionTag("ffmpeg version 9.1-full_build-www.gyan.dev") == "9.1" &&
       FfmpegLocator.ParseVersionTag("FFmpeg n9.0.2-custom") == "9.0.2" &&
       FfmpegLocator.ParseVersionTag("FFmpeg 9.0.3") == "9.0.3" &&
       FfmpegLocator.ParseVersionTag("FFmpeg N-123-gabcdef") == "N-123-gabcdef",
       "FFmpeg picker uses exact release tags and preserves local build IDs");
Assert(new[] { "9.0", "9.0.1", "9.0.2", "9.1" }.All(tag =>
       FfmpegAutoDownloader.AllProfiles.Count(p => p.VersionTag == tag &&
           p.Sha256?.Length == 64 && p.DownloadUrls.Any(url => url.EndsWith($"ffmpeg-{tag}-full_build.zip"))) == 1),
       "FFmpeg 9.x choices have matching Windows build URLs and checksums");
Assert(FfmpegAutoDownloader.GetDownloadUrls(FfmpegAutoDownloader.Profile80).Count >= 3 &&
       FfmpegAutoDownloader.GetDownloadUrls().SequenceEqual(FfmpegAutoDownloader.LatestProfile.DownloadUrls),
    "Default download uses the latest catalog release and FFmpeg 8.0 retains its mirrors");
Assert(FfmpegAutoDownloader.ParseNvidiaDriverVersion("32.0.15.8278") == 582.78 &&
       FfmpegAutoDownloader.ParseNvidiaDriverVersion("551.86") == 551.86,
    "FfmpegAutoDownloader.ParseNvidiaDriverVersion parses both WDDM registry and standard NVIDIA formats");
Assert(FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = GpuVendor.Nvidia, DriverVersion = "32.0.15.8278" }).Profile.VersionTag == "8.0" &&
       FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = GpuVendor.Nvidia, DriverVersion = "31.0.15.5186" }).Profile.VersionTag == "7.1.1" &&
       FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = GpuVendor.Nvidia, DriverVersion = "31.0.15.3623" }).Profile.VersionTag == "6.1.1" &&
       FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = GpuVendor.Nvidia, DriverVersion = "30.0.14.7414" }).Profile.VersionTag == "5.1.2",
    "FfmpegAutoDownloader.RecommendForTarget maps NVIDIA driver versions to compatible FFmpeg profiles");
foreach (var vendor in new[] { GpuVendor.Amd, GpuVendor.Intel, GpuVendor.Software, GpuVendor.Unknown })
{
    var recommendation = FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = vendor, DriverVersion = "31.0.12000.1" });
    Assert(recommendation.Profile == FfmpegAutoDownloader.LatestProfile && recommendation.MaxCompatibleMajor == 99,
        $"Latest catalog release is recommended for {vendor} without an NVIDIA-specific driver ceiling");
}
foreach (var (driver, tag, ceiling) in new[]
{
    ("610.00", "9.1", 9), ("32.0.16.1000", "9.1", 9), ("609.99", "8.0", 8),
    ("570.00", "8.0", 8), ("569.99", "7.1.1", 7), ("551.75", "6.1.1", 6),
    ("531.60", "5.1.2", 5), ("471.40", "5.1.2", 4), ("", "8.0", 8)
})
{
    var recommendation = FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = GpuVendor.Nvidia, DriverVersion = driver });
    Assert(recommendation.Profile.VersionTag == tag && recommendation.MaxCompatibleMajor == ceiling,
        $"NVIDIA driver compatibility boundary {driver}: {tag}/{ceiling}");
}
Assert(FfmpegLocator.InstalledVersionRank("FFmpeg 9.1-full_build") > FfmpegLocator.InstalledVersionRank("FFmpeg 9.0.2") &&
       FfmpegLocator.InstalledVersionRank("FFmpeg 9.10") > FfmpegLocator.InstalledVersionRank("FFmpeg 9.2") &&
       FfmpegLocator.InstalledVersionRank("FFmpeg 8.0") > FfmpegLocator.InstalledVersionRank("FFmpeg N-123-gabcdef"),
    "Installed FFmpeg releases are ranked numerically and identified stable releases take priority over unknown builds");
Assert(FfmpegLocator.IsVersionCompatible(9, 99) && !FfmpegLocator.IsVersionCompatible(null, 8),
    "Non-NVIDIA hardware accepts newer versions; unidentified NVIDIA builds require compatibility confirmation");
Assert(!FfmpegLocator.IsVersionCompatible(9, 8) && FfmpegLocator.IsVersionCompatible(8, 8) &&
       FfmpegCodecEngine.IsDriverVersionMismatchError("Driver does not support the required nvenc API version. Required: 13.1 Found: 13.0"),
    "FfmpegLocator & FfmpegCodecEngine detect FFmpeg 9.x vs NVIDIA 582.xx driver incompatibility");
Assert(AppAutoUpdater.ParseVersionTag("v2.3.0") == new Version(2, 3, 0) &&
       AppAutoUpdater.ParseVersionTag("2.2.2") == new Version(2, 2, 2) &&
       AppAutoUpdater.ParseVersionTag("v2.3.0") > AppAutoUpdater.ParseVersionTag("v2.2.2"),
    "AppAutoUpdater.ParseVersionTag parses and compares GitHub release tags accurately");
var av1Spec = OsdTelemetryBridge.ParseCodecString("video/mp4; codecs=\"av01.0.08M.10.0.110.09.16.09.0\"");
var hevcSpec = OsdTelemetryBridge.ParseCodecString("video/mp4; codecs=\"hev1.2.4.L150.B0\"");
var vp9Spec = OsdTelemetryBridge.ParseCodecString("video/webm; codecs=\"vp09.02.10.10.01.09.16.09.01\"");
var avcSpec = OsdTelemetryBridge.ParseCodecString("video/mp4; codecs=\"avc1.640028\"");
Assert(av1Spec.CodecName == "AV1" && av1Spec.BitDepth == "10-bit" && av1Spec.Chroma == "4:2:0" && av1Spec.IsHdr &&
       hevcSpec.CodecName == "HEVC" && hevcSpec.BitDepth == "10-bit" &&
       vp9Spec.CodecName == "VP9" && vp9Spec.BitDepth == "10-bit" && vp9Spec.IsHdr &&
       avcSpec.CodecName == "H.264" && avcSpec.BitDepth == "8-bit" && avcSpec.Chroma == "4:2:0",
    "OsdTelemetryBridge.ParseCodecString parses AV1/HEVC/VP9/H.264 bit depth, chroma, and HDR accurately");

string tmpOut = Path.Combine(Path.GetTempPath(), "gpu-codec-dotnet10-test-out");
if (Directory.Exists(tmpOut)) Directory.Delete(tmpOut, true);
var report = new BenchmarkSessionReport
{
    Target = swTarget,
    Options = new BenchOptions { EngineMode = BenchEngineMode.NativeD3d11Mf },
    CpuModel = GpuDiscoveryService.GetCpuModelName(),
    OsVersion = GpuDiscoveryService.GetOsVersionSummary(),
    EngineVersionInfo = nativeVer,
    PowerUnavailableReason = "测试无功耗传感器",
    Rows = syntheticRows
};
var exported = ReportExportService.ExportAll(tmpOut, report);
var exportedFiles = Directory.GetFiles(tmpOut).Select(Path.GetFileName).OrderBy(x => x).ToList();
Assert(File.Exists(exported.CsvPath), "CSV report exported");
Assert(File.Exists(exported.HtmlPath), "HTML report exported");
Assert(exportedFiles.Count == 2 && !exportedFiles.Any(f => f!.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)) && !exportedFiles.Any(f => f!.EndsWith(".png", StringComparison.OrdinalIgnoreCase)),
    $"Export directory contains only 1 CSV + 1 HTML (no .xlsx or loose .png files; actual={string.Join(", ", exportedFiles)})");

string htmlText = File.ReadAllText(exported.HtmlPath);
Assert(!htmlText.Contains("均值功耗(W)"), "HTML report hides empty power columns when no power readings exist");
Assert(!htmlText.Contains("功耗") && !htmlText.Contains("PSNR") && htmlText.Contains("FPS"), "Basic HTML shows FPS without power and auxiliary columns");
var basicCsv = File.ReadAllText(exported.CsvPath);
Assert(basicCsv.Contains("FPS") && !basicCsv.Contains("功耗") && basicCsv.Contains("PSNR") && basicCsv.Contains("采样判定") && basicCsv.Contains("采样波动CV"), "Basic CSV includes timing and verification details without power");
int embeddedImgCount = System.Text.RegularExpressions.Regex.Matches(htmlText, @"<img\s+[^>]*src=""data:image/png;base64,").Count;
Assert(embeddedImgCount == 1, $"HTML report embeds exactly 1 unified merged dashboard chart image (actual={embeddedImgCount})");

{
    var incomplete = new BenchmarkSessionReport
    {
        Target = new GpuTargetInfo { FullName = "GPU Test", DeviceId = 0x007B, ShortName = "GPU" },
        CpuModel = "Test, CPU", OsVersion = "Test OS",
        Rows = [new() { State = CellRunState.Pending }, new() { State = CellRunState.Skipped, Note = "已取消" },
            new() { State = CellRunState.Error }, new() { State = CellRunState.Unsupported },
            new() { State = CellRunState.Supported, Supported = true, Fps = 120, RunContext = new CellRunContext() }]
    };
    incomplete.Rows[^1].RunContext!.Dispose();
    var totals = SummaryCalculator.SummarizeDirection(incomplete.Rows);
    Assert(totals.Total == 2 && totals.Supported == 1 && totals.Valid == 1 &&
        totals.CompactText.Contains("2 项未完成") && totals.CompactText.Contains("1 项测试失败"),
        "Only tested verdicts contribute to basic coverage");
    var noVerdict = SummaryCalculator.SummarizeDirection(incomplete.Rows.Take(3));
    Assert(noVerdict.Total == 0 && noVerdict.CompactText.Contains("暂无有效判定") &&
        SummaryCalculator.ComputePeakRows(incomplete.Rows.Take(3)).All(r => r.Value == "未确认"),
        "No verdicts do not imply zero hardware support");
    var partialDir = Path.Combine(tmpOut, "partial");
    Directory.CreateDirectory(partialDir);
    var partialCsv = Path.Combine(partialDir, "test.csv");
    var partialHtml = Path.Combine(partialDir, "test.html");
    var distinctionCsv = Path.Combine(partialDir, "capability.csv");
    CsvReportWriter.Write(distinctionCsv, new BenchmarkSessionReport
    {
        Rows = [missingJm, outputMismatch, measurementFailure, rejectedHardware]
    });
    var distinctLines = File.ReadAllLines(distinctionCsv).Select(line => line.Split(',')).ToArray();
    Assert(distinctLines[0][^2] == "测试结果" && distinctLines[0][^1] == "判定依据" &&
        distinctLines.Skip(1).Select(cols => cols[10]).SequenceEqual(new[] { "未判定", "未判定", "支持", "不支持" }) &&
        distinctLines.Skip(1).Select(cols => cols[^2]).SequenceEqual(new[] { "缺少组件", "格式降级", "测量未完成", "不支持" }) &&
        distinctLines.Skip(1).All(cols => cols[11] == ""),
        "CSV separates hardware verdict, test result, evidence and missing measured FPS");
    CsvReportWriter.Write(partialCsv, incomplete);
    HtmlReportWriter.Write(partialHtml, incomplete, null);
    var lines = File.ReadAllLines(partialCsv);
    var html = File.ReadAllText(partialHtml);
    Assert(lines.Length == 6 && lines.Skip(1).Select(l => l.Split(',')[10]).SequenceEqual(
        new[] { "未测试", "已跳过", "未判定", "不支持", "支持" }) && lines.Skip(1).Take(3).All(l => l.Split(',')[11] == ""),
        "Partial CSV differentiates pending, cancelled, error, unsupported and supported");
    Assert(lines[0].Contains("GPU完整型号,GPU Device ID,CPU型号,操作系统版本,程序版本,构建编号,供电状态,测试开始时间,测试结束时间") &&
        lines[5].Contains("GPU Test,0x007B,\"Test, CPU\",Test OS,") && lines[5].Contains(BenchmarkSessionReport.BuildId) &&
        lines[5].Contains(incomplete.Rows[^1].RunContext!.StartedAt.ToString("O")) &&
        !lines[1].Contains(incomplete.Rows[^1].RunContext!.StartedAt.ToString("O")),
        "Basic CSV records escaped metadata and only timestamps attempted cells");
    Assert(html.Contains("未测试") && html.Contains("已跳过") && html.Contains("0x007B") &&
        html.Contains("供电状态") && html.Contains(BenchmarkSessionReport.BuildId),
        "HTML shows incomplete states and device provenance");
}

// 7. Real end-to-end FFmpeg software decode + encode smoke test (if ffmpeg available)
if (locator.IsAvailable && !args.Contains("--offline"))
{
    Console.WriteLine($"  [INFO] Running live FFmpeg E2E smoke test ({locator.VersionSummary})...");
    using var powerSvc = new PowerTelemetryService();
    var runner = new BenchmarkRunner(locator, srcMgr, powerSvc);
    var opts = new BenchOptions
    {
        EngineMode = BenchEngineMode.Ffmpeg,
        SpeedTier = BenchSpeedTier.Standard,
        EnablePowerSampling = false,
        Codecs = ["h264"],
        Resolutions = ["720p"],
        Combos = ["420-8"],
        IncludeDecode = true,
        IncludeEncode = true
    };
    var plan = runner.BuildMatrixPlan(swTarget, opts);
    var liveReport = await runner.RunSuiteAsync(swTarget, opts, plan, null, null, null, CancellationToken.None);
    Assert(liveReport.Rows.Count == 2 && liveReport.Rows.All(r => r.Supported && r.Fps is > 0), "Live FFmpeg E2E software H.264 720p steady-state decode+encode passed");

    // 8. Live Windows Native D3D11 + Media Foundation HW MFT E2E test on local physical GPU!
    if (firstHwGpu != null)
    {
        Console.WriteLine($"  [INFO] Running live Native D3D11/MF E2E benchmark on {firstHwGpu.ShortName}...");
        var nativeOpts = new BenchOptions
        {
            EngineMode = BenchEngineMode.NativeD3d11Mf,
            PipelineMode = BenchPipelineMode.GpuOnly,
            SpeedTier = BenchSpeedTier.Standard,
            EnablePowerSampling = false,
            Codecs = ["h264", "hevc", "av1"],
            Resolutions = ["1080p"],
            Combos = ["420-8", "422-10", "444-8", "444-10"],
            IncludeDecode = true,
            IncludeEncode = true
        };
        var nPlan = runner.BuildMatrixPlan(firstHwGpu, nativeOpts);
        var nReport = await runner.RunSuiteAsync(firstHwGpu, nativeOpts, nPlan, null, null, msg => Console.WriteLine("    " + msg), CancellationToken.None);
        bool CapDec(string codec, string combo) =>
            nReport.NativeCapabilities.Any(c => c.CodecKey == codec && c.ResolutionName == "1080p" && c.ComboKey == combo && c.D3d11DecodeSupported);
        bool CapEnc(string codec, string combo) =>
            nReport.NativeCapabilities.Any(c => c.CodecKey == codec && c.ResolutionName == "1080p" && c.ComboKey == combo && c.MfHwEncodeSupported);

        var nDec = nReport.Rows.First(r => r.Direction == CodecDirection.Decode && r.CodecKey == "h264" && r.ComboKey == "420-8");
        var nHevc422_10 = nReport.Rows.First(r => r.Direction == CodecDirection.Decode && r.CodecKey == "hevc" && r.ComboKey == "422-10");
        var nHevc444_8 = nReport.Rows.First(r => r.Direction == CodecDirection.Decode && r.CodecKey == "hevc" && r.ComboKey == "444-8");
        var nHevc444_10 = nReport.Rows.First(r => r.Direction == CodecDirection.Decode && r.CodecKey == "hevc" && r.ComboKey == "444-10");
        var nEncH264 = nReport.Rows.First(r => r.Direction == CodecDirection.Encode && r.CodecKey == "h264" && r.ComboKey == "420-8");
        var nEncAv1 = nReport.Rows.First(r => r.Direction == CodecDirection.Encode && r.CodecKey == "av1" && r.ComboKey == "420-8");
        Assert(nDec.Supported && nDec.Fps is > 30, $"Live Native D3D11/MF HW Decode H.264 1080p passed ({nDec.Fps:F1} FPS, PSNR={nDec.PsnrDb:F1} dB)");
        if (CapDec("hevc", "422-10"))
            Assert(nHevc422_10.Supported && nHevc422_10.PsnrDb is >= 99.0, $"Live Native D3D11/MF HW Decode HEVC 1080p 10-bit 4:2:2 passed ({nHevc422_10.Fps:F1} FPS, PSNR={nHevc422_10.PsnrDb:F1} dB)");
        else
            Assert(!nHevc422_10.Supported, $"Live Native D3D11/MF HW Decode HEVC 1080p 10-bit 4:2:2 properly rejected on {firstHwGpu.ShortName}");
        if (CapDec("hevc", "444-8"))
            Assert(nHevc444_8.Supported && nHevc444_8.PsnrDb is >= 99.0, $"Live Native D3D11/MF HW Decode HEVC 1080p 8-bit 4:4:4 (vuyx) passed ({nHevc444_8.Fps:F1} FPS, PSNR={nHevc444_8.PsnrDb:F1} dB)");
        else
            Assert(!nHevc444_8.Supported, $"Live Native D3D11/MF HW Decode HEVC 1080p 8-bit 4:4:4 properly rejected on {firstHwGpu.ShortName}");
        if (CapDec("hevc", "444-10"))
            Assert(nHevc444_10.Supported && nHevc444_10.PsnrDb is >= 99.0, $"Live Native D3D11/MF HW Decode HEVC 1080p 10-bit 4:4:4 passed ({nHevc444_10.Fps:F1} FPS, PSNR={nHevc444_10.PsnrDb:F1} dB)");
        else
            Assert(!nHevc444_10.Supported, $"Live Native D3D11/MF HW Decode HEVC 1080p 10-bit 4:4:4 properly rejected on {firstHwGpu.ShortName}");
        Assert(nEncH264.Supported && nEncH264.Fps is > 30 && nEncH264.PsnrDb is >= 28.0 && nEncH264.BitrateMbps is < 35.0,
            $"Live Native MF HW MFT Encode H.264 1080p passed ({nEncH264.Fps:F1} FPS, {nEncH264.BitrateMbps:F2} Mbps, PSNR={nEncH264.PsnrDb:F1} dB)");
        if (CapEnc("av1", "420-8"))
            Assert(nEncAv1.Supported && nEncAv1.Fps is > 30 && nEncAv1.PsnrDb is >= 28.0,
                $"Live Native MF HW MFT Encode AV1 1080p passed ({nEncAv1.Fps:F1} FPS, {nEncAv1.BitrateMbps:F2} Mbps, PSNR={nEncAv1.PsnrDb:F1} dB)");
        else
            Assert(!nEncAv1.Supported, $"Live Native MF HW MFT Encode AV1 1080p properly rejected on {firstHwGpu.ShortName}");
        Assert(!Directory.EnumerateFiles(srcMgr.RunDir, "*.raw").Any(),
            "Opt 3 live: Native Decode + Encode computed in-memory PSNR with 0 .raw files written to RunDir");

        // Fix 5 check: Native MF Probe must reject HEVC 4:2:2 silent down-conversion on NVIDIA Ada / Ampere / Turing
        if (firstHwGpu.Vendor == GpuVendor.Nvidia && !firstHwGpu.OfficialArch.Contains("Blackwell", StringComparison.OrdinalIgnoreCase))
        {
            var nvHevc422Caps = await nativeEngine.ProbeCapabilitiesAsync(firstHwGpu, ["hevc"], ["1080p"], ["422-8", "422-10"], CancellationToken.None);
            Assert(nvHevc422Caps.All(c => !c.MfHwEncodeSupported),
                $"Native MF Probe rejects HEVC 4:2:2 8/10-bit silent down-conversion on {firstHwGpu.ShortName} ({string.Join("; ", nvHevc422Caps.Select(c => $"{c.ComboKey}:{c.EncodeDetail}"))})");
        }

        // 8B. Live Native D3D11/MF Realtime Multi-Stream + VideoProcessor Render + Multi-Encoder E2E check!
        Console.WriteLine($"  [INFO] Running live Native Realtime Multi-Stream Decode+Encode on {firstHwGpu.ShortName} (dec×{firstHwGpu.DecodeEngineCount}/enc×{firstHwGpu.EncodeEngineCount})...");
        var realNativeOpts = new BenchOptions
        {
            EngineMode = BenchEngineMode.NativeD3d11Mf,
            PipelineMode = BenchPipelineMode.RealtimeCapacity,
            SpeedTier = BenchSpeedTier.Standard,
            TargetStreamFps = 30,
            EnablePowerSampling = true,
            Codecs = ["h264"],
            Resolutions = ["1080p"],
            Combos = ["420-8"],
            IncludeDecode = true,
            IncludeEncode = true
        };
        var realNativePlan = runner.BuildMatrixPlan(firstHwGpu, realNativeOpts);
        var realNativeRep = await runner.RunSuiteAsync(firstHwGpu, realNativeOpts, realNativePlan, null, null, msg => Console.WriteLine("    " + msg), CancellationToken.None);
        var rnDec = realNativeRep.Rows.First(r => r.Direction == CodecDirection.Decode);
        var rnEnc = realNativeRep.Rows.First(r => r.Direction == CodecDirection.Encode);
        Assert(rnDec.Supported && rnDec.SmoothStreamCount is >= 1 && rnDec.CapacityPoints.Any(p => p.Streams == rnDec.SmoothStreamCount && p.Meets(30)),
            $"Live Native Realtime Multi-Stream Decode H.264 1080p passed ({rnDec.ConcurrentStreams} streams, {rnDec.Fps:F1} FPS -> {rnDec.SmoothStreamCount}路@30, GPU={rnDec.PowerAvgW?.ToString("F1") ?? "N/A"}W, Pkg={rnDec.PackagePowerAvgW?.ToString("F1") ?? "N/A"}W)");
        Assert(rnEnc.Supported && rnEnc.SmoothStreamCount is >= 1 && rnEnc.CapacityPoints.Any(p => p.Streams == rnEnc.SmoothStreamCount && p.Meets(30)),
            $"Live Native Realtime Multi-Stream Encode H.264 1080p passed ({rnEnc.ConcurrentStreams} streams, {rnEnc.Fps:F1} FPS [single={nEncH264.Fps:F1} FPS] -> {rnEnc.SmoothStreamCount}路@30, {rnEnc.BitrateMbps:F2} Mbps)");

        // 9. Live FFmpeg Engine hardware decode (incl. 720p & genuine 12-bit verification!) + VRAM zero-copy encode + RealPlayback multi-stream + fail-closed 8K H.264
        var native12Caps = await nativeEngine.ProbeCapabilitiesAsync(firstHwGpu, ["h264", "hevc", "av1"], ["720p"], ["420-12"], CancellationToken.None);
        Assert(native12Caps.Count == 3 && !native12Caps.First(c => c.CodecKey == "h264").D3d11DecodeSupported && !native12Caps.First(c => c.CodecKey == "av1").D3d11DecodeSupported,
            $"Native D3D11 12-bit probe never falsely maps AV1/H.264 12-bit to 8/10-bit profiles on {firstHwGpu.ShortName}");

        // Pick a hardware GPU whose driver is compatible with the installed FFmpeg version (e.g. if FFmpeg 9.x requires NVENC 13.1 on Maxwell, prefer AMD/Intel GPU)
        var ffHwGpu = gpus.Where(g => !g.IsSoftware).FirstOrDefault(g =>
        {
            var probeLoc = new FfmpegLocator();
            probeLoc.LocateForTarget(g);
            return probeLoc.IsCompatibleWithTarget;
        }) ?? firstHwGpu;
        locator.LocateForTarget(ffHwGpu);
        bool ffToolchainCompat = locator.IsCompatibleWithTarget;

        var ffGpuCaps720 = await nativeEngine.ProbeCapabilitiesAsync(ffHwGpu, ["h264", "hevc", "av1"], ["720p"], ["420-8", "444-8", "420-12"], CancellationToken.None);
        bool FfCapDec(string codec, string combo) =>
            ffGpuCaps720.Any(c => c.CodecKey == codec && c.ResolutionName == "720p" && c.ComboKey == combo && c.D3d11DecodeSupported);
        bool FfCapEnc(string codec, string combo) =>
            ffGpuCaps720.Any(c => c.CodecKey == codec && c.ResolutionName == "720p" && c.ComboKey == combo && c.MfHwEncodeSupported);

        var ffHwOpts = new BenchOptions
        {
            EngineMode = BenchEngineMode.Ffmpeg,
            PipelineMode = BenchPipelineMode.GpuOnly,
            SpeedTier = BenchSpeedTier.Standard,
            EnablePowerSampling = false,
            Codecs = ["h264", "hevc", "av1"],
            Resolutions = ["720p"],
            Combos = ["420-8", "444-8", "420-12"],
            IncludeDecode = true,
            IncludeEncode = false
        };
        var ffPlan = runner.BuildMatrixPlan(ffHwGpu, ffHwOpts);
        var ffReport = await runner.RunSuiteAsync(ffHwGpu, ffHwOpts, ffPlan, null, null, msg => Console.WriteLine("    " + msg), CancellationToken.None);
        var ffH264 = ffReport.Rows.First(r => r.CodecKey == "h264" && r.ComboKey == "420-8");
        var ffH264_12 = ffReport.Rows.First(r => r.CodecKey == "h264" && r.ComboKey == "420-12");
        var ffHevc444 = ffReport.Rows.First(r => r.CodecKey == "hevc" && r.ComboKey == "444-8");
        var ffHevc12 = ffReport.Rows.First(r => r.CodecKey == "hevc" && r.ComboKey == "420-12");
        var ffAv1 = ffReport.Rows.First(r => r.CodecKey == "av1" && r.ComboKey == "420-8");
        var ffAv1_12 = ffReport.Rows.First(r => r.CodecKey == "av1" && r.ComboKey == "420-12");
        Assert(ffH264.Supported && ffH264.Fps is > 30 && ffH264.PsnrDb is >= 99.0, $"Live FFmpeg HW Decode H.264 720p 4:2:0 passed on {ffHwGpu.ShortName} ({ffH264.Fps:F1} FPS, PSNR={ffH264.PsnrDb:F1} dB)");
        Assert(ffH264_12.Supported ? ffH264_12.Fps > 0 :
            ffH264_12.State == CellRunState.Error && !string.IsNullOrEmpty(ffH264_12.Note) ||
            ffH264_12.State == CellRunState.Unsupported && !ffH264_12.Note.Contains("缺少"),
            "Live H.264 12-bit missing samples cannot be reported as hardware rejection");
        if (FfCapDec("hevc", "444-8"))
            Assert(ffHevc444.Supported && ffHevc444.PsnrDb is >= 99.0, $"Live FFmpeg HW Decode HEVC 720p 4:4:4 passed ({ffHevc444.Fps:F1} FPS, PSNR={ffHevc444.PsnrDb:F1} dB)");
        else
            Assert(!ffHevc444.Supported, $"Live FFmpeg HW Decode HEVC 720p 4:4:4 properly rejected on {ffHwGpu.ShortName}");
        if (FfCapDec("hevc", "420-12"))
            Assert(ffHevc12.Supported && ffHevc12.Fps is > 30 && ffHevc12.PsnrDb is >= 99.0, $"Live FFmpeg HW Decode HEVC 720p 12-bit 4:2:0 verified lossless ({ffHevc12.Fps:F1} FPS, PSNR={ffHevc12.PsnrDb:F1} dB)");
        else
            Assert(!ffHevc12.Supported, $"Live FFmpeg HW Decode HEVC 720p 12-bit properly rejected on {ffHwGpu.ShortName}");
        if (FfCapDec("av1", "420-8"))
            Assert(ffAv1.Supported && ffAv1.Fps is > 30 && ffAv1.PsnrDb is >= 99.0, $"Live FFmpeg HW Decode AV1 720p 4:2:0 passed on {ffHwGpu.ShortName} ({ffAv1.Fps:F1} FPS, PSNR={ffAv1.PsnrDb:F1} dB)");
        else
            Assert(!ffAv1.Supported, $"Live FFmpeg HW Decode AV1 720p 4:2:0 properly rejected on {ffHwGpu.ShortName}");
        Assert(ffAv1_12.Supported ? ffAv1_12.Fps > 0 && ffAv1_12.PsnrDb >= 99 :
            ffAv1_12.State == CellRunState.Unsupported || ffAv1_12.State == CellRunState.Error && !string.IsNullOrEmpty(ffAv1_12.Note),
            $"Live FFmpeg HW Decode AV1 720p 12-bit reports an evidenced verdict or reason on {ffHwGpu.ShortName} ({ffAv1_12.SupportLabel}: {ffAv1_12.Note})");

        if (ffToolchainCompat && FfCapEnc("hevc", "420-8"))
        {
            // Verify 12-bit HW Encode rejects silent 10-bit/8-bit down-conversion
            var enc12ProbeCell = new BenchCellResult
            {
                Id = "test-enc12-guard", Target = ffHwGpu, EngineMode = BenchEngineMode.Ffmpeg, Direction = CodecDirection.Encode,
                CodecKey = "hevc", CodecTitle = "HEVC", ResolutionName = "720p", Width = 1280, Height = 720,
                ComboKey = "420-12", ChromaLabel = "4:2:0", BitLabel = "12-bit"
            };
            var ffEnc12Engine = new FfmpegCodecEngine(locator, srcMgr);
            await ffEnc12Engine.RunCellAsync(enc12ProbeCell, new BenchOptions { EngineMode = BenchEngineMode.Ffmpeg, PipelineMode = BenchPipelineMode.GpuOnly, SpeedTier = BenchSpeedTier.Standard, EnablePowerSampling = false }, null, _ => { }, CancellationToken.None);
            Assert(enc12ProbeCell.Supported ? CodecCatalog.Combos["420-12"].MatchesProbeFormat(enc12ProbeCell.OutputPixelFormat) :
                enc12ProbeCell.State == CellRunState.Unsupported || enc12ProbeCell.State == CellRunState.Error && !string.IsNullOrEmpty(enc12ProbeCell.Note),
                $"Live FFmpeg HW Encode HEVC 720p 12-bit requires actual 12-bit output on {ffHwGpu.ShortName} ({enc12ProbeCell.SupportLabel}: {enc12ProbeCell.Note})");

            // Fix 1 + Fix 3 + Fix 4 live check: FFmpeg Standard 1080p HEVC 8-bit 4:2:0 encode uses VRAM zero-copy, normalized PSNR >= 34 dB, and invokes scoped power callback
            int scopeOpens = 0;
            int scopeDisposes = 0;
            var vramTestCell = new BenchCellResult
            {
                Id = "test-vram-hevc", Target = ffHwGpu, EngineMode = BenchEngineMode.Ffmpeg, Direction = CodecDirection.Encode,
                CodecKey = "hevc", CodecTitle = "HEVC", ResolutionName = "1080p", Width = 1920, Height = 1080,
                ComboKey = "420-8", ChromaLabel = "4:2:0", BitLabel = "8-bit"
            };
            var ffStdOpts = new BenchOptions
            {
                EngineMode = BenchEngineMode.Ffmpeg,
                PipelineMode = BenchPipelineMode.GpuOnly,
                SpeedTier = BenchSpeedTier.Standard,
                EnablePowerSampling = false
            };
            var ffEngine = new FfmpegCodecEngine(locator, srcMgr);
            await ffEngine.RunCellAsync(vramTestCell, ffStdOpts, null, _ => { }, CancellationToken.None, () =>
            {
                scopeOpens++;
                return new ActionDisposable(() => scopeDisposes++);
            });
            Assert(vramTestCell.Supported && vramTestCell.Note.Contains("显存驻留零拷贝"),
                $"Fix 1 live: FFmpeg HW Encode HEVC 1080p uses true VRAM zero-copy on {ffHwGpu.ShortName} ({vramTestCell.Fps:F1} FPS, {vramTestCell.Note})");
            Assert(vramTestCell.PsnrDb is >= 34.0,
                $"Fix 3 live: Normalized encode PSNR >= 34.0 dB (actual {vramTestCell.PsnrDb:F1} dB)");
            Assert(vramTestCell.BitrateMbps is >= 11.5 and <= 19.5,
                $"Opt 5 live: Steady-state HEVC 1080p bitrate tracks 15.0 Mbps target ({vramTestCell.BitrateMbps:F2} Mbps)");
            Assert(scopeOpens == 1 && scopeDisposes == 1,
                $"Fix 4 live: Steady-state power scope opened once and disposed once (opens={scopeOpens}, disposes={scopeDisposes})");
        }

        // Live FFmpeg Realtime Multi-Stream Decode + Encode verification on ffHwGpu!
        var ffRealOpts = new BenchOptions
        {
            EngineMode = BenchEngineMode.Ffmpeg,
            PipelineMode = BenchPipelineMode.RealtimeCapacity,
            SpeedTier = BenchSpeedTier.Standard,
            TargetStreamFps = 30,
            EnablePowerSampling = true,
            Codecs = ["h264"],
            Resolutions = ["720p"],
            Combos = ["420-8"],
            IncludeDecode = true,
            IncludeEncode = ffToolchainCompat && FfCapEnc("h264", "420-8")
        };
        var ffRealPlan = runner.BuildMatrixPlan(ffHwGpu, ffRealOpts);
        var ffRealRep = await runner.RunSuiteAsync(ffHwGpu, ffRealOpts, ffRealPlan, null, null, msg => Console.WriteLine("    " + msg), CancellationToken.None);
        var ffRealDec = ffRealRep.Rows.First(r => r.Direction == CodecDirection.Decode);
        Assert(ffRealDec.Supported && ffRealDec.SmoothStreamCount is >= 1 && ffRealDec.CapacityPoints.Any(p => p.Streams == ffRealDec.SmoothStreamCount && p.Meets(30)),
            $"Live FFmpeg Realtime Multi-Stream Decode H.264 720p passed on {ffHwGpu.ShortName} ({ffRealDec.ConcurrentStreams} streams, {ffRealDec.Fps:F1} FPS -> {ffRealDec.SmoothStreamCount}路@30)");
        if (ffRealOpts.IncludeEncode)
        {
            var ffRealEnc = ffRealRep.Rows.First(r => r.Direction == CodecDirection.Encode);
            Assert(ffRealEnc.Supported && ffRealEnc.SmoothStreamCount is >= 1 && ffRealEnc.CapacityPoints.Any(p => p.Streams == ffRealEnc.SmoothStreamCount && p.Meets(30)),
                $"Live FFmpeg Realtime Multi-Stream Encode H.264 720p passed on {ffHwGpu.ShortName} ({ffRealEnc.ConcurrentStreams} streams, {ffRealEnc.Fps:F1} FPS -> {ffRealEnc.SmoothStreamCount}路@30)");
        }

        // Opt 2 + Fix 2 live check: Cold-cache PreCheckDecodeCellAsync prunes unsupported formats & 8K H.264 with 0 full-res sources generated
        var h264_8kCaps = await nativeEngine.ProbeCapabilitiesAsync(firstHwGpu, ["h264"], ["8K"], ["420-8"], CancellationToken.None);
        if (h264_8kCaps.Count == 1 && !h264_8kCaps[0].D3d11DecodeSupported)
        {
            string coldDir = Path.Combine(Path.GetTempPath(), $"gpu-codec-cold-prune-{Guid.NewGuid():N}");
            try
            {
                var coldSm = new SourceMediaManager(locator, coldDir);
                var coldRunner = new BenchmarkRunner(locator, coldSm, powerSvc);
                var coldOpts = new BenchOptions
                {
                    EngineMode = BenchEngineMode.Ffmpeg,
                    PipelineMode = BenchPipelineMode.GpuOnly,
                    SpeedTier = BenchSpeedTier.Standard,
                    EnablePowerSampling = false,
                    Codecs = ["h264"],
                    Resolutions = ["8K"],
                    Combos = ["420-8", "444-8"],
                    IncludeDecode = true,
                    IncludeEncode = false
                };
                var coldPlan = coldRunner.BuildMatrixPlan(firstHwGpu, coldOpts);
                var coldRep = await coldRunner.RunSuiteAsync(firstHwGpu, coldOpts, coldPlan, null, null, null, CancellationToken.None);
                var cold8k420 = coldRep.Rows.First(r => r.ComboKey == "420-8");
                var cold8k444 = coldRep.Rows.First(r => r.ComboKey == "444-8");
                bool anyFullResCreated = Directory.EnumerateFiles(coldSm.SrcDir, "src_v6_*_7680x4320_*").Any();
                Assert(!cold8k420.Supported && cold8k420.Note.Contains("拦截回退软解") && !cold8k444.Supported,
                    $"Opt 2 + Fix 2 live: Cold-cache PreCheck pruned 8K H.264 420-8 & 444-8 ({cold8k420.Note})");
                Assert(!anyFullResCreated,
                    "Opt 2 live: Cold-cache PreCheck created 0 full-res 8K source files");
            }
            finally
            {
                try { if (Directory.Exists(coldDir)) Directory.Delete(coldDir, true); } catch { }
            }
        }
    }
}

// LocalMediaProbeService unit checks (ffprobe JSON parsing + DOS path normalization + live handle detection)
{
    string hevcHdrJson = """
    {
      "streams": [{
        "codec_name": "hevc",
        "profile": "Main 10",
        "pix_fmt": "yuv420p10le",
        "width": 3840,
        "height": 2160,
        "avg_frame_rate": "60000/1001",
        "color_transfer": "smpte2084",
        "bit_rate": "18500000"
      }],
      "format": { "bit_rate": "19000000" }
    }
    """;
    var hevcSnap = LocalMediaProbeService.ParseFfprobeJson(hevcHdrJson, @"D:\Videos\demo_hdr.mkv", "Microsoft.Media.Player");
    Assert(hevcSnap.IsLocalFile && hevcSnap.Codec.DisplayLine == "HEVC · 10-bit · 4:2:0 · HDR" &&
           hevcSnap.Width == 3840 && hevcSnap.Height == 2160 && Math.Abs(hevcSnap.Fps - 59.94) < 0.05 &&
           hevcSnap.BitrateText == "18.5 Mbps" && hevcSnap.PageTitle == "demo_hdr.mkv",
        $"LocalMediaProbeService parses HEVC 10-bit 4:2:0 HDR 4K60 ({hevcSnap.Codec.DisplayLine} | {hevcSnap.ResolutionFpsText})");

    string av1Json = """
    {
      "streams": [{
        "codec_name": "av1",
        "pix_fmt": "yuv422p10le",
        "width": 1920,
        "height": 1080,
        "avg_frame_rate": "24/1",
        "bits_per_raw_sample": "10"
      }],
      "format": { "bit_rate": "4200000" }
    }
    """;
    var av1Snap = LocalMediaProbeService.ParseFfprobeJson(av1Json, @"C:\clip.mp4", "PotPlayerMini64");
    Assert(av1Snap.Codec.DisplayLine == "AV1 · 10-bit · 4:2:2" && av1Snap.BitrateText == "4.2 Mbps",
        $"LocalMediaProbeService parses AV1 10-bit 4:2:2 ({av1Snap.Codec.DisplayLine})");

    Assert(LocalMediaProbeService.NormalizeDosPath(@"\\?\C:\Users\test\a.mp4") == @"C:\Users\test\a.mp4" &&
           LocalMediaProbeService.NormalizeDosPath(@"\\?\UNC\nas\share\b.mkv") == @"\\nas\share\b.mkv",
        "LocalMediaProbeService.NormalizeDosPath strips \\\\?\\ and \\\\?\\UNC\\ prefixes");

    // Live handle detection check: open a temporary .mp4 file in our own process and verify LocalMediaProbeService detects it
    if (LocalMediaProbeService.CanEnumerateKernelHandles())
    {
        string tmpVid = Path.Combine(Path.GetTempPath(), $"gpu_codec_probe_test_{Guid.NewGuid():N}.mp4");
        try
        {
            File.WriteAllBytes(tmpVid, new byte[256]);
            using var fs = new FileStream(tmpVid, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var probeSvc = new LocalMediaProbeService(new FfmpegLocator());
            var candidates = new List<(int, string)> { (Environment.ProcessId, "TestPlayer") };
            StreamVideoSnapshot? detected = null;
            for (int i = 0; i < 45 && detected == null; i++)
            {
                detected = probeSvc.GetOrRefreshLocalVideo(candidates);
                if (detected == null) await Task.Delay(100);
            }
            Assert(detected != null && detected.IsLocalFile && detected.PageTitle == Path.GetFileName(tmpVid),
                $"LocalMediaProbeService live handle detection found open .mp4 file ({detected?.PageTitle ?? "null"})");
        }
        finally
        {
            try { if (File.Exists(tmpVid)) File.Delete(tmpVid); } catch { }
        }
    }
    else
    {
        Console.WriteLine("  [INFO] Skipped live NtQuerySystemInformation handle scan inside restricted sandbox token.");
    }
}

// OsdSessionRecorder unit check (dual GPU+CPU power CSV + SVG HTML export)
{
    string recDir = Path.Combine(Path.GetTempPath(), $"gpu_codec_osd_rec_{Guid.NewGuid():N}");
    try
    {
        var rec = new OsdSessionRecorder();
        rec.Start();
        var localVid = new StreamVideoSnapshot(
            DateTime.UtcNow, "Microsoft.Media.Player", "test_4k.mkv", "hevc",
            new ParsedCodecSpec("HEVC", "10-bit", "4:2:0", true, "hevc"),
            3840, 2160, 60, false, true, IsLocalFile: true, BitrateText: "20 Mbps");
        rec.Append(new OsdDisplaySnapshot(
            OsdDecodeMode.HardwareDecode, "RTX 5090", "解码显卡功耗", true, 32.5, "NVML",
            45.0, 0, 12.0, "活跃进程 · 硬解: Microsoft.Media.Player", localVid, true,
            GpuName: "RTX 5090", GpuPowerWatts: 32.5, CpuName: "Ryzen 7 9800X3D", CpuPowerWatts: 24.1));
        await Task.Delay(50);
        rec.Append(new OsdDisplaySnapshot(
            OsdDecodeMode.SoftwareDecode, "Ryzen 7 9800X3D", "CPU封装功耗", true, 48.2, "Windows Energy Meter",
            0, 0, 30.0, "本地播放器软解 · Microsoft.Media.Player", localVid, true,
            GpuName: "GTX TITAN X", GpuPowerWatts: 58.0, CpuName: "Ryzen 7 9800X3D", CpuPowerWatts: 48.2));
        var osdExported = rec.StopAndExport(recDir);
        Assert(osdExported != null && osdExported.SampleCount == 2 &&
               File.Exists(osdExported.CsvPath) && File.Exists(osdExported.HtmlPath),
            "OsdSessionRecorder exports CSV and HTML report with dual GPU+CPU power");
        string osdCsvText = File.ReadAllText(osdExported!.CsvPath);
        string osdHtmlText = File.ReadAllText(osdExported.HtmlPath);
        Assert(osdCsvText.Contains("GPU功耗(W)") && osdCsvText.Contains("CPU封装功耗(W)") &&
               osdCsvText.Contains("32.50") && osdCsvText.Contains("48.20") && osdCsvText.Contains("test_4k.mkv"),
            "OsdSessionRecorder CSV includes GPU+CPU power, modes, and local video filename");
        Assert(osdHtmlText.Contains("<svg") && osdHtmlText.Contains("GPU 功耗") && osdHtmlText.Contains("CPU 封装功耗"),
            "OsdSessionRecorder HTML embeds SVG power and utilization timeline charts");
    }
    finally
    {
        try { if (Directory.Exists(recDir)) Directory.Delete(recDir, true); } catch { }
    }
}

Console.WriteLine($"=== Done: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;

sealed class ActionDisposable(Action onDispose) : IDisposable
{
    public void Dispose() => onDispose();
}
