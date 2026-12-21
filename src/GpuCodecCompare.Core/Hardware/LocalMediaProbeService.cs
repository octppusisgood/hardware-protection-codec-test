using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GpuCodecCompare.Core.Engines;

namespace GpuCodecCompare.Core.Hardware;

/// <summary>
/// Automatically detects the local video file currently opened by an active local media player
/// (e.g. Microsoft.Media.Player, PotPlayer, VLC, mpv, MPC-HC/BE) via Windows handle enumeration
/// and probes its codec/bit-depth/chroma/HDR/resolution/FPS/bitrate using ffprobe (cached per file).
/// </summary>
public sealed class LocalMediaProbeService
{
    private const int SystemExtendedHandleInformation = 64;
    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private const uint ProcessDupHandle = 0x0040;
    private const uint DuplicateSameAccess = 0x00000002;
    private const uint FileTypeDisk = 1;
    private const uint VolumeNameDos = 0x0;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".mov", ".avi", ".m4v", ".ts", ".m2ts", ".mts",
        ".flv", ".wmv", ".mpg", ".mpeg", ".vob", ".ogv", ".3gp", ".rmvb", ".rm",
        ".asf", ".f4v", ".mxf", ".y4m", ".ivf", ".h264", ".h265", ".hevc", ".av1"
    };

    private static readonly string[] BrowserProcessNames =
    [
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "edge"
    ];

    private readonly FfmpegLocator _ffmpegLocator;
    private readonly ConcurrentDictionary<string, StreamVideoSnapshot> _probeCache = new(StringComparer.OrdinalIgnoreCase);

    private int _fileObjectTypeIndex = -1;
    private DateTime _lastScanUtc = DateTime.MinValue;
    private StreamVideoSnapshot? _lastDetected;
    private int _scanInProgress;

    public LocalMediaProbeService(FfmpegLocator ffmpegLocator)
    {
        _ffmpegLocator = ffmpegLocator;
    }

    public static bool IsBrowserProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string p = processName.ToLowerInvariant();
        foreach (string b in BrowserProcessNames)
        {
            if (p == b || p.StartsWith(b + ".", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// Non-blocking call suitable for the 900ms OSD polling loop.
    /// Triggers an asynchronous handle scan + ffprobe when needed and returns the latest fresh local snapshot.
    /// </summary>
    public StreamVideoSnapshot? GetOrRefreshLocalVideo(IReadOnlyList<(int Pid, string ProcessName)> candidateProcesses)
    {
        if (candidateProcesses.Count == 0)
        {
            _lastDetected = null;
            return null;
        }

        // Throttle handle scans to at most once every 1.6s to keep CPU usage negligible.
        if ((DateTime.UtcNow - _lastScanUtc).TotalSeconds >= 1.6 &&
            Interlocked.CompareExchange(ref _scanInProgress, 1, 0) == 0)
        {
            var snapshotCandidates = candidateProcesses.ToList();
            _ = Task.Run(() =>
            {
                try
                {
                    var detected = DetectAndProbeNow(snapshotCandidates);
                    _lastDetected = detected;
                }
                catch
                {
                    // Keep previous snapshot on transient errors.
                }
                finally
                {
                    _lastScanUtc = DateTime.UtcNow;
                    Interlocked.Exchange(ref _scanInProgress, 0);
                }
            });
        }

        var current = _lastDetected;
        if (current == null) return null;
        return current with { UpdatedUtc = DateTime.UtcNow };
    }

    public void Clear()
    {
        _lastDetected = null;
    }

    private StreamVideoSnapshot? DetectAndProbeNow(List<(int Pid, string ProcessName)> candidates)
    {
        var pidToName = new Dictionary<int, string>();
        foreach (var (pid, name) in candidates)
        {
            if (pid > 0 && !IsBrowserProcess(name))
                pidToName[pid] = name;
        }

        // UWP Media Player / Movies & TV sometimes opens media files in mfpmp.exe or sibling player instances.
        bool hasUwpPlayer = pidToName.Values.Any(n =>
            n.Contains("media.player", StringComparison.OrdinalIgnoreCase) ||
            n.Equals("video.ui", StringComparison.OrdinalIgnoreCase));
        if (hasUwpPlayer)
        {
            foreach (string extraName in new[] { "Microsoft.Media.Player", "Video.UI", "mfpmp" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(extraName))
                    {
                        using (p)
                        {
                            if (p.Id > 0 && !pidToName.ContainsKey(p.Id))
                                pidToName[p.Id] = extraName;
                        }
                    }
                }
                catch { }
            }
        }

        if (pidToName.Count == 0) return null;

        var openFiles = FindOpenVideoFiles(pidToName.Keys);
        if (openFiles.Count == 0) return null;

        // Pick best match: prefer file whose name appears in any candidate window title, else largest non-temp file.
        var windowTitles = new List<string>();
        foreach (int pid in pidToName.Keys)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!string.IsNullOrWhiteSpace(p.MainWindowTitle))
                    windowTitles.Add(p.MainWindowTitle);
            }
            catch { }
        }

        var best = openFiles
            .OrderByDescending(x => MatchesWindowTitle(x.FilePath, windowTitles) ? 1 : 0)
            .ThenByDescending(x => IsLikelyTempOrSystemPath(x.FilePath) ? 0 : 1)
            .ThenByDescending(x => SafeGetFileSize(x.FilePath))
            .First();

        string playerName = pidToName.TryGetValue(best.Pid, out var pn) ? pn : "本地播放器";
        if (playerName.Equals("mfpmp", StringComparison.OrdinalIgnoreCase))
        {
            playerName = pidToName.Values.FirstOrDefault(v => !v.Equals("mfpmp", StringComparison.OrdinalIgnoreCase))
                         ?? "Media Player";
        }

        return ProbeVideoFile(best.FilePath, playerName);
    }

    private StreamVideoSnapshot ProbeVideoFile(string filePath, string playerName)
    {
        string fileName = Path.GetFileName(filePath);
        long size = 0;
        long ticks = 0;
        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Exists)
            {
                size = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
            }
        }
        catch { }

        string cacheKey = $"{filePath}|{size}|{ticks}";
        if (_probeCache.TryGetValue(cacheKey, out var cached))
        {
            return cached with { UpdatedUtc = DateTime.UtcNow, SiteHost = playerName };
        }

        string? ffprobe = _ffmpegLocator.FfprobePath;
        if (string.IsNullOrEmpty(ffprobe) || !File.Exists(ffprobe))
        {
            // Fallback without ffprobe: still show detected local filename & container.
            string ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
            var fallback = new StreamVideoSnapshot(
                UpdatedUtc: DateTime.UtcNow,
                SiteHost: playerName,
                PageTitle: fileName,
                RawMimeType: ext,
                Codec: new ParsedCodecSpec(string.IsNullOrEmpty(ext) ? "本地视频" : $"{ext} 本地视频", "未检测到 ffprobe", "", false, ext),
                Width: 0,
                Height: 0,
                Fps: 0,
                IsPaused: false,
                IsHdr: false,
                IsLocalFile: true,
                BitrateText: size > 0 ? FormatFileSize(size) : "");
            return fallback;
        }

        string? json = RunFfprobe(ffprobe, filePath);
        StreamVideoSnapshot parsed;
        if (!string.IsNullOrWhiteSpace(json))
        {
            parsed = ParseFfprobeJson(json, filePath, playerName);
        }
        else
        {
            string ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
            parsed = new StreamVideoSnapshot(
                UpdatedUtc: DateTime.UtcNow,
                SiteHost: playerName,
                PageTitle: fileName,
                RawMimeType: ext,
                Codec: new ParsedCodecSpec(string.IsNullOrEmpty(ext) ? "本地视频" : $"{ext} 视频", "", "", false, ext),
                Width: 0,
                Height: 0,
                Fps: 0,
                IsPaused: false,
                IsHdr: false,
                IsLocalFile: true,
                BitrateText: size > 0 ? FormatFileSize(size) : "");
        }

        _probeCache[cacheKey] = parsed;
        return parsed;
    }

    private static string? RunFfprobe(string ffprobePath, string filePath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffprobePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("quiet");
            psi.ArgumentList.Add("-print_format");
            psi.ArgumentList.Add("json");
            psi.ArgumentList.Add("-show_format");
            psi.ArgumentList.Add("-show_streams");
            psi.ArgumentList.Add("-select_streams");
            psi.ArgumentList.Add("v:0");
            psi.ArgumentList.Add(filePath);

            using var proc = Process.Start(psi);
            if (proc == null) return null;
            var readTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return readTask.Wait(1000) ? readTask.Result : null;
        }
        catch
        {
            return null;
        }
    }

    public static StreamVideoSnapshot ParseFfprobeJson(string json, string filePath, string playerName)
    {
        string fileName = Path.GetFileName(filePath);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string codecNameRaw = "";
        string pixFmt = "";
        string bitsRaw = "";
        string colorTransfer = "";
        string profile = "";
        int width = 0, height = 0;
        double fps = 0;
        long bitRate = 0;
        bool isDolbyVision = false;

        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array && streams.GetArrayLength() > 0)
        {
            var v = streams[0];
            codecNameRaw = GetStringProp(v, "codec_name");
            pixFmt = GetStringProp(v, "pix_fmt");
            bitsRaw = GetStringProp(v, "bits_per_raw_sample");
            colorTransfer = GetStringProp(v, "color_transfer");
            profile = GetStringProp(v, "profile");

            if (v.TryGetProperty("width", out var w) && w.TryGetInt32(out int wi)) width = wi;
            if (v.TryGetProperty("height", out var h) && h.TryGetInt32(out int hi)) height = hi;

            fps = ParseFraction(GetStringProp(v, "avg_frame_rate"));
            if (fps <= 0 || fps > 1000)
                fps = ParseFraction(GetStringProp(v, "r_frame_rate"));

            if (long.TryParse(GetStringProp(v, "bit_rate"), out long sb) && sb > 0)
                bitRate = sb;

            if (v.TryGetProperty("side_data_list", out var sdl) && sdl.ValueKind == JsonValueKind.Array)
            {
                foreach (var sd in sdl.EnumerateArray())
                {
                    string sdType = GetStringProp(sd, "side_data_type");
                    if (sdType.Contains("DOVI", StringComparison.OrdinalIgnoreCase) ||
                        sdType.Contains("Dolby Vision", StringComparison.OrdinalIgnoreCase))
                    {
                        isDolbyVision = true;
                        break;
                    }
                }
            }
        }

        if (bitRate <= 0 && root.TryGetProperty("format", out var fmt))
        {
            if (long.TryParse(GetStringProp(fmt, "bit_rate"), out long fb) && fb > 0)
                bitRate = fb;
        }

        string friendlyCodec = MapFriendlyCodecName(codecNameRaw, isDolbyVision);
        var (bitDepth, chroma) = ParsePixelFormat(pixFmt, bitsRaw, profile);
        bool isHdr = isDolbyVision
            || colorTransfer.Equals("smpte2084", StringComparison.OrdinalIgnoreCase)
            || colorTransfer.Equals("arib-std-b67", StringComparison.OrdinalIgnoreCase);

        var spec = new ParsedCodecSpec(friendlyCodec, bitDepth, chroma, isHdr, codecNameRaw);
        string bitrateText = bitRate > 0 ? FormatBitrate(bitRate) : "";

        return new StreamVideoSnapshot(
            UpdatedUtc: DateTime.UtcNow,
            SiteHost: playerName,
            PageTitle: fileName,
            RawMimeType: codecNameRaw,
            Codec: spec,
            Width: width,
            Height: height,
            Fps: fps,
            IsPaused: false,
            IsHdr: isHdr,
            IsLocalFile: true,
            BitrateText: bitrateText);
    }

    public static (string BitDepth, string Chroma) ParsePixelFormat(string pixFmt, string bitsPerRawSample, string profile)
    {
        string p = (pixFmt ?? "").ToLowerInvariant();
        string chroma = "";
        if (p.Contains("420") || p.Contains("nv12") || p.Contains("nv21") || p.Contains("p010") || p.Contains("p012") || p.Contains("p016"))
            chroma = "4:2:0";
        else if (p.Contains("422") || p.Contains("yuyv") || p.Contains("uyvy") || p.Contains("p210") || p.Contains("p212") || p.Contains("p216"))
            chroma = "4:2:2";
        else if (p.Contains("444") || p.Contains("p410") || p.Contains("p412") || p.Contains("p416"))
            chroma = "4:4:4";
        else if (p.Contains("rgb") || p.Contains("bgr") || p.Contains("gbr"))
            chroma = "RGB";

        string bitDepth = "";
        if (int.TryParse(bitsPerRawSample, out int rawBits) && rawBits >= 8 && rawBits <= 16)
        {
            bitDepth = $"{rawBits}-bit";
        }
        else if (p.Contains("12le") || p.Contains("12be") || p.Contains("p012") || p.Contains("p212") || p.Contains("p412") || p.Contains("12"))
        {
            bitDepth = "12-bit";
        }
        else if (p.Contains("10le") || p.Contains("10be") || p.Contains("p010") || p.Contains("p210") || p.Contains("p410") ||
                 (profile?.Contains("10", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            bitDepth = "10-bit";
        }
        else if (p.Contains("16le") || p.Contains("16be") || p.Contains("p016"))
        {
            bitDepth = "16-bit";
        }
        else if (!string.IsNullOrEmpty(p))
        {
            bitDepth = "8-bit";
        }

        return (bitDepth, chroma);
    }

    private static string MapFriendlyCodecName(string codecName, bool isDolbyVision)
    {
        string c = (codecName ?? "").ToLowerInvariant();
        string mapped = c switch
        {
            "h264" or "avc" => "H.264",
            "hevc" or "h265" => "HEVC",
            "av1" => "AV1",
            "vp9" => "VP9",
            "vp8" => "VP8",
            "mpeg2video" => "MPEG-2",
            "mpeg4" => "MPEG-4",
            "vc1" => "VC-1",
            "wmv3" => "WMV3",
            "prores" => "ProRes",
            "mjpeg" => "MJPEG",
            "theora" => "Theora",
            "" => "未知编码",
            _ => codecName!.ToUpperInvariant()
        };
        if (isDolbyVision && mapped == "HEVC") return "HEVC (Dolby Vision)";
        return mapped;
    }

    private static double ParseFraction(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        int slash = raw.IndexOf('/');
        if (slash > 0)
        {
            if (double.TryParse(raw.AsSpan(0, slash), CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(raw.AsSpan(slash + 1), CultureInfo.InvariantCulture, out double den) &&
                den > 0)
            {
                return num / den;
            }
            return 0;
        }
        return double.TryParse(raw, CultureInfo.InvariantCulture, out double val) ? val : 0;
    }

    private static string FormatBitrate(long bitsPerSec)
    {
        double mbps = bitsPerSec / 1_000_000.0;
        if (mbps >= 1.0) return $"{mbps:0.#} Mbps";
        double kbps = bitsPerSec / 1_000.0;
        return $"{kbps:0} kbps";
    }

    private static string FormatFileSize(long bytes)
    {
        double gb = bytes / (1024.0 * 1024.0 * 1024.0);
        if (gb >= 1.0) return $"{gb:0.##} GB";
        double mb = bytes / (1024.0 * 1024.0);
        return $"{mb:0.#} MB";
    }

    private static string GetStringProp(JsonElement el, string name)
    {
        return el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? (prop.GetString() ?? "")
            : "";
    }

    private static bool MatchesWindowTitle(string filePath, List<string> titles)
    {
        if (titles.Count == 0) return false;
        string nameNoExt = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrEmpty(nameNoExt)) return false;
        foreach (string t in titles)
        {
            if (t.Contains(nameNoExt, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsLikelyTempOrSystemPath(string filePath)
    {
        return filePath.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase)
            || filePath.Contains(@"\AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase)
            || filePath.Contains(@"\Program Files\", StringComparison.OrdinalIgnoreCase)
            || filePath.Contains(@"\Program Files (x86)\", StringComparison.OrdinalIgnoreCase);
    }

    private static long SafeGetFileSize(string filePath)
    {
        try { return new FileInfo(filePath).Length; }
        catch { return 0; }
    }

    // ========================== Windows Kernel Handle Enumeration ==========================

    public static bool CanEnumerateKernelHandles()
    {
        IntPtr buf = QueryAllExtendedHandles(out long count);
        if (buf == IntPtr.Zero) return false;
        Marshal.FreeHGlobal(buf);
        return count > 0;
    }

    private List<(int Pid, string FilePath)> FindOpenVideoFiles(IEnumerable<int> targetPids)
    {
        var results = new List<(int Pid, string FilePath)>();
        var pidSet = new HashSet<int>(targetPids);
        if (pidSet.Count == 0) return results;

        int fileTypeIndex = EnsureFileObjectTypeIndex();
        if (fileTypeIndex < 0) return results;

        IntPtr buf = QueryAllExtendedHandles(out long handleCount);
        if (buf == IntPtr.Zero || handleCount <= 0) return results;

        var handlesByPid = new Dictionary<int, List<IntPtr>>();
        try
        {
            int entrySize = Marshal.SizeOf<SystemHandleTableEntryInfoEx>();
            long offset = IntPtr.Size * 2; // NumberOfHandles + Reserved

            for (long i = 0; i < handleCount; i++)
            {
                var entry = Marshal.PtrToStructure<SystemHandleTableEntryInfoEx>(new IntPtr(buf.ToInt64() + offset + i * entrySize));
                int pid = unchecked((int)entry.UniqueProcessId.ToUInt64());
                if (!pidSet.Contains(pid)) continue;
                if (entry.ObjectTypeIndex != fileTypeIndex) continue;
                if (IsPipeRiskGrantedAccess(entry.GrantedAccess)) continue;

                if (!handlesByPid.TryGetValue(pid, out var list))
                {
                    list = new List<IntPtr>();
                    handlesByPid[pid] = list;
                }
                list.Add(unchecked((IntPtr)(long)entry.HandleValue.ToUInt64()));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }

        IntPtr currentProc = GetCurrentProcess();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (pid, handleList) in handlesByPid)
        {
            IntPtr hProc = OpenProcess(ProcessDupHandle, false, (uint)pid);
            if (hProc == IntPtr.Zero) continue;
            try
            {
                foreach (IntPtr remoteHandle in handleList)
                {
                    if (!DuplicateHandle(hProc, remoteHandle, currentProc, out IntPtr dupHandle, 0, false, DuplicateSameAccess))
                        continue;

                    try
                    {
                        string? path = TryGetDiskFilePathSafe(dupHandle);
                        if (string.IsNullOrEmpty(path)) continue;
                        string ext = Path.GetExtension(path);
                        if (!VideoExtensions.Contains(ext)) continue;
                        if (seenPaths.Add(path) && File.Exists(path))
                        {
                            results.Add((pid, path));
                        }
                    }
                    finally
                    {
                        CloseHandle(dupHandle);
                    }
                }
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        return results;
    }

    private int EnsureFileObjectTypeIndex()
    {
        if (_fileObjectTypeIndex >= 0) return _fileObjectTypeIndex;
        try
        {
            string? selfExe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(selfExe) || !File.Exists(selfExe)) return -1;

            using var safeHandle = File.OpenHandle(selfExe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            ulong targetHandleVal = unchecked((ulong)safeHandle.DangerousGetHandle().ToInt64());
            ulong myPid = (ulong)Environment.ProcessId;

            IntPtr buf = QueryAllExtendedHandles(out long handleCount);
            if (buf == IntPtr.Zero) return -1;
            try
            {
                int entrySize = Marshal.SizeOf<SystemHandleTableEntryInfoEx>();
                long offset = IntPtr.Size * 2;
                for (long i = 0; i < handleCount; i++)
                {
                    var entry = Marshal.PtrToStructure<SystemHandleTableEntryInfoEx>(new IntPtr(buf.ToInt64() + offset + i * entrySize));
                    if (entry.UniqueProcessId.ToUInt64() == myPid &&
                        entry.HandleValue.ToUInt64() == targetHandleVal)
                    {
                        _fileObjectTypeIndex = entry.ObjectTypeIndex;
                        return _fileObjectTypeIndex;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch { }
        return -1;
    }

    private static IntPtr QueryAllExtendedHandles(out long handleCount)
    {
        handleCount = 0;
        int length = 1024 * 1024; // 1 MB initial
        for (int attempt = 0; attempt < 8; attempt++)
        {
            IntPtr buf = Marshal.AllocHGlobal(length);
            uint status = NtQuerySystemInformation(SystemExtendedHandleInformation, buf, length, out int returnLength);
            if (status == 0)
            {
                handleCount = Marshal.ReadIntPtr(buf).ToInt64();
                return buf;
            }
            Marshal.FreeHGlobal(buf);
            if (status != StatusInfoLengthMismatch) return IntPtr.Zero;
            length = Math.Max(returnLength + 65536, length * 2);
            if (length > 128 * 1024 * 1024) return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    private static bool IsPipeRiskGrantedAccess(uint grantedAccess)
    {
        // Classic Windows synchronous named-pipe access masks that can block GetFileType / NtQueryObject.
        return grantedAccess == 0x0012019F
            || grantedAccess == 0x001A019F
            || grantedAccess == 0x00120189
            || grantedAccess == 0x00100000;
    }

    private static string? TryGetDiskFilePathSafe(IntPtr dupHandle)
    {
        // Fast check: disk files never block GetFileType or GetFinalPathNameByHandleW.
        // We still guard against exotic synchronous pipe handles by running on a short-timed task.
        string? result = null;
        var task = Task.Run(() =>
        {
            if (GetFileType(dupHandle) != FileTypeDisk) return;
            var sb = new StringBuilder(1024);
            uint len = GetFinalPathNameByHandleW(dupHandle, sb, (uint)sb.Capacity, VolumeNameDos);
            if (len == 0) return;
            if (len >= sb.Capacity)
            {
                sb.EnsureCapacity((int)len + 1);
                len = GetFinalPathNameByHandleW(dupHandle, sb, (uint)sb.Capacity, VolumeNameDos);
                if (len == 0) return;
            }
            result = NormalizeDosPath(sb.ToString(0, (int)len));
        });

        return task.Wait(120) ? result : null;
    }

    public static string NormalizeDosPath(string rawPath)
    {
        if (string.IsNullOrEmpty(rawPath)) return "";
        if (rawPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + rawPath.Substring(8);
        if (rawPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            return rawPath.Substring(4);
        return rawPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemHandleTableEntryInfoEx
    {
        public IntPtr Object;
        public UIntPtr UniqueProcessId;
        public UIntPtr HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        int systemInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle,
        uint dwDesiredAccess,
        bool bInheritHandle,
        uint dwOptions);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        IntPtr hFile,
        StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);
}
