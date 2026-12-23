using System.Diagnostics;
using System.Text.RegularExpressions;
using GpuCodecCompare.Core.Models;
using GpuCodecCompare.Power;
using Microsoft.Win32;

namespace GpuCodecCompare.Core.Hardware;

public static class GpuDiscoveryService
{
    private static readonly Regex VirtualDisplayRx = new(
        @"(Microsoft Basic Display|Remote Display|Virtual Display|Parsec|IddSample|Sunshine|DeskIn|ToDesk|AnyDesk|TeamViewer|Citrix|VMware|VirtualBox|Hyper-V|RdpIdd|Spacedesk|LuminonCore|Meta Virtual|Oculus Virtual|VDD)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<GpuTargetInfo> DiscoverTargets(bool includeSoftwareFallback = true, bool queryEngineCounts = true)
    {
        var targets = new List<GpuTargetInfo>();
        var dxgiList = Reader.ListDxgiAdapters();
        var nvSmiList = QueryNvidiaSmiList();
        var regPnpMap = ReadDisplayRegistryDevices();

        int nvCounter = 0;
        int intelCounter = 0;
        int amdCounter = 0;
        int otherCounter = 0;

        foreach (var d in dxgiList)
        {
            if (string.IsNullOrWhiteSpace(d.Name)) continue;
            if (VirtualDisplayRx.IsMatch(d.Name)) continue;

            var vendor = ParseVendor(d.Vendor, d.Name);
            string pnpId = $"PCI\\VEN_{d.VendorId:X4}&DEV_{d.DeviceId:X4}";
            string driverVer = "";

            if (regPnpMap.TryGetValue((d.VendorId, d.DeviceId), out var regInfo))
            {
                if (!string.IsNullOrEmpty(regInfo.PnpId)) pnpId = regInfo.PnpId;
                driverVer = regInfo.DriverVersion;
            }

            int nvIdx = -1;
            if (vendor == GpuVendor.Nvidia)
            {
                nvIdx = MatchNvidiaIndex(nvSmiList, d, nvCounter);
            }

            string key = vendor switch
            {
                GpuVendor.Nvidia => nvCounter++ == 0 ? "nv" : $"nv{nvCounter}",
                GpuVendor.Intel => intelCounter++ == 0 ? "intel" : $"intel{intelCounter}",
                GpuVendor.Amd => amdCounter++ == 0 ? "amd" : $"amd{amdCounter}",
                GpuVendor.Meta => $"meta{++otherCounter}",
                _ => $"gpu{++otherCounter}"
            };

            string shortName = CodecCatalog.GetGpuShortName(d.Name);
            string arch = vendor == GpuVendor.Nvidia ? OfficialNvidiaMatrix.GetArchitecture(d.Name) : "";
            var engCounts = queryEngineCounts ? Reader.GetCodecEngineCounts(d.LuidLow, d.LuidHigh, d.LuidString) : new HardwareEngineCounts();

            targets.Add(new GpuTargetInfo
            {
                Key = key,
                FullName = d.Name.Trim(),
                ShortName = shortName,
                Vendor = vendor,
                PnpDeviceId = pnpId,
                DxgiIndex = d.Index,
                NvIndex = nvIdx,
                DeviceId = d.DeviceId,
                VideoMemoryBytes = d.VideoMemory,
                PciBus = d.Bus,
                PciSlot = d.Slot,
                PciFunction = d.Function,
                LuidLow = d.LuidLow,
                LuidHigh = d.LuidHigh,
                LuidString = d.LuidString ?? "",
                DriverVersion = driverVer,
                OfficialArch = arch,
                DecodeEngineCount = engCounts.DecodeEngines,
                EncodeEngineCount = engCounts.EncodeEngines,
                VideoProcessingEngineCount = engCounts.VideoProcessingEngines,
                EngineCountSource = engCounts.Source
            });
        }

        if (includeSoftwareFallback)
        {
            targets.Add(new GpuTargetInfo
            {
                Key = "sw",
                FullName = $"CPU 软件编解码 ({GetCpuModelName()})",
                ShortName = "CPU 软解/软编",
                Vendor = GpuVendor.Software,
                DxgiIndex = -1,
                NvIndex = -1,
                DecodeEngineCount = 0,
                EncodeEngineCount = 0
            });
        }

        return targets;
    }

    public static void DetectEngineCounts(GpuTargetInfo target)
    {
        if (target.IsSoftware) return;
        var counts = Reader.GetCodecEngineCounts(target.LuidLow, target.LuidHigh, target.LuidString);
        target.DecodeEngineCount = counts.DecodeEngines;
        target.EncodeEngineCount = counts.EncodeEngines;
        target.VideoProcessingEngineCount = counts.VideoProcessingEngines;
        target.EngineCountSource = counts.Source;
    }

    public static string GetCpuModelName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var val = key?.GetValue("ProcessorNameString")?.ToString();
            if (!string.IsNullOrWhiteSpace(val))
                return Regex.Replace(val, @"\s+", " ").Trim();
        }
        catch { }
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Unknown CPU";
    }

    public static string GetOsVersionSummary()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string prod = key?.GetValue("ProductName")?.ToString() ?? "Windows";
            string disp = key?.GetValue("DisplayVersion")?.ToString() ?? "";
            string build = key?.GetValue("CurrentBuildNumber")?.ToString() ?? Environment.OSVersion.Version.Build.ToString();
            string ubr = key?.GetValue("UBR")?.ToString() ?? "";
            if (int.TryParse(build, out int buildNum) && buildNum >= 22000 && prod.Contains("Windows 10"))
                prod = prod.Replace("Windows 10", "Windows 11");
            return $"{prod} {disp} (Build {build}{(string.IsNullOrEmpty(ubr) ? "" : "." + ubr)})".Trim();
        }
        catch
        {
            return Environment.OSVersion.VersionString;
        }
    }

    private static GpuVendor ParseVendor(string? dxgiVendor, string name)
    {
        return dxgiVendor?.ToLowerInvariant() switch
        {
            "nv" => GpuVendor.Nvidia,
            "intel" => GpuVendor.Intel,
            "amd" => GpuVendor.Amd,
            "meta" => GpuVendor.Meta,
            _ => name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? GpuVendor.Nvidia
               : name.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? GpuVendor.Intel
               : (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) ? GpuVendor.Amd
               : GpuVendor.Unknown
        };
    }

    private static Dictionary<(uint Ven, int Dev), (string PnpId, string DriverVersion)> ReadDisplayRegistryDevices()
    {
        var map = new Dictionary<(uint, int), (string, string)>();
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls == null) return map;
            foreach (string sub in cls.GetSubKeyNames())
            {
                if (!Regex.IsMatch(sub, @"^\d{4}$")) continue;
                try
                {
                    using var k = cls.OpenSubKey(sub);
                    string matchId = k?.GetValue("MatchingDeviceId")?.ToString() ?? "";
                    string drvVer = k?.GetValue("DriverVersion")?.ToString() ?? "";
                    var m = Regex.Match(matchId, @"VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        uint ven = Convert.ToUInt32(m.Groups[1].Value, 16);
                        int dev = Convert.ToInt32(m.Groups[2].Value, 16);
                        map[(ven, dev)] = (matchId.ToUpperInvariant(), drvVer);
                    }
                }
                catch { }
            }
        }
        catch { }
        return map;
    }

    private sealed record NvSmiGpu(int Index, string Name, int Bus, int Slot);

    private static List<NvSmiGpu> QueryNvidiaSmiList()
    {
        var list = new List<NvSmiGpu>();
        try
        {
            string? exe = new[]
            {
                Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe")
            }.FirstOrDefault(File.Exists);
            if (exe == null) return list;

            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--query-gpu=index,name,pci.bus_id --format=csv,noheader",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            if (p == null) return list;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);

            foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split(',');
                if (parts.Length < 3) continue;
                if (!int.TryParse(parts[0].Trim(), out int idx)) continue;
                string name = parts[1].Trim();
                int bus = -1, slot = -1;
                var m = Regex.Match(parts[2].Trim(), @":([0-9A-Fa-f]{2}):([0-9A-Fa-f]{2})\.");
                if (m.Success)
                {
                    bus = Convert.ToInt32(m.Groups[1].Value, 16);
                    slot = Convert.ToInt32(m.Groups[2].Value, 16);
                }
                list.Add(new NvSmiGpu(idx, name, bus, slot));
            }
        }
        catch { }
        return list;
    }

    private static int MatchNvidiaIndex(List<NvSmiGpu> smiList, DxgiAdapterInfo adapter, int fallbackIdx)
    {
        if (smiList.Count == 0) return fallbackIdx;
        if (adapter.Bus >= 0 && adapter.Slot >= 0)
        {
            var byPci = smiList.FirstOrDefault(g => g.Bus == adapter.Bus && g.Slot == adapter.Slot);
            if (byPci != null) return byPci.Index;
        }
        var byName = smiList.FirstOrDefault(g => string.Equals(g.Name, adapter.Name, StringComparison.OrdinalIgnoreCase));
        return byName?.Index ?? fallbackIdx;
    }
}
