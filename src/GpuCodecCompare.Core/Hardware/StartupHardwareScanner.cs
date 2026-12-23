using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Hardware;

public static class StartupHardwareScanner
{
    public static Task<List<GpuTargetInfo>> ScanAsync(FfmpegLocator locator, SourceMediaManager sourceManager,
        IProgress<string>? progress, CancellationToken ct)
        => Task.Run(async () =>
        {
            progress?.Report("正在枚举显卡...");
            var targets = GpuDiscoveryService.DiscoverTargets(queryEngineCounts: false);
            var ffmpeg = new FfmpegCodecEngine(locator, sourceManager);
            var native = new NativeMfCodecEngine(sourceManager, locator);

            foreach (var target in targets.Where(t => !t.IsSoftware))
            {
                ct.ThrowIfCancellationRequested();
                locator.LocateForTarget(target);
                target.StartupFfmpegVersion = locator.ShortVersionLabel;
                foreach (string codec in CodecCatalog.DefaultSoloCodecs)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report($"正在检测 {target.ShortName} · {CodecCatalog.Codecs[codec].DisplayName} 硬件编解码...");
                    string combo = codec == "vvc" ? "420-10" : "420-8";
                    var ff = await ffmpeg.ProbeStartupFormatAsync(target, codec, combo, ct);
                    NativeCapabilityEntry? cap = null;
                    string nativeDetail;
                    try
                    {
                        cap = (await native.ProbeCapabilitiesAsync(target, [codec], ["720p"], [combo], ct)).FirstOrDefault();
                        nativeDetail = cap?.Detail ?? "原生硬件接口未检测到";
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        nativeDetail = ex.Message;
                    }
                    if (cap != null) target.StartupNativeCapabilities.Add(cap);
                    target.StartupCapabilities.Add(new StartupCodecCapability(codec, combo, ff.Decode, ff.Encode,
                        cap?.D3d11DecodeSupported == true, cap?.MfHwEncodeSupported == true,
                        ff.DecodeDetail, ff.EncodeDetail, nativeDetail));
                }
            }

            // Run engine enumeration after probes so the driver has initialized its media engines.
            foreach (var target in targets.Where(t => !t.IsSoftware))
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"正在识别 {target.ShortName} 编解码引擎数量...");
                try
                {
                    GpuDiscoveryService.DetectEngineCounts(target);
                    locator.LocateForTarget(target);
                    await ffmpeg.SampleActiveEnginesAsync(target, () =>
                    {
                        int dec = target.DecodeEngineCount, enc = target.EncodeEngineCount;
                        string priorSource = target.EngineCountSource;
                        GpuDiscoveryService.DetectEngineCounts(target);
                        if (target.DecodeEngineCount > dec || target.EncodeEngineCount > enc)
                            target.EngineCountSource = "活动硬件会话 · " + target.EngineCountSource;
                        else target.EngineCountSource = priorSource;
                        target.DecodeEngineCount = Math.Max(dec, target.DecodeEngineCount);
                        target.EncodeEngineCount = Math.Max(enc, target.EncodeEngineCount);
                    }, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    target.EngineCountSource += $"；活动节点复核未完成：{ex.Message}";
                }
            }
            return targets;
        }, ct);
}
