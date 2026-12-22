using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Hardware;
using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Core.Orchestration;
using GpuCodecCompare.Core.Reporting;

if (args.Length >= 2 && (args[0].Equals("--run", StringComparison.OrdinalIgnoreCase) || args[0] == "--sweep"))
{
    bool isNative = args[1].Equals("native", StringComparison.OrdinalIgnoreCase);
    string outDir = args.Length >= 3 ? args[2] : Path.Combine(AppContext.BaseDirectory, "results");
    var discovered = GpuDiscoveryService.DiscoverTargets(includeSoftwareFallback: false);
    var gpu = discovered.FirstOrDefault() ?? throw new InvalidOperationException("未检测到物理 GPU");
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
        opts.PipelineMode = BenchPipelineMode.RealPlayback;
        opts.StressTest = args.Contains("--stress");
        if (args.Contains("--60fps")) opts.TargetStreamFps = 60;
        opts.Codecs = ["h264"];
        opts.Resolutions = [args.Length > 3 ? args[3] : "1080p"];
        opts.Combos = ["420-8"];
        opts.IncludeDecode = !args.Contains("--encode-only");
        opts.IncludeEncode = !args.Contains("--decode-only");
    }
    var plan = br.BuildMatrixPlan(gpu, opts);
    Console.WriteLine($"=== {plan.Count}-CELL BENCHMARK: {gpu.FullName} | Engine={opts.EngineMode} ===");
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
Assert(new BenchOptions().PipelineMode == BenchPipelineMode.RealPlayback && new BenchOptions().TargetStreamFps == 30,
    "BenchOptions defaults to RealPlayback (multi-stream + GPU render) with 30 FPS smooth stream baseline");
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
var measuredCell = new BenchCellResult { Supported = true, Fps = 400, Target = arc140vSim };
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
var example = new BenchCellResult { Supported = true, Fps = 500, TargetStreamFps = 30 };
Assert(example.AddCapacityStep(new(1, 80, 80)) && example.AddCapacityStep(new(2, 70, 30)) &&
    !example.AddCapacityStep(new(3, 105, 29.99)) && !example.AddCapacityStep(new(4, 150, 33)),
    "Capacity stops at the first stream below target, even with surplus aggregate FPS");
example.LoadPoints.Add(new(8, 500, 50));
example.FinalizeDerivedMetrics(CodecCatalog.Combos["420-8"], null, 30);
Assert(example.StreamLabel == "2 路" && example.Fps == 500 && example.CapacityPoints.Count == 3,
    "2 streams at 30 FPS are independent of the full-load measurement");
var tooSlow = new BenchCellResult { Supported = true, Fps = 120 };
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
Assert(gpus.Where(g => !g.IsSoftware).All(g => g.DecodeEngineCount >= 1 && g.EncodeEngineCount >= 1),
    "WDDM D3DKMT engine discovery detects >= 1 hardware decode & encode engines on all physical GPUs");

var locator = new FfmpegLocator();
var srcMgr = new SourceMediaManager(locator);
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
var errCell = new BenchCellResult { State = CellRunState.Error, Supported = false };
Assert(errCell.SupportLabel == "异常", "BenchCellResult.SupportLabel distinguishes Error (异常) from Unsupported (不支持)");
Assert(PowerTelemetryService.IsWarmupReason("Intel 能量计数器采样预热中") &&
       PowerTelemetryService.IsWarmupReason("等待 Intel 能量计数器更新") &&
       PowerTelemetryService.IsWarmupReason("Windows Energy Meter 采样预热中") &&
       PowerTelemetryService.IsWarmupReason("等待 Windows Energy Meter 更新") &&
       PowerTelemetryService.IsWarmupReason("等待下一次采样") &&
       !PowerTelemetryService.IsWarmupReason("未找到 NVIDIA 驱动的 NVML 接口"),
    "PowerTelemetryService.IsWarmupReason recognizes Intel IGCL & Windows Energy Meter warmup states");
Assert(FfmpegAutoDownloader.GetDownloadUrls().Count >= 3, "FfmpegAutoDownloader exposes multi-mirror official FFmpeg 8.0 URLs");
Assert(FfmpegAutoDownloader.ParseNvidiaDriverVersion("32.0.15.8278") == 582.78 &&
       FfmpegAutoDownloader.ParseNvidiaDriverVersion("551.86") == 551.86,
    "FfmpegAutoDownloader.ParseNvidiaDriverVersion parses both WDDM registry and standard NVIDIA formats");
Assert(FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = GpuVendor.Nvidia, DriverVersion = "32.0.15.8278" }).Profile.VersionTag == "8.0" &&
       FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = GpuVendor.Nvidia, DriverVersion = "31.0.15.5186" }).Profile.VersionTag == "7.1.1" &&
       FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = GpuVendor.Nvidia, DriverVersion = "31.0.15.3623" }).Profile.VersionTag == "6.1.1" &&
       FfmpegAutoDownloader.RecommendForTarget(new GpuTargetInfo { Vendor = GpuVendor.Nvidia, DriverVersion = "30.0.14.7414" }).Profile.VersionTag == "5.1.2",
    "FfmpegAutoDownloader.RecommendForTarget maps NVIDIA driver versions to compatible FFmpeg profiles");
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
Assert(htmlText.Contains("99.9 dB"), "HTML report includes 99.9 dB = ∞ legend");
int embeddedImgCount = System.Text.RegularExpressions.Regex.Matches(htmlText, @"<img\s+[^>]*src=""data:image/png;base64,").Count;
Assert(embeddedImgCount == 1, $"HTML report embeds exactly 1 unified merged dashboard chart image (actual={embeddedImgCount})");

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

        // 8B. Live Native D3D11/MF RealPlayback Multi-Stream + VideoProcessor Render + Multi-Encoder E2E check!
        Console.WriteLine($"  [INFO] Running live Native RealPlayback Multi-Stream Decode+Encode on {firstHwGpu.ShortName} (dec×{firstHwGpu.DecodeEngineCount}/enc×{firstHwGpu.EncodeEngineCount})...");
        var realNativeOpts = new BenchOptions
        {
            EngineMode = BenchEngineMode.NativeD3d11Mf,
            PipelineMode = BenchPipelineMode.RealPlayback,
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
        Assert(rnDec.Supported && rnDec.CapacityPoints.Any(p => p.Streams >= 2) && rnDec.Fps == rnDec.LoadPoints.Max(p => p.Fps) && rnDec.Fps is > 30 && rnDec.SmoothStreamCount is >= 1 && rnDec.Note.Contains("路错峰并发"),
            $"Live Native RealPlayback Multi-Stream Decode H.264 1080p passed ({rnDec.ConcurrentStreams} streams, {rnDec.Fps:F1} FPS -> {rnDec.SmoothStreamCount}路@30, GPU={rnDec.PowerAvgW?.ToString("F1") ?? "N/A"}W, Pkg={rnDec.PackagePowerAvgW?.ToString("F1") ?? "N/A"}W)");
        Assert(rnEnc.Supported && rnEnc.CapacityPoints.Any(p => p.Streams >= 2) && rnEnc.Fps == rnEnc.LoadPoints.Max(p => p.Fps) && rnEnc.Fps is > 30 && rnEnc.SmoothStreamCount is >= 1 && rnEnc.Note.Contains("路并发动态上传"),
            $"Live Native RealPlayback Multi-Stream Encode H.264 1080p passed ({rnEnc.ConcurrentStreams} streams, {rnEnc.Fps:F1} FPS [single={nEncH264.Fps:F1} FPS] -> {rnEnc.SmoothStreamCount}路@30, {rnEnc.BitrateMbps:F2} Mbps)");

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
        Assert(!ffH264_12.Supported && ffH264_12.State == CellRunState.Unsupported, "Live FFmpeg HW Decode H.264 720p 12-bit cleanly marked Unsupported (not Error)");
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
        Assert(!ffAv1_12.Supported && ffAv1_12.State == CellRunState.Unsupported, $"Live FFmpeg HW Decode AV1 720p 12-bit properly rejected on {ffHwGpu.ShortName} ({ffAv1_12.Note})");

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
            Assert(!enc12ProbeCell.Supported && enc12ProbeCell.State == CellRunState.Unsupported,
                $"Live FFmpeg HW Encode HEVC 720p 12-bit rejects silent 10-bit downgrade on {ffHwGpu.ShortName} ({enc12ProbeCell.Note})");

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

        // Live FFmpeg RealPlayback Multi-Stream Decode + Encode verification on ffHwGpu!
        var ffRealOpts = new BenchOptions
        {
            EngineMode = BenchEngineMode.Ffmpeg,
            PipelineMode = BenchPipelineMode.RealPlayback,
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
        Assert(ffRealDec.Supported && ffRealDec.CapacityPoints.Any(p => p.Streams >= 2) && ffRealDec.Fps == ffRealDec.LoadPoints.Max(p => p.Fps) && ffRealDec.Fps is > 30 && ffRealDec.SmoothStreamCount is >= 1,
            $"Live FFmpeg RealPlayback Multi-Stream Decode H.264 720p passed on {ffHwGpu.ShortName} ({ffRealDec.ConcurrentStreams} streams, {ffRealDec.Fps:F1} FPS -> {ffRealDec.SmoothStreamCount}路@30)");
        if (ffRealOpts.IncludeEncode)
        {
            var ffRealEnc = ffRealRep.Rows.First(r => r.Direction == CodecDirection.Encode);
            Assert(ffRealEnc.Supported && ffRealEnc.CapacityPoints.Any(p => p.Streams >= 2) && ffRealEnc.Fps == ffRealEnc.LoadPoints.Max(p => p.Fps) && ffRealEnc.Fps is > 30 && ffRealEnc.SmoothStreamCount is >= 1,
                $"Live FFmpeg RealPlayback Multi-Stream Encode H.264 720p passed on {ffHwGpu.ShortName} ({ffRealEnc.ConcurrentStreams} streams, {ffRealEnc.Fps:F1} FPS -> {ffRealEnc.SmoothStreamCount}路@30)");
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
