/*
 * Copyright 1993-2026 NVIDIA Corporation.  All rights reserved.
 *
 * NOTICE TO USER:
 *
 * This source code is subject to NVIDIA ownership rights under U.S. and
 * international Copyright laws.  Users and possessors of this source code
 * are hereby granted a nonexclusive, royalty-free license to use this code
 * in individual and commercial software.
 *
 * NVIDIA MAKES NO REPRESENTATION ABOUT THE SUITABILITY OF THIS SOURCE
 * CODE FOR ANY PURPOSE.  IT IS PROVIDED "AS IS" WITHOUT EXPRESS OR
 * IMPLIED WARRANTY OF ANY KIND.  NVIDIA DISCLAIMS ALL WARRANTIES WITH
 * REGARD TO THIS SOURCE CODE, INCLUDING ALL IMPLIED WARRANTIES OF
 * MERCHANTABILITY, NONINFRINGEMENT, AND FITNESS FOR A PARTICULAR PURPOSE.
 * IN NO EVENT SHALL NVIDIA BE LIABLE FOR ANY SPECIAL, INDIRECT, INCIDENTAL,
 * OR CONSEQUENTIAL DAMAGES, OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS
 * OF USE, DATA OR PROFITS,  WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE
 * OR OTHER TORTIOUS ACTION,  ARISING OUT OF OR IN CONNECTION WITH THE USE
 * OR PERFORMANCE OF THIS SOURCE CODE.
 *
 * U.S. Government End Users.   This source code is a "commercial item" as
 * that term is defined at  48 C.F.R. 2.101 (OCT 1995), consisting  of
 * "commercial computer  software"  and "commercial computer software
 * documentation" as such terms are  used in 48 C.F.R. 12.212 (SEPT 1995)
 * and is provided to the U.S. Government only as a commercial end item.
 * Consistent with 48 C.F.R.12.212 and 48 C.F.R. 227.7202-1 through
 * 227.7202-4 (JUNE 1995), all U.S. Government End Users acquire the
 * source code with only those rights set forth herein.
 *
 * Any use of this source code in individual and commercial software must
 * include, in the user documentation and internal comments to the code,
 * the above Disclaimer and U.S. Government End Users Notice.
 */
//
// Copyright (c) 2016 - 2022 Advanced Micro Devices, Inc. All rights reserved.
//
// MIT LICENSE:
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.


/*
Intel IGCL ABI: Copyright (C) 2025 Intel Corporation
Intel Software License Agreement
10.07.21 

Use and Redistribution. You may use and redistribute Intel’s Control API software and the header files for the Intel® Graphics Control Library (collectively, the “Software”), solely for use on Intel platforms, provided the following conditions are met:
* Redistributions must reproduce the above copyright notice and the following terms of use in the Software and in the documentation and/or other materials provided with the distribution.
* Neither the name of Intel nor the names of its suppliers may be used to endorse or promote products derived from this Software without specific prior written permission.
* No reverse engineering, decompilation, or disassembly of Software provided to you in binary form is permitted.

Third Party Software. The Software may contain Third Party Software. “Third Party Software” is third party software, open source software or other Intel software listed in the “third-party-software.txt” or other similarly named text file that is included with the Software. Third Party Software, even if included with the distribution of the Software, may be governed by separate license terms, including without limitation, third party license terms, open source software notices and terms, and/or other Intel software license terms. These separate license terms solely govern your use of the Third Party Software.

Ownership. Title to the Software and all copies remain with Intel or its suppliers. 

DISCLAIMER. THIS SOFTWARE IS PROVIDED "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE, AND NON-INFRINGEMENT ARE DISCLAIMED. THIS SOFTWARE IS NOT INTENDED FOR USE IN SYSTEMS OR APPLICATIONS WHERE FAILURE OF THE SOFTWARE MAY CAUSE PERSONAL INJURY OR DEATH AND YOU AGREE THAT YOU ARE FULLY RESPONSIBLE FOR ANY CLAIMS, COSTS, DAMAGES, EXPENSES, AND ATTORNEYS’ FEES ARISING OUT OF ANY SUCH USE, EVEN IF ANY CLAIM ALLEGES THAT INTEL WAS NEGLIGENT REGARDING THE DESIGN OR MANUFACTURE OF THE SOFTWARE.

LIMITATION OF LIABILITY; INDEMNITY. IN NO EVENT WILL INTEL BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE. YOU AGREE TO INDEMNIFY, DEFEND, AND HOLD INTEL HARMLESS AGAINST ANY CLAIMS, DAMAGES, AND EXPENSES RESULTING FROM YOUR USE OR UNAUTHORIZED USE OF THE SOFTWARE.

No support. Intel may make changes to the Software, at any time without notice, and is not obligated to support, update or provide training for the Software.

Termination. Your right to use the Software is terminated immediately in the event of your breach of this agreement.

Feedback. Should you provide Intel with comments, modifications, corrections, enhancements or other input (“Feedback”) related to the Software Intel will be free to use, disclose, reproduce, license or otherwise distribute or exploit the Feedback in its sole discretion without any obligations or restrictions of any kind, including without limitation, intellectual property rights or licensing obligations.

Compliance with laws. You agree to comply with all applicable laws and regulations governing your use, transfer, import or export (or prohibition thereof) of the Software.

Governing law. All disputes will be governed by the laws of the United States of America and the State of Delaware without reference to conflict of law principles and subject to the exclusive jurisdiction of the state or federal courts sitting in the State of Delaware, and each party agrees that it submits to the personal jurisdiction and venue of those courts and waives any objections. The United Nations Convention on Contracts for the International Sale of Goods (1980) is specifically excluded and will not apply to the Software.

Severability. The parties intend that if a court holds that any provision of this agreement is invalid or unenforceable under applicable law, the court will modify the provision to the minimum extent necessary to make it valid and enforceable or sever and delete the provision from this agreement. Any change to or deletion of a provision of this agreement under this Section will not affect the validity or enforceability of the remainder of this agreement, which will continue in full force and effect.

*/
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

// Read-only driver interfaces. No fan, voltage, clock or power-limit setters.
namespace GpuCodecCompare.Power
{
    public sealed class Reading
    {
        public bool Available { get; internal set; }
        public double Watts { get; internal set; }
        public string Source { get; internal set; }
        public string Reason { get; internal set; }
        internal static Reading Missing(string reason) { return new Reading { Reason = reason, Source = "", Watts = double.NaN }; }
        internal static Reading Value(double watts, string source)
        {
            if (double.IsNaN(watts) || double.IsInfinity(watts) || watts < 0 || watts > 10000)
                return Missing("驱动返回了无效的功耗读数");
            return new Reading { Available = true, Watts = watts, Source = source, Reason = "" };
        }
    }

    public sealed class HardwareEngineCounts
    {
        public int DecodeEngines { get; init; }
        public int EncodeEngines { get; init; }
        public int VideoProcessingEngines { get; init; }
        public string Source { get; init; } = "";
    }

    public sealed class DxgiAdapterInfo
    {
        public int Index { get; internal set; }
        public string Vendor { get; internal set; }
        public uint VendorId { get; internal set; }
        public string Name { get; internal set; }
        public int DeviceId { get; internal set; }
        public long VideoMemory { get; internal set; }
        public int Bus { get; internal set; }
        public int Slot { get; internal set; }
        public int Function { get; internal set; }
        public uint LuidLow { get; internal set; }
        public int LuidHigh { get; internal set; }
        public string LuidString { get; internal set; }
    }

    internal sealed class Device
    {
        internal IntPtr Handle;
        internal int Index, DeviceId, Bus = -1, Slot = -1, Function = -1;
        internal uint VendorId, LuidLow;
        internal int LuidHigh;
        internal long VideoMemory;
        internal bool IsIntegrated;
        internal string Pnp = "", Name = "", Luid = "";
        internal double LastTime = double.NaN, LastEnergy, LastMediaTime = double.NaN;
        internal string LastScope;
        internal void Reset() { LastTime = double.NaN; LastMediaTime = double.NaN; LastScope = null; }
    }

    internal static class Match
    {
        internal static Device Select(List<Device> devices, string pnp, int bus, int slot, int function, string luid = null)
        {
            if (devices == null || devices.Count == 0) return null;

            // Pass 0: exact Windows Adapter LUID match (100% unambiguous across multi-GPU & headless GPUs).
            if (!string.IsNullOrEmpty(luid))
            {
                var exactLuid = new List<Device>();
                foreach (var d in devices)
                {
                    if (!string.IsNullOrEmpty(d.Luid) && string.Equals(luid, d.Luid, StringComparison.OrdinalIgnoreCase))
                        exactLuid.Add(d);
                }
                if (exactLuid.Count > 0) return exactLuid.Count == 1 ? exactLuid[0] : null;
            }

            // Pass 1: exact PCI Bus/Slot/Function match takes precedence over fallback PnP/DeviceId matching.
            bool hasTargetPci = bus >= 0 && slot >= 0 && function >= 0;
            bool anyDeviceHasPci = false;
            if (hasTargetPci)
            {
                var exactPci = new List<Device>();
                foreach (var d in devices)
                {
                    if (d.Bus >= 0) anyDeviceHasPci = true;
                    if (d.Bus == bus && d.Slot == slot && d.Function == function) exactPci.Add(d);
                }
                if (exactPci.Count > 0) return exactPci.Count == 1 ? exactPci[0] : null;
            }

            // Pass 2: exact PnP ID match (only among devices without conflicting PCI coordinates).
            if (!string.IsNullOrEmpty(pnp))
            {
                var exactPnp = new List<Device>();
                foreach (var d in devices)
                {
                    if (hasTargetPci && d.Bus >= 0) continue;
                    if (!string.IsNullOrEmpty(d.Pnp) && string.Equals(pnp, d.Pnp, StringComparison.OrdinalIgnoreCase))
                        exactPnp.Add(d);
                }
                if (exactPnp.Count > 0) return exactPnp.Count == 1 ? exactPnp[0] : null;
            }

            // Pass 3: DEV_XXXX fallback (only when PCI coordinates couldn't disambiguate).
            if (hasTargetPci && anyDeviceHasPci) return null;
            var candidates = new List<Device>();
            var m = Regex.Match(pnp ?? "", @"DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            int targetDevId = m.Success ? Convert.ToInt32(m.Groups[1].Value, 16) : 0;
            foreach (var d in devices)
            {
                if (targetDevId != 0 && d.DeviceId != 0 && d.DeviceId != targetDevId) continue;
                candidates.Add(d);
            }
            return candidates.Count == 1 ? candidates[0] : null;
        }
    }

    internal static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll")] internal static extern bool FreeLibrary(IntPtr module);
        internal static IntPtr Load(params string[] paths)
        {
            foreach (string path in paths)
            {
                if (string.IsNullOrEmpty(path)) continue;
                if (Path.IsPathRooted(path))
                {
                    if (!File.Exists(path)) continue;
                    IntPtr module = LoadLibraryEx(Path.GetFullPath(path), IntPtr.Zero, 8);
                    if (module != IntPtr.Zero) return module;
                }
                else
                {
                    IntPtr module = LoadLibraryEx(path, IntPtr.Zero, 0);
                    if (module != IntPtr.Zero) return module;
                }
            }
            return IntPtr.Zero;
        }
        internal static T Function<T>(IntPtr module, string name) where T : class
        {
            IntPtr address = GetProcAddress(module, name);
            return address == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer(address, typeof(T)) as T;
        }
        internal static string SystemFile(string name) { return Path.Combine(Environment.SystemDirectory, name); }
        internal static string Error(string api, uint code) { return api + " 返回 0x" + code.ToString("X8") + (code == 0x40000006 ? "（权限不足，请以管理员身份启动本程序）" : ""); }
    }

    internal interface IReader : IDisposable
    {
        Reading Read(string pnp, int bus, int slot, int function, string luid);
        void Reset();
    }

    // Read-only Windows Energy Meter (EMI / RAPL) reader for integrated GPUs.
    // Supports isolated GPU domain (PP1/GT) and CPU-core-subtracted Non-Core domain (PKG - PP0/Cores)
    // to prevent CPU load spikes from contaminating iGPU/Media power readings.
    internal sealed class EnergyMeterReader
    {
        private System.Diagnostics.PerformanceCounterCategory category;
        private bool unavailable;
        private readonly Dictionary<string, System.Diagnostics.CounterSample> lastSamples = new Dictionary<string, System.Diagnostics.CounterSample>(StringComparer.OrdinalIgnoreCase);

        internal void Reset()
        {
            lastSamples.Clear();
        }

        internal Reading Read(bool preferGpuDomain, string gpuDomainLabel, string packageDomainLabel)
        {
            if (unavailable) return Reading.Missing("Windows Energy Meter 不可用");
            try
            {
                if (category == null) category = new System.Diagnostics.PerformanceCounterCategory("Energy Meter");
                var counters = category.ReadCategory();
                var powerTable = counters["power"];
                if (powerTable == null || powerTable.Count == 0)
                {
                    unavailable = true;
                    return Reading.Missing("Windows Energy Meter 未提供功耗计数器");
                }

                string gpuInst = null;
                string pkgInst = null;
                var coreInsts = new List<string>();
                foreach (string inst in powerTable.Keys)
                {
                    string lower = (inst ?? "").ToLowerInvariant();
                    if (lower == "_total") continue;
                    if (gpuInst == null && (lower.Contains("_pp1") || lower.EndsWith("_gt") || lower.Contains("_gpu") || lower.Contains("igpu")))
                        gpuInst = inst;
                    if (pkgInst == null && (lower.EndsWith("_pkg") || lower.Contains("_pkg_") || lower.EndsWith("_package")))
                        pkgInst = inst;
                    if (lower.Contains("_pp0") || lower.EndsWith("_core"))
                        coreInsts.Add(inst);
                }

                if (string.IsNullOrEmpty(gpuInst) && string.IsNullOrEmpty(pkgInst))
                    return Reading.Missing("Windows Energy Meter 未找到匹配的域计数器");

                // Snapshot all relevant instances in one pass.
                var currSamples = new Dictionary<string, System.Diagnostics.CounterSample>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(gpuInst)) currSamples[gpuInst] = powerTable[gpuInst].Sample;
                if (!string.IsNullOrEmpty(pkgInst)) currSamples[pkgInst] = powerTable[pkgInst].Sample;
                foreach (string c in coreInsts) currSamples[c] = powerTable[c].Sample;

                if (lastSamples.Count == 0)
                {
                    foreach (var kv in currSamples) lastSamples[kv.Key] = kv.Value;
                    return Reading.Missing("Windows Energy Meter 采样预热中");
                }

                // 1. Prefer isolated GPU domain (Intel PP1 / GT) when requested and reporting active power.
                if (preferGpuDomain && !string.IsNullOrEmpty(gpuInst) &&
                    lastSamples.TryGetValue(gpuInst, out var prevGpu) &&
                    currSamples.TryGetValue(gpuInst, out var currGpu) &&
                    currGpu.TimeStamp > prevGpu.TimeStamp && currGpu.RawValue != prevGpu.RawValue)
                {
                    double gpuMw = System.Diagnostics.CounterSample.Calculate(prevGpu, currGpu);
                    if (!double.IsNaN(gpuMw) && !double.IsInfinity(gpuMw) && gpuMw >= 50.0)
                    {
                        foreach (var kv in currSamples) lastSamples[kv.Key] = kv.Value;
                        return Reading.Value(gpuMw / 1000.0, gpuDomainLabel);
                    }
                }

                // 2. Non-core domain: PKG - CPU Cores (PP0 on Intel, sum of core*_core on AMD).
                if (!string.IsNullOrEmpty(pkgInst) &&
                    lastSamples.TryGetValue(pkgInst, out var prevPkg) &&
                    currSamples.TryGetValue(pkgInst, out var currPkg))
                {
                    if (currPkg.TimeStamp <= prevPkg.TimeStamp || currPkg.RawValue == prevPkg.RawValue)
                        return Reading.Missing("等待 Windows Energy Meter 更新");

                    double pkgMw = System.Diagnostics.CounterSample.Calculate(prevPkg, currPkg);
                    double coreSumMw = 0.0;
                    int validCores = 0;
                    foreach (string c in coreInsts)
                    {
                        if (lastSamples.TryGetValue(c, out var prevC) && currSamples.TryGetValue(c, out var currC) && currC.TimeStamp > prevC.TimeStamp)
                        {
                            double cMw = System.Diagnostics.CounterSample.Calculate(prevC, currC);
                            if (!double.IsNaN(cMw) && !double.IsInfinity(cMw) && cMw >= 0)
                            {
                                coreSumMw += cMw;
                                validCores++;
                            }
                        }
                    }

                    foreach (var kv in currSamples) lastSamples[kv.Key] = kv.Value;

                    if (double.IsNaN(pkgMw) || double.IsInfinity(pkgMw) || pkgMw < 10.0)
                        return Reading.Missing("等待 Windows Energy Meter 更新");

                    if (validCores > 0)
                    {
                        double nonCoreMw = pkgMw - coreSumMw;
                        if (nonCoreMw >= 10.0 && nonCoreMw <= pkgMw * 1.05)
                            return Reading.Value(nonCoreMw / 1000.0, "Windows Energy Meter · 非核心域(SoC+核显，已剔除CPU核心)");
                    }

                    return Reading.Value(pkgMw / 1000.0, packageDomainLabel);
                }

                foreach (var kv in currSamples) lastSamples[kv.Key] = kv.Value;
                return Reading.Missing("等待 Windows Energy Meter 更新");
            }
            catch
            {
                unavailable = true;
                return Reading.Missing("Windows Energy Meter 不可用");
            }
        }

        internal Reading ReadPackageOnly(string label)
        {
            if (unavailable) return Reading.Missing("Windows Energy Meter 不可用");
            try
            {
                if (category == null) category = new System.Diagnostics.PerformanceCounterCategory("Energy Meter");
                var counters = category.ReadCategory();
                var powerTable = counters["power"];
                if (powerTable == null || powerTable.Count == 0) { unavailable = true; return Reading.Missing("Windows Energy Meter 不可用"); }
                string pkgInst = null;
                foreach (string inst in powerTable.Keys)
                {
                    string lower = (inst ?? "").ToLowerInvariant();
                    if (lower == "_total") continue;
                    if (lower.EndsWith("_pkg") || lower.Contains("_pkg_") || lower.EndsWith("_package")) { pkgInst = inst; break; }
                }
                if (string.IsNullOrEmpty(pkgInst)) return Reading.Missing("未找到 CPU 封装功耗计数器");
                var curr = powerTable[pkgInst].Sample;
                string key = "pkgonly:" + pkgInst;
                if (!lastSamples.TryGetValue(key, out var prev))
                {
                    lastSamples[key] = curr;
                    return Reading.Missing("Windows Energy Meter 采样预热中");
                }
                if (curr.TimeStamp <= prev.TimeStamp || curr.RawValue == prev.RawValue)
                    return Reading.Missing("等待 Windows Energy Meter 更新");
                double mw = System.Diagnostics.CounterSample.Calculate(prev, curr);
                lastSamples[key] = curr;
                if (double.IsNaN(mw) || double.IsInfinity(mw) || mw < 10.0)
                    return Reading.Missing("等待 Windows Energy Meter 更新");
                return Reading.Value(mw / 1000.0, label);
            }
            catch { unavailable = true; return Reading.Missing("Windows Energy Meter 不可用"); }
        }
    }

    internal sealed class NvidiaReader : IReader
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Init();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Count(out uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Handle(uint index, out IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Power(IntPtr handle, out uint milliwatts);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Pci(IntPtr handle, ref PciInfo pci);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)] private struct PciInfo
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] public string LegacyBusId;
            public uint Domain, Bus, Device, DeviceId, SubsystemId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string BusId;
        }
        private IntPtr module;
        private Init shutdown;
        private Power power;
        private readonly List<Device> devices = new List<Device>();
        private string error;
        internal NvidiaReader()
        {
            string programFiles = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            module = Native.Load(Native.SystemFile("nvml.dll"), Path.Combine(programFiles, @"NVIDIA Corporation\NVSMI\nvml.dll"));
            if (module == IntPtr.Zero) { error = "未找到 NVIDIA 驱动的 NVML 接口"; return; }
            var init = Native.Function<Init>(module, "nvmlInit_v2");
            var count = Native.Function<Count>(module, "nvmlDeviceGetCount_v2");
            var handle = Native.Function<Handle>(module, "nvmlDeviceGetHandleByIndex_v2");
            var pci = Native.Function<Pci>(module, "nvmlDeviceGetPciInfo_v3") ?? Native.Function<Pci>(module, "nvmlDeviceGetPciInfo_v2");
            power = Native.Function<Power>(module, "nvmlDeviceGetPowerUsage");
            if (init == null || count == null || handle == null || power == null) { error = "NVIDIA 驱动缺少 NVML 功耗接口"; return; }
            int result = init();
            if (result != 0) { error = "NVML 初始化失败，错误码 " + result; return; }
            shutdown = Native.Function<Init>(module, "nvmlShutdown");
            uint n;
            if (count(out n) != 0 || n > 64) { error = "NVML 显卡枚举失败"; return; }
            for (uint i = 0; i < n; i++)
            {
                IntPtr h;
                if (handle(i, out h) != 0) continue;
                var d = new Device { Handle = h, Index = (int)i };
                if (pci != null)
                {
                    var info = new PciInfo();
                    if (pci(h, ref info) == 0)
                    {
                        d.Bus = (int)info.Bus; d.Slot = (int)info.Device;
                        d.DeviceId = (int)(info.DeviceId >> 16);
                        var m = Regex.Match(info.BusId ?? "", @"\.([0-7])$");
                        d.Function = m.Success ? int.Parse(m.Groups[1].Value) : -1;
                    }
                }
                devices.Add(d);
            }
        }
        public Reading Read(string pnp, int bus, int slot, int function, string luid)
        {
            if (error != null) return Reading.Missing(error);
            var d = Match.Select(devices, pnp, bus, slot, function, luid);
            if (d == null) return Reading.Missing("NVML 无法唯一匹配目标显卡的 PCI 位置");
            uint milliwatts;
            int rc = power(d.Handle, out milliwatts);
            return rc == 0 ? Reading.Value(milliwatts / 1000.0, "NVIDIA NVML · 驱动报告功耗") : Reading.Missing("NVML 功耗不可用，错误码 " + rc + (rc == 3 ? "（此显卡或驱动不支持）" : rc == 4 ? "（权限不足）" : ""));
        }
        public void Reset() { }
        public void Dispose() { if (shutdown != null) { shutdown(); shutdown = null; } if (module != IntPtr.Zero) { Native.FreeLibrary(module); module = IntPtr.Zero; } }
    }

    // Process-wide ref-counted AMD ADLX session (amdadlx64.dll / amdadlx32.dll).
    // Supports both AMD discrete GPUs (TBP / GPU Power) and AMD integrated GPUs / APUs.
    internal sealed class AdlxSession
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int QueryFullVersionFn(out ulong fullVersion);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitFn(ulong fullVersion, out IntPtr system);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TerminateFn();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate long ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string iid, out IntPtr iface);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetGpusFn(IntPtr self, out IntPtr gpuList);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPerfFn(IntPtr self, out IntPtr perfServices);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint SizeFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AtGpuFn(IntPtr self, uint index, out IntPtr gpu);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetStrFn(IntPtr self, out IntPtr str);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetIntFn(IntPtr self, out int val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetLuidFn(IntPtr self, out AdapterIdentity.Luid luid);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetCurrentMetricsFn(IntPtr self, IntPtr gpu, out IntPtr metrics);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDoubleFn(IntPtr self, out double val);

        private static readonly object gate = new object();
        private static int refCount;
        private static IntPtr module, system, gpuList, perf;
        private static TerminateFn terminate;
        private static readonly List<Device> devices = new List<Device>();
        private static string initError;

        private static T Vtbl<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(obj);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size), typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr obj)
        {
            if (obj == IntPtr.Zero) return;
            try { Vtbl<ReleaseFn>(obj, 1)(obj); } catch { }
            obj = IntPtr.Zero;
        }

        internal static void Acquire()
        {
            lock (gate)
            {
                refCount++;
                if (refCount > 1) return;
                InitializeLocked();
            }
        }

        internal static void Release()
        {
            lock (gate)
            {
                if (refCount <= 0) return;
                refCount--;
                if (refCount > 0) return;
                CleanupLocked();
            }
        }

        private static void InitializeLocked()
        {
            initError = null;
            devices.Clear();
            module = Native.Load(Native.SystemFile(IntPtr.Size == 8 ? "amdadlx64.dll" : "amdadlx32.dll"));
            if (module == IntPtr.Zero) { initError = "未找到 AMD 驱动的 ADLX 接口"; return; }
            var queryVer = Native.Function<QueryFullVersionFn>(module, "ADLXQueryFullVersion");
            var initStd = Native.Function<InitFn>(module, "ADLXInitialize");
            var initCompat = Native.Function<InitFn>(module, "ADLXInitializeWithIncompatibleDriver");
            terminate = Native.Function<TerminateFn>(module, "ADLXTerminate");
            if (queryVer == null || (initStd == null && initCompat == null) || terminate == null)
            {
                initError = "AMD 驱动缺少 ADLX 初始化入口";
                CleanupLocked();
                return;
            }
            ulong ver;
            if (queryVer(out ver) != 0) ver = 0x1000000000000UL;

            // Try standard ADLXInitialize first; if it fails or returns 0 GPUs (common on AMD Ryzen iGPUs / Windows Update drivers),
            // retry with ADLXInitializeWithIncompatibleDriver.
            bool ok = false;
            if (initStd != null && initStd(ver, out system) == 0 && system != IntPtr.Zero)
            {
                if (EnumerateLocked() && devices.Count > 0) ok = true;
                else ResetObjectsLocked(callTerminate: true);
            }
            if (!ok && initCompat != null && initCompat(ver, out system) == 0 && system != IntPtr.Zero)
            {
                if (EnumerateLocked() && devices.Count > 0) ok = true;
                else ResetObjectsLocked(callTerminate: true);
            }
            if (!ok)
            {
                initError = "ADLX 未枚举到可用的 AMD 显卡";
                CleanupLocked();
            }
        }

        private static bool EnumerateLocked()
        {
            devices.Clear();
            if (Vtbl<GetGpusFn>(system, 1)(system, out gpuList) != 0 || gpuList == IntPtr.Zero) return false;
            if (Vtbl<GetPerfFn>(system, 9)(system, out perf) != 0 || perf == IntPtr.Zero) return false;
            uint count = Vtbl<SizeFn>(gpuList, 3)(gpuList);
            if (count > 64) count = 64;
            for (uint i = 0; i < count; i++)
            {
                IntPtr gpu;
                if (Vtbl<AtGpuFn>(gpuList, 11)(gpuList, i, out gpu) != 0 || gpu == IntPtr.Zero) continue;
                var d = new Device { Handle = gpu, Index = (int)i };
                IntPtr pStr;
                if (Vtbl<GetStrFn>(gpu, 7)(gpu, out pStr) == 0 && pStr != IntPtr.Zero) d.Name = Marshal.PtrToStringAnsi(pStr) ?? "";
                if (Vtbl<GetStrFn>(gpu, 9)(gpu, out pStr) == 0 && pStr != IntPtr.Zero) d.Pnp = Marshal.PtrToStringAnsi(pStr) ?? "";
                if (Vtbl<GetStrFn>(gpu, 14)(gpu, out pStr) == 0 && pStr != IntPtr.Zero)
                {
                    string devHex = Marshal.PtrToStringAnsi(pStr) ?? "";
                    int parsed;
                    if (int.TryParse(devHex.Replace("0x", "").Replace("0X", ""), System.Globalization.NumberStyles.HexNumber, null, out parsed))
                        d.DeviceId = parsed;
                }
                int gpuType;
                if (Vtbl<GetIntFn>(gpu, 5)(gpu, out gpuType) == 0) d.IsIntegrated = (gpuType == 1); // GPUTYPE_INTEGRATED = 1
                int uniqueId;
                if (Vtbl<GetIntFn>(gpu, 18)(gpu, out uniqueId) == 0 && uniqueId >= 0)
                {
                    d.Bus = uniqueId >> 8;
                    d.Slot = (uniqueId >> 3) & 0x1F;
                    d.Function = uniqueId & 0x7;
                }
                IntPtr gpu2;
                if (Vtbl<QueryInterfaceFn>(gpu, 2)(gpu, "IADLXGPU2", out gpu2) == 0 && gpu2 != IntPtr.Zero)
                {
                    try
                    {
                        AdapterIdentity.Luid luid;
                        if (Vtbl<GetLuidFn>(gpu2, 34)(gpu2, out luid) == 0 && (luid.Low != 0 || luid.High != 0))
                        {
                            d.LuidLow = luid.Low;
                            d.LuidHigh = luid.High;
                            d.Luid = AdapterIdentity.FormatLuid(luid);
                        }
                    }
                    finally { SafeRelease(ref gpu2); }
                }
                devices.Add(d);
            }
            return true;
        }

        private static void ResetObjectsLocked(bool callTerminate)
        {
            foreach (var d in devices)
            {
                IntPtr h = d.Handle;
                SafeRelease(ref h);
                d.Handle = IntPtr.Zero;
            }
            devices.Clear();
            SafeRelease(ref perf);
            SafeRelease(ref gpuList);
            system = IntPtr.Zero;
            if (callTerminate && terminate != null)
            {
                try { terminate(); } catch { }
            }
        }

        private static void CleanupLocked()
        {
            ResetObjectsLocked(callTerminate: system != IntPtr.Zero || module != IntPtr.Zero);
            terminate = null;
            if (module != IntPtr.Zero) { Native.FreeLibrary(module); module = IntPtr.Zero; }
        }

        internal static bool TryRead(string pnp, int bus, int slot, int function, string luid, out Reading reading, out bool matchedIntegrated)
        {
            reading = null;
            matchedIntegrated = false;
            lock (gate)
            {
                if (perf == IntPtr.Zero || devices.Count == 0)
                {
                    if (!string.IsNullOrEmpty(initError)) reading = Reading.Missing(initError);
                    return false;
                }
                var d = Match.Select(devices, pnp, bus, slot, function, luid);
                if (d == null) return false;
                matchedIntegrated = d.IsIntegrated;

                IntPtr metrics;
                int rc = Vtbl<GetCurrentMetricsFn>(perf, 18)(perf, d.Handle, out metrics);
                if (rc != 0 || metrics == IntPtr.Zero)
                {
                    reading = Reading.Missing("ADLX 功耗读取失败，错误码 " + rc);
                    return false;
                }
                try
                {
                    double tbp = double.NaN, gpuPower = double.NaN;
                    bool hasTbp = Vtbl<GetDoubleFn>(metrics, 10)(metrics, out tbp) == 0 && !double.IsNaN(tbp) && !double.IsInfinity(tbp) && tbp >= 0 && tbp <= 10000;
                    bool hasGpu = Vtbl<GetDoubleFn>(metrics, 9)(metrics, out gpuPower) == 0 && !double.IsNaN(gpuPower) && !double.IsInfinity(gpuPower) && gpuPower >= 0 && gpuPower <= 10000;

                    if (d.IsIntegrated)
                    {
                        if (hasGpu) { reading = Reading.Value(gpuPower, "AMD ADLX · 核显/APU"); return true; }
                        if (hasTbp) { reading = Reading.Value(tbp, "AMD ADLX · 整卡"); return true; }
                    }
                    else
                    {
                        if (hasTbp) { reading = Reading.Value(tbp, "AMD ADLX · 整卡"); return true; }
                        if (hasGpu) { reading = Reading.Value(gpuPower, "AMD ADLX · GPU芯片"); return true; }
                    }
                    reading = Reading.Missing("ADLX 未提供此显卡的功耗传感器");
                    return false;
                }
                finally { SafeRelease(ref metrics); }
            }
        }
    }

    internal sealed class AmdReader : IReader
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Allocate(int bytes);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Create(Allocate allocator, int connectedOnly, out IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Destroy(IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Count(IntPtr context, out int count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Adapters(IntPtr context, IntPtr buffer, int bytes);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Query(IntPtr context, int index, IntPtr output);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CurrentPower(IntPtr context, int index, int type, out int power);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)] private struct Adapter
        {
            public int Size, Index;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Udid;
            public int Bus, Slot, Function, Vendor;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Display;
            public int Present, Exists;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DriverPath;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DriverPathExt;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Pnp;
            public int DisplayIndex;
        }
        private IntPtr module, context;
        private Destroy destroy;
        private Query query;
        private CurrentPower current;
        private readonly Allocate allocator;
        private readonly List<IntPtr> allocations = new List<IntPtr>();
        private readonly List<Device> devices = new List<Device>();
        private readonly EnergyMeterReader energyMeter = new EnergyMeterReader();
        private bool adlxAcquired;
        private string error;
        internal AmdReader()
        {
            AdlxSession.Acquire();
            adlxAcquired = true;

            allocator = delegate(int size) { IntPtr p = Marshal.AllocHGlobal(size); allocations.Add(p); return p; };
            module = Native.Load(Native.SystemFile(IntPtr.Size == 8 ? "atiadlxx.dll" : "atiadlxy.dll"));
            if (module == IntPtr.Zero) { error = "未找到 AMD 驱动的 ADL 接口"; return; }
            var create = Native.Function<Create>(module, "ADL2_Main_Control_Create");
            var count = Native.Function<Count>(module, "ADL2_Adapter_NumberOfAdapters_Get");
            var adapters = Native.Function<Adapters>(module, "ADL2_Adapter_AdapterInfo_Get");
            destroy = Native.Function<Destroy>(module, "ADL2_Main_Control_Destroy");
            query = Native.Function<Query>(module, "ADL2_New_QueryPMLogData_Get");
            current = Native.Function<CurrentPower>(module, "ADL2_Overdrive6_CurrentPower_Get");
            if (create == null || count == null || adapters == null || destroy == null) { error = "AMD 驱动缺少 ADL2 接口"; return; }
            int result = create(allocator, 0, out context);
            if (result != 0) { error = "ADL 初始化失败，错误码 " + result; context = IntPtr.Zero; return; }
            int n;
            if (count(context, out n) != 0 || n < 0 || n > 64) { error = "ADL 显卡枚举失败"; return; }
            int stride = Marshal.SizeOf(typeof(Adapter));
            IntPtr buffer = Marshal.AllocHGlobal(stride * Math.Max(1, n));
            try
            {
                Marshal.Copy(new byte[stride * Math.Max(1, n)], 0, buffer, stride * Math.Max(1, n));
                for (int i = 0; i < n; i++) Marshal.WriteInt32(buffer, i * stride, stride);
                if (adapters(context, buffer, stride * n) != 0) { error = "ADL 读取适配器信息失败"; return; }
                var activeDevices = new List<Device>();
                var staleDevices = new List<Device>();
                var activePositions = new HashSet<string>();
                var stalePositions = new HashSet<string>();
                for (int i = 0; i < n; i++)
                {
                    var a = (Adapter)Marshal.PtrToStructure(IntPtr.Add(buffer, stride * i), typeof(Adapter));
                    if ((a.Pnp ?? "").IndexOf("VEN_1002", StringComparison.OrdinalIgnoreCase) < 0 && a.Vendor != 0x1002 && a.Vendor != 1002 && a.Vendor != -1002) continue;
                    string position = a.Bus + ":" + a.Slot + ":" + a.Function;
                    var m = Regex.Match(a.Pnp ?? "", @"DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase);
                    var dev = new Device { Index = a.Index, Bus = a.Bus, Slot = a.Slot, Function = a.Function, Pnp = a.Pnp, Name = a.Name, DeviceId = m.Success ? Convert.ToInt32(m.Groups[1].Value, 16) : 0 };
                    bool isActive = (a.Present != 0 || a.Exists != 0) && a.Bus >= 0 && a.Slot >= 0 && a.Function >= 0;
                    if (isActive)
                    {
                        if (activePositions.Add(position)) activeDevices.Add(dev);
                    }
                    else
                    {
                        if (stalePositions.Add(position)) staleDevices.Add(dev);
                    }
                }
                devices.AddRange(activeDevices.Count > 0 ? activeDevices : staleDevices);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        // ADL PMLog values are W; Overdrive6 CurrentPower values are fixed point W * 256.
        internal static Reading Sensor(IntPtr buffer, int sensor, string source)
        {
            int offset = 4 + sensor * 8;
            return Marshal.ReadInt32(buffer, offset) != 0 ? Reading.Value(Marshal.ReadInt32(buffer, offset + 4), source) : Reading.Missing("传感器不支持");
        }
        private static bool IsDesktopRyzenIodIgpu(string pnp)
        {
            // Ryzen 7000 Raphael (DEV_164E) & Ryzen 9000 Granite Ridge (DEV_13C0) desktop IOD iGPUs:
            // ADLX GPUPower reports full CPU Socket PPT (contaminated by CPU core load).
            // Prefer Windows Energy Meter Non-Core domain (PKG - CPU Cores) to strip CPU core spikes.
            var m = Regex.Match(pnp ?? "", @"DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            if (!m.Success) return false;
            int devId = Convert.ToInt32(m.Groups[1].Value, 16);
            return devId == 0x13C0 || devId == 0x164E;
        }
        public Reading Read(string pnp, int bus, int slot, int function, string luid)
        {
            // 0. For desktop Ryzen 7000/9000 IOD iGPUs, prefer Windows Energy Meter (PKG - CPU Cores)
            // so CPU core load does not contaminate iGPU/Media power readings.
            if (IsDesktopRyzenIodIgpu(pnp))
            {
                var emiDesktop = energyMeter.Read(preferGpuDomain: false, "Windows Energy Meter · AMD 核显域", "Windows Energy Meter · APU封装功耗");
                if (emiDesktop.Available || (emiDesktop.Reason != null && (emiDesktop.Reason.Contains("预热") || emiDesktop.Reason.Contains("等待"))))
                    return emiDesktop;
            }

            // 1. Primary: AMD ADLX (supports modern AMD discrete GPUs & mobile APU integrated GPUs).
            Reading adlxReading;
            bool isIntegrated;
            if (AdlxSession.TryRead(pnp, bus, slot, function, luid, out adlxReading, out isIntegrated) && adlxReading != null && adlxReading.Available)
                return adlxReading;

            // 2. Fallback: AMD ADL2 (older Radeon drivers / cards without ADLX power support).
            Reading adlResult = null;
            if (error == null)
            {
                var d = Match.Select(devices, pnp, bus, slot, function, luid);
                if (d != null)
                {
                    int result = -8;
                    if (query != null)
                    {
                        const int bytes = 4 + 256 * 8;
                        IntPtr buffer = Marshal.AllocHGlobal(bytes);
                        try
                        {
                            Marshal.Copy(new byte[bytes], 0, buffer, bytes); Marshal.WriteInt32(buffer, bytes);
                            result = query(context, d.Index, buffer);
                            if (result == 0)
                            {
                                var board = Sensor(buffer, 73, "AMD ADL · 整卡"); if (board.Available) return board;
                                var chip = Sensor(buffer, 23, "AMD ADL · GPU芯片"); if (chip.Available) return chip;
                            }
                        }
                        finally { Marshal.FreeHGlobal(buffer); }
                    }
                    if (current != null)
                    {
                        foreach (int type in new int[] { 0, 3 })
                        {
                            int raw; result = current(context, d.Index, type, out raw);
                            if (result == 0) { var r = Reading.Value(raw / 256.0, type == 0 ? "AMD ADL Overdrive6 · GPU Total" : "AMD ADL Overdrive6 · GPU芯片"); if (r.Available) return r; }
                        }
                    }
                    adlResult = Reading.Missing("AMD 驱动未提供可用功耗传感器，错误码 " + result);
                }
                else
                {
                    adlResult = Reading.Missing("ADL 无法唯一匹配目标显卡的 PCI 位置");
                }
            }

            // 3. Fallback for AMD integrated GPU / APU: Windows Energy Meter (RAPL package power).
            if (isIntegrated)
            {
                var emi = energyMeter.Read(preferGpuDomain: false, "Windows Energy Meter · AMD 核显域", "Windows Energy Meter · APU封装功耗");
                if (emi.Available || (emi.Reason != null && (emi.Reason.Contains("预热") || emi.Reason.Contains("等待"))))
                    return emi;
            }

            return adlxReading ?? adlResult ?? Reading.Missing(error ?? "AMD 驱动未提供可用功耗传感器");
        }
        public void Reset() { energyMeter.Reset(); }
        public void Dispose()
        {
            if (adlxAcquired) { AdlxSession.Release(); adlxAcquired = false; }
            if (context != IntPtr.Zero && destroy != null) { destroy(context); context = IntPtr.Zero; }
            foreach (var p in allocations) Marshal.FreeHGlobal(p); allocations.Clear();
            if (module != IntPtr.Zero) { Native.FreeLibrary(module); module = IntPtr.Zero; }
            GC.KeepAlive(allocator);
        }
    }

    internal sealed class IntelReader : IReader
    {
        [StructLayout(LayoutKind.Sequential)] private struct InitArgs
        { public uint Size; public byte Version; public uint AppVersion, Flags, SupportedVersion; public Guid ApplicationId; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)] private struct Properties
        {
            public uint Size; public byte Version; public IntPtr DeviceIdBuffer;
            public uint DeviceIdBytes, DeviceType, Functions; public ulong DriverVersion, FirmwareMajor, FirmwareMinor, FirmwareBuild;
            public uint VendorId, DeviceId, Revision, Eus, Subslices, Slices;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 100)] public string Name;
            public uint Flags, Frequency; public ushort SubsystemId, SubsystemVendorId;
            public byte Bus, Slot, Function; public uint XeCores;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 108)] public byte[] Reserved;
        }
        [StructLayout(LayoutKind.Explicit, Size = 8)] internal struct Number
        {
            [FieldOffset(0)] public sbyte I8; [FieldOffset(0)] public byte U8;
            [FieldOffset(0)] public short I16; [FieldOffset(0)] public ushort U16;
            [FieldOffset(0)] public int I32; [FieldOffset(0)] public uint U32;
            [FieldOffset(0)] public long I64; [FieldOffset(0)] public ulong U64;
            [FieldOffset(0)] public float F32; [FieldOffset(0)] public double F64;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct Item
        {
            public byte Supported; public int Units, Type; public Number Value;
            internal double AsDouble()
            {
                switch (Type) { case 0: return Value.I8; case 1: return Value.U8; case 2: return Value.I16; case 3: return Value.U16; case 4: return Value.I32; case 5: return Value.U32; case 6: return Value.I64; case 7: return Value.U64; case 8: return Value.F32; case 9: return Value.F64; default: return double.NaN; }
            }
        }
        // IGCL public ABI: ctl_power_telemetry_t (full allocation, energy + media activity fields used).
        [StructLayout(LayoutKind.Explicit, Size = 1024)] private struct Telemetry
        {
            [FieldOffset(0)] public uint Size; [FieldOffset(4)] public byte Version;
            [FieldOffset(8)] public Item Time; [FieldOffset(32)] public Item GpuEnergy;
            [FieldOffset(176)] public Item MediaActivity;
            [FieldOffset(384)] public Item CardEnergy;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint Init(ref InitArgs args, out IntPtr api);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint Close(IntPtr api);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint Enumerate(IntPtr api, ref uint count, [Out] IntPtr[] handles);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GetProperties(IntPtr handle, ref Properties props);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GetTelemetry(IntPtr handle, ref Telemetry data);
        private IntPtr module, api;
        private Close close;
        private GetTelemetry telemetry;
        private readonly List<Device> devices = new List<Device>();
        private readonly EnergyMeterReader energyMeter = new EnergyMeterReader();
        private string error;
        internal IntelReader()
        {
            string dllName = IntPtr.Size == 8 ? "ControlLib.dll" : "ControlLib32.dll";
            module = Native.Load(Native.SystemFile(dllName), dllName);
            if (module == IntPtr.Zero) { error = "未找到 Intel 驱动的 IGCL 接口，请安装支持 IGCL 的显卡驱动"; return; }
            var init = Native.Function<Init>(module, "ctlInit");
            var enumerate = Native.Function<Enumerate>(module, "ctlEnumerateDevices");
            var properties = Native.Function<GetProperties>(module, "ctlGetDeviceProperties");
            close = Native.Function<Close>(module, "ctlClose");
            telemetry = Native.Function<GetTelemetry>(module, "ctlPowerTelemetryGet");
            if (init == null || enumerate == null || properties == null || telemetry == null || close == null) { error = "Intel 驱动缺少 IGCL 功耗接口"; return; }
            var args = new InitArgs { Size = (uint)Marshal.SizeOf(typeof(InitArgs)), AppVersion = 0x10001, Flags = 1 };
            uint rc = init(ref args, out api);
            if (rc != 0) { args.Flags = 0; rc = init(ref args, out api); }
            if (rc != 0) { error = Native.Error("ctlInit", rc); api = IntPtr.Zero; return; }
            uint count = 0; rc = enumerate(api, ref count, null);
            if (rc != 0 || count > 64) { error = Native.Error("ctlEnumerateDevices", rc); return; }
            var handles = new IntPtr[count]; rc = enumerate(api, ref count, handles);
            if (rc != 0) { error = Native.Error("ctlEnumerateDevices", rc); return; }
            foreach (var handle in handles)
            {
                IntPtr id = Marshal.AllocHGlobal(8);
                try
                {
                    Marshal.WriteInt64(id, 0);
                    var p = new Properties { Size = (uint)Marshal.SizeOf(typeof(Properties)), Version = 2, DeviceIdBuffer = id, DeviceIdBytes = 8, Reserved = new byte[108] };
                    rc = properties(handle, ref p);
                    if (rc != 0) { p.Version = 0; rc = properties(handle, ref p); }
                    if (rc != 0 || p.VendorId != 0x8086 || p.DeviceType != 1) continue;
                    var luid = new AdapterIdentity.Luid { Low = unchecked((uint)Marshal.ReadInt32(id, 0)), High = Marshal.ReadInt32(id, 4) };
                    string luidStr = (luid.Low != 0 || luid.High != 0) ? AdapterIdentity.FormatLuid(luid) : "";
                    // CTL_ADAPTER_PROPERTIES_FLAG_INTEGRATED = bit 0
                    devices.Add(new Device { Handle = handle, Name = p.Name, DeviceId = (int)p.DeviceId, Bus = p.Version >= 2 ? p.Bus : -1, Slot = p.Version >= 2 ? p.Slot : -1, Function = p.Version >= 2 ? p.Function : -1, IsIntegrated = (p.Flags & 1u) != 0, LuidLow = luid.Low, LuidHigh = luid.High, Luid = luidStr });
                }
                finally { Marshal.FreeHGlobal(id); }
            }
        }
        private static int ResolveDeviceId(Device d, string pnp)
        {
            if (d != null && d.DeviceId > 0) return d.DeviceId;
            var m = Regex.Match(pnp ?? "", @"DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            if (m.Success) return Convert.ToInt32(m.Groups[1].Value, 16);
            return 0;
        }
        private static bool HasSeparateSocMediaTile(int deviceId)
        {
            // Meteor Lake (0x7D40-0x7D67 / 0x7DD0-0x7DDF)、Arrow Lake (0x7D41/0x7D51/0x7D67)、
            // Lunar Lake (Arc 140V/130V: 0x6400-0x64FF) 与 Panther Lake (0xB080-0xB0FF):
            // 媒体引擎位于独立 SoC/Media 模块，视频编解码时 3D Graphics Tile 处于休眠，IGCL GpuEnergy 会回报 0.0W。
            return (deviceId >= 0x7D40 && deviceId <= 0x7D67)
                || (deviceId >= 0x7DD0 && deviceId <= 0x7DDF)
                || (deviceId >= 0x6400 && deviceId <= 0x64FF)
                || (deviceId >= 0xB080 && deviceId <= 0xB0FF);
        }
        private static bool IsLikelyIntegratedIntel(int bus, int slot, int function)
        {
            // Intel integrated GPUs on desktop/mobile platforms reside at PCI 00:02.0.
            return bus == 0 && slot == 2 && function == 0;
        }
        internal static Reading Energy(Device device, double time, double energy, string scope)
        {
            if (double.IsNaN(time) || double.IsInfinity(time) || double.IsNaN(energy) || double.IsInfinity(energy) || energy < 0) { device.Reset(); return Reading.Missing("Intel 能量计数器无效"); }
            double previousTime = device.LastTime, previousEnergy = device.LastEnergy;
            string previousScope = device.LastScope;
            if (time == previousTime) return Reading.Missing("等待 Intel 能量计数器更新");
            device.LastTime = time; device.LastEnergy = energy; device.LastScope = scope;
            if (double.IsNaN(previousTime) || scope != previousScope || time <= previousTime || energy < previousEnergy || time - previousTime > 5)
                return Reading.Missing("Intel 能量计数器采样预热中");
            double dt = time - previousTime;
            double watts = (energy - previousEnergy) / dt;
            return Reading.Value(watts, "Intel IGCL · " + scope);
        }
        public Reading Read(string pnp, int bus, int slot, int function, string luid)
        {
            if (error != null)
            {
                if (IsLikelyIntegratedIntel(bus, slot, function))
                {
                    int fallbackDevId = ResolveDeviceId(null, pnp);
                    bool separateSoc = HasSeparateSocMediaTile(fallbackDevId);
                    var emi = energyMeter.Read(preferGpuDomain: !separateSoc, "Windows Energy Meter · Intel 核显域", separateSoc ? "Windows Energy Meter · SoC封装功耗（含媒体模块）" : "Windows Energy Meter · SoC/封装功耗");
                    if (emi.Available || (emi.Reason != null && (emi.Reason.Contains("预热") || emi.Reason.Contains("等待"))))
                        return emi;
                }
                return Reading.Missing(error);
            }
            var d = Match.Select(devices, pnp, bus, slot, function, luid);
            if (d == null) return Reading.Missing("IGCL 无法唯一匹配目标显卡的 PCI 位置");
            var data = new Telemetry { Size = (uint)Marshal.SizeOf(typeof(Telemetry)) };
            uint rc = telemetry(d.Handle, ref data);
            if (rc != 0)
            {
                d.Reset();
                if (d.IsIntegrated)
                {
                    int devIdErr = ResolveDeviceId(d, pnp);
                    bool separateSoc = HasSeparateSocMediaTile(devIdErr);
                    var emi = energyMeter.Read(preferGpuDomain: !separateSoc, "Windows Energy Meter · Intel 核显域", separateSoc ? "Windows Energy Meter · SoC封装功耗（含媒体模块）" : "Windows Energy Meter · SoC/封装功耗");
                    if (emi.Available || (emi.Reason != null && (emi.Reason.Contains("预热") || emi.Reason.Contains("等待"))))
                        return emi;
                }
                return Reading.Missing(Native.Error("ctlPowerTelemetryGet", rc));
            }
            if (data.Time.Supported == 0 || data.Time.Units != 7) return Reading.Missing("Intel 驱动未提供有效的采样时间戳");
            bool card = data.CardEnergy.Supported != 0 && data.CardEnergy.Units == 6;
            int devId = ResolveDeviceId(d, pnp);
            if (d.IsIntegrated && !card && HasSeparateSocMediaTile(devId))
            {
                // Meteor Lake / Arrow Lake iGPU: prefer Windows Energy Meter Package domain (includes SoC Media Tile).
                var emi = energyMeter.Read(preferGpuDomain: false, "Windows Energy Meter · Intel 核显域", "Windows Energy Meter · SoC封装功耗（含媒体模块）");
                if (emi.Available || (emi.Reason != null && (emi.Reason.Contains("预热") || emi.Reason.Contains("等待"))))
                    return emi;
                return Reading.Missing(string.Format("核显媒体引擎位于独立 SoC 模块 (DEV_{0:X4})，IGCL 芯片计数器不含编解码功耗", devId));
            }
            Item energy = card ? data.CardEnergy : data.GpuEnergy;
            if (energy.Supported == 0 || energy.Units != 6)
            {
                if (d.IsIntegrated)
                {
                    var emi = energyMeter.Read(preferGpuDomain: true, "Windows Energy Meter · Intel 核显域", "Windows Energy Meter · SoC/封装功耗");
                    if (emi.Available || (emi.Reason != null && (emi.Reason.Contains("预热") || emi.Reason.Contains("等待"))))
                        return emi;
                }
                return Reading.Missing("Intel 驱动未提供 GPU 能量计数器");
            }
            string scope = card ? "整卡" : (d.IsIntegrated ? "核显芯片/共享封装域" : "GPU芯片");
            var reading = Energy(d, data.Time.AsDouble(), energy.AsDouble(), scope);
            if (d.IsIntegrated && !card && reading.Available && reading.Watts < 0.05)
            {
                // 3D Graphics Tile is in RC6 sleep (0.0W) while Media Engine is active; fall back to SoC Energy Meter.
                var emi = energyMeter.Read(preferGpuDomain: false, "Windows Energy Meter · Intel 核显域", "Windows Energy Meter · SoC封装功耗（含媒体模块）");
                if (emi.Available || (emi.Reason != null && (emi.Reason.Contains("预热") || emi.Reason.Contains("等待"))))
                    return emi;
            }
            return reading;
        }
        public void Reset() { foreach (var d in devices) d.Reset(); energyMeter.Reset(); }
        public void Dispose() { if (api != IntPtr.Zero && close != null) { close(api); api = IntPtr.Zero; } if (module != IntPtr.Zero) { Native.FreeLibrary(module); module = IntPtr.Zero; } }
    }

    public sealed class Reader : IDisposable
    {
        private readonly Dictionary<string, IReader> providers = new Dictionary<string, IReader>();
        private readonly EnergyMeterReader cpuEnergyMeter = new EnergyMeterReader();
        private Dictionary<string, List<Device>> dxgiAdapters;
        private bool disposed;
        public Reading ReadCpuPackagePower()
        {
            if (disposed) return Reading.Missing("功耗读取器已关闭");
            return cpuEnergyMeter.ReadPackageOnly("Windows Energy Meter · CPU封装功耗");
        }
        public Reading Read(string vendor, string pnp, int bus, int slot, int function)
        {
            return Read(vendor, pnp, bus, slot, function, null);
        }
        public Reading Read(string vendor, string pnp, int bus, int slot, int function, string luid)
        {
            if (disposed) return Reading.Missing("功耗读取器已关闭");
            try
            {
                IReader provider;
                if (!providers.TryGetValue(vendor, out provider))
                {
                    switch (vendor) { case "nv": provider = new NvidiaReader(); break; case "amd": provider = new AmdReader(); break; case "intel": provider = new IntelReader(); break; default: return Reading.Missing("此厂商没有已集成的功耗接口"); }
                    providers.Add(vendor, provider);
                }
                return provider.Read(pnp, bus, slot, function, luid);
            }
            catch (Exception e) { return Reading.Missing("驱动功耗接口调用失败：" + e.Message); }
        }
        public int GetDxgiAdapterIndex(string vendor, string pnp, int bus, int slot, int function)
        {
            try
            {
                if (dxgiAdapters == null) dxgiAdapters = AdapterIdentity.EnumerateAdapters();
                List<Device> list;
                if (!dxgiAdapters.TryGetValue(vendor, out list)) return -1;
                var d = AdapterIdentity.Select(list, pnp, bus, slot, function);
                return d != null ? d.Index : -1;
            }
            catch { return -1; }
        }
        public static DxgiAdapterInfo[] ListDxgiAdapters()
        {
            try
            {
                var map = AdapterIdentity.EnumerateAdapters();
                var all = new List<DxgiAdapterInfo>();
                foreach (var kv in map)
                {
                    foreach (var d in kv.Value)
                    {
                        all.Add(new DxgiAdapterInfo
                        {
                            Index = d.Index, Vendor = kv.Key, VendorId = d.VendorId, Name = d.Name, DeviceId = d.DeviceId,
                            VideoMemory = d.VideoMemory, Bus = d.Bus, Slot = d.Slot, Function = d.Function,
                            LuidLow = d.LuidLow, LuidHigh = d.LuidHigh, LuidString = d.Luid
                        });
                    }
                }
                all.Sort((a, b) => a.Index.CompareTo(b.Index));
                return all.ToArray();
            }
            catch { return new DxgiAdapterInfo[0]; }
        }
        public static HardwareEngineCounts GetCodecEngineCounts(uint luidLow, int luidHigh, string luidString = null)
        {
            return AdapterIdentity.QueryCodecEngineCounts(luidLow, luidHigh, luidString);
        }
        [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint esFlags);
        public static void SetSystemBusy(bool busy)
        {
            try { SetThreadExecutionState(busy ? 0x80000001u : 0x80000000u); } catch { }
        }
        public void Reset() { foreach (var provider in providers.Values) provider.Reset(); }
        public void Dispose() { if (disposed) return; foreach (var provider in providers.Values) provider.Dispose(); providers.Clear(); disposed = true; }
    }

    public sealed class LiveReading
    {
        public string TargetKey { get; internal set; }
        public string AdapterLuid { get; internal set; }
        public System.DateTime UpdatedUtc { get; internal set; }
        public bool PowerAvailable { get; internal set; }
        public double Watts { get; internal set; }
        public string PowerSource { get; internal set; }
        public string PowerReason { get; internal set; }
        public bool DecodeAvailable { get; internal set; }
        public double DecodePercent { get; internal set; }
        public string DecodeReason { get; internal set; }
        public bool EncodeAvailable { get; internal set; }
        public double EncodePercent { get; internal set; }
        public string EncodeReason { get; internal set; }
        public bool SharedAvailable { get; internal set; }
        public double SharedPercent { get; internal set; }
        public string ActiveDecodeProcess { get; internal set; }
        public string ActiveEncodeProcess { get; internal set; }
        internal static LiveReading Pending(string key)
        {
            return new LiveReading { TargetKey = key, UpdatedUtc = System.DateTime.UtcNow, PowerReason = "采样中", DecodeReason = "采样中", EncodeReason = "采样中" };
        }
    }

    internal static class AdapterIdentity
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Luid { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Description
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
            public uint Vendor, Device, Subsystem, Revision;
            public UIntPtr VideoMemory, SystemMemory, SharedMemory;
            public Luid Luid; public uint Flags;
        }
        [StructLayout(LayoutKind.Sequential)] private struct OpenAdapter { public Luid Luid; public uint Handle; }
        [StructLayout(LayoutKind.Sequential)] private struct QueryInfo { public uint Handle, Type; public IntPtr Data; public uint Size; }
        [StructLayout(LayoutKind.Sequential)] private struct Address { public uint Bus, Slot, Function; }
        [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
        private struct NodeMetadata
        {
            public uint NodeOrdinalAndAdapterIndex;
            public int EngineType;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FriendlyName;
            public uint Flags;
            public byte GpuMmuSupported;
            public byte IoMmuSupported;
        }
        [DllImport("dxgi.dll", CallingConvention = CallingConvention.StdCall)] private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [DllImport("gdi32.dll")] private static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapter adapter);
        [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref QueryInfo info);
        [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint handle);

        internal static HardwareEngineCounts QueryCodecEngineCounts(uint luidLow, int luidHigh, string luidString)
        {
            HardwareEngineCounts wddm = null;
            if (luidLow != 0 || luidHigh != 0)
            {
                var opened = new OpenAdapter { Luid = new Luid { Low = luidLow, High = luidHigh } };
                if (D3DKMTOpenAdapterFromLuid(ref opened) == 0)
                {
                    int metaSize = Marshal.SizeOf(typeof(NodeMetadata));
                    IntPtr buffer = Marshal.AllocHGlobal(metaSize);
                    try
                    {
                        int typedDecode = 0, typedEncode = 0, typedCodec = 0, typedVp = 0;
                        int namedDecode = 0, namedEncode = 0, namedCodec = 0, namedVp = 0;
                        int queriedNodes = 0;

                        // KMTQAITYPE_NODEMETADATA = 25 (WDDM 2.0+ kernel engine node enumeration)
                        for (uint node = 0; node < 64; node++)
                        {
                            var req = new NodeMetadata { NodeOrdinalAndAdapterIndex = node };
                            Marshal.StructureToPtr(req, buffer, false);
                            var query = new QueryInfo { Handle = opened.Handle, Type = 25, Data = buffer, Size = (uint)metaSize };
                            if (D3DKMTQueryAdapterInfo(ref query) != 0) break;
                            queriedNodes++;

                            var nm = (NodeMetadata)Marshal.PtrToStructure(buffer, typeof(NodeMetadata));
                            string name = (nm.FriendlyName ?? "").Trim().ToLowerInvariant();
                            bool isJpeg = name.Contains("jpeg") || name.Contains("mjpeg");
                            if (isJpeg) continue;

                            // DXGK_ENGINE_TYPE: 2 = VIDEO_DECODE, 3 = VIDEO_ENCODE, 4 = VIDEO_PROCESSING, 9 = VIDEO_CODEC
                            if (nm.EngineType == 2) typedDecode++;
                            else if (nm.EngineType == 3) typedEncode++;
                            else if (nm.EngineType == 4) typedVp++;
                            else if (nm.EngineType == 9) typedCodec++;
                            else if (!string.IsNullOrEmpty(name))
                            {
                                if (name.Contains("video decode") || name.Contains("nvdec") || name.Contains("vdbox"))
                                    namedDecode++;
                                else if (name.Contains("video encode") || name.Contains("nvenc"))
                                    namedEncode++;
                                else if (name.Contains("video codec") || name.StartsWith("vcn"))
                                    namedCodec++;
                                else if (name.Contains("video processing"))
                                    namedVp++;
                            }
                        }

                        if (queriedNodes > 0)
                        {
                            int dec = Math.Max(typedDecode > 0 ? typedDecode : namedDecode, typedCodec > 0 ? typedCodec : namedCodec);
                            int enc = Math.Max(typedEncode > 0 ? typedEncode : namedEncode, typedCodec > 0 ? typedCodec : namedCodec);
                            int vp = typedVp > 0 ? typedVp : namedVp;
                            wddm = new HardwareEngineCounts
                            {
                                DecodeEngines = dec,
                                EncodeEngines = enc,
                                VideoProcessingEngines = vp,
                                Source = "WDDM D3DKMT"
                            };
                        }
                    }
                    catch { }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                        D3DKMTCloseAdapter(ref opened.Handle);
                    }
                }
            }

            if (!string.IsNullOrEmpty(luidString))
            {
                try
                {
                    var cat = new System.Diagnostics.PerformanceCounterCategory("GPU Engine");
                    var decEngines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var encEngines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var codecEngines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var vpEngines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (string inst in cat.GetInstanceNames())
                    {
                        if (inst.IndexOf("_" + luidString + "_", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var m = Regex.Match(inst, @"_phys_(\d+)_eng_(\d+)_engtype_(.*)$", RegexOptions.IgnoreCase);
                        if (!m.Success) continue;
                        string type = m.Groups[3].Value.Replace(" ", "").Replace("_", "").ToLowerInvariant();
                        if (type.Contains("jpeg")) continue;
                        string engId = m.Groups[1].Value + ":" + m.Groups[2].Value;
                        if (type.Contains("codec") || (type.Contains("decode") && type.Contains("encode"))) codecEngines.Add(engId);
                        else if (type.Contains("decode")) decEngines.Add(engId);
                        else if (type.Contains("encode")) encEngines.Add(engId);
                        else if (type.Contains("videoprocessing")) vpEngines.Add(engId);
                    }

                    if (decEngines.Count > 0 || encEngines.Count > 0 || codecEngines.Count > 0)
                    {
                        return new HardwareEngineCounts
                        {
                            DecodeEngines = Math.Max(wddm?.DecodeEngines ?? 0, Math.Max(decEngines.Count, codecEngines.Count)),
                            EncodeEngines = Math.Max(wddm?.EncodeEngines ?? 0, Math.Max(encEngines.Count, codecEngines.Count)),
                            VideoProcessingEngines = Math.Max(wddm?.VideoProcessingEngines ?? 0, vpEngines.Count),
                            Source = wddm == null ? "Windows GPU Engine" :
                                $"WDDM {wddm.DecodeEngines}解/{wddm.EncodeEngines}编；GPU Engine {Math.Max(decEngines.Count, codecEngines.Count)}解/{Math.Max(encEngines.Count, codecEngines.Count)}编"
                        };
                    }
                }
                catch { }
            }

            return wddm ?? new HardwareEngineCounts { Source = "未检测到可识别的驱动节点" };
        }
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Enumerate(IntPtr factory, uint index, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Describe(IntPtr adapter, out Description description);
        private static T Method<T>(IntPtr instance, int slot) where T : class
        {
            IntPtr table = Marshal.ReadIntPtr(instance);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), typeof(T)) as T;
        }
        internal static string FormatLuid(Luid value) { return "luid_0x" + unchecked((uint)value.High).ToString("X8") + "_0x" + value.Low.ToString("X8"); }
        internal static Device Select(List<Device> devices, string pnp, int bus, int slot, int function)
        {
            var exact = new List<Device>();
            if (bus >= 0 && slot >= 0 && function >= 0)
                foreach (var d in devices) if (d.Bus == bus && d.Slot == slot && d.Function == function) exact.Add(d);
            return exact.Count > 0 ? (exact.Count == 1 ? exact[0] : null) : Match.Select(devices, pnp, bus, slot, function);
        }
        internal static Dictionary<string, List<Device>> EnumerateAdapters()
        {
            var result = new Dictionary<string, List<Device>>();
            Guid iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            IntPtr factory;
            int rc = CreateDXGIFactory1(ref iid, out factory);
            if (rc < 0) Marshal.ThrowExceptionForHR(rc);
            try
            {
                var enumerate = Method<Enumerate>(factory, 12);
                for (uint index = 0; index < 64; index++)
                {
                    IntPtr adapter; rc = enumerate(factory, index, out adapter);
                    if (rc == unchecked((int)0x887A0002)) break;
                    if (rc < 0) Marshal.ThrowExceptionForHR(rc);
                    try
                    {
                        Description description;
                        rc = Method<Describe>(adapter, 10)(adapter, out description);
                        if (rc < 0 || (description.Flags & 2) != 0) continue;
                        string vendor = description.Vendor == 0x8086 ? "intel" : description.Vendor == 0x10de ? "nv" : (description.Vendor == 0x1002 || description.Vendor == 0x1022) ? "amd" : (description.Vendor == 0x1ed5 || description.Vendor == 0x1ed2) ? "meta" : "other";
                        var device = new Device { Index = (int)index, VendorId = description.Vendor, Name = description.Name, DeviceId = (int)description.Device, VideoMemory = unchecked((long)description.VideoMemory.ToUInt64()), LuidLow = description.Luid.Low, LuidHigh = description.Luid.High, Luid = FormatLuid(description.Luid) };
                        var opened = new OpenAdapter { Luid = description.Luid };
                        if (D3DKMTOpenAdapterFromLuid(ref opened) == 0)
                        {
                            IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Address)));
                            try
                            {
                                // KMTQAITYPE_ADAPTERADDRESS = 6, read-only PCI bus/device/function query.
                                var query = new QueryInfo { Handle = opened.Handle, Type = 6, Data = buffer, Size = (uint)Marshal.SizeOf(typeof(Address)) };
                                if (D3DKMTQueryAdapterInfo(ref query) == 0)
                                {
                                    var address = (Address)Marshal.PtrToStructure(buffer, typeof(Address));
                                    // Indirect Display Driver (IDD) virtual clones report Bus=0xFFFFFFFF / Slot=0xFFFF; skip them.
                                    if (address.Bus > 65534 || address.Slot == 0xFFFF || address.Function == 0xFFFF) continue;
                                    device.Bus = (int)address.Bus; device.Slot = (int)address.Slot; device.Function = (int)address.Function;
                                }
                            }
                            finally { Marshal.FreeHGlobal(buffer); D3DKMTCloseAdapter(ref opened.Handle); }
                        }
                        List<Device> list;
                        if (!result.TryGetValue(vendor, out list)) { list = new List<Device>(); result.Add(vendor, list); }
                        list.Add(device);
                    }
                    finally { Marshal.Release(adapter); }
                }
            }
            finally { Marshal.Release(factory); }
            return result;
        }
    }

    internal sealed class EnginePoint
    {
        internal string Name; internal double Percent; internal bool Ready;
    }
    internal enum MediaEngineKind { Decode, Encode, Shared }

    internal sealed class MediaEngineNode
    {
        internal string Id = "";
        internal MediaEngineKind Kind;
        internal double TotalPercent;
        internal Dictionary<int, double> ByPid = new();
    }

    internal sealed class EngineTotals
    {
        internal List<MediaEngineNode> MediaNodes = new();
        internal bool DecodeAvailable, EncodeAvailable, SharedAvailable, Render3DAvailable;
        internal double Decode, Encode, Shared, Render3D;
            internal double[] DecodeLoads = [], EncodeLoads = [];
        internal string DecodeReason = "驱动未提供独立解码引擎计数器", EncodeReason = "驱动未提供独立编码引擎计数器";
        internal string ActiveDecodeProcess = "", ActiveEncodeProcess = "", Active3DProcess = "";
        internal int ActiveDecodePid, ActiveEncodePid, Active3DPid;
    }
    internal sealed class EngineSampler
    {
        private readonly Dictionary<string, System.Diagnostics.CounterSample> previous = new Dictionary<string, System.Diagnostics.CounterSample>();
        private System.Diagnostics.PerformanceCounterCategory category;
        private string lastLuid;
        private static string ResolveProcessName(int pid)
        {
            if (pid <= 0) return "";
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                return p.ProcessName ?? "";
            }
            catch { return ""; }
        }
        internal static EngineTotals Aggregate(IEnumerable<EnginePoint> points, string luid)
        {
            var decode = new Dictionary<string, double>(); var encode = new Dictionary<string, double>();
            var shared = new Dictionary<string, double>(); var render3d = new Dictionary<string, double>();
            var decodeByPid = new Dictionary<int, double>(); var encodeByPid = new Dictionary<int, double>();
            var render3dByPid = new Dictionary<int, double>();
            var totals = new EngineTotals();
            var mediaNodes = new Dictionary<string, MediaEngineNode>();
            foreach (var point in points)
            {
                if (point.Name.IndexOf("_" + luid + "_", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var match = Regex.Match(point.Name, @"_phys_(\d+)_eng_(\d+)_engtype_(.*)$", RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                string type = match.Groups[3].Value.Replace(" ", "").Replace("_", "").ToLowerInvariant();
                bool dec = type.Contains("decode"), enc = type.Contains("encode"), common = type.Contains("codec") || (dec && enc);
                bool is3d = type == "3d" || type.Contains("videoprocessing") || type.Contains("compute");
                if (!dec && !enc && !common && !is3d) continue;
                if (dec && !common) totals.DecodeReason = "采样预热中";
                if (enc && !common) totals.EncodeReason = "采样预热中";
                if (!point.Ready || double.IsNaN(point.Percent) || double.IsInfinity(point.Percent) || point.Percent < 0) continue;

                string engine = match.Groups[1].Value + ":" + match.Groups[2].Value;
                if (dec || enc || common)
                {
                    var values = common ? shared : dec ? decode : encode;
                    double sum; values.TryGetValue(engine, out sum); values[engine] = sum + point.Percent;
                    var kind = common ? MediaEngineKind.Shared : dec ? MediaEngineKind.Decode : MediaEngineKind.Encode;
                    string nodeKey = kind + ":" + engine;
                    if (!mediaNodes.TryGetValue(nodeKey, out var node))
                    {
                        node = new MediaEngineNode { Id = engine, Kind = kind };
                        mediaNodes.Add(nodeKey, node);
                    }
                    node.TotalPercent += point.Percent;
                    var owner = Regex.Match(point.Name, @"^pid_(\d+)_", RegexOptions.IgnoreCase);
                    if (owner.Success && int.TryParse(owner.Groups[1].Value, out int pid) && pid > 0)
                    {
                        node.ByPid.TryGetValue(pid, out double own);
                        node.ByPid[pid] = own + point.Percent;
                    }
                }
                else if (is3d)
                {
                    double sum; render3d.TryGetValue(engine, out sum); render3d[engine] = sum + point.Percent;
                }

                if (point.Percent >= 0.5)
                {
                    var pm = Regex.Match(point.Name, @"^pid_(\d+)_", RegexOptions.IgnoreCase);
                    if (pm.Success && int.TryParse(pm.Groups[1].Value, out int pid) && pid > 0)
                    {
                        if (dec || common) { decodeByPid.TryGetValue(pid, out double dp); decodeByPid[pid] = dp + point.Percent; }
                        if (enc || common) { encodeByPid.TryGetValue(pid, out double ep); encodeByPid[pid] = ep + point.Percent; }
                        if (is3d) { render3dByPid.TryGetValue(pid, out double rp); render3dByPid[pid] = rp + point.Percent; }
                    }
                }
            }
            foreach (var group in mediaNodes.Values.GroupBy(n => n.Id))
            {
                var node = group.First();
                if (group.Count() > 1)
                {
                    // Conflicting labels for a single physical engine indicate a shared node.
                    // Avoid counting that engine twice in a simultaneous-direction workload.
                    node = new MediaEngineNode
                    {
                        Id = group.Key,
                        Kind = MediaEngineKind.Shared,
                        TotalPercent = group.Max(n => n.TotalPercent),
                        ByPid = group.SelectMany(n => n.ByPid).GroupBy(p => p.Key)
                            .ToDictionary(g => g.Key, g => g.Max(p => p.Value))
                    };
                }
                node.TotalPercent = Math.Min(100, node.TotalPercent);
                totals.MediaNodes.Add(node);
            }
            totals.DecodeLoads = decode.Values.Select(v => Math.Min(100, v)).ToArray();
            totals.EncodeLoads = encode.Values.Select(v => Math.Min(100, v)).ToArray();
            // Sum processes on one physical engine, then report the busiest engine of each class.
            foreach (double value in decode.Values) { totals.DecodeAvailable = true; totals.Decode = Math.Max(totals.Decode, Math.Min(100, value)); }
            foreach (double value in encode.Values) { totals.EncodeAvailable = true; totals.Encode = Math.Max(totals.Encode, Math.Min(100, value)); }
            foreach (double value in shared.Values) { totals.SharedAvailable = true; totals.Shared = Math.Max(totals.Shared, Math.Min(100, value)); }
            foreach (double value in render3d.Values) { totals.Render3DAvailable = true; totals.Render3D = Math.Max(totals.Render3D, Math.Min(100, value)); }
            int topDecPid = 0; double topDecVal = 0;
            foreach (var kv in decodeByPid) if (kv.Value > topDecVal) { topDecVal = kv.Value; topDecPid = kv.Key; }
            int topEncPid = 0; double topEncVal = 0;
            foreach (var kv in encodeByPid) if (kv.Value > topEncVal) { topEncVal = kv.Value; topEncPid = kv.Key; }
            int top3dPid = 0; double top3dVal = 0;
            foreach (var kv in render3dByPid) if (kv.Value > top3dVal) { top3dVal = kv.Value; top3dPid = kv.Key; }
            if (topDecPid > 0) { totals.ActiveDecodePid = topDecPid; totals.ActiveDecodeProcess = ResolveProcessName(topDecPid); }
            if (topEncPid > 0) { totals.ActiveEncodePid = topEncPid; totals.ActiveEncodeProcess = ResolveProcessName(topEncPid); }
            if (top3dPid > 0) { totals.Active3DPid = top3dPid; totals.Active3DProcess = ResolveProcessName(top3dPid); }
            if (totals.DecodeAvailable) totals.DecodeReason = "整卡所有进程合计，同类中最忙的解码引擎";
            if (totals.EncodeAvailable) totals.EncodeReason = "整卡所有进程合计，同类中最忙的编码引擎";
            return totals;
        }
        internal EngineTotals Read(string luid)
        {
            if (!string.Equals(lastLuid, luid, StringComparison.OrdinalIgnoreCase)) { previous.Clear(); lastLuid = luid; }
            if (category == null) category = new System.Diagnostics.PerformanceCounterCategory("GPU Engine");
            var counters = category.ReadCategory();
            var utilization = counters["Utilization Percentage"];
            if (utilization == null) throw new InvalidOperationException("Windows 未提供 GPU 引擎占用计数器");
            var next = new Dictionary<string, System.Diagnostics.CounterSample>();
            var points = new List<EnginePoint>();
            foreach (string name in utilization.Keys)
            {
                if (name.IndexOf("_" + luid + "_", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var sample = utilization[name].Sample;
                var point = new EnginePoint { Name = name };
                System.Diagnostics.CounterSample before;
                if (previous.TryGetValue(name, out before))
                {
                    try { point.Percent = System.Diagnostics.CounterSample.Calculate(before, sample); point.Ready = true; } catch { }
                }
                points.Add(point); next[name] = sample;
            }
            previous.Clear(); foreach (var pair in next) previous[pair.Key] = pair.Value;
            return Aggregate(points, luid);
        }

        internal Dictionary<string, EngineTotals> ReadAll(IEnumerable<string> luids)
        {
            var luidList = new List<string>();
            foreach (string l in luids) if (!string.IsNullOrEmpty(l)) luidList.Add(l);
            var map = new Dictionary<string, EngineTotals>(StringComparer.OrdinalIgnoreCase);
            if (luidList.Count == 0) return map;

            if (category == null) category = new System.Diagnostics.PerformanceCounterCategory("GPU Engine");
            var counters = category.ReadCategory();
            var utilization = counters["Utilization Percentage"];
            if (utilization == null) return map;

            var next = new Dictionary<string, System.Diagnostics.CounterSample>();
            var pointsByLuid = new Dictionary<string, List<EnginePoint>>(StringComparer.OrdinalIgnoreCase);
            foreach (string l in luidList) pointsByLuid[l] = new List<EnginePoint>();

            foreach (string name in utilization.Keys)
            {
                string matchedLuid = null;
                foreach (string l in luidList)
                {
                    if (name.IndexOf("_" + l + "_", StringComparison.OrdinalIgnoreCase) >= 0) { matchedLuid = l; break; }
                }
                if (matchedLuid == null) continue;
                var sample = utilization[name].Sample;
                var point = new EnginePoint { Name = name };
                System.Diagnostics.CounterSample before;
                if (previous.TryGetValue(name, out before))
                {
                    try { point.Percent = System.Diagnostics.CounterSample.Calculate(before, sample); point.Ready = true; } catch { }
                }
                pointsByLuid[matchedLuid].Add(point);
                next[name] = sample;
            }
            previous.Clear();
            foreach (var pair in next) previous[pair.Key] = pair.Value;

            foreach (var kv in pointsByLuid) map[kv.Key] = Aggregate(kv.Value, kv.Key);
            return map;
        }
    }

    public sealed class MultiGpuEngineSnapshot
    {
        internal double[] DecodeLoads = [], EncodeLoads = [];
        internal List<MediaEngineNode> MediaNodes = new();
        public string AdapterLuid { get; internal set; } = "";
        public bool DecodeAvailable { get; internal set; }
        public double DecodePercent { get; internal set; }
        public bool EncodeAvailable { get; internal set; }
        public double EncodePercent { get; internal set; }
        public bool SharedAvailable { get; internal set; }
        public double SharedPercent { get; internal set; }
        public bool Render3DAvailable { get; internal set; }
        public double Render3DPercent { get; internal set; }
        public string ActiveDecodeProcess { get; internal set; } = "";
        public string ActiveEncodeProcess { get; internal set; } = "";
        public string Active3DProcess { get; internal set; } = "";
        public int ActiveDecodePid { get; internal set; }
        public int ActiveEncodePid { get; internal set; }
        public int Active3DPid { get; internal set; }
        public double EffectiveDecodePercent => DecodeAvailable ? DecodePercent : (SharedAvailable ? SharedPercent : 0);
        public double EffectiveEncodePercent => EncodeAvailable ? EncodePercent : (SharedAvailable ? SharedPercent : 0);
        public double Effective3DPercent => Render3DAvailable ? Render3DPercent : 0;
    }

    public sealed class MultiGpuEngineMonitor
    {
        private readonly EngineSampler sampler = new EngineSampler();
        public Dictionary<string, MultiGpuEngineSnapshot> PollAll(IEnumerable<string> luids)
        {
            var result = new Dictionary<string, MultiGpuEngineSnapshot>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var raw = sampler.ReadAll(luids);
                foreach (var kv in raw)
                {
                    result[kv.Key] = new MultiGpuEngineSnapshot
                    {
                        AdapterLuid = kv.Key,
                        DecodeAvailable = kv.Value.DecodeAvailable,
                        DecodeLoads = kv.Value.DecodeLoads, EncodeLoads = kv.Value.EncodeLoads,
                        MediaNodes = kv.Value.MediaNodes,
                        DecodePercent = kv.Value.Decode,
                        EncodeAvailable = kv.Value.EncodeAvailable,
                        EncodePercent = kv.Value.Encode,
                        SharedAvailable = kv.Value.SharedAvailable,
                        SharedPercent = kv.Value.Shared,
                        Render3DAvailable = kv.Value.Render3DAvailable,
                        Render3DPercent = kv.Value.Render3D,
                        ActiveDecodeProcess = kv.Value.ActiveDecodeProcess ?? "",
                        ActiveEncodeProcess = kv.Value.ActiveEncodeProcess ?? "",
                        Active3DProcess = kv.Value.Active3DProcess ?? "",
                        ActiveDecodePid = kv.Value.ActiveDecodePid,
                        ActiveEncodePid = kv.Value.ActiveEncodePid,
                        Active3DPid = kv.Value.Active3DPid
                    };
                }
            }
            catch { }
            return result;
        }
    }

    public sealed class LiveMonitor : IDisposable
    {
        private sealed class Target
        {
            internal string Vendor, Pnp, Key; internal int Bus, Slot, Function; internal bool PowerEnabled;
        }
        private readonly object gate = new object();
        private readonly System.Threading.AutoResetEvent wake = new System.Threading.AutoResetEvent(false);
        private readonly System.Threading.Thread thread;
        private volatile bool stopping;
        private volatile bool paused;
        private Target selected;
        private LiveReading snapshot = LiveReading.Pending("");
        public LiveMonitor()
        {
            thread = new System.Threading.Thread(Run); thread.IsBackground = true; thread.Name = "GPU live monitor"; thread.Start();
        }
        public void SetPaused(bool value)
        {
            paused = value;
            if (!value) wake.Set();
        }
        public void SetTarget(string vendor, string pnp, int bus, int slot, int function, string key, bool powerEnabled)
        {
            lock (gate)
            {
                if (stopping) return;
                if (selected != null && selected.Key == key && selected.Vendor == vendor && selected.Pnp == pnp && selected.Bus == bus && selected.Slot == slot && selected.Function == function && selected.PowerEnabled == powerEnabled) return;
                selected = new Target { Vendor = vendor, Pnp = pnp, Bus = bus, Slot = slot, Function = function, Key = key, PowerEnabled = powerEnabled };
                snapshot = LiveReading.Pending(key); wake.Set();
            }
        }
        public LiveReading Snapshot() { lock (gate) { return snapshot; } }
        private void Run()
        {
            Reader power = new Reader();
            var engines = new EngineSampler();
            Dictionary<string, List<Device>> adapters = null;
            Target previousTarget = null;
            try
            {
                while (!stopping)
                {
                    Target target; lock (gate) { target = selected; }
                    if (!paused && target != null && !string.IsNullOrEmpty(target.Key))
                    {
                        var reading = LiveReading.Pending(target.Key);
                        if (!object.ReferenceEquals(target, previousTarget)) { power.Reset(); previousTarget = target; }
                        try
                        {
                            if (adapters == null) adapters = AdapterIdentity.EnumerateAdapters();
                            List<Device> devices;
                            Device device = adapters.TryGetValue(target.Vendor, out devices) ? AdapterIdentity.Select(devices, target.Pnp, target.Bus, target.Slot, target.Function) : null;
                            if (device == null) throw new InvalidOperationException("无法唯一匹配目标显卡的 Windows 引擎计数器");
                            reading.AdapterLuid = device.Luid;
                            var totals = engines.Read(device.Luid);
                            reading.DecodeAvailable = totals.DecodeAvailable; reading.DecodePercent = totals.Decode; reading.DecodeReason = totals.DecodeReason;
                            reading.EncodeAvailable = totals.EncodeAvailable; reading.EncodePercent = totals.Encode; reading.EncodeReason = totals.EncodeReason;
                            reading.SharedAvailable = totals.SharedAvailable; reading.SharedPercent = totals.Shared;
                            reading.ActiveDecodeProcess = totals.ActiveDecodeProcess;
                            reading.ActiveEncodeProcess = totals.ActiveEncodeProcess;
                        }
                        catch (Exception e) { reading.DecodeReason = reading.EncodeReason = e.Message; }
                        if (target.PowerEnabled)
                        {
                            var watts = power.Read(target.Vendor, target.Pnp, target.Bus, target.Slot, target.Function, reading.AdapterLuid);
                            reading.PowerAvailable = watts.Available; reading.Watts = watts.Watts; reading.PowerSource = watts.Source; reading.PowerReason = watts.Reason;
                        }
                        else reading.PowerReason = "功耗采样已关闭";
                        reading.UpdatedUtc = System.DateTime.UtcNow;
                        lock (gate) { if (object.ReferenceEquals(target, selected)) snapshot = reading; }
                    }
                    wake.WaitOne(1000);
                }
            }
            finally { power.Dispose(); wake.Dispose(); }
        }
        public void Dispose()
        {
            lock (gate) { if (stopping) return; stopping = true; wake.Set(); }
            thread.Join(1000);
        }
    }

}
