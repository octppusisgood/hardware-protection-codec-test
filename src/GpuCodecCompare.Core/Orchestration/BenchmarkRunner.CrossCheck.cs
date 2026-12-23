using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Orchestration;

public sealed partial class BenchmarkRunner
{
    private readonly Dictionary<string, FfmpegCodecEngine.FormatRetest> _tinyCrossChecks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _referenceCrossChecks = new(StringComparer.Ordinal);

    private void ResetCrossChecks()
    {
        _tinyCrossChecks.Clear();
        _referenceCrossChecks.Clear();
        try { NativeInterop.NativeResetIntelVplCapabilities(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
    }

    internal static bool NeedsCrossCheck(BenchCellResult cell) =>
        !cell.Target.IsSoftware && !cell.HasVerdict &&
        cell.State is CellRunState.Error or CellRunState.Unsupported;

    private static bool PrimaryFormatRejected(BenchCellResult cell)
    {
        if (cell.FormatMismatch) return true;
        string note = cell.Note;
        return new[] { "invalid video parameters", "unsupported (-3)",
            "encoding parameters are not supported", "不支持该输入像素格式",
            "不支持该分辨率/格式", "unsupported profile", "hardware does not support" }
            .Any(term => note.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool CanConfirmHardwareRejection(bool sourceValidated, bool explicitRejection, int driverStatus,
        bool nativePositive, bool nativeRejected, BenchEngineMode engineMode) =>
        sourceValidated && explicitRejection && !nativePositive &&
        (driverStatus is 2 or 3 or 4 || nativeRejected && driverStatus != 1 && engineMode == BenchEngineMode.Ffmpeg);

    internal static (int Status, string Detail) IntelDriverCapability(BenchCellResult cell)
    {
        if (cell.Target.Vendor != GpuVendor.Intel) return (0, "");
        var combo = CodecCatalog.Combos[cell.ComboKey];
        var req = new NativeInterop.NativeCapQuery
        {
            LuidLow = cell.Target.LuidLow, LuidHigh = cell.Target.LuidHigh, DxgiIndex = cell.Target.DxgiIndex,
            CodecId = NativeInterop.ToNativeCodecId(cell.CodecKey), Width = cell.Width, Height = cell.Height,
            Chroma = NativeInterop.ToNativeChroma(combo.ChromaKey), BitDepth = combo.BitDepth
        };
        try
        {
            unsafe
            {
                byte* message = stackalloc byte[512];
                new Span<byte>(message, 512).Clear();
                int status = NativeInterop.NativeQueryIntelVplCapability(ref req,
                    cell.Direction == CodecDirection.Encode ? 1 : 0, message, 512);
                return (status, NativeInterop.ReadUtf8(message, 512));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return (0, "oneVPL 能力查询接口不可用");
        }
    }

    internal static void ApplyCrossCheck(BenchCellResult cell, CapabilityCrossCheck conclusion, string evidence)
    {
        cell.CrossCheck = conclusion;
        cell.CrossCheckDetail = evidence;
        if (conclusion == CapabilityCrossCheck.HardwareRejected)
        {
            cell.State = CellRunState.Unsupported;
            cell.Supported = false;
            cell.FormatVerified = false;
        }
        else if (conclusion == CapabilityCrossCheck.AlternateVerified)
        {
            // Preserve the primary benchmark failure and do not substitute short
            // probe FPS or throughput from another API for the requested test.
            cell.State = CellRunState.Error;
            cell.Supported = false;
            cell.FormatVerified = true;
        }
    }

    private async Task CrossValidateAsync(BenchCellResult cell, BenchOptions options,
        IReadOnlyList<NativeCapabilityEntry> nativeCaps, string? source, Action<string>? log,
        CancellationToken ct, IReadOnlyList<BenchCellResult>? suite = null)
    {
        if (!NeedsCrossCheck(cell)) return;
        ct.ThrowIfCancellationRequested();
        log?.Invoke($"  黄色测项复测 · {cell.CodecTitle} {cell.DirectionLabel} {cell.ResolutionName} {cell.ComboKey}");
        var evidence = new List<string> { $"首次测试：{cell.Note}" };
        try
        {
            if (cell.Combined)
            {
                var solo = suite?.Where(c => !c.Combined && c.CodecKey == cell.CodecKey &&
                    c.ComboKey == cell.ComboKey && c.ResolutionName == cell.ResolutionName && c.HasVerdict).ToArray() ?? [];
                if (solo.Any(c => c.HardwareUnsupported))
                {
                    evidence.Add("同规格独立测项明确拒绝：" + string.Join("；", solo.Where(c => c.HardwareUnsupported)
                        .Select(c => $"{c.DirectionLabel} {c.CapabilityEvidence}")));
                    ApplyCrossCheck(cell, CapabilityCrossCheck.HardwareRejected, string.Join(" | ", evidence));
                }
                else
                {
                    evidence.Add(solo.Select(c => c.Direction).Distinct().Count() == 2
                        ? "独立编解码均已验证支持，联合并发能力仍需实际共同完成"
                        : "联合负载失败无法单独确认任一方向的硬件规格");
                    ApplyCrossCheck(cell, CapabilityCrossCheck.Inconclusive, string.Join(" | ", evidence));
                }
                return;
            }

            bool decode = cell.Direction == CodecDirection.Decode;
            var driver = await Task.Run(() => IntelDriverCapability(cell), ct);
            bool driverRejected = driver.Status is 2 or 3 or 4;
            if (driver.Detail.Length > 0) evidence.Add(driver.Detail);

            var native = nativeCaps.FirstOrDefault(c => c.CodecKey == cell.CodecKey &&
                c.ResolutionName == cell.ResolutionName && c.ComboKey == cell.ComboKey);
            if (native == null)
            {
                try
                {
                    native = (await _nativeEngine.ProbeCapabilitiesAsync(cell.Target,
                        [cell.CodecKey], [cell.ResolutionName], [cell.ComboKey], ct)).FirstOrDefault();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    evidence.Add($"Windows 原生能力查询失败：{ex.Message}");
                }
            }
            bool nativePositive = native is { ProbeSkipped: false } &&
                (decode ? native.D3d11DecodeSupported : native.MfHwEncodeSupported);
            bool nativeRejected = decode && NativeMfCodecEngine.IsExplicitDecodeCapabilityRejection(native);
            if (native != null)
                evidence.Add($"Windows 原生能力：{(decode ? native.DecodeDetail : native.EncodeDetail)}");

            bool actualPrimaryRejected = PrimaryFormatRejected(cell);
            bool sourceValidated = !decode;
            FfmpegCodecEngine.FormatRetest? retest = null;
            bool fullSource = false;
            string? probeSource = source;
            if (decode && _locator.HasCompleteToolchain)
            {
                // A format-wide driver limit can be retested using a small validated
                // reference, avoiding generation of entire unsupported 4K/8K clips.
                // Positive results at small resolution cannot validate a larger cell.
                bool nativeProfileMissing = nativeRejected && native != null &&
                    (native.DecodeDetail.Contains("未暴露 D3D11 解码 Profile", StringComparison.Ordinal) ||
                     native.DecodeDetail.Contains("不支持目标输出表面格式", StringComparison.Ordinal));
                bool tiny = source == null && !nativePositive &&
                    (driver.Status is 2 or 3 || nativeProfileMissing);
                int width = tiny ? 640 : cell.Width;
                int height = tiny ? 360 : cell.Height;
                fullSource = width == cell.Width && height == cell.Height;
                try
                {
                    probeSource ??= await _sourceManager.EnsureSourceAsync(cell.CodecKey, width, height,
                        options.SourceFps, cell.ComboKey, 12, null, ct);
                    if (!_referenceCrossChecks.TryGetValue(probeSource, out sourceValidated))
                    {
                        sourceValidated = await _ffmpegEngine.VerifyReferenceClipAsync(probeSource, cell, width, height, ct);
                        _referenceCrossChecks[probeSource] = sourceValidated;
                    }
                    if (!sourceValidated)
                    {
                        evidence.Add("参考软件解码或 ffprobe 未验证素材的编码、色度、位深及帧数");
                        ApplyCrossCheck(cell, CapabilityCrossCheck.SoftwarePathIssue, string.Join(" | ", evidence));
                        return;
                    }
                    evidence.Add($"软件参考素材 {width}×{height} 实际格式和解码帧已验证");

                    // For FFmpeg tests, an explicitly bound D3D11VA path is independent
                    // of QSV/NVDEC. The primary vendor path is useful for native tests
                    // or to reproduce a rejection against the validated reference.
                    bool alternateD3d = options.EngineMode == BenchEngineMode.Ffmpeg && nativePositive &&
                        cell.Target.Vendor is GpuVendor.Intel or GpuVendor.Nvidia;
                    string key = $"{cell.Target.Key}|{cell.Target.LuidString}|{options.SourceFps}|{cell.CodecKey}|{cell.ComboKey}|{alternateD3d}";
                    if (!fullSource && _tinyCrossChecks.TryGetValue(key, out var cached))
                        retest = cached;
                    else
                    {
                        retest = await _ffmpegEngine.RetestDecodeFormatAsync(cell, probeSource, alternateD3d, ct);
                        if (!fullSource) _tinyCrossChecks[key] = retest;
                    }
                    evidence.Add(retest.Detail);
                    if (retest.Verified && !fullSource)
                    {
                        // The driver list and small real output conflict. Test the exact
                        // resolution before assigning any hardware support verdict.
                        probeSource = await _sourceManager.EnsureSourceAsync(cell.CodecKey, cell.Width, cell.Height,
                            options.SourceFps, cell.ComboKey, 12, null, ct);
                        sourceValidated = await _ffmpegEngine.VerifyReferenceClipAsync(probeSource, cell, cell.Width, cell.Height, ct);
                        if (!sourceValidated)
                        {
                            ApplyCrossCheck(cell, CapabilityCrossCheck.SoftwarePathIssue,
                                string.Join(" | ", evidence) + " | 目标分辨率的素材校验失败");
                            return;
                        }
                        fullSource = true;
                        retest = await _ffmpegEngine.RetestDecodeFormatAsync(cell, probeSource, alternateD3d, ct);
                        evidence.Add(retest.Detail);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    evidence.Add($"素材或解码复核异常：{ex.Message}");
                    ApplyCrossCheck(cell, CapabilityCrossCheck.Inconclusive, string.Join(" | ", evidence));
                    return;
                }
            }
            else if (!decode && _locator.HasCompleteToolchain)
            {
                retest = await _ffmpegEngine.RetestEncodeFormatAsync(cell, options, !driverRejected || nativePositive, ct);
                evidence.Add(retest.Detail);
            }

            if (retest?.Verified == true && (!decode || fullSource))
            {
                ApplyCrossCheck(cell, CapabilityCrossCheck.AlternateVerified, string.Join(" | ", evidence));
                return;
            }

            // A native capability declaration is insufficient to prove usable output.
            // Only exercise the actual native route if that declaration is affirmative.
            if (nativePositive && options.EngineMode == BenchEngineMode.Ffmpeg && (!decode || fullSource && sourceValidated))
            {
                var alternate = await _nativeEngine.RetestFormatAsync(cell, options, probeSource, ct);
                evidence.Add(alternate.Detail);
                if (alternate.Verified)
                {
                    ApplyCrossCheck(cell, CapabilityCrossCheck.AlternateVerified, string.Join(" | ", evidence));
                    return;
                }
            }

            // A repeated MFX decoder initialization error -16 is ambiguous on its
            // own. A complete driver capability list excluding the required
            // profile and the validated reference make this specific case conclusive.
            const string undefinedDecoder = "Error initializing the MFX video decoder: undefined behavior (-16)";
            bool repeatedMissingProfile = decode && driver.Status == 2 &&
                cell.Note.Contains(undefinedDecoder, StringComparison.OrdinalIgnoreCase) &&
                retest?.Detail.Contains(undefinedDecoder, StringComparison.OrdinalIgnoreCase) == true;
            bool explicitRejection = actualPrimaryRejected || retest?.DriverRejected == true || repeatedMissingProfile;
            // The current adapter's driver capability list must agree with a real
            // format rejection. Missing APIs, software fallback, timeouts, or a
            // negative D3D11 mapping alone never prove a hardware limitation.
            if (CanConfirmHardwareRejection(sourceValidated, explicitRejection, driver.Status,
                nativePositive, nativeRejected, options.EngineMode))
            {
                evidence.Add(decode
                    ? "参考码流已验证，目标 GPU 驱动能力与实际解码拒绝证据一致"
                    : "目标 GPU 驱动能力与实际编码拒绝/输出规格差异证据一致");
                ApplyCrossCheck(cell, CapabilityCrossCheck.HardwareRejected, string.Join(" | ", evidence));
            }
            else if (retest?.SoftwareLimited == true)
            {
                evidence.Add("已确认 FFmpeg 软件接口或输入格式受限；硬件能力仍需实际输出证明");
                ApplyCrossCheck(cell, CapabilityCrossCheck.SoftwarePathIssue, string.Join(" | ", evidence));
            }
            else
            {
                evidence.Add("交叉验证尚未取得一致的规格拒绝或实际合格输出");
                ApplyCrossCheck(cell, CapabilityCrossCheck.Inconclusive, string.Join(" | ", evidence));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            evidence.Add($"交叉验证未完成：{ex.Message}");
            ApplyCrossCheck(cell, CapabilityCrossCheck.Inconclusive, string.Join(" | ", evidence));
        }
        finally
        {
            log?.Invoke($"  交叉验证结论 · {cell.CapabilityLabel} / {cell.TestResultLabel} · {cell.CrossCheckDetail}");
        }
    }
}
