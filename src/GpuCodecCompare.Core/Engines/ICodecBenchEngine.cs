using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

/// <summary>
/// Unified benchmark engine interface implemented by both FFmpeg engine and Windows Native D3D11+MF engine.
/// </summary>
public interface ICodecBenchEngine
{
    BenchEngineMode Mode { get; }
    string DisplayName { get; }
    string GetVersionInfo();
    void RequestStop(bool stop);

    Task<List<NativeCapabilityEntry>> ProbeCapabilitiesAsync(
        GpuTargetInfo target,
        IReadOnlyList<string> codecs,
        IReadOnlyList<string> resolutions,
        IReadOnlyList<string> combos,
        CancellationToken ct);

    Task<bool> PreCheckDecodeCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        IReadOnlyList<NativeCapabilityEntry> nativeCaps,
        Action<string> log,
        CancellationToken ct);

    Task RunCellAsync(
        BenchCellResult cell,
        BenchOptions options,
        string? sourceFile,
        Action<string> log,
        CancellationToken ct,
        Func<IDisposable?>? beginSteadyPowerScope = null);
}

/// <summary>
/// Extension interface for future vendor-specific direct SDK backends (NVENC/NVDEC, Intel oneVPL, AMD AMF).
/// </summary>
public interface INativeVendorBackend
{
    GpuVendor Vendor { get; }
    string BackendName { get; }
    bool IsAvailable(GpuTargetInfo target);
    Task<bool> TryRunCellAsync(BenchCellResult cell, BenchOptions options, string? sourceFile, CancellationToken ct);
}
