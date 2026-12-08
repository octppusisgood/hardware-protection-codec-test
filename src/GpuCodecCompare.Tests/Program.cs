using System.IO.Compression;
using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Hardware;
using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Core.Orchestration;
using GpuCodecCompare.Core.Reporting;

if (args.Length >= 2 && args[0].Equals("--run", StringComparison.OrdinalIgnoreCase))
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
        UniformBitrate = false
    };
    var plan = br.BuildMatrixPlan(gpu, opts);
    Console.WriteLine($"=== FULL 144-CELL BENCHMARK: {gpu.FullName} | Engine={opts.EngineMode} ===");
    var rep = await br.RunSuiteAsync(gpu, opts, plan, null, null, msg => Console.WriteLine(msg), CancellationToken.None);
    var exp = ReportExportService.ExportAll(outDir, rep);
    Console.WriteLine($"EXPORTED_CSV={exp.CsvPath}");
    Console.WriteLine($"EXPORTED_HTML={exp.HtmlPath}");
    Console.WriteLine($"EXPORTED_XLSX={exp.XlsxPath}");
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
string d3d11SilentSwFallbackStderr =
    "[D3D11VA @ 000001] Using device 1002:15bf (AMD Radeon 780M Graphics).\n" +
    "Stream mapping:\n  Stream #0:0 -> #0:0 (h264 (native) -> wrapped_avframe (native))\n" +
    "Output #0, null, to 'pipe:':\n  Stream #0:0(und): Video: wrapped_avframe, yuv420p10le(progressive), 640x360";
Assert(FfmpegCodecEngine.TestDecodeSwFallback(d3d11SilentSwFallbackStderr, expectHwSurface: true), "TestDecodeSwFallback catches silent D3D11VA CPU fallback despite D3D11VA device header");
string d3d11GenuineHwStderr =
    "[D3D11VA @ 000001] Using device 1002:15bf (AMD Radeon 780M Graphics).\n" +
    "Stream mapping:\n  Stream #0:0 -> #0:0 (h264 (native) -> wrapped_avframe (native))\n" +
    "Output #0, null, to 'pipe:':\n  Stream #0:0(und): Video: wrapped_avframe, d3d11(progressive), 640x360";
Assert(!FfmpegCodecEngine.TestDecodeSwFallback(d3d11GenuineHwStderr, expectHwSurface: true), "TestDecodeSwFallback accepts genuine D3D11VA d3d11 hardware surface output");

// 4. Source Bitrate Spec lengths (1800 / 960 / 360)
Assert(SourceMediaManager.GetSourceBitrateSpec(1920, 1080).TargetFrames == 1800, "1080p single-file target frames = 1800");
Assert(SourceMediaManager.GetSourceBitrateSpec(3840, 2160).TargetFrames == 960, "4K single-file target frames = 960");
Assert(SourceMediaManager.GetSourceBitrateSpec(7680, 4320).TargetFrames == 360, "8K single-file target frames = 360");

// 5. Native DLL P/Invoke smoke test & GPU discovery + live D3D11/MF probe
var gpus = GpuDiscoveryService.DiscoverTargets(includeSoftwareFallback: true);
Console.WriteLine($"  [INFO] Discovered targets ({gpus.Count}): {string.Join(", ", gpus.Select(g => $"{g.FullName} [{g.PciBadge}]"))}");
Assert(gpus.Any(g => g.IsSoftware), "GPU discovery includes CPU software target");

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
    new() { Id = "dec1", Target = swTarget, EngineMode = BenchEngineMode.NativeD3d11Mf, Direction = CodecDirection.Decode, CodecKey = "h264", CodecTitle = "H.264", ResolutionName = "1080p", Width = 1920, Height = 1080, ComboKey = "420-8", ChromaLabel = "4:2:0", BitLabel = "8-bit", ToolName = "H.264 (H264_VLD_NOFGT)", Supported = true, State = CellRunState.Supported, Frames = 1200, ElapsedSeconds = 2.0, Fps = 600.0, PsnrDb = 99.9, Note = "原生D3D11/MF·显存零拷回" },
    new() { Id = "enc1", Target = swTarget, EngineMode = BenchEngineMode.NativeD3d11Mf, Direction = CodecDirection.Encode, CodecKey = "h264", CodecTitle = "H.264", ResolutionName = "1080p", Width = 1920, Height = 1080, ComboKey = "420-8", ChromaLabel = "4:2:0", BitLabel = "8-bit", ToolName = "H.264 HW MFT", Supported = true, State = CellRunState.Supported, Frames = 900, ElapsedSeconds = 2.0, Fps = 450.0, BitrateMbps = 15.2, PsnrDb = 39.1, Note = "原生MF硬件MFT·显存驻留零拷贝" }
};
foreach (var r in syntheticRows) r.FinalizeDerivedMetrics(CodecCatalog.Combos[r.ComboKey], null);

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
Assert(FfmpegAutoDownloader.GetDownloadUrls().Count >= 3, "FfmpegAutoDownloader exposes multi-mirror official FFmpeg 8.0 URLs");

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
Assert(File.Exists(exported.CsvPath), "CSV report exported");
Assert(File.Exists(exported.HtmlPath), "HTML report exported");
Assert(File.Exists(exported.XlsxPath), "XLSX report exported");
Assert(exported.PngPaths.Count == 3, "PNG exporter generated Matrix Table PNG + 2 FPS charts (skipped empty power charts)");
Assert(exported.PngPaths.Any(p => p.EndsWith("-结果矩阵图.png", StringComparison.OrdinalIgnoreCase) && File.Exists(p) && new FileInfo(p).Length > 4096),
    "Matrix Table PNG (结果矩阵图.png) exported cleanly");

string htmlText = File.ReadAllText(exported.HtmlPath);
Assert(!htmlText.Contains("均值功耗(W)"), "HTML report hides empty power columns when no power readings exist");
Assert(htmlText.Contains("99.9 dB"), "HTML report includes 99.9 dB = ∞ legend");

using (var zip = ZipFile.OpenRead(exported.XlsxPath))
{
    var chartEntries = zip.Entries.Where(e => e.FullName.StartsWith("xl/charts/chart")).ToList();
    Assert(chartEntries.Count == 2, "XLSX workbook contains exactly 2 native Excel charts (skipped empty power charts)");
    using var sr = new StreamReader(chartEntries[0].Open());
    string chartXml = sr.ReadToEnd();
    Assert(chartXml.Contains("$A$4:$A$4") && chartXml.Contains("$B$4:$B$4"), "XLSX chart row formula points to exact data rows");
}

// 7. Real end-to-end FFmpeg software decode + encode smoke test (if ffmpeg available)
if (locator.IsAvailable)
{
    Console.WriteLine($"  [INFO] Running live FFmpeg E2E smoke test ({locator.VersionSummary})...");
    using var powerSvc = new PowerTelemetryService();
    var runner = new BenchmarkRunner(locator, srcMgr, powerSvc);
    var opts = new BenchOptions
    {
        EngineMode = BenchEngineMode.Ffmpeg,
        SpeedTier = BenchSpeedTier.Quick,
        EnablePowerSampling = false,
        Codecs = ["h264"],
        Resolutions = ["1080p"],
        Combos = ["420-8"],
        IncludeDecode = true,
        IncludeEncode = true
    };
    var plan = runner.BuildMatrixPlan(swTarget, opts);
    var liveReport = await runner.RunSuiteAsync(swTarget, opts, plan, null, null, null, CancellationToken.None);
    Assert(liveReport.Rows.Count == 2 && liveReport.Rows.All(r => r.Supported), "Live FFmpeg E2E software H.264 1080p decode+encode passed");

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
        var nDec = nReport.Rows.First(r => r.Direction == CodecDirection.Decode && r.CodecKey == "h264" && r.ComboKey == "420-8");
        var nHevc422_10 = nReport.Rows.First(r => r.Direction == CodecDirection.Decode && r.CodecKey == "hevc" && r.ComboKey == "422-10");
        var nHevc444_8 = nReport.Rows.First(r => r.Direction == CodecDirection.Decode && r.CodecKey == "hevc" && r.ComboKey == "444-8");
        var nHevc444_10 = nReport.Rows.First(r => r.Direction == CodecDirection.Decode && r.CodecKey == "hevc" && r.ComboKey == "444-10");
        var nEncH264 = nReport.Rows.First(r => r.Direction == CodecDirection.Encode && r.CodecKey == "h264" && r.ComboKey == "420-8");
        var nEncAv1 = nReport.Rows.First(r => r.Direction == CodecDirection.Encode && r.CodecKey == "av1" && r.ComboKey == "420-8");
        Assert(nDec.Supported && nDec.Fps is > 30, $"Live Native D3D11/MF HW Decode H.264 1080p passed ({nDec.Fps:F1} FPS, PSNR={nDec.PsnrDb:F1} dB)");
        Assert(nHevc422_10.Supported && nHevc422_10.PsnrDb is >= 99.0, $"Live Native D3D11/MF HW Decode HEVC 1080p 10-bit 4:2:2 passed ({nHevc422_10.Fps:F1} FPS, PSNR={nHevc422_10.PsnrDb:F1} dB)");
        Assert(nHevc444_8.Supported && nHevc444_8.PsnrDb is >= 99.0, $"Live Native D3D11/MF HW Decode HEVC 1080p 8-bit 4:4:4 (vuyx) passed ({nHevc444_8.Fps:F1} FPS, PSNR={nHevc444_8.PsnrDb:F1} dB)");
        Assert(nHevc444_10.Supported && nHevc444_10.PsnrDb is >= 99.0, $"Live Native D3D11/MF HW Decode HEVC 1080p 10-bit 4:4:4 passed ({nHevc444_10.Fps:F1} FPS, PSNR={nHevc444_10.PsnrDb:F1} dB)");
        Assert(nEncH264.Supported && nEncH264.Fps is > 30 && nEncH264.PsnrDb is >= 28.0 && nEncH264.BitrateMbps is < 35.0,
            $"Live Native MF HW MFT Encode H.264 1080p passed ({nEncH264.Fps:F1} FPS, {nEncH264.BitrateMbps:F2} Mbps, PSNR={nEncH264.PsnrDb:F1} dB)");
        Assert(nEncAv1.Supported && nEncAv1.Fps is > 30 && nEncAv1.PsnrDb is >= 28.0,
            $"Live Native MF HW MFT Encode AV1 1080p passed ({nEncAv1.Fps:F1} FPS, {nEncAv1.BitrateMbps:F2} Mbps, PSNR={nEncAv1.PsnrDb:F1} dB)");

        // 9. Live FFmpeg Engine hardware decode E2E verification (catches QSV hwdownload PSNR bugs!)
        var ffHwOpts = new BenchOptions
        {
            EngineMode = BenchEngineMode.Ffmpeg,
            PipelineMode = BenchPipelineMode.GpuOnly,
            SpeedTier = BenchSpeedTier.Quick,
            EnablePowerSampling = false,
            Codecs = ["h264", "hevc", "av1"],
            Resolutions = ["1080p"],
            Combos = ["420-8", "444-8"],
            IncludeDecode = true,
            IncludeEncode = false
        };
        var ffPlan = runner.BuildMatrixPlan(firstHwGpu, ffHwOpts);
        var ffReport = await runner.RunSuiteAsync(firstHwGpu, ffHwOpts, ffPlan, null, null, msg => Console.WriteLine("    " + msg), CancellationToken.None);
        var ffH264 = ffReport.Rows.First(r => r.CodecKey == "h264" && r.ComboKey == "420-8");
        var ffHevc444 = ffReport.Rows.First(r => r.CodecKey == "hevc" && r.ComboKey == "444-8");
        var ffAv1 = ffReport.Rows.First(r => r.CodecKey == "av1" && r.ComboKey == "420-8");
        Assert(ffH264.Supported && ffH264.PsnrDb is >= 99.0, $"Live FFmpeg HW Decode H.264 1080p 4:2:0 passed (PSNR={ffH264.PsnrDb:F1} dB)");
        Assert(ffHevc444.Supported && ffHevc444.PsnrDb is >= 99.0, $"Live FFmpeg HW Decode HEVC 1080p 4:4:4 passed (PSNR={ffHevc444.PsnrDb:F1} dB)");
        Assert(ffAv1.Supported && ffAv1.PsnrDb is >= 99.0, $"Live FFmpeg HW Decode AV1 1080p 4:2:0 passed (PSNR={ffAv1.PsnrDb:F1} dB)");
    }
}

Console.WriteLine($"=== Done: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;
