namespace GpuCodecCompare.Core.Models;

public enum GpuVendor
{
    Unknown,
    Nvidia,
    Intel,
    Amd,
    Meta,
    Software
}

public enum BenchEngineMode
{
    Ffmpeg,
    NativeD3d11Mf
}

public enum BenchPipelineMode
{
    RealPlayback,
    GpuOnly,
    Platform
}

public enum BenchSpeedTier
{
    Standard,
    Precision
}

public enum CodecDirection
{
    Decode,
    Encode
}

public enum CellRunState
{
    Pending,
    Running,
    Supported,
    Unsupported,
    Skipped,
    Error
}

public sealed record CodecDescriptor(
    string Key,
    string DisplayName,
    string NvDecoder,
    string NvLegacyDecoder,
    string IntelDecoder,
    string D3d11Decoder,
    string SwDecoder,
    string NvEncoder,
    string IntelEncoder,
    string AmdEncoder,
    string SwEncoder,
    string SwQualityStyle,
    string ContainerExt);

public sealed record PixelCombo(
    string Key,
    string ChromaKey,
    string ChromaLabel,
    int BitDepth,
    string FfmpegPixFmt,
    string[] AcceptedProbeFormats)
{
    public string DisplayName => $"{ChromaLabel} {BitDepth}-bit";
    public string BitLabel => $"{BitDepth}-bit";

    public double RawBytesPerPixel
    {
        get
        {
            double chromaFactor = ChromaKey switch
            {
                "444" => 3.0,
                "422" => 2.0,
                _ => 1.5
            };
            return chromaFactor * (Math.Max(8, BitDepth) / 8.0);
        }
    }

    public bool MatchesProbeFormat(string? realPixFmt)
    {
        if (string.IsNullOrWhiteSpace(realPixFmt)) return false;
        return AcceptedProbeFormats.Any(f => string.Equals(f, realPixFmt.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record ResolutionSpec(string Name, int Width, int Height, int Rank)
{
    public double Megapixels => (Width * (double)Height) / 1_000_000.0;
}

public sealed class GpuTargetInfo
{
    public string Key { get; init; } = "";
    public string FullName { get; init; } = "";
    public string ShortName { get; init; } = "";
    public GpuVendor Vendor { get; init; } = GpuVendor.Unknown;
    public string VendorKey => Vendor switch
    {
        GpuVendor.Nvidia => "nv",
        GpuVendor.Intel => "intel",
        GpuVendor.Amd => "amd",
        GpuVendor.Meta => "meta",
        GpuVendor.Software => "sw",
        _ => "other"
    };
    public bool IsSoftware => Vendor == GpuVendor.Software;
    public string PnpDeviceId { get; init; } = "";
    public int DxgiIndex { get; init; } = -1;
    public int NvIndex { get; init; } = -1;
    public int DeviceId { get; init; }
    public long VideoMemoryBytes { get; init; }
    public int PciBus { get; init; } = -1;
    public int PciSlot { get; init; } = -1;
    public int PciFunction { get; init; } = -1;
    public uint LuidLow { get; init; }
    public int LuidHigh { get; init; }
    public string LuidString { get; init; } = "";
    public string DriverVersion { get; init; } = "";
    public string OfficialArch { get; init; } = "";
    public int DecodeEngineCount { get; init; } = 1;
    public int EncodeEngineCount { get; init; } = 1;
    public int VideoProcessingEngineCount { get; init; }

    public int GetEngineCount(CodecDirection direction) =>
        IsSoftware ? 0 : (direction == CodecDirection.Decode ? Math.Max(1, DecodeEngineCount) : Math.Max(1, EncodeEngineCount));

    public bool IsLikelyIntegrated
    {
        get
        {
            if (IsSoftware) return false;
            if (Vendor == GpuVendor.Intel && PciBus == 0 && PciSlot == 2 && PciFunction == 0) return true;
            if (VideoMemoryBytes > 0 && VideoMemoryBytes <= 2_600_000_000L && Vendor is GpuVendor.Intel or GpuVendor.Amd) return true;
            if (FullName.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ||
                FullName.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(FullName, @"\b(7[468]0M|8[689]0M|Arc\(TM\)\s*1[34]0V|Arc\s*1[34]0V|Iris|UHD\s*Graphics)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return true;
            return false;
        }
    }

    public string PciBadge
    {
        get
        {
            if (IsSoftware) return "CPU 软件编解码";
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(PnpDeviceId))
            {
                var m = System.Text.RegularExpressions.Regex.Match(PnpDeviceId, @"VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success) parts.Add(m.Value.ToUpperInvariant());
            }
            if (DecodeEngineCount > 1 || EncodeEngineCount > 1)
            {
                parts.Add($"{DecodeEngineCount}解/{EncodeEngineCount}编");
            }
            if (VideoMemoryBytes > 0)
            {
                double gb = VideoMemoryBytes / (1024.0 * 1024.0 * 1024.0);
                parts.Add(gb >= 1.0 ? $"{gb:0.#} GB VRAM" : $"{VideoMemoryBytes / (1024.0 * 1024.0):0} MB VRAM");
            }
            if (DxgiIndex >= 0) parts.Add($"DXGI #{DxgiIndex}");
            return string.Join(" · ", parts);
        }
    }
}

public sealed class BenchOptions
{
    public BenchEngineMode EngineMode { get; set; } = BenchEngineMode.Ffmpeg;
    public BenchPipelineMode PipelineMode { get; set; } = BenchPipelineMode.RealPlayback;
    public BenchSpeedTier SpeedTier { get; set; } = BenchSpeedTier.Standard;
    public bool UniformBitrate { get; set; } = true;
    public bool EnablePowerSampling { get; set; } = true;
    public string Preset { get; set; } = "p4";
    public int Quality { get; set; } = 23;
    public int SourceFps { get; set; } = 30;
    public int TargetStreamFps { get; set; } = 30;
    public List<string> Codecs { get; set; } = ["h264", "hevc", "vp9", "av1"];
    public List<string> Resolutions { get; set; } = ["720p", "1080p", "4K", "8K"];
    public List<string> Combos { get; set; } = ["420-8", "420-10", "420-12", "422-8", "422-10", "422-12", "444-8", "444-10", "444-12"];
    public bool IncludeDecode { get; set; } = true;
    public bool IncludeEncode { get; set; } = true;

    public double WarmupDurationSeconds => PipelineMode == BenchPipelineMode.RealPlayback
        ? (SpeedTier == BenchSpeedTier.Precision ? 4.0 : 3.2)
        : 1.5;

    public double BenchDurationSeconds => SpeedTier switch
    {
        BenchSpeedTier.Precision => 5.0,
        _ => PipelineMode == BenchPipelineMode.RealPlayback ? 2.5 : 2.0
    };

    public int ResolveConcurrentStreams(GpuTargetInfo target, CodecDirection direction, int width, int height)
    {
        if (PipelineMode != BenchPipelineMode.RealPlayback || target.IsSoftware)
            return 1;

        int hwEngines = Math.Max(1, target.GetEngineCount(direction));
        bool is8k = width >= 7680 || height >= 4320;
        bool lowDedicatedVram = !target.IsLikelyIntegrated && target.VideoMemoryBytes > 512_000_000L && target.VideoMemoryBytes <= 4_600_000_000L;

        if (direction == CodecDirection.Decode)
        {
            if (is8k)
                return lowDedicatedVram ? 2 : Math.Clamp(Math.Max(4, hwEngines * 2), 2, 4);
            return Math.Clamp(Math.Max(4, hwEngines * 2), 4, 6);
        }
        else
        {
            // Stay safely within consumer GeForce NVENC concurrent session limits while saturating 1/2/3+ HW encoders
            if (is8k)
                return lowDedicatedVram ? 1 : Math.Clamp(Math.Max(2, hwEngines), 2, 3);
            return Math.Clamp(Math.Max(2, hwEngines), 2, 4);
        }
    }

    public string PipelineModeLabel => PipelineMode switch
    {
        BenchPipelineMode.RealPlayback => $"真实多流场景 (多路并发压满多编解码器 + GPU缩放渲染合成 · {TargetStreamFps}帧流畅度基准)",
        BenchPipelineMode.Platform => "单流平台回传 (全分辨率CPU喂帧 + 解码回传内存)",
        _ => "单流纯显卡 (单引擎显存驻留零拷贝喂帧 + 硬解零拷回)"
    };

    public string SpeedTierLabel => SpeedTier switch
    {
        BenchSpeedTier.Precision => "精准跑分 (稳态 5 秒/格)",
        _ => "标准跑分 (稳态 2 秒/格)"
    };

    public string EngineModeLabel => EngineMode == BenchEngineMode.NativeD3d11Mf
        ? "Windows 原生引擎 (D3D11 Video + Media Foundation 硬件 MFT)"
        : "FFmpeg 引擎 (NVDEC/NVENC · QSV · D3D11VA/AMF)";
}

public sealed class BenchCellResult
{
    public string Id { get; init; } = "";
    public GpuTargetInfo Target { get; init; } = new();
    public BenchEngineMode EngineMode { get; init; }
    public CodecDirection Direction { get; init; }
    public string DirectionLabel => Direction == CodecDirection.Decode ? "解码" : "编码";
    public string CodecKey { get; init; } = "";
    public string CodecTitle { get; init; } = "";
    public string ResolutionName { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public string ComboKey { get; init; } = "420-8";
    public string ChromaLabel { get; init; } = "4:2:0";
    public string BitLabel { get; init; } = "8-bit";
    public string ToolName { get; set; } = "";
    public string OfficialStatus { get; init; } = "";

    public CellRunState State { get; set; } = CellRunState.Pending;
    public bool Supported { get; set; }
    public string SupportLabel => State == CellRunState.Error ? "异常" : (Supported ? "支持" : "不支持");
    public string InferredBy { get; set; } = "";

    public int Frames { get; set; }
    public double ElapsedSeconds { get; set; }
    public double? Fps { get; set; }
    public int HwEngineCount { get; set; }
    public int ConcurrentStreams { get; set; } = 1;
    public int TargetStreamFps { get; set; } = 30;
    public int? SmoothStreamCount { get; set; }
    public BenchPipelineMode PipelineMode { get; set; } = BenchPipelineMode.RealPlayback;
    public double? MegapixelsPerSec { get; set; }
    public double? WeightedBandwidthMBps { get; set; }
    public double? BitrateMbps { get; set; }
    public double? PsnrDb { get; set; }

    public List<double> PowerSamples { get; } = [];
    public List<double> PackagePowerSamples { get; } = [];
    public double? PowerAvgW { get; set; }
    public double? PowerMaxW { get; set; }
    public double? PowerIdleW { get; set; }
    public double? PowerNetW { get; set; }
    public double? PackagePowerAvgW { get; set; }
    public double? PackagePowerMaxW { get; set; }
    public double? EfficiencyFpsPerW { get; set; }
    public string PowerSource { get; set; } = "";
    public string Note { get; set; } = "";

    public bool HasSharedPackageWall =>
        Target.IsLikelyIntegrated ||
        PowerSource.Contains("Energy Meter", StringComparison.OrdinalIgnoreCase) ||
        PowerSource.Contains("核显", StringComparison.OrdinalIgnoreCase) ||
        PowerSource.Contains("SoC", StringComparison.OrdinalIgnoreCase) ||
        PowerSource.Contains("APU", StringComparison.OrdinalIgnoreCase);

    public static int ComputeSmoothStreamCount(double fps, int targetStreamFps)
    {
        if (fps <= 0 || double.IsNaN(fps) || double.IsInfinity(fps)) return 0;
        int target = Math.Max(1, targetStreamFps);
        // 1st stream requires >= 98% of target FPS; 2+ concurrent streams allow 4% frame-pacing jitter headroom (e.g. 31.2 FPS/stream for 30fps)
        if (fps < target * 0.98) return 0;
        int multi = (int)Math.Floor(fps / (target * 1.04));
        return Math.Max(1, multi);
    }

    public void RecalculateSmoothStreams(int targetStreamFps)
    {
        TargetStreamFps = Math.Max(1, targetStreamFps);
        SmoothStreamCount = (Supported && Fps is > 0)
            ? ComputeSmoothStreamCount(Fps.Value, TargetStreamFps)
            : null;
    }

    public void FinalizeDerivedMetrics(PixelCombo combo, double? idleWatts, int targetStreamFps = 0)
    {
        if (targetStreamFps > 0) TargetStreamFps = targetStreamFps;
        if (HwEngineCount <= 0 && !Target.IsSoftware)
            HwEngineCount = Target.GetEngineCount(Direction);

        if (!Supported)
        {
            Frames = 0;
            ElapsedSeconds = 0;
            Fps = null;
            SmoothStreamCount = null;
            MegapixelsPerSec = null;
            WeightedBandwidthMBps = null;
            BitrateMbps = null;
            PowerSamples.Clear();
            PackagePowerSamples.Clear();
            PowerAvgW = null;
            PowerMaxW = null;
            PowerIdleW = null;
            PowerNetW = null;
            PackagePowerAvgW = null;
            PackagePowerMaxW = null;
            EfficiencyFpsPerW = null;
            return;
        }

        if (Fps is > 0)
        {
            SmoothStreamCount = ComputeSmoothStreamCount(Fps.Value, TargetStreamFps);
        }
        else
        {
            SmoothStreamCount = null;
        }

        if (Fps is > 0 && Width > 0 && Height > 0)
        {
            MegapixelsPerSec = Math.Round((Fps.Value * Width * (double)Height) / 1_000_000.0, 1);
            WeightedBandwidthMBps = Math.Round((Fps.Value * Width * (double)Height * combo.RawBytesPerPixel) / 1_000_000.0, 1);
        }
        else
        {
            MegapixelsPerSec = null;
            WeightedBandwidthMBps = null;
        }

        if (PowerSamples.Count > 0)
        {
            double avgW = ComputeTrimmedAverage(PowerSamples);
            double maxW = PowerSamples.Max();
            PowerAvgW = avgW < 1.0 ? Math.Round(avgW, 2) : Math.Round(avgW, 1);
            PowerMaxW = maxW < 1.0 ? Math.Round(maxW, 2) : Math.Round(maxW, 1);
            if (idleWatts.HasValue)
            {
                PowerIdleW = idleWatts.Value;
                PowerNetW = Math.Round(PowerAvgW.Value - idleWatts.Value, 1);
            }
            if (Fps is > 0 && PowerAvgW is > 0.05)
            {
                EfficiencyFpsPerW = Math.Round(Fps.Value / PowerAvgW.Value, 2);
            }
        }

        if (PackagePowerSamples.Count > 0)
        {
            double pkgAvg = ComputeTrimmedAverage(PackagePowerSamples);
            double pkgMax = PackagePowerSamples.Max();
            PackagePowerAvgW = pkgAvg < 1.0 ? Math.Round(pkgAvg, 2) : Math.Round(pkgAvg, 1);
            PackagePowerMaxW = pkgMax < 1.0 ? Math.Round(pkgMax, 2) : Math.Round(pkgMax, 1);
        }
    }

    public static double ComputeTrimmedAverage(IReadOnlyList<double> samples)
    {
        if (samples.Count == 0) return 0;
        if (samples.Count < 5) return samples.Average();
        var sorted = samples.OrderBy(v => v).ToArray();
        int trim = Math.Max(1, sorted.Length / 5);
        double sum = 0;
        int count = sorted.Length - trim * 2;
        for (int i = trim; i < sorted.Length - trim; i++) sum += sorted[i];
        return count > 0 ? sum / count : sorted.Average();
    }
}

public sealed class NativeCapabilityEntry
{
    public string CodecKey { get; init; } = "";
    public string CodecTitle { get; init; } = "";
    public string ResolutionName { get; init; } = "";
    public string ComboKey { get; init; } = "";
    public string ComboDisplay { get; init; } = "";
    public bool D3d11DecodeSupported { get; init; }
    public string D3d11ProfileName { get; init; } = "";
    public bool MfHwEncodeSupported { get; init; }
    public string MfEncoderName { get; init; } = "";
    public string DecodeDetail { get; init; } = "";
    public string EncodeDetail { get; init; } = "";
    public string Detail => string.IsNullOrEmpty(EncodeDetail) ? DecodeDetail : $"{DecodeDetail} | {EncodeDetail}";
}

public sealed class BenchmarkSessionReport
{
    public DateTime GeneratedAt { get; init; } = DateTime.Now;
    public GpuTargetInfo Target { get; init; } = new();
    public BenchOptions Options { get; init; } = new();
    public string CpuModel { get; init; } = "";
    public string OsVersion { get; init; } = "";
    public string EngineVersionInfo { get; init; } = "";
    public double? IdleWatts { get; init; }
    public string PowerSourceName { get; init; } = "";
    public string PowerUnavailableReason { get; init; } = "";
    public List<BenchCellResult> Rows { get; init; } = [];
    public List<NativeCapabilityEntry> NativeCapabilities { get; init; } = [];
}
