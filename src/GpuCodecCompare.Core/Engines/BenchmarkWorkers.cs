using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace GpuCodecCompare.Core.Engines;

internal static class BenchmarkWorkers
{
    internal const string Tag = "comment=GpuCodecCompare.Benchmark.v1";
    private static readonly Lazy<SafeFileHandle?> Job = new(CreateJob);

    // A non-inheritable, process-lifetime handle. No other instance owns this job.
    // Existing cancellation still works when the host forbids nested jobs.
    internal static Process Start(ProcessStartInfo info)
    {
        var job = Job.Value;
        var child = Process.Start(info) ?? throw new InvalidOperationException($"无法启动 {info.FileName}");
        if (job != null)
        {
            try { AssignProcessToJobObject(job, child.SafeHandle); }
            catch (InvalidOperationException) { } // the probe already exited
            catch (System.ComponentModel.Win32Exception) { }
        }
        return child;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW")]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, IntPtr name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int size);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    private static SafeFileHandle? CreateJob()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var handle = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
        var limits = new ExtendedLimits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!handle.IsInvalid && SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()))
            return handle;
        handle.Dispose();
        return null;
    }

    internal static bool Matches(string command, string root)
    {
        if (!command.Contains("-progress pipe:1 ") || !command.Contains("-benchmark ") ||
            !command.Contains("-nostdin ") || !command.Contains("-stats_period ")) return false;
        if (command.Contains("-metadata " + Tag + " ") &&
            (command.EndsWith(" NUL", StringComparison.OrdinalIgnoreCase) || command.EndsWith(" -"))) return true;

        // Old releases did not tag workers. Require the app's own concat list
        // or the exact synthetic encoder input and a discard-only output.
        string run = Regex.Escape(Path.Combine(root, "run") + Path.DirectorySeparatorChar);
        if (command.Contains("-stream_loop -1 -f concat -safe 0 -i ") &&
            Regex.IsMatch(command, @"-i ""?" + run + @"concat_[0-9a-f]{12}_80\.txt""? -an -f null -$", RegexOptions.IgnoreCase))
            return true;
        return command.EndsWith(" NUL", StringComparison.OrdinalIgnoreCase) &&
            command.Contains("-f lavfi -i testsrc2=s=") && command.Contains("loop=loop=-1:size=") &&
            Regex.IsMatch(command, @",noise=alls=6:allf=t:all_seed=\d+,trim=end_frame=(6|12)\b") &&
            Regex.IsMatch(command, @"-an -f (h264|hevc|ivf|matroska -flush_packets 1) NUL$");
    }

    internal static async Task CleanAsync(string root, Action<string>? log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return;
        var message = await Task.Run(() => Scan(root, ct), ct);
        log?.Invoke(message);
    }

    internal static string Scan(string root, CancellationToken ct, int? onlyPid = null)
    {
        int stopped = 0, active = 0, failed = 0;
        var pending = new List<Process>();
        try
        {
            using var self = Process.GetCurrentProcess();
            using var identity = WindowsIdentity.GetCurrent();
            string? sid = identity.User?.Value;
            if (sid == null) return "无法确认当前用户，跳过旧任务清理";
            dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
            dynamic service = locator.ConnectServer(".", @"root\cimv2");
            string query = $"SELECT * FROM Win32_Process WHERE Name='ffmpeg.exe' AND SessionId={self.SessionId}";
            if (onlyPid.HasValue) query += $" AND ProcessId={onlyPid.Value}";
            foreach (dynamic row in service.ExecQuery(query))
            {
                ct.ThrowIfCancellationRequested();
                dynamic fields = row.Properties_;
                string? command = fields.Item("CommandLine").Value;
                if (command == null || !Matches(command, root)) continue;
                int pid = Convert.ToInt32(fields.Item("ProcessId").Value);
                int parent = Convert.ToInt32(fields.Item("ParentProcessId").Value);
                if (parent <= 0 || parent == Environment.ProcessId) continue;
                try
                {
                    using var owner = Parent(parent);
                    if (owner != null && !owner.HasExited) { active++; continue; }
                    dynamic account = row.ExecMethod_("GetOwnerSid");
                    if ((string?)account.Properties_.Item("Sid").Value != sid) continue;
                    var worker = Process.GetProcessById(pid);
                    try
                    {
                        // Pin a process handle and match WMI creation time before stopping it.
                        _ = worker.SafeHandle;
                        string stamp = worker.StartTime.ToString("yyyyMMddHHmmss.ffffff", System.Globalization.CultureInfo.InvariantCulture);
                        if (!worker.ProcessName.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase) ||
                            !((string)fields.Item("CreationDate").Value).StartsWith(stamp, StringComparison.Ordinal)) continue;
                        worker.Kill();
                        pending.Add(worker);
                    }
                    finally { if (!pending.Contains(worker)) worker.Dispose(); }
                }
                catch (ArgumentException) { } // already exited
                catch (InvalidOperationException) { }
                catch (Exception) { failed++; }
            }
            var timer = Stopwatch.StartNew();
            foreach (var child in pending)
            {
                if (child.WaitForExit(Math.Max(0, 5000 - (int)timer.ElapsedMilliseconds))) stopped++;
                else failed++;
            }
            return $"测试前检查 · 已清理 {stopped} 个旧任务" +
                (active > 0 ? $" · 保留其他窗口的 {active} 个活动任务，可能影响成绩" : "") +
                (failed > 0 ? $" · {failed} 个任务未能确认或清理，可能影响成绩" : "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"旧任务检查未完成，未确认的进程已保留 · {ex.Message}";
        }
        finally { foreach (var child in pending) child.Dispose(); }
    }

    private static Process? Parent(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
    }
}
