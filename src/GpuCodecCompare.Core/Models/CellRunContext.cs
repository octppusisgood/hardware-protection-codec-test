using System.Runtime.InteropServices;

namespace GpuCodecCompare.Core.Models;

// Capture at execution time. Export can happen much later or after a single-cell retest.
public sealed class CellRunContext : IDisposable
{
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; private set; }
    public string Supply { get; private set; } = ReadSupply();

    public void Dispose()
    {
        if (FinishedAt.HasValue) return;
        FinishedAt = DateTimeOffset.Now;
        string end = ReadSupply();
        if (Supply != end) Supply += " → " + end;
    }

    private static string ReadSupply()
    {
        if (!OperatingSystem.IsWindows()) return "未知";
        try
        {
            if (GetSystemPowerStatus(out var status))
                return status.AcLineStatus switch { 0 => "电池", 1 => "外接电源", _ => "未知" };
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return "未知";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public uint BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
