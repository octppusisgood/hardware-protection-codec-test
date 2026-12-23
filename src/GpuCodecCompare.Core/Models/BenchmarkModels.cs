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
    Basic,
    RealPlayback,
    GpuOnly,
    Platform,
    RealtimeCapacity
}

public enum BenchSpeedTier
{
    Standard,
    Precision
}

public enum CodecDirection
{
    Decode,
    Encode,
    Combined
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
    public string DeviceIdLabel => !IsSoftware && DeviceId > 0 ? $"0x{DeviceId:X4}" : "";
    public long VideoMemoryBytes { get; init; }
    public int PciBus { get; init; } = -1;
    public int PciSlot { get; init; } = -1;
    public int PciFunction { get; init; } = -1;
    public uint LuidLow { get; init; }
    public int LuidHigh { get; init; }
    public string LuidString { get; init; } = "";
    public string DriverVersion { get; init; } = "";
    public string OfficialArch { get; init; } = "";
    public int DecodeEngineCount { get; set; }
    public int EncodeEngineCount { get; set; }
    public int VideoProcessingEngineCount { get; set; }
    public string EngineCountSource { get; set; } = "";
    public string StartupFfmpegVersion { get; set; } = "";
    public List<StartupCodecCapability> StartupCapabilities { get; } = [];
    public List<NativeCapabilityEntry> StartupNativeCapabilities { get; } = [];
    public string EngineCountTooltip => IsSoftware ? "CPU 软件编解码" : $"驱动可见的编解码节点数量 · {EngineCountSource}\n≥1 表示实际硬件通路已验证，但节点数量尚未确认。";

    public string VideoMemoryLabel => IsSoftware
        ? "CPU 内存"
        : VideoMemoryBytes > 0
            ? $"{VideoMemoryBytes / (1024.0 * 1024 * 1024):0.#} GB"
            : "—";

    public string DecodeEngineCountLabel => DecodeEngineCount > 0 ? DecodeEngineCount.ToString() :
        StartupCapabilities.Any(c => c.FfmpegDecodeSupported) ? "≥1" : "?";
    public string EncodeEngineCountLabel => EncodeEngineCount > 0 ? EncodeEngineCount.ToString() :
        StartupCapabilities.Any(c => c.FfmpegEncodeSupported) ? "≥1" : "?";
    public string EngineCountLabel => IsSoftware ? "CPU" : $"{DecodeEngineCountLabel} 解 / {EncodeEngineCountLabel} 编";

    public int GetDetectedEngineCount(CodecDirection direction) =>
        IsSoftware ? 0 : (direction == CodecDirection.Decode ? DecodeEngineCount : EncodeEngineCount);

    public int GetEngineCount(CodecDirection direction) =>
        IsSoftware ? 0 : Math.Max(1, GetDetectedEngineCount(direction));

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
                parts.Add(EngineCountLabel.Replace(" ", ""));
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
    public bool StressTest { get; set; }
    public BenchPipelineMode PipelineMode { get; set; } = BenchPipelineMode.Basic;
    public bool MultiStream { get; set; } = true;
    public bool CodecScope { get; set; }
    public BenchSpeedTier SpeedTier { get; set; } = BenchSpeedTier.Standard;
    public bool UniformBitrate { get; set; } = true;
    private bool _powerRequested = true;
    public bool EnablePowerSampling { get => !IsBasic && _powerRequested; set => _powerRequested = value; }
    public string Preset { get; set; } = "p4";
    public int Quality { get; set; } = 23;
    private int _sourceFps = 30;
    public int SourceFps
    {
        get => PipelineMode == BenchPipelineMode.RealtimeCapacity ? TargetStreamFps : _sourceFps;
        set => _sourceFps = value;
    }
    public int TargetStreamFps { get; set; } = 30;
    public List<string> Codecs { get; set; } = [.. CodecCatalog.DefaultSoloCodecs];
    public List<string> Resolutions { get; set; } = ["720p", "1080p", "4K", "8K"];
    public List<string> Combos { get; set; } = ["420-8", "420-10", "420-12", "422-8", "422-10", "422-12", "444-8", "444-10", "444-12"];
    public bool IncludeDecode { get; set; } = true;
    public bool IncludeEncode { get; set; } = true;
    public bool? IncludeCombined { get; set; }
    public bool RunCombined => StressTest && (IncludeCombined ?? (IncludeEncode && IncludeDecode));

    public double WarmupDurationSeconds => StressTest ? 1.0 : _capacity ? 1.0 : PipelineMode switch
    {
        BenchPipelineMode.Basic => SpeedTier == BenchSpeedTier.Precision ? 1.0 : 0.8,
        BenchPipelineMode.RealtimeCapacity => 2.0,
        BenchPipelineMode.RealPlayback => SpeedTier == BenchSpeedTier.Precision ? 4.0 : 3.2,
        _ => 1.5
    };

    private bool _capacity;
    private int? _requestedStreams;
    internal bool IsBasic => PipelineMode == BenchPipelineMode.Basic && !StressTest;
    internal bool IsMultiStreamPipeline => StressTest || PipelineMode == BenchPipelineMode.RealtimeCapacity ||
        (MultiStream && PipelineMode == BenchPipelineMode.RealPlayback);
    internal bool IsLoadRound => _requestedStreams.HasValue && IsMultiStreamPipeline;
    internal BenchOptions ForStreams(int count, bool capacity = false)
    {
        var round = (BenchOptions)MemberwiseClone();
        round._requestedStreams = count;
        round._capacity = capacity;
        return round;
    }

    public int ResolveConcurrentStreams(GpuTargetInfo target, CodecDirection direction, int width, int height)
    {
        if (StressTest || PipelineMode == BenchPipelineMode.RealtimeCapacity) return _requestedStreams ?? 1;
        if (!IsMultiStreamPipeline || (target.IsSoftware && !StressTest))
            return 1;

        if (_requestedStreams.HasValue) return _requestedStreams.Value;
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

    public string StreamModeLabel => !IsBasic && MultiStream ? "多流" : "单流";
    public string ScopeLabel => CodecScope ? "编解码器测试" : "平台整体性能测试";
    public string PipelineModeLabel => StressTest ? $"{ScopeLabel} · 满载测试 · 不限速" : PipelineMode switch
    {
        BenchPipelineMode.RealtimeCapacity => $"{ScopeLabel} · 多路测试 · 每路实时输入 {TargetStreamFps} FPS",
        BenchPipelineMode.Basic => $"{ScopeLabel} · 基准测试 · 格式支持、单路稳态 FPS",
        BenchPipelineMode.RealPlayback => $"{StreamModeLabel} · {ScopeLabel} · 视频处理",
        BenchPipelineMode.Platform => $"{StreamModeLabel} · {ScopeLabel} · 系统内存传输（全分辨率CPU喂帧 + 解码回传内存）",
        _ => $"{StreamModeLabel} · {ScopeLabel} · 硬件编解码（优先使用显存零拷贝）"
    };

    public string SpeedTierLabel => IsBasic ? (SpeedTier == BenchSpeedTier.Precision ? "精细 · 单路 FPS" : "标准 · 单路 FPS") : SpeedTier == BenchSpeedTier.Precision
        ? "自动收敛 · 精细 (FPS 2%，功耗 2.5%)"
        : "标准 · 自动收敛 (FPS 4%，功耗 5%)";

    public string EngineModeLabel => EngineMode == BenchEngineMode.NativeD3d11Mf
        ? "Windows 原生引擎 (D3D11 Video + Media Foundation 硬件 MFT)"
        : "FFmpeg 引擎 (NVDEC/NVENC · QSV · D3D11VA/AMF)";
}

public sealed record LoadPoint(int Streams, double Fps, double SlowestFps)
{
    public double Seconds { get; init; }
    public int PowerSampleCount { get; init; }
    public bool IsCapacity { get; init; }
    public bool MissedDeadline { get; init; }
    public bool Meets(int target) => !MissedDeadline && SlowestFps >= target;
    public double? MeanWatts { get; init; }
    public string Summary => IsCapacity
        ? $"路数测试 · {Streams} 路 · 最慢 {SlowestFps:F2} FPS · {Seconds:F2} 秒{(MissedDeadline ? " · 积压或丢帧" : "")}"
        : $"负载测试 · {Streams} 路 · 总 {Fps:F1} FPS · {Seconds:F2} 秒" +
          (MeanWatts.HasValue ? $" · {MeanWatts:F1} W（{PowerSampleCount} 次）" : " · 功耗 —");
}

public sealed record FullLoadMetrics(
    int EncodeStreams, int DecodeStreams, double? EncodeFps, double? DecodeFps,
    double? EncodeRetention, double? DecodeRetention, string Status, bool Verified)
{
    public string Rates => $"编 {EncodeFps:F1} / 解 {DecodeFps:F1}";
    public string Streams => $"编 {EncodeStreams} 路 / 解 {DecodeStreams} 路";
}

public enum CapabilityCrossCheck { None, HardwareRejected, AlternateVerified, SoftwarePathIssue, Inconclusive }

public sealed class BenchCellResult
{
    internal bool RejectUnavailableTestFormat()
    {
        string? reason = CodecCatalog.GetUnavailableTestReason(CodecKey, ComboKey, Width, Height);
        if (reason == null) return false;
        Supported = false;
        State = CellRunState.Skipped;
        Note = reason;
        return true;
    }

    public string Id { get; init; } = "";
    public GpuTargetInfo Target { get; init; } = new();
    public BenchEngineMode EngineMode { get; init; }
    public CodecDirection Direction { get; init; }
    public bool Combined => Direction == CodecDirection.Combined;
    public string DirectionLabel => Combined ? "编解码同时满载" :
        (Direction == CodecDirection.Decode ? "解码" : "编码") + (StressTest ? "满载" : "");
    public FullLoadMetrics? FullLoad { get; set; }
    public double? EncodeUsage { get; set; }
    public double? DecodeUsage { get; set; }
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
    public CellRunContext? RunContext { get; internal set; }
    // Supported governs usable benchmark results. FormatVerified records independent
    // evidence of working hardware output even when the timing window cannot finish.
    public bool FormatVerified { get; set; }
    public CapabilityCrossCheck CrossCheck { get; set; }
    public string CrossCheckDetail { get; set; } = "";
    public bool HardwareSupported => (State == CellRunState.Supported && Supported) ||
        ((State is CellRunState.Error or CellRunState.Unsupported) && FormatVerified);
    public bool HardwareUnsupported => State == CellRunState.Unsupported && !FormatVerified &&
        (CrossCheck == CapabilityCrossCheck.HardwareRejected || !FormatMismatch);
    public bool HasVerdict => HardwareSupported || HardwareUnsupported;
    public bool Supported { get; set; }

    public string CapabilityLabel => State switch
    {
        CellRunState.Pending => "未测试",
        CellRunState.Running => "测试中",
        CellRunState.Skipped => "已跳过",
        _ when HardwareSupported => "支持",
        _ when HardwareUnsupported => "不支持",
        _ => "未判定"
    };

    public string CapabilityEvidence => CrossCheckDetail.Length > 0 ? CrossCheckDetail : State switch
    {
        CellRunState.Pending or CellRunState.Running or CellRunState.Skipped => "",
        _ when HardwareSupported && FormatVerified => "请求规格的实际输出已验证",
        _ when HardwareSupported => "实测通路输出已验证",
        _ when HardwareUnsupported => "当前硬件及驱动通路明确拒绝请求规格（详见备注）",
        _ when FormatMismatch => "实际输出与请求规格不一致，硬件能力待确认",
        _ => "测试未取得足以判定能力的证据"
    };

    public string MatrixStatusLabel => State == CellRunState.Error ||
        State == CellRunState.Unsupported && !HardwareUnsupported && (FormatMismatch || FormatVerified)
        ? $"{CapabilityLabel}\n{SupportLabel}" : SupportLabel;

    public string TestResultLabel => State == CellRunState.Supported && Supported
        ? BelowTarget ? "未达目标帧率" : Unconfirmed ? "测速未确认稳定" : "测速完成"
        : SupportLabel;
    public bool BelowTarget => IsRealtime && Supported && State == CellRunState.Supported && SmoothStreamCount == 0;
    public string SingleRateLabel => (SlowestFps ?? Fps) is double rate ? $"{rate:F2} FPS" : "—";
    public bool FormatDowngraded
    {
        get
        {
            if (!FormatMismatch || HardwareUnsupported || Supported || State != CellRunState.Unsupported ||
                !CodecCatalog.Combos.TryGetValue(ComboKey, out var requested)) return false;
            var actual = CodecCatalog.Combos.Values.FirstOrDefault(c => c.MatchesProbeFormat(OutputPixelFormat));
            // The catalog orders chroma as 420 < 422 < 444. Unknown output is not evidence of a downgrade.
            return actual != null && (actual.BitDepth < requested.BitDepth ||
                string.CompareOrdinal(actual.ChromaKey, requested.ChromaKey) < 0);
        }
    }

    // Preserve the original diagnostic in Note and expose the actionable outcome in every report.
    private string FailureLabel
    {
        get
        {
            if (CrossCheck == CapabilityCrossCheck.AlternateVerified) return "测试通路失败";
            if (CrossCheck == CapabilityCrossCheck.SoftwarePathIssue) return "软件通路受限";
            bool Matches(params string[] terms) => terms.Any(term => Note.Contains(term, StringComparison.OrdinalIgnoreCase));

            if (Matches("版本不兼容", "版本过高", "driver version", "Driver does not support the required", "minimum required Nvidia"))
                return "驱动不兼容";
            if (Matches("空间不足", "余量不足", "内存不足", "显存不足", "out of memory", "cannot allocate memory"))
                return "资源不足";
            if (Matches("超时", "timed out", "timeout")) return "测试超时";
            if (Matches("未确认完整", "未确认输出足够", "缺少可验证的硬件输出", "未确认硬件输出", "回退软解"))
                return "输出校验失败";
            if (Matches("测量未完成", "并发会话不足", "输出中断", "输出提前停止")) return "测量未完成";
            if (Matches("PSNR 校验异常", "PSNR 校验失败", "画面严重失真", "客观校验失败")) return "画质校验失败";
            if (Matches("缺少 FFmpeg", "缺少 JM", "未找到可用的 FFmpeg", "未包含", "未安装", "cannot load", "unknown decoder", "unknown encoder", "unrecognized option", "missing tool"))
                return "缺少组件";
            if (Matches("未提供", "未配置", "尚未接入", "通路不可用", "D3D11 Video 标准规范", "D3D11 Video 无 VP9")) return "通路不可用";
            if (Matches("素材", "样本", "片源")) return "素材失败";
            if (Matches("缺少")) return "缺少组件";
            if (Matches("device creation failed", "device removed", "device lost", "no device available", "no such device",
                        "Error initializing the MFX session", "设备初始化", "创建 D3D11", "匹配到目标物理显卡"))
                return "设备不可用";
            if (Matches("Low power mode is unsupported", "编码模式")) return "编码模式被拒绝";
            if (Matches("invalid video parameters", "Invalid argument", "invalid video configuration", "参数不匹配", "unsupported (-3)",
                        "encoding parameters are not supported by the QSV runtime"))
                return "参数被拒绝";
            if (Matches("未完成", "会话数不足"))
                return "测量未完成";
            if (Matches("编码探针", "编码测速", "encoder")) return "编码失败";
            if (Matches("解码预检", "微型预筛", "分辨率预检", "解码通路", "decoder", "decoding"))
                return "解码失败";
            return "测试失败";
        }
    }

    public string SupportLabel => State switch
    {
        CellRunState.Pending => "未测试",
        CellRunState.Skipped => "已跳过",
        CellRunState.Running => "测试中",
        CellRunState.Error => FailureLabel,
        _ when BelowTarget => SingleRateLabel,
        _ when Supported => "支持",
        _ when HardwareUnsupported => "不支持",
        _ when CrossCheck == CapabilityCrossCheck.SoftwarePathIssue => "软件通路受限",
        _ when FormatDowngraded => "格式降级",
        _ when FormatMismatch => "格式不符",
        _ when HardwareSupported => "测量未完成",
        _ => "不支持"
    };
    public string InferredBy { get; set; } = "";
    public bool FormatMismatch { get; set; }
    public string OutputPixelFormat { get; set; } = "";
    public string DataPath { get; set; } = "";
    public bool Unconfirmed => IsBasic && Supported && Measurement.ReachedLimit;
    public string TimingDetails => !IsBasic || !Supported || !Measurement.Complete ? "" :
        $"{Measurement.Outcome} · {Frames} 帧 / {ElapsedSeconds:F2} 秒" +
        (Measurement.DiscardedSeconds > 0 ? $" · 另有 {Measurement.DiscardedSeconds:F2} 秒重新计时" : "") +
        (Measurement.VariationPercent is double cv ? $" · 采样波动 {cv:F1}%" : "");

    public int Frames { get; set; }
    public double ElapsedSeconds { get; set; }
    public double? Fps { get; set; }
    public int HwEngineCount { get; set; }
    public int ConcurrentStreams { get; set; } = 1;
    public int TargetStreamFps { get; set; } = 30;
    public int? SmoothStreamCount { get; set; }
    public bool StressTest { get; set; }
    public BenchPipelineMode PipelineMode { get; set; } = BenchPipelineMode.Basic;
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

    internal SteadyMeasurement Measurement { get; set; } = new(false, false);
    public double? EngineUsage { get; set; }
    public string EngineUsageSource { get; set; } = "";
    public bool EngineUsageVerified { get; set; }
    public double? SlowestFps { get; set; }
    public List<LoadPoint> CapacityPoints { get; } = [];
    public List<LoadPoint> LoadPoints { get; } = [];
    public IEnumerable<LoadPoint> AllPoints => CapacityPoints.Concat(LoadPoints);
    public bool IsRealtime => PipelineMode == BenchPipelineMode.RealtimeCapacity;
    public bool IsBasic => PipelineMode == BenchPipelineMode.Basic && !StressTest;
    public bool LoadVerified => FullLoad?.Verified ?? (EngineUsageVerified && EngineUsage >= 95);
    public string LoadMarker => Unconfirmed ? "†" : StressTest ? (FullLoad is { Verified: false } ? "*" : "") : !IsBasic && LoadPoints.Count > 0 && !LoadVerified ? "*" : "";
    public bool AddCapacityStep(LoadPoint step)
    {
        if (step.Streams != CapacityPoints.Count + 1 ||
            (CapacityPoints.Count > 0 && CapacityPoints[^1].SlowestFps < TargetStreamFps))
            return false;
        CapacityPoints.Add(step with { IsCapacity = true });
        return step.SlowestFps >= TargetStreamFps;
    }
    public string ProgressText { get; set; } = "";
    public string RoundSummary => string.Join(" / ", AllPoints.Select(p => p.Summary));
    public string PowerIssue { get; set; } = "";
    public bool IsStreamLowerBound => SmoothStreamCount is > 0 && CapacityPoints.Count > 0
        && !CapacityPoints.Any(p => p.Streams == SmoothStreamCount + 1 && !p.Meets(TargetStreamFps));
    public string StreamLabel => BelowTarget ? SingleRateLabel : Combined && FullLoad != null ? FullLoad.Streams : StressTest && Fps.HasValue ? $"{ConcurrentStreams} 路" : SmoothStreamCount is not int count ? "—"
        : $"{(CapacityPoints.Count == 0 ? "估" : IsStreamLowerBound ? "≥" : "")}{count} 路";
    public string LoadDescription => EngineUsage is double usage
        ? $"媒体引擎最低占用均值 {usage:0.#}% · {EngineUsageSource}" : "媒体引擎占用率未确认";
    public string PowerLabel => PowerAvgW is > 0
        ? $"{(Target.IsSoftware ? "CPU " : HasSharedPackageWall ? "共享 " : "")}{PowerAvgW:0.##} W"
        : PowerIssue == "未开启" ? "功耗未开启" : "功耗 —";

    internal BenchCellResult NewRound(int streams, CodecDirection? direction = null) => new()
    {
        Id = Id, Target = Target, EngineMode = EngineMode, PipelineMode = PipelineMode, StressTest = StressTest,
        Direction = direction ?? Direction, CodecKey = CodecKey, CodecTitle = CodecTitle,
        ResolutionName = ResolutionName, Width = Width, Height = Height, ComboKey = ComboKey,
        ChromaLabel = ChromaLabel, BitLabel = BitLabel, ToolName = ToolName,
        OfficialStatus = OfficialStatus, HwEngineCount = HwEngineCount,
        ConcurrentStreams = streams, TargetStreamFps = TargetStreamFps,
        State = CellRunState.Running
    };

    internal void TakeRound(BenchCellResult round)
    {
        if (IsBasic) Measurement = round.Measurement;
        FormatVerified = round.FormatVerified;
        FormatMismatch = round.FormatMismatch;
        OutputPixelFormat = round.OutputPixelFormat;
        DataPath = round.DataPath;
        ToolName = round.ToolName;
        State = round.State;
        Supported = round.Supported;
        InferredBy = round.InferredBy;
        Frames = round.Frames;
        ElapsedSeconds = round.ElapsedSeconds;
        Fps = round.Fps;
        SlowestFps = round.SlowestFps;
        EngineUsage = round.EngineUsage;
        EngineUsageSource = round.EngineUsageSource;
        EngineUsageVerified = round.EngineUsageVerified;
        EncodeUsage = round.EncodeUsage;
        DecodeUsage = round.DecodeUsage;
        FullLoad = round.FullLoad;
        ConcurrentStreams = round.ConcurrentStreams;
        BitrateMbps = round.BitrateMbps;
        PsnrDb = round.PsnrDb;
        Note = round.Note;
        PowerSource = round.PowerSource;
        PowerIssue = round.PowerIssue;
        PowerSamples.Clear();
        PowerSamples.AddRange(round.PowerSamples);
        PackagePowerSamples.Clear();
        PackagePowerSamples.AddRange(round.PackagePowerSamples);
    }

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
        SmoothStreamCount = null;
        if (IsBasic || StressTest) return;
        if (IsRealtime)
        {
            if (CapacityPoints.Count > 0)
                SmoothStreamCount = CapacityPoints.Where(p => p.Meets(TargetStreamFps))
                    .Select(p => p.Streams).DefaultIfEmpty(0).Max();
            return;
        }
        if (CapacityPoints.Count > 0)
        {
            SmoothStreamCount = CapacityPoints.TakeWhile(p => p.SlowestFps >= TargetStreamFps).Count();
        }
        else if (!StressTest && Supported && Fps is > 0 && (PipelineMode is BenchPipelineMode.GpuOnly or BenchPipelineMode.Platform || Target.IsSoftware))
        {
            SmoothStreamCount = ComputeSmoothStreamCount(Fps.Value, TargetStreamFps);
        }
    }

    public void FinalizeDerivedMetrics(PixelCombo combo, double? idleWatts, int targetStreamFps = 0)
    {
        if (targetStreamFps > 0) TargetStreamFps = targetStreamFps;
        if (IsBasic)
        {
            PowerSamples.Clear();
            PackagePowerSamples.Clear();
            PowerSource = PowerIssue = "";
            PowerAvgW = PowerMaxW = PowerNetW = PowerIdleW = EfficiencyFpsPerW = null;
            PackagePowerAvgW = PackagePowerMaxW = null;
            MegapixelsPerSec = WeightedBandwidthMBps = null;
            SlowestFps = null;
            SmoothStreamCount = null;
            if (Supported) return;
        }
        if (HwEngineCount <= 0 && !Target.IsSoftware)
            HwEngineCount = Target.GetDetectedEngineCount(Direction);

        if (!Supported)
        {
            EngineUsage = EncodeUsage = DecodeUsage = null;
            EngineUsageSource = "";
            EngineUsageVerified = false;
            Frames = 0;
            ElapsedSeconds = 0;
            Fps = null;
            RecalculateSmoothStreams(TargetStreamFps);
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

        RecalculateSmoothStreams(TargetStreamFps);
        PowerAvgW = PowerMaxW = PowerNetW = EfficiencyFpsPerW = null;
        PackagePowerAvgW = PackagePowerMaxW = null;
        PowerIdleW = idleWatts;
        PowerSamples.RemoveAll(w => !double.IsFinite(w) || w <= 0);
        PackagePowerSamples.RemoveAll(w => !double.IsFinite(w) || w <= 0);
        if (PowerSamples.Count < 3 && PowerIssue.Length == 0)
            PowerIssue = "有效功耗采样不足 3 次";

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

        if (PowerSamples.Count >= 3 && PowerIssue.Length == 0)
        {
            double avgW = IsRealtime || StressTest ? PowerSamples.Average() : ComputeTrimmedAverage(PowerSamples);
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

        if (PackagePowerSamples.Count >= 3)
        {
            double pkgAvg = IsRealtime || StressTest ? PackagePowerSamples.Average() : ComputeTrimmedAverage(PackagePowerSamples);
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

public sealed record StartupCodecCapability(string CodecKey, string ComboKey, bool FfmpegDecodeSupported,
    bool FfmpegEncodeSupported, bool NativeDecodeSupported, bool NativeEncodeSupported, string DecodeDetail, string EncodeDetail,
    string NativeDetail);

public sealed class NativeCapabilityEntry
{
    public string CodecKey { get; init; } = "";
    public string CodecTitle { get; init; } = "";
    public string ResolutionName { get; init; } = "";
    public string ComboKey { get; init; } = "";
    public string ComboDisplay { get; init; } = "";
    public bool ProbeSkipped { get; init; }
    public string DecodeStatus => ProbeSkipped ? "未检测" : D3d11DecodeSupported ? "支持" : "未通过";
    public string EncodeStatus => ProbeSkipped ? "未检测" : MfHwEncodeSupported ? "支持" : "未通过";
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
    public static string ProgramVersion => typeof(BenchmarkSessionReport).Assembly.GetName().Version?.ToString(3) ?? "未知";
    public static string BuildId => typeof(BenchmarkSessionReport).Module.ModuleVersionId.ToString("N");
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
