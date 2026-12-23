using System.Diagnostics;
using System.Text.RegularExpressions;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed class FfmpegLocator
{
    private readonly Dictionary<string, string> _knownPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Size, DateTime Modified, string Summary, int? Major)> _binaryVersions =
        new(StringComparer.OrdinalIgnoreCase);
    public IEnumerable<string> KnownVersions => _knownPaths.Where(p => File.Exists(p.Value)).Select(p => p.Key);
    public string? CurrentVersionTag => IsAvailable ? ParseVersionTag(VersionSummary) : null;

    public static string? ParseVersionTag(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return null;
        var token = Regex.Match(summary, @"^(?:ffmpeg\s+(?:version\s+)?)?(\S+)", RegexOptions.IgnoreCase).Groups[1].Value;
        var release = Regex.Match(token, @"^n?(\d+\.\d+(?:\.\d+)?)(?=$|[-+_])", RegexOptions.IgnoreCase);
        return release.Success ? release.Groups[1].Value : token;
    }

    private void RememberBinary()
    {
        if (HasCompleteToolchain && CurrentVersionTag is string tag) _knownPaths[tag] = FfmpegPath!;
    }

    public string? FfmpegPath { get; private set; }
    public string? FfprobePath { get; private set; }
    public string VersionSummary { get; private set; } = "未检测到 FFmpeg";
    public string ShortVersionLabel { get; private set; } = "未检测到 FFmpeg";
    public int? DetectedMajorVersion { get; private set; }
    public FfmpegVersionProfile RecommendedProfile { get; private set; } = FfmpegAutoDownloader.LatestProfile;
    public bool HasRecommendedDownload => RecommendedProfile.MaxCompatibleMajor <= MaxCompatibleMajor;
    public string RecommendationReason { get; private set; } = "";
    public int MaxCompatibleMajor { get; private set; } = 99;
    public double? TargetNvidiaDriverVersion { get; private set; }
    public bool IsCompatibleWithTarget { get; private set; } = true;
    public string IncompatibilityReason { get; private set; } = "";

    public bool IsAvailable => !string.IsNullOrEmpty(FfmpegPath) && File.Exists(FfmpegPath);
    public bool HasCompleteToolchain => IsAvailable && !string.IsNullOrEmpty(FfprobePath) && File.Exists(FfprobePath);
    public bool HasCompatibleToolchain => HasCompleteToolchain && IsCompatibleWithTarget;

    public FfmpegLocator(string? appBaseDir = null) => Locate(appBaseDir);

    public void Locate(string? appBaseDir = null) => LocateForTarget(null, appBaseDir);

    public string? FindInstalledProfileBinary(string versionTag, string? appBaseDir = null)
    {
        if (_knownPaths.TryGetValue(versionTag, out var known) && File.Exists(known)
            && File.Exists(Path.Combine(Path.GetDirectoryName(known)!, "ffprobe.exe"))) return known;
        if (!Regex.IsMatch(versionTag, @"^\d+\.\d+(?:\.\d+)?$")) return null;
        string baseDir = appBaseDir ?? AppContext.BaseDirectory;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dirs = new List<string>
        {
            Path.Combine(baseDir, "ffmpeg", versionTag, "bin"),
            Path.Combine(Path.GetFullPath(Path.Combine(baseDir, "..")), "ffmpeg", versionTag, "bin"),
            Path.Combine(Directory.GetCurrentDirectory(), "ffmpeg", versionTag, "bin")
        };
        if (!string.IsNullOrEmpty(localAppData))
            dirs.Add(Path.Combine(localAppData, "GpuCodecCompare", "ffmpeg", versionTag, "bin"));

        foreach (string d in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string exe = Path.Combine(d, "ffmpeg.exe");
            string probe = Path.Combine(d, "ffprobe.exe");
            if (File.Exists(exe) && File.Exists(probe)) return exe;
        }
        return null;
    }

    public bool TryUseInstalledVersion(FfmpegVersionProfile profile, GpuTargetInfo? target = null, string? appBaseDir = null)
    {
        string? exe = FindInstalledProfileBinary(profile.VersionTag, appBaseDir);
        return exe != null && TryUseBinary(profile, exe, target);
    }

    internal bool TryUseBinary(FfmpegVersionProfile profile, string exe, GpuTargetInfo? target)
    {
        var (ok, verSummary, major) = InspectBinary(exe);
        if (!ok || !string.Equals(ParseVersionTag(verSummary), profile.VersionTag, StringComparison.OrdinalIgnoreCase))
            return false;
        string probe = Path.Combine(Path.GetDirectoryName(exe)!, "ffprobe.exe");
        if (!File.Exists(probe)) return false;

        var rec = FfmpegAutoDownloader.RecommendForTarget(target);
        RecommendedProfile = rec.Profile;
        RecommendationReason = rec.Reason;
        MaxCompatibleMajor = rec.MaxCompatibleMajor;
        TargetNvidiaDriverVersion = rec.NvidiaDriverVersion;

        FfmpegPath = exe;
        FfprobePath = probe;
        VersionSummary = verSummary;
        ShortVersionLabel = BuildShortLabel(verSummary);
        DetectedMajorVersion = major;
        RememberBinary();
        IsCompatibleWithTarget = IsVersionCompatible(major, MaxCompatibleMajor);
        string drvText = TargetNvidiaDriverVersion.HasValue ? $"{TargetNvidiaDriverVersion:F2}" : "当前版本";
        IncompatibilityReason = IsCompatibleWithTarget ? "" : CompatibilityMessage(ShortVersionLabel, major, drvText);
        return true;
    }

    public void LocateForTarget(GpuTargetInfo? target, string? appBaseDir = null)
    {
        var rec = FfmpegAutoDownloader.RecommendForTarget(target);
        RecommendedProfile = rec.Profile;
        RecommendationReason = rec.Reason;
        MaxCompatibleMajor = rec.MaxCompatibleMajor;
        TargetNvidiaDriverVersion = rec.NvidiaDriverVersion;
        IsCompatibleWithTarget = true;
        IncompatibilityReason = "";

        string baseDir = appBaseDir ?? AppContext.BaseDirectory;
        var candidates = new List<string>();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // 1. Exact target-recommended version folder (app dir & LocalAppData)
        foreach (string dir in new[] { baseDir, Path.GetFullPath(Path.Combine(baseDir, "..")), Directory.GetCurrentDirectory() })
        {
            candidates.Add(Path.Combine(dir, "ffmpeg", RecommendedProfile.VersionTag, "bin", "ffmpeg.exe"));
            candidates.Add(Path.Combine(dir, "ffmpeg", "bin", "ffmpeg.exe"));
            candidates.Add(Path.Combine(dir, "ffmpeg", "ffmpeg.exe"));
            candidates.Add(Path.Combine(dir, "ffmpeg.exe"));
            AddVersionedSubdirs(candidates, Path.Combine(dir, "ffmpeg"));
        }

        // 2. Per-user LocalAppData managed & WinGet folders
        if (!string.IsNullOrEmpty(localAppData))
        {
            string appFfmpegRoot = Path.Combine(localAppData, "GpuCodecCompare", "ffmpeg");
            candidates.Add(Path.Combine(appFfmpegRoot, RecommendedProfile.VersionTag, "bin", "ffmpeg.exe"));
            candidates.Add(Path.Combine(appFfmpegRoot, "bin", "ffmpeg.exe"));
            AddVersionedSubdirs(candidates, appFfmpegRoot);

            candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "ffmpeg.exe"));
            string wingetPkgs = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetPkgs))
            {
                try
                {
                    foreach (string pkgDir in Directory.EnumerateDirectories(wingetPkgs, "*FFmpeg*"))
                    {
                        candidates.AddRange(Directory.EnumerateFiles(pkgDir, "ffmpeg.exe", SearchOption.AllDirectories));
                    }
                }
                catch { }
            }
        }

        // 3. Temp tool cache & common Windows install folders
        string tempFf = Path.Combine(Path.GetTempPath(), "gpu-codec-compare", "ffmpeg");
        if (Directory.Exists(tempFf))
        {
            try
            {
                candidates.AddRange(Directory.EnumerateFiles(tempFf, "ffmpeg.exe", SearchOption.AllDirectories));
            }
            catch { }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
            candidates.Add(Path.Combine(userProfile, "scoop", "shims", "ffmpeg.exe"));

        candidates.Add(@"C:\ffmpeg\bin\ffmpeg.exe");
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(progFiles))
            candidates.Add(Path.Combine(progFiles, "ffmpeg", "bin", "ffmpeg.exe"));

        // 4. System PATH
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string p in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string trimmed = p.Trim().Trim('"');
                if (!string.IsNullOrEmpty(trimmed))
                    candidates.Add(Path.Combine(trimmed, "ffmpeg.exe"));
            }
            catch { }
        }

        (string Path, string Probe, string Summary, int? Major)? bestCompatible = null;
        string? firstIncompatibleFfmpeg = null;
        string? firstIncompatibleProbe = null;
        string firstIncompatibleVer = "";
        int? firstIncompatibleMajor = null;
        string? partialMatch = null;
        string partialVer = "";
        int? partialMajor = null;

        foreach (string cand in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(cand)) continue;
            var (ok, verSummary, major) = InspectBinary(cand);
            if (!ok) continue;

            string? dir = Path.GetDirectoryName(cand);
            string probe = dir != null ? Path.Combine(dir, "ffprobe.exe") : "";
            bool hasProbe = File.Exists(probe);
            bool compatible = IsVersionCompatible(major, MaxCompatibleMajor);

            if (hasProbe && ParseVersionTag(verSummary) is string tag)
                _knownPaths.TryAdd(tag, cand);

            if (hasProbe && compatible)
            {
                if (bestCompatible == null ||
                    InstalledVersionRank(verSummary) > InstalledVersionRank(bestCompatible.Value.Summary))
                    bestCompatible = (cand, probe, verSummary, major);
                continue;
            }

            if (hasProbe && !compatible && firstIncompatibleFfmpeg == null)
            {
                firstIncompatibleFfmpeg = cand;
                firstIncompatibleProbe = probe;
                firstIncompatibleVer = verSummary;
                firstIncompatibleMajor = major;
            }
            else if (!hasProbe && partialMatch == null)
            {
                partialMatch = cand;
                partialVer = verSummary;
                partialMajor = major;
            }
        }

        if (bestCompatible is { } best)
        {
            FfmpegPath = best.Path;
            FfprobePath = best.Probe;
            VersionSummary = best.Summary;
            ShortVersionLabel = BuildShortLabel(best.Summary);
            DetectedMajorVersion = best.Major;
            RememberBinary();
            IsCompatibleWithTarget = true;
            IncompatibilityReason = "";
            return;
        }

        if (firstIncompatibleFfmpeg != null)
        {
            FfmpegPath = firstIncompatibleFfmpeg;
            FfprobePath = firstIncompatibleProbe;
            VersionSummary = firstIncompatibleVer;
            ShortVersionLabel = BuildShortLabel(firstIncompatibleVer);
            DetectedMajorVersion = firstIncompatibleMajor;
            RememberBinary();
            IsCompatibleWithTarget = false;
            string drvText = TargetNvidiaDriverVersion.HasValue ? $"{TargetNvidiaDriverVersion:F2}" : "当前版本";
            IncompatibilityReason = CompatibilityMessage(ShortVersionLabel, firstIncompatibleMajor, drvText);
            return;
        }

        if (partialMatch != null)
        {
            FfmpegPath = partialMatch;
            FfprobePath = null;
            VersionSummary = partialVer + " (缺少 ffprobe)";
            ShortVersionLabel = BuildShortLabel(partialVer);
            DetectedMajorVersion = partialMajor;
            IsCompatibleWithTarget = IsVersionCompatible(partialMajor, MaxCompatibleMajor);
            return;
        }

        FfmpegPath = null;
        FfprobePath = null;
        DetectedMajorVersion = null;
        IsCompatibleWithTarget = false;
        ShortVersionLabel = "未检测到 FFmpeg";
        VersionSummary = HasRecommendedDownload
            ? $"未检测到 FFmpeg（推荐下载 FFmpeg {RecommendedProfile.VersionTag}）"
            : $"未检测到 FFmpeg（{RecommendationReason}）";
    }

    public static bool IsVersionCompatible(int? detectedMajor, int maxCompatibleMajor)
    {
        if (maxCompatibleMajor >= 99) return true;
        return detectedMajor.HasValue && detectedMajor.Value <= maxCompatibleMajor;
    }

    internal static Version InstalledVersionRank(string versionSummary) =>
        Version.TryParse(ParseVersionTag(versionSummary), out var version) ? version : new Version(0, 0);

    private string CompatibilityMessage(string versionLabel, int? major, string driver)
    {
        string message = major.HasValue
            ? $"{versionLabel} 与 NVIDIA 驱动 {driver} 的已知兼容范围不匹配"
            : $"{versionLabel} 的版本无法识别，NVIDIA 驱动 {driver} 的兼容性尚未确认";
        return $"{message}（{RecommendationReason}）";
    }

    public static int? ParseMajorVersion(string? versionText)
    {
        if (string.IsNullOrWhiteSpace(versionText)) return null;
        var m = Regex.Match(versionText, @"(?:ffmpeg\s+version\s+|FFmpeg\s+|^)n?(\d+)\.", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int major) && major >= 3 && major <= 30)
            return major;
        return null;
    }

    private static string BuildShortLabel(string versionSummary)
    {
        if (string.IsNullOrWhiteSpace(versionSummary)) return "FFmpeg";
        return $"FFmpeg {ParseVersionTag(versionSummary)}";
    }

    private static void AddVersionedSubdirs(List<string> candidates, string ffmpegRoot)
    {
        if (!Directory.Exists(ffmpegRoot)) return;
        try
        {
            foreach (string sub in Directory.EnumerateDirectories(ffmpegRoot))
            {
                string exe = Path.Combine(sub, "bin", "ffmpeg.exe");
                if (File.Exists(exe)) candidates.Add(exe);
            }
        }
        catch { }
    }

    private (bool Ok, string VersionSummary, int? Major) InspectBinary(string exe)
    {
        try
        {
            var info = new FileInfo(exe);
            long size = info.Length;
            DateTime modified = info.LastWriteTimeUtc;
            bool cacheable = (info.Attributes & FileAttributes.ReparsePoint) == 0;
            if (cacheable && _binaryVersions.TryGetValue(exe, out var cached) &&
                cached.Size == size && cached.Modified == modified)
                return (true, cached.Summary, cached.Major);

            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (p == null) return (false, "", null);
            var firstLine = p.StandardOutput.ReadLineAsync();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(); } catch { }
                return (false, "", null);
            }
            if (p.ExitCode != 0) return (false, "", null);
            string first = firstLine.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult() ?? "";
            if (!first.Contains("ffmpeg version", StringComparison.OrdinalIgnoreCase))
                return (false, "", null);
            var m = Regex.Match(first, @"ffmpeg version\s+([^\s]+)", RegexOptions.IgnoreCase);
            string summary = m.Success ? $"FFmpeg {m.Groups[1].Value}" : first.Trim();
            int? major = ParseMajorVersion(summary);
            if (cacheable) _binaryVersions[exe] = (size, modified, summary, major);
            return (true, summary, major);
        }
        catch
        {
            return (false, "", null);
        }
    }
}
