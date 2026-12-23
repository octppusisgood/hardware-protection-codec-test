using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Hardware;
using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Core.Orchestration;
using GpuCodecCompare.Core.Reporting;

namespace GpuCodecCompare.App.ViewModels;

public sealed class ToggleOptionItem : INotifyPropertyChanged
{
    private bool _isChecked;
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    private string _supportHint = "";
    public string SupportHint
    {
        get => _supportHint;
        set { if (_supportHint != value) { _supportHint = value; OnPropertyChanged(); } }
    }
    public bool IsChecked
    {
        get => _isChecked;
        set { if (_isChecked != value) { _isChecked = value; OnPropertyChanged(); Changed?.Invoke(); } }
    }
    public event Action? Changed;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed record MatrixColumnSpec(string Key, string ResolutionName, string ComboKey)
{
    public string HeaderText => $"{ResolutionName}\n{ComboKey}";
}

public sealed class MatrixRowViewModel
{
    public string RowHeader { get; init; } = "";
    public CodecDirection Direction { get; init; }
    public bool IsSectionStart { get; init; }
    public string CodecKey { get; init; } = "";
    public Dictionary<string, BenchCellRowViewModel> CellsByColKey { get; } = new(StringComparer.OrdinalIgnoreCase);

    public BenchCellRowViewModel? this[string colKey] =>
        CellsByColKey.TryGetValue(colKey, out var vm) ? vm : null;
}

public sealed class BenchCellRowViewModel : INotifyPropertyChanged
{
    public BenchCellResult Model { get; }
    public BenchCellRowViewModel(BenchCellResult model) => Model = model;

    public string Direction => Model.DirectionLabel;
    public string Codec => Model.CodecTitle;
    public string Resolution => Model.ResolutionName;
    public string Spec => $"{Model.BitLabel} {Model.ChromaLabel}";
    public string ToolName => Model.ToolName;
    public string Official => string.IsNullOrEmpty(Model.OfficialStatus) ? "—" : Model.OfficialStatus;
    public CellRunState State => Model.State;
    public bool BelowTarget => Model.BelowTarget;
    public bool FormatDowngraded => Model.FormatDowngraded;
    public bool CapabilityUnconfirmed => (State is CellRunState.Error or CellRunState.Unsupported) && !Model.HasVerdict;

    public string StatusText => Model.State switch
    {
        CellRunState.Pending => "未测",
        CellRunState.Running => "测试中",
        CellRunState.Supported => Model.SupportLabel,
        CellRunState.Unsupported => Model.MatrixStatusLabel.Replace("\n", " · "),
        CellRunState.Skipped => "已跳过",
        CellRunState.Error => Model.MatrixStatusLabel.Replace("\n", " · "),
        _ => "—"
    };

    public string CapabilityText => Model.CapabilityLabel;
    public string TestResultText => Model.TestResultLabel;

    public string EngineCountText => Model.Combined ? Model.Target.EngineCountLabel : Model.Target.IsSoftware ? "CPU" : (Model.HwEngineCount > 0 ? $"×{Model.HwEngineCount}" : "未知");
    public string SlowestText => Model.SlowestFps?.ToString("F2") ?? "—";
    public string SmoothStreamsText => Model.SmoothStreamCount.HasValue ? $"{Model.StreamLabel} @{Model.TargetStreamFps}" : "—";
    public string PackagePowerText => Model.PackagePowerAvgW.HasValue ? $"{Model.PackagePowerAvgW:F1}" : "—";

    public string MatrixStatus => State == CellRunState.Running && Model.ProgressText.Length > 0
        ? Model.ProgressText : Model.MatrixStatusLabel;
    public bool HasMeasurement => !BelowTarget && State == CellRunState.Supported && (Model.Fps is > 0 || Model.FullLoad != null);
    public string MatrixStreams => Model.StreamLabel;
    public string MatrixRouteTestText => Model.ConcurrentStreams > 0 ? $"{Model.ConcurrentStreams} 路" : "";
    public Visibility MatrixRouteTestVisibility => State == CellRunState.Running && Model.ProgressText.Contains("路数", StringComparison.Ordinal)
        ? Visibility.Visible : Visibility.Collapsed;
    public string MatrixStreamCorner => (Model.SmoothStreamCount ?? Model.ConcurrentStreams) > 0
        ? (Model.SmoothStreamCount ?? Model.ConcurrentStreams).ToString() : "—";
    public Visibility MatrixStreamCornerVisibility => !Model.StressTest && !Model.IsRealtime && HasMeasurement && (Model.SmoothStreamCount ?? Model.ConcurrentStreams) > 1
        ? Visibility.Visible : Visibility.Collapsed;
    public string MatrixFps => Model.Combined && Model.FullLoad is { } full
        ? $"编 {full.EncodeFps:F1} / 解 {full.DecodeFps:F1}{Model.LoadMarker}" : Model.IsRealtime ? Model.StreamLabel : Model.Fps.HasValue ? $"{Model.Fps:F1} FPS{Model.LoadMarker}" : "负载测试异常";
    public Visibility MatrixPowerVisibility => Model.IsBasic ? Visibility.Collapsed : Visibility.Visible;
    public string MatrixPower => Model.PowerLabel;

    public string CellTooltip
    {
        get
        {
            string head = $"{Model.CodecTitle} {Model.DirectionLabel} · {Model.ResolutionName} {Model.BitLabel} {Model.ChromaLabel}";
            string workloadLabel = Model.StressTest ? "负载" : "并发";
            bool showRouteInfo = HasMeasurement;
            string engLine = Model.Combined ? Model.Target.EngineCountLabel : Model.Target.IsSoftware
                ? "执行单元: CPU 多线程软件编解码"
                : $"驱动节点: {(Model.HwEngineCount > 0 ? Model.HwEngineCount.ToString() : "未知")} {(Model.Direction == CodecDirection.Decode ? "解码" : "编码")}{(showRouteInfo && Model.ConcurrentStreams > 1 ? $" · {Model.ConcurrentStreams} 路{workloadLabel}" : "")}";

            if (Model.State == CellRunState.Pending)
                return $"{head}\n{engLine}\n状态: 未测\n点击此格可单独测试这一项";

            var lines = new List<string> { head, $"能力结论 · {Model.CapabilityLabel}", $"测试结果 · {Model.TestResultLabel} | 编解码器 · {Model.ToolName}", engLine };
            if (!string.IsNullOrEmpty(Model.CapabilityEvidence)) lines.Add(Model.CapabilityEvidence);
            if (Model.State == CellRunState.Running && Model.IsBasic) return $"{head}\n{MatrixStatus}\n正在检查单路帧率稳定性。";
            if (Model.State == CellRunState.Running) return $"{head}\n{MatrixStatus}\n稳态测量不设固定时长，可点击停止。";
            if (Model.CapacityPoints.Count > 0)
            {
                if (!BelowTarget) lines.Add($"最大路数  {SmoothStreamsText} FPS");
                var passed = Model.CapacityPoints.TakeWhile(p => p.Meets(Model.TargetStreamFps)).LastOrDefault();
                if (passed != null) lines.Add($"  {passed.Streams} 路达标 · 最慢一路 {passed.SlowestFps:F2} FPS");
                var failed = Model.CapacityPoints.FirstOrDefault(p => !p.Meets(Model.TargetStreamFps));
                lines.Add(failed == null ? "  显示已验证下限。" :
                    $"  {failed.Streams} 路测试 · 最慢一路 {failed.SlowestFps:F2} FPS{(failed.MissedDeadline ? " · 持续积压或丢帧、补帧" : "")}");
            }
            if (Model.FullLoad is { } full)
            {
                lines.Add($"{full.Status} · {Model.ElapsedSeconds:F1} 秒");
                if (Model.Combined) lines.Add($"{full.Rates} FPS · {full.Streams}");
                else lines.Add($"{Model.Fps:F1} FPS · {Model.ConcurrentStreams} 路");
                if (Model.EncodeUsage.HasValue) lines.Add($"编码占用 {Model.EncodeUsage:F1}%");
                if (Model.DecodeUsage.HasValue) lines.Add($"解码占用 {Model.DecodeUsage:F1}%");
                if (Model.PowerMaxW.HasValue) lines.Add($"峰值 {Model.PowerMaxW:0.##} W");
                if (Model.PowerNetW.HasValue) lines.Add($"待机 {Model.PowerIdleW:0.##} W · 增量 {Model.PowerNetW:0.##} W");
            }
            else if (Model.Fps.HasValue)
            {
                if (Model.IsRealtime) lines.Add($"总输出 {Model.Fps:F1} FPS · 最慢一路 {Model.SlowestFps:F2} FPS");
                else if (Model.IsBasic)
                {
                    lines.Add(Model.Unconfirmed ? $"单路平均 {Model.Fps:F1} FPS † 未计入稳态汇总" : $"单路稳态帧率  {Model.Fps:F1} FPS");
                    if (Model.TimingDetails.Length > 0) lines.Add(Model.TimingDetails);
                }
                else lines.Add($"实测帧率  {Model.Fps:F1} FPS");
                lines.Add($"计时窗口  共 {Model.Frames} 帧 / {Model.ElapsedSeconds:F2} 秒");
            }
            if (!Model.IsBasic && Model.BitrateMbps.HasValue) lines.Add($"单流码率: {Model.BitrateMbps:F2} Mbps");
            if (!Model.IsBasic && Model.PsnrDb.HasValue) lines.Add($"PSNR: {Model.PsnrDb:F1} dB");
            if (HasMeasurement && !Model.IsBasic)
            {
                if (Model.PowerAvgW.HasValue)
                {
                    lines.Add($"同轮稳态平均功耗  {Model.PowerLabel} · {Model.PowerSamples.Count} 次采样 · {Model.PowerSource}");
                    if (Model.HasSharedPackageWall) lines.Add("共享域读数可能包含其他单元的功耗。");
                }
                else lines.Add($"功耗不可用  {Model.PowerIssue}");
                if (Model.PackagePowerAvgW.HasValue)
                    lines.Add($"CPU/SoC 封装  {Model.PackagePowerAvgW:0.##} W（单列参考）");
            }
            if (!string.IsNullOrWhiteSpace(Note)) lines.Add($"备注: {Model.Note}");
            lines.Add("(点击此格可单独重测)");
            return string.Join("\n", lines);
        }
    }

    public string FullLoadStatus => Model.FullLoad?.Status ?? "—";
    public string EncodeRate => Model.FullLoad?.EncodeFps?.ToString("F1") ?? "—";
    public string DecodeRate => Model.FullLoad?.DecodeFps?.ToString("F1") ?? "—";
    public string Retention => Model.Combined && Model.FullLoad is { } full ? $"{full.EncodeRetention:F1}% / {full.DecodeRetention:F1}%" : "—";
    public string FpsText => Model.Fps.HasValue ? $"{Model.Fps:F1}{Model.LoadMarker}" : "—";
    public string MpixText => Model.MegapixelsPerSec.HasValue ? $"{Model.MegapixelsPerSec:F1}" : "—";
    public string BwText => Model.WeightedBandwidthMBps.HasValue ? $"{Model.WeightedBandwidthMBps:F1}" : "—";
    public string BitrateText => Model.BitrateMbps.HasValue ? $"{Model.BitrateMbps:F2}" : "—";
    public string PsnrText => Model.PsnrDb.HasValue ? $"{Model.PsnrDb:F1}" : "—";
    public string PowerText => Model.PowerAvgW.HasValue ? $"{Model.PowerAvgW:F1}" : "—";
    public string EffText => Model.EfficiencyFpsPerW.HasValue ? $"{Model.EfficiencyFpsPerW:F2}" : "—";
    public string Note => Model.Unconfirmed ? $"未确认稳定 · {Model.Note}" : Model.Note;

    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    public event PropertyChangedEventHandler? PropertyChanged;
}

public enum FfmpegMismatchAction
{
    Cancel,
    DownloadCompatible,
    ContinueTesting
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly FfmpegLocator _ffmpegLocator;
    private readonly SourceMediaManager _sourceManager;
    private readonly PowerTelemetryService _powerService;
    private readonly OsdTelemetryBridge _osdBridge = new();
    private readonly OsdSessionRecorder _osdRecorder = new();
    private readonly LocalMediaProbeService _localMediaProbe;
    private readonly GpuCodecCompare.Power.MultiGpuEngineMonitor _osdEngineMonitor = new();
    private readonly string _cpuModelName = GpuDiscoveryService.GetCpuModelName();
    private string _osdRecordingNote = "";
    private readonly BenchmarkRunner _runner;
    private readonly DispatcherTimer _liveTimer;
    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _osdPollCts;
    private FfmpegVersionProfile? _manualPinnedProfile;
    private AppUpdateInfo? _pendingUpdateInfo;
    private string _updateButtonLabel = "🔄 检查更新";
    private string _lastExportDirectory = Path.Combine(AppContext.BaseDirectory, "results");

    public Func<string, string, string, FfmpegMismatchAction>? PromptFfmpegMismatch { get; set; }
    public Func<AppUpdateInfo, bool>? ConfirmAppUpdate { get; set; }

    private GpuTargetInfo? _selectedGpu;
    private bool _isNativeEngine;
    private BenchPipelineMode _pipelineMode = BenchPipelineMode.Basic;
    private int _realtimeTargetFps = 30;
    private int CurrentTargetFps => IsRealtimeMode ? _realtimeTargetFps : 30;
    private bool _uniformBitrate = true;
    private bool _enablePower = true;
    private bool _includeDecode = true;
    private bool _includeEncode = true;
    private BenchSpeedTier _speedTier = BenchSpeedTier.Standard;
    private bool _isRunning;
    private bool _isDarkTheme = true;
    private double _progressPercent;
    private string _statusText = "正在初始化硬件检测...";
    private bool _initializingHardware = true;
    private bool _startupStarted;
    private readonly CancellationTokenSource _startupCts = new();
    private string _startupHardwareSummary = "正在检测硬件编解码格式与引擎数量...";
    private string _engineStatusBadge = "";
    private string _livePowerText = "--";
    private double _livePowerPercent;
    private string _liveDecodeText = "--";
    private double _liveDecodePercent;
    private string _liveEncodeText = "--";
    private double _liveEncodePercent;
    private string _liveNote = "正在等待实时遥测采样...";
    private string _decodeSummaryText = "—";
    private string _encodeSummaryText = "—";
    private BenchmarkSessionReport? _lastReport;

    public ObservableCollection<GpuTargetInfo> Gpus { get; } = [];
    public ObservableCollection<ToggleOptionItem> CodecItems { get; } = [];
    public ObservableCollection<ToggleOptionItem> ResolutionItems { get; } = [];
    public ObservableCollection<ToggleOptionItem> ChromaItems { get; } = [];
    public ObservableCollection<ToggleOptionItem> BitDepthItems { get; } = [];
    public ObservableCollection<BenchCellRowViewModel> MatrixRows { get; } = [];
    public ObservableCollection<MatrixRowViewModel> Matrix2DRows { get; } = [];

    public List<MatrixColumnSpec> Matrix2DColumns { get; private set; } = [];
    public ObservableCollection<NativeCapabilityEntry> NativeCaps { get; } = [];
    public ObservableCollection<string> Logs { get; } = [];
    public IEnumerable<FfmpegVersionProfile> FfmpegProfiles
    {
        get
        {
            foreach (var profile in FfmpegAutoDownloader.AllProfiles) yield return profile;
            foreach (var tag in _ffmpegLocator.KnownVersions)
                if (!FfmpegAutoDownloader.AllProfiles.Any(p => p.VersionTag == tag))
                    yield return new FfmpegVersionProfile(tag, 0, 0, "", []);
        }
    }

    public string? CurrentFfmpegTag => _ffmpegLocator.HasCompleteToolchain ? _ffmpegLocator.CurrentVersionTag : null;
    public string FfmpegSelectionHint => _ffmpegLocator.IsAvailable
        ? $"{_ffmpegLocator.VersionSummary}\n{_ffmpegLocator.FfmpegPath}" +
          (_ffmpegLocator.HasCompleteToolchain ? "" : "\n缺少 ffprobe")
        : "未检测到 FFmpeg，选择版本即可下载。";

    public event Action? MatrixStructureChanged;
    public event Action<OsdDisplaySnapshot>? OsdSnapshotUpdated;

    public void EnsureOsdBridgeStarted() => _osdBridge.Start();

    public void StartOsdMonitoring()
    {
        _osdBridge.Start();
        if (_osdPollCts != null) return;
        _osdPollCts = new CancellationTokenSource();
        var ct = _osdPollCts.Token;
        var hwGpus = Gpus.Where(g => !g.IsSoftware && !string.IsNullOrEmpty(g.LuidString)).ToList();
        var luids = hwGpus.Select(g => g.LuidString).ToList();

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var engineMap = _osdEngineMonitor.PollAll(luids);
                    var stream = _osdBridge.GetLatestSnapshot();
                    var snap = BuildIndependentOsdSnapshot(hwGpus, engineMap, stream);
                    if (_osdRecorder.IsRecording)
                    {
                        _osdRecorder.Append(snap);
                        snap = snap with
                        {
                            IsRecording = true,
                            RecordedSamples = _osdRecorder.SampleCount,
                            RecordedSeconds = _osdRecorder.ElapsedSeconds,
                            RecordingNote = _osdRecordingNote
                        };
                    }
                    Application.Current?.Dispatcher.BeginInvoke(() => OsdSnapshotUpdated?.Invoke(snap));
                }
                catch { }
                try { await Task.Delay(900, ct); } catch { break; }
            }
        }, ct);
    }

    public void ToggleOsdRecording()
    {
        if (!_osdRecorder.IsRecording)
        {
            _osdRecorder.Start();
            _osdRecordingNote = "⏺ 录制中 · 同时记录 GPU + CPU 功耗与编解码状态";
            AppendLog("[OSD] 开始录制编解码功耗与状态时间轴...");
            return;
        }

        string outDir = Path.Combine(AppContext.BaseDirectory, "results", "osd-logs");
        var res = _osdRecorder.StopAndExport(outDir);
        if (res != null)
        {
            _osdRecordingNote = $"已保存 {res.SampleCount} 点 ({res.DurationSec:0.#}s): {Path.GetFileName(res.HtmlPath)}";
            AppendLog($"[OSD] 录制已导出 ({res.SampleCount} 点 / {res.DurationSec:0.#}s): {res.CsvPath} | {res.HtmlPath}");
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{res.HtmlPath}\"",
                    UseShellExecute = true
                });
            }
            catch { }
        }
        else
        {
            _osdRecordingNote = "录制已停止（无采样点）";
        }
    }

    public void StopOsdMonitoring()
    {
        if (_osdRecorder.IsRecording)
        {
            string outDir = Path.Combine(AppContext.BaseDirectory, "results", "osd-logs");
            var res = _osdRecorder.StopAndExport(outDir);
            if (res != null)
            {
                _osdRecordingNote = $"已自动保存: {Path.GetFileName(res.HtmlPath)}";
                AppendLog($"[OSD] 关闭前已自动保存录制 ({res.SampleCount} 点): {res.CsvPath}");
            }
        }
        try { _osdPollCts?.Cancel(); } catch { }
        try { _osdPollCts?.Dispose(); } catch { }
        _osdPollCts = null;
    }

    public OsdDisplaySnapshot BuildInitialOsdSnapshot()
    {
        return new OsdDisplaySnapshot(
            Mode: OsdDecodeMode.Idle,
            HardwareName: "自动识别当前解码硬件...",
            PowerLabel: "实时功耗",
            PowerAvailable: false,
            PowerWatts: 0,
            PowerSource: "",
            DecodePercent: 0,
            EncodePercent: 0,
            Render3DPercent: 0,
            ActiveProcessText: "活跃进程 · 检测中...",
            Stream: _osdBridge.GetLatestSnapshot(),
            BridgeListening: _osdBridge.IsListening);
    }

    private static bool IsDesktopShellProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string p = processName.ToLowerInvariant();
        return p == "dwm" || p == "csrss" || p == "explorer"
            || p == "shellexperiencehost" || p == "startmenuexperiencehost"
            || p == "searchhost" || p == "textinputhost" || p == "lockapp"
            || p == "gpucodeccompare";
    }

    private static bool IsKnownLocalVideoPlayer(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string p = processName.ToLowerInvariant();
        return p.Contains("media.player") || p == "video.ui" || p.Contains("potplayer")
            || p == "vlc" || p == "mpv" || p.StartsWith("mpc-hc") || p.StartsWith("mpc-be")
            || p == "ffplay" || p == "wmplayer" || p == "kodi" || p.Contains("bilibili")
            || p.Contains("qqlive") || p.Contains("qyclient") || p.Contains("youku")
            || p.Contains("kmplayer") || p.Contains("gom") || p.Contains("iina");
    }

    private OsdDisplaySnapshot BuildIndependentOsdSnapshot(
        List<GpuTargetInfo> hwGpus,
        Dictionary<string, GpuCodecCompare.Power.MultiGpuEngineSnapshot> engineMap,
        StreamVideoSnapshot? stream)
    {
        // 1. Scan ALL physical GPUs simultaneously (independent of SelectedGpu!).
        GpuTargetInfo? activeDecGpu = null;
        GpuCodecCompare.Power.MultiGpuEngineSnapshot? activeDecEng = null;
        double bestDec = 0;

        GpuTargetInfo? activeEncGpu = null;
        GpuCodecCompare.Power.MultiGpuEngineSnapshot? activeEncEng = null;
        double bestEnc = 0;

        GpuTargetInfo? active3dGpu = null;
        GpuCodecCompare.Power.MultiGpuEngineSnapshot? active3dEng = null;
        double best3d = 0;

        foreach (var gpu in hwGpus)
        {
            if (!engineMap.TryGetValue(gpu.LuidString, out var eng)) continue;
            if (eng.EffectiveDecodePercent > bestDec) { bestDec = eng.EffectiveDecodePercent; activeDecGpu = gpu; activeDecEng = eng; }
            if (eng.EffectiveEncodePercent > bestEnc) { bestEnc = eng.EffectiveEncodePercent; activeEncGpu = gpu; activeEncEng = eng; }
            if (eng.Effective3DPercent > best3d) { best3d = eng.Effective3DPercent; active3dGpu = gpu; active3dEng = eng; }
        }

        // Resolve local video file info when no active browser stream is playing.
        StreamVideoSnapshot? effectiveStream = stream;
        if (effectiveStream == null || effectiveStream.IsPaused)
        {
            var localCandidates = new List<(int Pid, string ProcessName)>();
            if (activeDecEng != null && bestDec >= 1.0 && activeDecEng.ActiveDecodePid > 0 &&
                !LocalMediaProbeService.IsBrowserProcess(activeDecEng.ActiveDecodeProcess))
            {
                localCandidates.Add((activeDecEng.ActiveDecodePid, activeDecEng.ActiveDecodeProcess));
            }
            if (active3dEng != null && best3d >= 1.5 && active3dEng.Active3DPid > 0 &&
                IsKnownLocalVideoPlayer(active3dEng.Active3DProcess))
            {
                localCandidates.Add((active3dEng.Active3DPid, active3dEng.Active3DProcess));
            }
            foreach (var eng in engineMap.Values)
            {
                if (eng.EffectiveDecodePercent >= 1.0 && eng.ActiveDecodePid > 0 &&
                    !LocalMediaProbeService.IsBrowserProcess(eng.ActiveDecodeProcess))
                {
                    localCandidates.Add((eng.ActiveDecodePid, eng.ActiveDecodeProcess));
                }
                if (eng.Effective3DPercent >= 1.5 && eng.Active3DPid > 0 &&
                    IsKnownLocalVideoPlayer(eng.Active3DProcess))
                {
                    localCandidates.Add((eng.Active3DPid, eng.Active3DProcess));
                }
            }

            var localMedia = _localMediaProbe.GetOrRefreshLocalVideo(localCandidates);
            if (localMedia != null) effectiveStream = localMedia;
        }
        else
        {
            _localMediaProbe.Clear();
        }

        // Always read CPU package power as well so GPU + CPU dual power is recorded simultaneously.
        var cpuPwrGlobal = _powerService.ReadCpuPackagePower();
        double? cpuWattsGlobal = cpuPwrGlobal.Available ? cpuPwrGlobal.Watts : null;
        bool isRec = _osdRecorder.IsRecording;
        int recSamples = _osdRecorder.SampleCount;
        double recSecs = _osdRecorder.ElapsedSeconds;
        string recNote = _osdRecordingNote;

        // Case A: Active GPU hardware decode (and optionally hardware encode simultaneously, e.g., video editor export)
        if (activeDecGpu != null && activeDecEng != null && bestDec >= 1.0)
        {
            var pwr = _powerService.ReadOnce(activeDecGpu);
            bool alsoEnc = activeDecEng.EffectiveEncodePercent >= 1.0;
            var procs = new List<string>();
            if (!string.IsNullOrEmpty(activeDecEng.ActiveDecodeProcess)) procs.Add($"硬解: {activeDecEng.ActiveDecodeProcess}");
            if (!string.IsNullOrEmpty(activeDecEng.ActiveEncodeProcess)) procs.Add($"硬编: {activeDecEng.ActiveEncodeProcess}");
            string procText = procs.Count > 0 ? $"活跃进程 · {string.Join(" | ", procs)}" : "活跃进程 · 硬件解码活跃";
            return new OsdDisplaySnapshot(
                Mode: alsoEnc ? OsdDecodeMode.HardwareCodecBoth : OsdDecodeMode.HardwareDecode,
                HardwareName: activeDecGpu.ShortName,
                PowerLabel: alsoEnc ? "编解码卡功耗" : "解码显卡功耗",
                PowerAvailable: pwr.Available,
                PowerWatts: pwr.Watts,
                PowerSource: pwr.Available ? pwr.Source : pwr.Reason,
                DecodePercent: bestDec,
                EncodePercent: activeDecEng.EffectiveEncodePercent,
                Render3DPercent: activeDecEng.Effective3DPercent,
                ActiveProcessText: procText,
                Stream: effectiveStream,
                BridgeListening: _osdBridge.IsListening,
                GpuName: activeDecGpu.ShortName,
                GpuPowerWatts: pwr.Available ? pwr.Watts : null,
                CpuName: _cpuModelName,
                CpuPowerWatts: cpuWattsGlobal,
                IsRecording: isRec,
                RecordedSamples: recSamples,
                RecordedSeconds: recSecs,
                RecordingNote: recNote);
        }

        // Case B: Active GPU hardware encode only (e.g., Premiere/Resolve/Jianying/OBS exporting)
        if (activeEncGpu != null && activeEncEng != null && bestEnc >= 1.0)
        {
            var pwr = _powerService.ReadOnce(activeEncGpu);
            string procText = !string.IsNullOrEmpty(activeEncEng.ActiveEncodeProcess)
                ? $"活跃进程 · 硬编: {activeEncEng.ActiveEncodeProcess}"
                : "活跃进程 · 硬件编码活跃";
            return new OsdDisplaySnapshot(
                Mode: OsdDecodeMode.HardwareEncode,
                HardwareName: activeEncGpu.ShortName,
                PowerLabel: "编码显卡功耗",
                PowerAvailable: pwr.Available,
                PowerWatts: pwr.Watts,
                PowerSource: pwr.Available ? pwr.Source : pwr.Reason,
                DecodePercent: 0,
                EncodePercent: bestEnc,
                Render3DPercent: activeEncEng.Effective3DPercent,
                ActiveProcessText: procText,
                Stream: effectiveStream,
                BridgeListening: _osdBridge.IsListening,
                GpuName: activeEncGpu.ShortName,
                GpuPowerWatts: pwr.Available ? pwr.Watts : null,
                CpuName: _cpuModelName,
                CpuPowerWatts: cpuWattsGlobal,
                IsRecording: isRec,
                RecordedSamples: recSamples,
                RecordedSeconds: recSecs,
                RecordingNote: recNote);
        }

        // Case C: Browser video actively playing OR local video player rendering with 0% GPU hardware decode -> CPU Software Decode!
        bool localPlayerSw = active3dEng != null && best3d >= 2.0 && IsKnownLocalVideoPlayer(active3dEng.Active3DProcess);
        if ((stream != null && !stream.IsPaused) || localPlayerSw)
        {
            var renderGpu = active3dGpu ?? hwGpus.FirstOrDefault();
            var renderGpuPwr = renderGpu != null ? _powerService.ReadOnce(renderGpu) : new GpuCodecCompare.Power.Reading();
            string procText = localPlayerSw
                ? $"本地播放器软解 · {active3dEng!.Active3DProcess} (渲染卡 {active3dGpu?.ShortName} 3D {best3d:0.#}%)"
                : "所有显卡硬解均为 0%，当前由 CPU 软件解码";
            string srcNote = cpuPwrGlobal.Available ? cpuPwrGlobal.Source : cpuPwrGlobal.Reason;
            if (renderGpu != null && renderGpuPwr.Available)
                srcNote = $"{srcNote} · 渲染卡 {renderGpu.ShortName} {renderGpuPwr.Watts:0.1}W";
            return new OsdDisplaySnapshot(
                Mode: OsdDecodeMode.SoftwareDecode,
                HardwareName: _cpuModelName,
                PowerLabel: "CPU封装功耗",
                PowerAvailable: cpuPwrGlobal.Available,
                PowerWatts: cpuPwrGlobal.Watts,
                PowerSource: srcNote,
                DecodePercent: 0,
                EncodePercent: 0,
                Render3DPercent: best3d,
                ActiveProcessText: procText,
                Stream: effectiveStream,
                BridgeListening: _osdBridge.IsListening,
                GpuName: renderGpu?.ShortName ?? "",
                GpuPowerWatts: renderGpuPwr.Available ? renderGpuPwr.Watts : null,
                CpuName: _cpuModelName,
                CpuPowerWatts: cpuWattsGlobal,
                IsRecording: isRec,
                RecordedSamples: recSamples,
                RecordedSeconds: recSecs,
                RecordingNote: recNote);
        }

        // Case D: Active GPU 3D/Compute rendering (e.g., DaVinci/PR color grading, Jianying preview, games)
        // Ignore low-utilization desktop compositor jitter (dwm/explorer/etc. when moving mouse on desktop).
        double render3dThreshold = (active3dEng != null && IsDesktopShellProcess(active3dEng.Active3DProcess)) ? 25.0 : 8.0;
        if (active3dGpu != null && active3dEng != null && best3d >= render3dThreshold)
        {
            var pwr = _powerService.ReadOnce(active3dGpu);
            string procText = !string.IsNullOrEmpty(active3dEng.Active3DProcess)
                ? $"活跃进程 · 3D/渲染: {active3dEng.Active3DProcess}"
                : "活跃进程 · GPU 3D/计算活跃";
            return new OsdDisplaySnapshot(
                Mode: OsdDecodeMode.GpuRender3D,
                HardwareName: active3dGpu.ShortName,
                PowerLabel: "渲染显卡功耗",
                PowerAvailable: pwr.Available,
                PowerWatts: pwr.Watts,
                PowerSource: pwr.Available ? pwr.Source : pwr.Reason,
                DecodePercent: 0,
                EncodePercent: 0,
                Render3DPercent: best3d,
                ActiveProcessText: procText,
                Stream: effectiveStream,
                BridgeListening: _osdBridge.IsListening,
                GpuName: active3dGpu.ShortName,
                GpuPowerWatts: pwr.Available ? pwr.Watts : null,
                CpuName: _cpuModelName,
                CpuPowerWatts: cpuWattsGlobal,
                IsRecording: isRec,
                RecordedSamples: recSamples,
                RecordedSeconds: recSecs,
                RecordingNote: recNote);
        }

        var idleGpu = (SelectedGpu != null && !SelectedGpu.IsSoftware) ? SelectedGpu : hwGpus.FirstOrDefault();
        var idleGpuPwr = (isRec && idleGpu != null) ? _powerService.ReadOnce(idleGpu) : new GpuCodecCompare.Power.Reading();
        return new OsdDisplaySnapshot(
            Mode: OsdDecodeMode.Idle,
            HardwareName: $"空闲 · 自动监测 {hwGpus.Count} 张显卡 + CPU",
            PowerLabel: "实时功耗",
            PowerAvailable: false,
            PowerWatts: 0,
            PowerSource: "播放视频或渲染时自动锁定活跃硬件",
            DecodePercent: 0,
            EncodePercent: 0,
            Render3DPercent: best3d,
            ActiveProcessText: "活跃进程 · 空闲",
            Stream: effectiveStream,
            BridgeListening: _osdBridge.IsListening,
            GpuName: idleGpu?.ShortName ?? "",
            GpuPowerWatts: idleGpuPwr.Available ? idleGpuPwr.Watts : null,
            CpuName: _cpuModelName,
            CpuPowerWatts: cpuWattsGlobal,
            IsRecording: isRec,
            RecordedSamples: recSamples,
            RecordedSeconds: recSecs,
            RecordingNote: recNote);
    }

    public string? FindBrowserExtensionDirectory()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "browser-extension"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "browser-extension")),
            Path.Combine(Directory.GetCurrentDirectory(), "browser-extension")
        ];
        return candidates.FirstOrDefault(d => Directory.Exists(d) && File.Exists(Path.Combine(d, "manifest.json")));
    }

    public void OpenBrowserExtensionFolder()
    {
        string? dir = FindBrowserExtensionDirectory();
        if (dir != null)
        {
            try { Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true }); } catch { }
            AppendLog($"已打开浏览器扩展目录: {dir}");
        }
        else
        {
            MessageBox.Show("未找到 browser-extension 文件夹，请确认已解压完整便携包。", "未找到扩展目录", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    public void LaunchMonitorBrowser()
    {
        EnsureOsdBridgeStarted();
        string? extDir = FindBrowserExtensionDirectory();
        if (extDir == null)
        {
            MessageBox.Show("未找到内置 browser-extension 扩展目录，请确认已解压完整便携包。", "无法启动监控浏览器", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string? browserExe = new[]
        {
            Path.Combine(pfx86, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(pfx86, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(localAppData, @"Google\Chrome\Application\chrome.exe")
        }.FirstOrDefault(File.Exists);

        if (browserExe == null)
        {
            MessageBox.Show("本机未检测到 Microsoft Edge 或 Google Chrome，请手动在浏览器中加载扩展。", "未找到支持的浏览器", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string profileDir = Path.Combine(localAppData, "GpuCodecCompare", "osd-browser-profile");
        Directory.CreateDirectory(profileDir);

        string args = $"--user-data-dir=\"{profileDir}\" --load-extension=\"{extDir}\" --no-first-run --no-default-browser-check";
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = browserExe,
                Arguments = args,
                UseShellExecute = false
            });
            string bName = Path.GetFileNameWithoutExtension(browserExe);
            StatusText = $"已启动监控模式浏览器 ({bName})，打开任意视频网站即可在 OSD 查看编码与位深";
            AppendLog($"已启动监控模式浏览器: {browserExe} (自动加载扩展: {extDir})");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"启动监控模式浏览器失败：{ex.Message}", "启动失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public MainViewModel()
    {
        _ffmpegLocator = new FfmpegLocator();
        _localMediaProbe = new LocalMediaProbeService(_ffmpegLocator);
        _sourceManager = new SourceMediaManager(_ffmpegLocator);
        _powerService = new PowerTelemetryService();
        _runner = new BenchmarkRunner(_ffmpegLocator, _sourceManager, _powerService);

        foreach (string k in CodecCatalog.DefaultSoloCodecs)
        {
            var item = new ToggleOptionItem { Key = k, Label = CodecCatalog.Codecs[k].DisplayName, IsChecked = true };
            item.Changed += OnOptionsChanged;
            CodecItems.Add(item);
        }
        foreach (var kv in CodecCatalog.Resolutions)
        {
            var item = new ToggleOptionItem { Key = kv.Key, Label = kv.Key, IsChecked = true };
            item.Changed += OnOptionsChanged;
            ResolutionItems.Add(item);
        }
        foreach (var (k, lbl) in new[] { ("420", "4:2:0"), ("422", "4:2:2"), ("444", "4:4:4") })
        {
            var item = new ToggleOptionItem { Key = k, Label = lbl, IsChecked = true };
            item.Changed += OnOptionsChanged;
            ChromaItems.Add(item);
        }
        foreach (var (k, lbl) in new[] { ("8", "8-bit"), ("10", "10-bit"), ("12", "12-bit") })
        {
            var item = new ToggleOptionItem { Key = k, Label = lbl, IsChecked = true };
            item.Changed += OnOptionsChanged;
            BitDepthItems.Add(item);
        }

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _liveTimer.Tick += (_, _) => PollLiveTelemetry();
    }

    public GpuTargetInfo? SelectedGpu
    {
        get => _selectedGpu;
        set
        {
            if (_selectedGpu != value)
            {
                _selectedGpu = value;
                _manualPinnedProfile = null;
                OnPropertyChanged();
                _powerService.SetLiveTarget(value, _enablePower);
                _ffmpegLocator.LocateForTarget(value);
                NativeCaps.Clear();
                if (value != null)
                    foreach (var cap in value.StartupNativeCapabilities) NativeCaps.Add(cap);
                if (value?.IsSoftware == true && IsNativeEngine)
                    IsNativeEngine = false;
                RefreshEngineBadge();
                RefreshStartupSupport();
                OnOptionsChanged();
            }
        }
    }

    public bool IsNativeEngine
    {
        get => _isNativeEngine;
        set
        {
            if (_isNativeEngine != value)
            {
                _isNativeEngine = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsFfmpegEngine));
                RefreshEngineBadge();
                RefreshStartupSupport();
                OnOptionsChanged();
            }
        }
    }

    public bool IsFfmpegEngine
    {
        get => !_isNativeEngine;
        set => IsNativeEngine = !value;
    }

    private enum TestRunMode { Basic, Realtime, Stress }
    private bool _stress;

    private bool _codecScope = true;
    private TestRunMode _testRunMode = TestRunMode.Basic;
    private readonly Dictionary<(BenchPipelineMode, bool, int), (List<BenchCellResult> Rows, BenchmarkSessionReport? Report)> _byMode = new();

    public bool IsRealtimeMode
    {
        get => _testRunMode == TestRunMode.Realtime;
        set { if (value) SetRunMode(TestRunMode.Realtime); }
    }

    public bool IsCodecTestMode
    {
        get => _codecScope;
        set { if (value) SetScopeMode(true); }
    }

    public bool IsPlatformPerformanceMode
    {
        get => !_codecScope;
        set { if (value) SetScopeMode(false); }
    }

    public bool IsStressMode
    {
        get => _testRunMode == TestRunMode.Stress;
        set { if (value) SetRunMode(TestRunMode.Stress); }
    }
    public Visibility ExtraMetricsVisibility => IsBasicMode ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CapacityVisibility => IsRealtimeMode ? Visibility.Visible : Visibility.Collapsed;

    public bool CanChooseTarget => CanEditOptions && IsRealtimeMode;
    public string MatrixLegend => IsRealtimeMode
        ? $"多路测试  ·  每路实时输入 {CurrentTargetFps} FPS  ·  最大达标路数与同期平均功耗  ·  黄底显示单路实测帧率  ·  ≥ 表示已验证下限"
        : _stress
        ? "满载测试  ·  同时运行时分列编、解 FPS  ·  同期平均功耗  ·  * 满载未确认  ·  共享 含其他单元"
        : "基准测试  ·  格式支持  ·  单路稳态 FPS";
    public bool IsBasicMode
    {
        get => _testRunMode == TestRunMode.Basic;
        set { if (value) SetRunMode(TestRunMode.Basic); }
    }

    private void SetScopeMode(bool codecScope)
    {
        if (IsRunning || _codecScope == codecScope) return;
        _codecScope = codecScope;
        ApplyTestSelection(resetCache: true);
    }

    private void SetRunMode(TestRunMode mode)
    {
        if (IsRunning || _testRunMode == mode) return;
        _testRunMode = mode;
        ApplyTestSelection();
    }

    private void ApplyTestSelection(bool resetCache = false)
    {
        BenchPipelineMode pipeline = _testRunMode switch
        {
            TestRunMode.Basic => BenchPipelineMode.Basic,
            TestRunMode.Realtime => BenchPipelineMode.RealtimeCapacity,
            _ => BenchPipelineMode.RealPlayback
        };
        SetPipelineMode(pipeline, _testRunMode == TestRunMode.Stress, force: true, resetCache: resetCache);
    }

    private void SetPipelineMode(BenchPipelineMode mode, bool stress = false, bool force = false, bool resetCache = false, bool saveCurrent = true)
    {
        if (IsRunning || (!force && _pipelineMode == mode && _stress == stress)) return;
        if (resetCache)
            _byMode.Clear();
        else if (saveCurrent)
            _byMode[(_pipelineMode, _stress, _pipelineMode == BenchPipelineMode.RealtimeCapacity ? CurrentTargetFps : 0)] = (MatrixRows.Select(r => r.Model).ToList(), _lastReport);
        _stress = stress;
        _testRunMode = stress ? TestRunMode.Stress :
            mode == BenchPipelineMode.RealtimeCapacity ? TestRunMode.Realtime : TestRunMode.Basic;
        OnPropertyChanged(nameof(IsStressMode));
        OnPropertyChanged(nameof(FullLoadVisibility));
        OnPropertyChanged(nameof(NormalRateVisibility));
        OnPropertyChanged(nameof(CanChooseTarget));
        _pipelineMode = mode;
        OnPropertyChanged(nameof(RealtimeTargetVisibility));
        NotifyTargetFps();
        OnPropertyChanged(nameof(MatrixLegend));
        OnPropertyChanged(nameof(IsRealtimeMode));
        OnPropertyChanged(nameof(IsCodecTestMode));
        OnPropertyChanged(nameof(IsPlatformPerformanceMode));
        OnPropertyChanged(nameof(IsBasicMode));
        OnPropertyChanged(nameof(ExtraMetricsVisibility));
        OnPropertyChanged(nameof(CapacityVisibility));
        _lastReport = null;
        if (SelectedGpu != null)
        {
            var opts = BuildCurrentOptions();
            if (!resetCache && _byMode.TryGetValue((mode, stress, IsRealtimeMode ? CurrentTargetFps : 0), out var saved) && saved.Rows.Count > 0)
            {
                _lastReport = saved.Report;
                if (_lastReport != null) _lastReport.Options.TargetStreamFps = CurrentTargetFps;
                foreach (var row in saved.Rows) row.RecalculateSmoothStreams(CurrentTargetFps);
                PopulateMatrixFromPlan(opts, saved.Rows);
            }
            else PopulateMatrixFromPlan(opts, _runner.BuildMatrixPlan(SelectedGpu, opts));
        }
        OnPropertyChanged(nameof(CanExport));
    }

    public bool IsTargetFps30
    {
        get => CurrentTargetFps == 30;
        set { if (value) SetTargetStreamFps(30); }
    }

    public bool IsTargetFps60
    {
        get => CurrentTargetFps == 60;
        set { if (value) SetTargetStreamFps(60); }
    }

    public Visibility RealtimeTargetVisibility => IsRealtimeMode ? Visibility.Visible : Visibility.Collapsed;

    public bool IsTargetFps120
    {
        get => CurrentTargetFps == 120;
        set { if (value && IsRealtimeMode) SetTargetStreamFps(120); }
    }

    private void NotifyTargetFps()
    {
        OnPropertyChanged(nameof(IsTargetFps30));
        OnPropertyChanged(nameof(IsTargetFps60));
        OnPropertyChanged(nameof(IsTargetFps120));
    }

    private void SetTargetStreamFps(int fps)
    {
        if (IsRunning || !IsRealtimeMode || CurrentTargetFps == fps) return;
        _byMode[(_pipelineMode, false, CurrentTargetFps)] = (MatrixRows.Select(r => r.Model).ToList(), _lastReport);
        _realtimeTargetFps = fps;
        SetPipelineMode(_pipelineMode, force: true, saveCurrent: false);
    }

    public bool UniformBitrate
    {
        get => _uniformBitrate;
        set { if (_uniformBitrate != value) { _uniformBitrate = value; OnPropertyChanged(); } }
    }

    public bool EnablePower
    {
        get => _enablePower;
        set { if (_enablePower != value) { _enablePower = value; OnPropertyChanged(); _powerService.SetLiveTarget(_selectedGpu, value); } }
    }

    private bool _includeCombined = true;
    public bool IncludeCombined
    {
        get => _includeCombined;
        set { if (_includeCombined != value) { _includeCombined = value; OnPropertyChanged(); OnOptionsChanged(); } }
    }
    public Visibility NormalRateVisibility => IsStressMode ? Visibility.Collapsed : Visibility.Visible;
    public Visibility FullLoadVisibility => IsStressMode ? Visibility.Visible : Visibility.Collapsed;
    public bool IncludeDecode
    {
        get => _includeDecode;
        set { if (_includeDecode != value) { _includeDecode = value; OnPropertyChanged(); OnOptionsChanged(); } }
    }

    public bool IncludeEncode
    {
        get => _includeEncode;
        set { if (_includeEncode != value) { _includeEncode = value; OnPropertyChanged(); OnOptionsChanged(); } }
    }

    public bool IsSpeedStd { get => _speedTier == BenchSpeedTier.Standard; set { if (value) SetSpeedTier(BenchSpeedTier.Standard); } }
    public bool IsSpeedPrec { get => _speedTier == BenchSpeedTier.Precision; set { if (value) SetSpeedTier(BenchSpeedTier.Precision); } }

    private void SetSpeedTier(BenchSpeedTier tier)
    {
        _speedTier = tier;
        OnPropertyChanged(nameof(IsSpeedStd));
        OnPropertyChanged(nameof(IsSpeedPrec));
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set { if (_isRunning != value) { _isRunning = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanEditOptions)); OnPropertyChanged(nameof(CanChooseTarget)); OnPropertyChanged(nameof(CanExport)); } }
    }

    public bool CanEditOptions => !_isRunning && !_initializingHardware;
    public string StartupHardwareSummary { get => _startupHardwareSummary; private set { _startupHardwareSummary = value; OnPropertyChanged(); } }
    public bool CanExport => !_isRunning && (_lastReport != null || MatrixRows.Any(r => r.Model.State != CellRunState.Pending));
    public string LastExportDirectory => _lastExportDirectory;
    public string CpuModelText => _cpuModelName;
    public bool IsFfmpegMissing => !_ffmpegLocator.HasCompatibleToolchain;
    public Visibility FfmpegMissingVisibility => IsFfmpegMissing ? Visibility.Visible : Visibility.Collapsed;
    public string FfmpegDownloadLabel => _ffmpegLocator.HasRecommendedDownload
        ? $"⬇ 下载适配版 FFmpeg {_ffmpegLocator.RecommendedProfile.VersionTag}"
        : "无已知适配下载版本";

    public bool IsDarkTheme
    {
        get => _isDarkTheme;
        set { if (_isDarkTheme != value) { _isDarkTheme = value; OnPropertyChanged(); OnPropertyChanged(nameof(ThemeToggleLabel)); OnPropertyChanged(nameof(ThemeIcon)); } }
    }
    public string ThemeToggleLabel => _isDarkTheme ? "☀ 浅色模式" : "🌙 深色模式";
    public string ThemeIcon => _isDarkTheme ? "☀" : "🌙";
    public string UpdateButtonLabel { get => _updateButtonLabel; private set { if (_updateButtonLabel != value) { _updateButtonLabel = value; OnPropertyChanged(); } } }

    public double ProgressPercent { get => _progressPercent; private set { _progressPercent = value; OnPropertyChanged(); } }
    public string StatusText { get => _statusText; private set { _statusText = value; OnPropertyChanged(); } }
    public string EngineStatusBadge { get => _engineStatusBadge; private set { _engineStatusBadge = value; OnPropertyChanged(); } }
    public string LivePowerText { get => _livePowerText; private set { _livePowerText = value; OnPropertyChanged(); } }
    public double LivePowerPercent { get => _livePowerPercent; private set { _livePowerPercent = value; OnPropertyChanged(); } }
    public string LiveDecodeText { get => _liveDecodeText; private set { _liveDecodeText = value; OnPropertyChanged(); } }
    public double LiveDecodePercent { get => _liveDecodePercent; private set { _liveDecodePercent = value; OnPropertyChanged(); } }
    public string LiveEncodeText { get => _liveEncodeText; private set { _liveEncodeText = value; OnPropertyChanged(); } }
    public double LiveEncodePercent { get => _liveEncodePercent; private set { _liveEncodePercent = value; OnPropertyChanged(); } }
    public string LiveNote { get => _liveNote; private set { _liveNote = value; OnPropertyChanged(); } }
    public string DecodeSummaryText { get => _decodeSummaryText; private set { _decodeSummaryText = value; OnPropertyChanged(); } }
    public string EncodeSummaryText { get => _encodeSummaryText; private set { _encodeSummaryText = value; OnPropertyChanged(); } }

    public BenchOptions BuildCurrentOptions()
    {
        var combos = new List<string>();
        foreach (var c in ChromaItems.Where(i => i.IsChecked))
        {
            foreach (var b in BitDepthItems.Where(i => i.IsChecked))
            {
                string key = $"{c.Key}-{b.Key}";
                if (CodecCatalog.Combos.ContainsKey(key)) combos.Add(key);
            }
        }
        return new BenchOptions
        {
            EngineMode = _isNativeEngine ? BenchEngineMode.NativeD3d11Mf : BenchEngineMode.Ffmpeg,
            PipelineMode = _pipelineMode,
            MultiStream = !IsBasicMode,
            CodecScope = _codecScope,
            StressTest = _stress,
            SpeedTier = _speedTier,
            TargetStreamFps = CurrentTargetFps,
            UniformBitrate = _uniformBitrate,
            EnablePowerSampling = _enablePower,
            IncludeDecode = _includeDecode,
            IncludeEncode = _includeEncode,
            IncludeCombined = _stress && _includeCombined,
            Codecs = CodecItems.Where(i => i.IsChecked).Select(i => i.Key).ToList(),
            Resolutions = ResolutionItems.Where(i => i.IsChecked).Select(i => i.Key).ToList(),
            Combos = combos
        };
    }

    public async Task InitializeHardwareAsync()
    {
        if (_startupStarted) return;
        _startupStarted = true;
        var ct = _startupCts.Token;
        List<GpuTargetInfo> targets;
        bool scanFailed = false;
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (_initializingHardware && !ct.IsCancellationRequested)
                {
                    StatusText = message;
                    StartupHardwareSummary = message;
                }
            });
            targets = await StartupHardwareScanner.ScanAsync(_ffmpegLocator, _sourceManager, progress, ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            scanFailed = true;
            AppendLog($"启动硬件预检未完成：{ex.Message}");
            try { targets = await Task.Run(() => GpuDiscoveryService.DiscoverTargets(), ct); }
            catch (OperationCanceledException) { return; }
            catch { targets = []; }
        }
        if (ct.IsCancellationRequested) return;

        foreach (var target in targets)
        {
            Gpus.Add(target);
            if (target.IsSoftware) continue;
            foreach (var cap in target.StartupCapabilities)
                AppendLog($"{target.ShortName} · {CodecCatalog.Codecs[cap.CodecKey].DisplayName} {cap.ComboKey} · FFmpeg 解：{cap.DecodeDetail} · 编：{cap.EncodeDetail} · 原生：{cap.NativeDetail}");
            AppendLog($"{target.ShortName} · 驱动可见节点 {target.EngineCountLabel} · {target.EngineCountSource}");
        }
        SelectedGpu = Gpus.FirstOrDefault(g => !g.IsSoftware) ?? Gpus.FirstOrDefault();
        RefreshEngineBadge();
        RefreshStartupSupport();
        _initializingHardware = false;
        OnPropertyChanged(nameof(CanEditOptions));
        OnPropertyChanged(nameof(CanChooseTarget));
        StatusText = scanFailed ? "硬件预检未完整完成，可选择项目实测" : "硬件预检完成，可选择测试项目";
        _liveTimer.Start();
        _ = CheckUpdateSilentlyOnStartupAsync();
    }

    private void RefreshStartupSupport()
    {
        var gpu = SelectedGpu;
        if (gpu == null || gpu.IsSoftware)
        {
            StartupHardwareSummary = gpu == null ? "未检测到可用设备" : "CPU 软件编解码";
            foreach (var item in CodecItems) item.SupportHint = "";
            return;
        }
        var caps = gpu.StartupCapabilities;
        string Names(IEnumerable<StartupCodecCapability> entries) =>
            string.Join("、", entries.Select(c => CodecCatalog.Codecs[c.CodecKey].DisplayName).DefaultIfEmpty("未确认"));
        string dec = Names(caps.Where(c => IsNativeEngine ? c.NativeDecodeSupported : c.FfmpegDecodeSupported));
        string enc = Names(caps.Where(c => IsNativeEngine ? c.NativeEncodeSupported : c.FfmpegEncodeSupported));
        string route = IsNativeEngine ? "原生驱动预检" : $"FFmpeg 启动预检 ({gpu.StartupFfmpegVersion})";
        StartupHardwareSummary = $"{route} · 解码：{dec} · 编码：{enc} · 引擎节点：{gpu.EngineCountLabel}";
        foreach (var item in CodecItems)
        {
            var cap = caps.FirstOrDefault(c => c.CodecKey == item.Key);
            item.SupportHint = cap == null ? "启动时未确认，选择后可实测" :
                $"{cap.ComboKey} 启动预检\nFFmpeg 解码：{cap.DecodeDetail}\nFFmpeg 编码：{cap.EncodeDetail}\n原生驱动：{cap.NativeDetail}";
        }
    }

    private void RefreshEngineBadge()
    {
        string nativeInfo = _runner.GetEngine(BenchEngineMode.NativeD3d11Mf).GetVersionInfo();
        string ffInfo = _ffmpegLocator.VersionSummary;
        string compatSuffix = "";
        if (!_ffmpegLocator.HasCompleteToolchain)
        {
            compatSuffix = _ffmpegLocator.HasRecommendedDownload
                ? $" · ⚠ 推荐下载适配版 FFmpeg {_ffmpegLocator.RecommendedProfile.VersionTag}"
                : $" · ⚠ {_ffmpegLocator.RecommendationReason}";
        }
        else if (!_ffmpegLocator.IsCompatibleWithTarget)
        {
            compatSuffix = $" · ⚠ {_ffmpegLocator.IncompatibilityReason}";
        }
        else if (_ffmpegLocator.TargetNvidiaDriverVersion.HasValue)
        {
            compatSuffix = $" · 已适配 NVIDIA 驱动 {_ffmpegLocator.TargetNvidiaDriverVersion:F2}";
        }

        string ffWarn = _ffmpegLocator.HasCompleteToolchain ? "" : " · ⚠ 未检测到 FFmpeg (缺解码素材与PSNR校验)";
        EngineStatusBadge = _isNativeEngine
            ? $"当前: 原生引擎 ({nativeInfo}){ffWarn}"
            : $"当前: FFmpeg 引擎 ({ffInfo}{compatSuffix})";
        OnPropertyChanged(nameof(CurrentFfmpegTag));
        OnPropertyChanged(nameof(IsFfmpegMissing));
        OnPropertyChanged(nameof(FfmpegMissingVisibility));
        OnPropertyChanged(nameof(FfmpegDownloadLabel));
    }

    private bool _changingScope;

    public void SetTestScope(bool selected)
    {
        if (IsRunning) return;
        var items = CodecItems.Concat(ResolutionItems).Concat(ChromaItems).Concat(BitDepthItems);
        if (IncludeDecode == selected && IncludeEncode == selected && (!_stress || IncludeCombined == selected) && items.All(i => i.IsChecked == selected)) return;
        _changingScope = true;
        try
        {
            foreach (var item in items) item.IsChecked = selected;
            IncludeDecode = IncludeEncode = selected;
            if (_stress) IncludeCombined = selected;
        }
        finally { _changingScope = false; }
        OnOptionsChanged();
    }

    private void OnOptionsChanged()
    {
        if (!_changingScope && !IsRunning) RebuildMatrixSkeleton();
    }

    public void RebuildMatrixSkeleton()
    {
        _byMode.Clear();
        _lastReport = null;
        OnPropertyChanged(nameof(CanExport));
        if (SelectedGpu == null) return;
        var opts = BuildCurrentOptions();
        var plan = _runner.BuildMatrixPlan(SelectedGpu, opts);
        PopulateMatrixFromPlan(opts, plan);
    }

    private Dictionary<string, BenchCellRowViewModel> PopulateMatrixFromPlan(BenchOptions opts, List<BenchCellResult> plan)
    {
        MatrixRows.Clear();
        Matrix2DRows.Clear();
        var cols = new List<MatrixColumnSpec>();
        foreach (string res in opts.Resolutions)
        {
            foreach (string cb in opts.Combos)
            {
                cols.Add(new MatrixColumnSpec($"{res}|{cb}", res, cb));
            }
        }
        Matrix2DColumns = cols;

        var vmById = new Dictionary<string, BenchCellRowViewModel>(plan.Count);
        var rowMap = new Dictionary<string, MatrixRowViewModel>(StringComparer.OrdinalIgnoreCase);

        // Preserve exact row order: Decode rows then Encode rows in catalog order
        var dirs = new List<CodecDirection>();
        if (opts.IncludeDecode) dirs.Add(CodecDirection.Decode);
        if (opts.IncludeEncode) dirs.Add(CodecDirection.Encode);
        if (opts.RunCombined) dirs.Add(CodecDirection.Combined);

        foreach (var dir in dirs)
        {
            string dirText = dir == CodecDirection.Combined ? "编解码同时满载" :
                (dir == CodecDirection.Decode ? "解码" : "编码") + (opts.StressTest ? "满载" : "");
            foreach (string ck in opts.Codecs)
            {
                if (!CodecCatalog.Codecs.TryGetValue(ck, out var desc)) continue;
                string rk = $"{dir}|{ck}";
                var r = new MatrixRowViewModel { RowHeader = $"{desc.DisplayName} {dirText}", Direction = dir, CodecKey = ck, IsSectionStart = dir != dirs[0] && !rowMap.Values.Any(row => row.Direction == dir) };
                rowMap[rk] = r;
                Matrix2DRows.Add(r);
            }
        }

        foreach (var cell in plan)
        {
            var vm = new BenchCellRowViewModel(cell);
            MatrixRows.Add(vm);
            vmById[cell.Id] = vm;
            string rk = $"{cell.Direction}|{cell.CodecKey}";
            string colKey = $"{cell.ResolutionName}|{cell.ComboKey}";
            if (rowMap.TryGetValue(rk, out var mRow))
                mRow.CellsByColKey[colKey] = vm;
        }

        MatrixStructureChanged?.Invoke();
        return vmById;
    }

    private async Task CheckUpdateSilentlyOnStartupAsync()
    {
        try
        {
            await Task.Delay(2000);
            var (ok, info, _) = await AppAutoUpdater.CheckLatestReleaseAsync(CancellationToken.None);
            if (ok && info != null && info.HasUpdate)
            {
                _pendingUpdateInfo = info;
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    UpdateButtonLabel = $"🆕 发现新版 {info.LatestTag}";
                    AppendLog($"检测到新版本 {info.LatestTag}（当前 v{info.CurrentVersion}），点击右上角按钮可一键更新。");
                });
            }
        }
        catch { }
    }

    public async Task CheckAndApplyUpdateAsync()
    {
        if (IsRunning) return;
        _runCts = new CancellationTokenSource();
        IsRunning = true;
        ProgressPercent = 0;
        StatusText = "正在检查 GitHub 最新版本...";

        try
        {
            var (ok, info, err) = await AppAutoUpdater.CheckLatestReleaseAsync(_runCts.Token);
            if (!ok || info == null)
            {
                StatusText = err;
                AppendLog(err);
                MessageBox.Show($"{err}\n\n请检查网络连接后重试。", "检查更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!info.HasUpdate)
            {
                UpdateButtonLabel = "🔄 检查更新";
                StatusText = $"当前已是最新版本 (v{info.CurrentVersion})";
                AppendLog($"检查更新: 当前已是最新版本 v{info.CurrentVersion}（GitHub 最新 {info.LatestTag}）。");
                MessageBox.Show($"当前已是最新版本 v{info.CurrentVersion}（GitHub 最新正式版：{info.LatestTag}）。",
                    "已是最新版本", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _pendingUpdateInfo = info;
            UpdateButtonLabel = $"🆕 发现新版 {info.LatestTag}";
            StatusText = $"发现新版本 {info.LatestTag}（当前 v{info.CurrentVersion}）";

            bool shouldUpdate = ConfirmAppUpdate != null
                ? ConfirmAppUpdate(info)
                : MessageBox.Show($"发现新版本 {info.LatestTag}，是否立即下载更新并自动重启？", "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes;

            if (!shouldUpdate) return;

            var progress = new Progress<AppUpdateProgress>(p =>
            {
                StatusText = p.Stage;
                if (p.TotalBytes > 0) ProgressPercent = p.Percent;
            });

            var (dlOk, scriptPath, dlMsg) = await AppAutoUpdater.DownloadAndStageUpdateAsync(
                info,
                progress,
                logMsg => Application.Current.Dispatcher.Invoke(() => AppendLog(logMsg)),
                _runCts.Token);

            StatusText = dlMsg;
            if (!dlOk)
            {
                MessageBox.Show(dlMsg, "自动更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            AppendLog($"更新已就绪，正在退出并启动自动替换脚本至 {info.LatestTag}...");
            AppAutoUpdater.LaunchUpdaterScript(scriptPath);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            StatusText = "更新已取消";
            AppendLog("软件更新已取消。");
        }
        catch (Exception ex)
        {
            StatusText = $"更新异常: {ex.Message}";
            AppendLog($"软件更新异常: {ex}");
            MessageBox.Show($"更新异常：{ex.Message}", "更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsRunning = false;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    public bool IsProfileInstalled(FfmpegVersionProfile profile) =>
        _ffmpegLocator.FindInstalledProfileBinary(profile.VersionTag) != null;



    public async Task<bool> SelectOrDownloadFfmpegProfileAsync(FfmpegVersionProfile profile, bool forceDownload = false)
    {
        if (IsRunning) return false;
        if (!forceDownload && _ffmpegLocator.TryUseInstalledVersion(profile, SelectedGpu))
        {
            _manualPinnedProfile = profile;
            RefreshEngineBadge();
            StatusText = $"已切换至本地 {_ffmpegLocator.VersionSummary}";
            AppendLog($"手动切换 FFmpeg 版本: {_ffmpegLocator.VersionSummary} ({_ffmpegLocator.FfmpegPath})");
            return true;
        }
        if (profile.DownloadUrls.Length == 0)
        {
            StatusText = $"无法加载本地 FFmpeg {profile.VersionTag}，请检查安装路径。";
            return false;
        }
        bool ok = await DownloadFfmpegAsync(profile);
        return ok;
    }

    public async Task<bool> DownloadFfmpegAsync(FfmpegVersionProfile? profileOverride = null)
    {
        if (IsRunning) return false;
        var rec = FfmpegAutoDownloader.RecommendForTarget(SelectedGpu);
        var profile = profileOverride ?? rec.Profile;
        if (profileOverride == null && profile.MaxCompatibleMajor > rec.MaxCompatibleMajor)
        {
            StatusText = rec.Reason;
            MessageBox.Show(rec.Reason, "无已知适配下载版本", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        string verTag = profile.VersionTag;
        _runCts = new CancellationTokenSource();
        IsRunning = true;
        ProgressPercent = 0;
        StatusText = $"正在准备下载 FFmpeg {verTag} 便携组件...";
        if (profileOverride == null) AppendLog($"显卡匹配结果: {rec.Reason}");
        AppendLog($"开始自动下载 FFmpeg {verTag} + ffprobe 便携组件...");

        try
        {
            var progress = new Progress<FfmpegDownloadProgress>(p =>
            {
                StatusText = p.Stage;
                if (p.TotalBytes > 0) ProgressPercent = p.Percent;
            });

            var (ok, msg) = await FfmpegAutoDownloader.DownloadAndInstallAsync(
                _ffmpegLocator,
                SelectedGpu,
                profile,
                progress,
                logMsg => Application.Current.Dispatcher.Invoke(() => AppendLog(logMsg)),
                _runCts.Token);

            if (ok) _manualPinnedProfile = profile;
            RefreshEngineBadge();
            StatusText = msg;
            if (!ok)
            {
                MessageBox.Show(
                    $"{msg}\n\n你也可以手动下载 FFmpeg {verTag}：\n将 ffmpeg.exe / ffprobe.exe 放入程序同级的 ffmpeg\\{verTag}\\bin\\ 目录。",
                    "FFmpeg 自动下载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return ok;
        }
        catch (OperationCanceledException)
        {
            StatusText = "FFmpeg 下载已取消";
            AppendLog("FFmpeg 下载已由用户取消。");
            return false;
        }
        catch (Exception ex)
        {
            StatusText = $"FFmpeg 下载异常: {ex.Message}";
            AppendLog($"FFmpeg 下载异常: {ex}");
            MessageBox.Show($"FFmpeg 下载异常：{ex.Message}", "下载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            IsRunning = false;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private async Task<bool> EnsureFfmpegBeforeRunAsync(BenchOptions opts)
    {
        if (_manualPinnedProfile != null)
        {
            if (!_ffmpegLocator.TryUseInstalledVersion(_manualPinnedProfile, SelectedGpu))
                _ffmpegLocator.LocateForTarget(SelectedGpu);
        }
        else
        {
            _ffmpegLocator.LocateForTarget(SelectedGpu);
        }
        RefreshEngineBadge();

        bool isFfmpegMode = opts.EngineMode == BenchEngineMode.Ffmpeg;
        string recVer = _ffmpegLocator.RecommendedProfile.VersionTag;

        if (isFfmpegMode && _ffmpegLocator.HasCompatibleToolchain) return true;
        if (!isFfmpegMode && _ffmpegLocator.HasCompleteToolchain) return true;

        if (isFfmpegMode)
        {
            if (!_ffmpegLocator.HasRecommendedDownload)
            {
                if (_ffmpegLocator.HasCompleteToolchain)
                    return MessageBox.Show($"{_ffmpegLocator.RecommendationReason}\n\n当前版本 {_ffmpegLocator.ShortVersionLabel} 尚未确认兼容。是否继续进行实际硬件测试？",
                        "兼容性待确认", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
                MessageBox.Show(_ffmpegLocator.RecommendationReason, "无已知适配下载版本", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            if (_ffmpegLocator.HasCompleteToolchain && !_ffmpegLocator.IsCompatibleWithTarget)
            {
                var choice = PromptFfmpegMismatch != null
                    ? PromptFfmpegMismatch(_ffmpegLocator.IncompatibilityReason, _ffmpegLocator.ShortVersionLabel, recVer)
                    : FfmpegMismatchAction.Cancel;

                if (choice == FfmpegMismatchAction.Cancel) return false;
                if (choice == FfmpegMismatchAction.DownloadCompatible)
                {
                    _manualPinnedProfile = null;
                    return await DownloadFfmpegAsync(_ffmpegLocator.RecommendedProfile);
                }
                return true;
            }
            else
            {
                var rec = FfmpegAutoDownloader.RecommendForTarget(SelectedGpu);
                var ans = MessageBox.Show(
                    $"检测到本机未安装完整的 FFmpeg / ffprobe 组件。\n\n根据当前显卡（{rec.Reason}），推荐下载官方适配版 FFmpeg {recVer}（保存于程序目录 ffmpeg\\{recVer}\\bin\\，下次免下载）。\n\n是否立即自动下载并开始测试？",
                    $"需要适配版 FFmpeg {recVer}", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (ans != MessageBoxResult.Yes) return false;
                return await DownloadFfmpegAsync(rec.Profile);
            }
        }
        else
        {
            var ans = MessageBox.Show(
                $"Windows 原生解码测试需要完整的 FFmpeg / ffprobe 工具链生成并校验测试素材。\n\n是否立即自动下载 FFmpeg {FfmpegAutoDownloader.LatestProfile.VersionTag} 便携版，并在预检通过后开始测试？",
                "需要 FFmpeg 组件", MessageBoxButton.YesNo, MessageBoxImage.Question);
            return ans == MessageBoxResult.Yes && await DownloadFfmpegAsync(FfmpegAutoDownloader.LatestProfile);
        }
    }

    private async Task<bool> PrepareBenchmarkDependenciesAsync(BenchOptions opts, IReadOnlyList<BenchCellResult> plan)
    {
        if (BenchmarkRunner.RequiresFfmpeg(opts, plan) && !await EnsureFfmpegBeforeRunAsync(opts))
            return false;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            IReadOnlyList<BenchmarkDependencyIssue> issues;
            _runCts = new CancellationTokenSource();
            IsRunning = true;
            StatusText = "正在预检所选测项的测试组件...";
            AppendLog(StatusText);
            try
            {
                issues = await _runner.CheckDependenciesAsync(opts, plan, _runCts.Token, AppendLog);
            }
            catch (OperationCanceledException)
            {
                StatusText = "已取消组件预检";
                return false;
            }
            catch (Exception ex)
            {
                StatusText = $"组件预检失败：{ex.Message}";
                AppendLog(StatusText);
                MessageBox.Show(StatusText, "测试前组件检查", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            finally
            {
                IsRunning = false;
                _runCts.Dispose();
                _runCts = null;
            }

            if (issues.Count == 0) return true;
            string details = string.Join("\n", issues.Select(issue => issue.Detail));
            StatusText = "组件预检未通过，测试尚未开始";
            bool native = opts.EngineMode == BenchEngineMode.NativeD3d11Mf;
            var profile = native ? FfmpegAutoDownloader.LatestProfile : _ffmpegLocator.RecommendedProfile;
            if (attempt == 0 && issues.All(issue => issue.Kind == BenchmarkDependencyKind.Ffmpeg) &&
                (native || _ffmpegLocator.HasRecommendedDownload) && profile.DownloadUrls.Length > 0)
            {
                var answer = MessageBox.Show($"{details}\n\n是否下载完整的 FFmpeg {profile.VersionTag} 组件并重新预检？",
                    "测试前组件检查", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes || !await DownloadFfmpegAsync(profile))
                    return false;
                continue;
            }

            MessageBox.Show($"{details}\n\n请解决以上问题或调整所选测项后重新开始。已有测试结果保留。",
                "测试前组件检查", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        return false;
    }

    public async Task RunSingleCellAsync(BenchCellRowViewModel cellVm)
    {
        if (SelectedGpu == null || IsRunning) return;
        var opts = BuildCurrentOptions();
        if (!await PrepareBenchmarkDependenciesAsync(opts, [cellVm.Model])) return;

        _runCts = new CancellationTokenSource();
        IsRunning = true;
        string ffTag = opts.EngineMode == BenchEngineMode.Ffmpeg ? $"[{_ffmpegLocator.ShortVersionLabel}] " : "";
        StatusText = $"{ffTag}单格测试: {cellVm.Codec} {cellVm.Direction} {cellVm.Resolution} {cellVm.Spec}...";

        try
        {
            await _runner.RunSingleCellAsync(
                SelectedGpu,
                opts,
                cellVm.Model,
                onCellUpdated: _ => Application.Current.Dispatcher.Invoke(cellVm.Refresh),
                onLog: msg => Application.Current.Dispatcher.Invoke(() => AppendLog(msg)),
                _runCts.Token);

            RefreshSummariesFromCurrentRows();
            _lastReport = BuildSnapshotReportFromCurrentRows(opts);
            OnPropertyChanged(nameof(CanExport));
            string fps = cellVm.Model.Combined ? cellVm.Model.FullLoad?.Rates ?? "—" : cellVm.Model.Fps.HasValue ? $"{cellVm.Model.Fps:F1} FPS{cellVm.Model.LoadMarker}" : "—";
            string power = cellVm.Model.PowerLabel;
            string streams = !cellVm.Model.Combined && cellVm.Model.ConcurrentStreams > 1 ? $" · {cellVm.Model.ConcurrentStreams} 路" : "";
            StatusText = cellVm.Model.IsBasic
                ? $"单格测试完成 · {cellVm.Codec} {cellVm.Direction} {cellVm.Resolution} {cellVm.Spec} · {(cellVm.Model.Supported ? fps : cellVm.StatusText)}"
                : cellVm.Model.IsRealtime && !cellVm.HasMeasurement
                ? $"单格测试完成 · {cellVm.Codec} {cellVm.Direction} {cellVm.Resolution} {cellVm.Spec} · {cellVm.StatusText}"
                : $"单格测试完成 · {cellVm.Codec} {cellVm.Direction} {cellVm.Resolution} {cellVm.Spec}{streams} · {fps} · {power}";
        }
        catch (OperationCanceledException)
        {
            cellVm.Model.State = CellRunState.Skipped;
            cellVm.Model.Supported = false;
            cellVm.Model.Note = "已取消";
            RefreshSummariesFromCurrentRows();
            _lastReport = BuildSnapshotReportFromCurrentRows(opts);
            cellVm.Refresh();
            StatusText = "单格测试已取消";
        }
        catch (Exception ex)
        {
            cellVm.Model.State = CellRunState.Error;
            cellVm.Model.Supported = false;
            cellVm.Model.Note = ex.Message;
            RefreshSummariesFromCurrentRows();
            _lastReport = BuildSnapshotReportFromCurrentRows(opts);
            cellVm.Refresh();
            StatusText = $"单格测试失败: {ex.Message}";
            AppendLog($"单格测试异常: {ex}");
        }
        finally
        {
            IsRunning = false;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private void RefreshSummariesFromCurrentRows()
    {
        var all = MatrixRows.Select(r => r.Model).ToList();
        var decSum = SummaryCalculator.SummarizeDirection(all.Where(r => r.Direction == CodecDirection.Decode));
        var encSum = SummaryCalculator.SummarizeDirection(all.Where(r => r.Direction == CodecDirection.Encode));
        DecodeSummaryText = decSum.CompactText;
        EncodeSummaryText = encSum.CompactText;
    }

    public async Task ProbeNativeCapabilitiesOnlyAsync()
    {
        if (SelectedGpu == null || IsRunning) return;
        if (SelectedGpu.IsSoftware)
        {
            AppendLog("CPU 软解模式无 D3D11/MF 硬件驱动能力，请选择物理 GPU。");
            return;
        }
        IsRunning = true;
        StatusText = "正在查询 Windows 原生 D3D11 Video + MF 硬件驱动能力...";
        try
        {
            var opts = BuildCurrentOptions();
            var caps = await _runner.ProbeNativeCapabilitiesAsync(SelectedGpu, opts, CancellationToken.None);
            NativeCaps.Clear();
            foreach (var c in caps) NativeCaps.Add(c);
            int dOk = caps.Count(c => c.D3d11DecodeSupported);
            int eOk = caps.Count(c => c.MfHwEncodeSupported);
            StatusText = $"原生能力探针完成: D3D11 解码支持 {dOk}/{caps.Count} · MF 硬件编码支持 {eOk}/{caps.Count}";
            AppendLog(StatusText);
        }
        catch (Exception ex)
        {
            StatusText = $"原生能力探针失败: {ex.Message}";
            AppendLog(StatusText);
        }
        finally
        {
            IsRunning = false;
        }
    }

    public async Task StartBenchmarkAsync()
    {
        if (SelectedGpu == null || IsRunning) return;
        var opts = BuildCurrentOptions();
        if (opts.Codecs.Count == 0 || opts.Resolutions.Count == 0 || opts.Combos.Count == 0 || (!opts.IncludeDecode && !opts.IncludeEncode && !opts.RunCombined))
        {
            MessageBox.Show("请至少勾选 1 个格式、1 个分辨率、1 个位深/色度规格和 1 个测试方向。", "参数不完整", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var plan = _runner.BuildMatrixPlan(SelectedGpu, opts);
        if (!await PrepareBenchmarkDependenciesAsync(opts, plan)) return;

        var vmById = PopulateMatrixFromPlan(opts, plan);

        _runCts = new CancellationTokenSource();
        IsRunning = true;
        ProgressPercent = 0;
        DecodeSummaryText = "测试进行中...";
        EncodeSummaryText = "测试进行中...";

        try
        {
            var report = await _runner.RunSuiteAsync(
                SelectedGpu,
                opts,
                plan,
                onCellUpdated: cell => Application.Current.Dispatcher.Invoke(() =>
                {
                    if (vmById.TryGetValue(cell.Id, out var rvm)) rvm.Refresh();
                }),
                onProgress: (done, total, msg) => Application.Current.Dispatcher.Invoke(() =>
                {
                    ProgressPercent = total > 0 ? (done * 100.0 / total) : 0;
                    StatusText = msg;
                }),
                onLog: msg => Application.Current.Dispatcher.Invoke(() => AppendLog(msg)),
                _runCts.Token);

            _lastReport = report;
            NativeCaps.Clear();
            foreach (var c in report.NativeCapabilities) NativeCaps.Add(c);

            RefreshSummariesFromCurrentRows();

            OnPropertyChanged(nameof(CanExport));

            AppendLog("全部测试已完成，可点击「导出报告」选择保存文件夹（包含 CSV 原始数据与合并大图 HTML 网页报告）。");
            StatusText = opts.StressTest ? "满载测试完成 · 带 * 的结果未确认满载，详见详细数据列表" : $"测试完成 · 解码 {DecodeSummaryText} · 编码 {EncodeSummaryText} · 可点击导出报告保存结果";
        }
        catch (OperationCanceledException)
        {
            foreach (var row in MatrixRows.Where(r => r.State is CellRunState.Running or CellRunState.Skipped))
            {
                row.Model.State = CellRunState.Skipped;
                row.Refresh();
            }
            RefreshSummariesFromCurrentRows();
            if (MatrixRows.Any(r => r.Model.State != CellRunState.Pending))
                _lastReport = BuildSnapshotReportFromCurrentRows(opts);
            OnPropertyChanged(nameof(CanExport));
            StatusText = "测试已手动停止（已测数据可点击「导出报告」保存）";
            AppendLog("测试已由用户取消。");
        }
        catch (Exception ex)
        {
            StatusText = $"测试出错: {ex.Message}";
            AppendLog($"测试异常: {ex}");
        }
        finally
        {
            IsRunning = false;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    public void StopBenchmark()
    {
        _runner.RequestNativeStop(true);
        _runCts?.Cancel();
        StatusText = "正在停止当前测试...";
    }

    private BenchmarkSessionReport BuildSnapshotReportFromCurrentRows(BenchOptions opts)
    {
        return new BenchmarkSessionReport
        {
            GeneratedAt = DateTime.Now,
            Target = SelectedGpu ?? new GpuTargetInfo(),
            Options = opts,
            CpuModel = GpuDiscoveryService.GetCpuModelName(),
            OsVersion = GpuDiscoveryService.GetOsVersionSummary(),
            EngineVersionInfo = _runner.GetEngine(opts.EngineMode).GetVersionInfo(),
            Rows = MatrixRows.Select(r => r.Model).ToList(),
            NativeCapabilities = NativeCaps.ToList()
        };
    }

    public void ExportReportToFolder(string outputDir)
    {
        var report = _lastReport ?? (MatrixRows.Any(r => r.Model.State != CellRunState.Pending)
            ? BuildSnapshotReportFromCurrentRows(BuildCurrentOptions())
            : null);
        if (report == null) return;

        _lastExportDirectory = outputDir;
        var exported = ReportExportService.ExportAll(outputDir, report);
        AppendLog($"报告已导出至文件夹: {outputDir}");
        AppendLog($"  - 原始数据表格: {Path.GetFileName(exported.CsvPath)}");
        AppendLog($"  - 合并大图网页报告: {Path.GetFileName(exported.HtmlPath)}");
        StatusText = $"导出成功！已保存至: {outputDir}";
        try
        {
            Process.Start(new ProcessStartInfo { FileName = outputDir, UseShellExecute = true });
        }
        catch { }
    }

    public void OpenSourcesFolder()
    {
        Directory.CreateDirectory(_sourceManager.SrcDir);
        try { Process.Start(new ProcessStartInfo { FileName = _sourceManager.SrcDir, UseShellExecute = true }); } catch { }
    }

    public void ClearSourceCache()
    {
        if (IsRunning) return;
        int n = _sourceManager.ClearSourceCache();
        AppendLog($"已清除 {n} 个缓存测试素材文件。");
        StatusText = $"已清除 {n} 个缓存测试素材";
    }

    private void PollLiveTelemetry()
    {
        if (IsRunning)
            foreach (var row in MatrixRows.Where(r => r.State == CellRunState.Running)) row.Refresh();
        var snap = _powerService.GetLiveSnapshot();
        if (SelectedGpu == null || SelectedGpu.IsSoftware)
        {
            LivePowerText = "N/A"; LivePowerPercent = 0;
            LiveDecodeText = "N/A"; LiveDecodePercent = 0;
            LiveEncodeText = "N/A"; LiveEncodePercent = 0;
            LiveNote = "当前选择 CPU 软件模式（无 GPU 遥测）";
            return;
        }

        if (snap.PowerAvailable)
        {
            LivePowerText = $"{snap.Watts:F1} W";
            LivePowerPercent = Math.Clamp(snap.Watts / 300.0 * 100.0, 2, 100);
        }
        else
        {
            LivePowerText = "N/A";
            LivePowerPercent = 0;
        }

        if (snap.DecodeAvailable)
        {
            LiveDecodeText = $"{snap.DecodePercent:0.#}%";
            LiveDecodePercent = Math.Clamp(snap.DecodePercent, 0, 100);
        }
        else if (snap.SharedAvailable)
        {
            LiveDecodeText = $"{snap.SharedPercent:0.#}%";
            LiveDecodePercent = Math.Clamp(snap.SharedPercent, 0, 100);
        }
        else
        {
            LiveDecodeText = "--";
            LiveDecodePercent = 0;
        }

        if (snap.EncodeAvailable)
        {
            LiveEncodeText = $"{snap.EncodePercent:0.#}%";
            LiveEncodePercent = Math.Clamp(snap.EncodePercent, 0, 100);
        }
        else if (snap.SharedAvailable)
        {
            LiveEncodeText = $"{snap.SharedPercent:0.#}%";
            LiveEncodePercent = Math.Clamp(snap.SharedPercent, 0, 100);
        }
        else
        {
            LiveEncodeText = "--";
            LiveEncodePercent = 0;
        }

        string pNote = snap.PowerAvailable ? snap.PowerSource : snap.PowerReason;
        LiveNote = $"功耗来源: {pNote}  |  LUID: {(string.IsNullOrEmpty(snap.AdapterLuid) ? SelectedGpu.LuidString : snap.AdapterLuid)}" +
            (IsRunning && snap.EncodeAvailable && !string.IsNullOrWhiteSpace(snap.EncodeReason) ? $"  |  编码占用: {snap.EncodeReason}" : "");
    }

    public void AppendLog(string message)
    {
        Logs.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
        if (Logs.Count > 500) Logs.RemoveAt(0);
    }

    public void Dispose()
    {
        _startupCts.Cancel();
        _liveTimer.Stop();
        StopOsdMonitoring();
        _runCts?.Cancel();
        _osdBridge.Dispose();
        _powerService.Dispose();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
