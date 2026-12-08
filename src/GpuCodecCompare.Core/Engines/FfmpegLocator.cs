using System.Diagnostics;
using System.Text.RegularExpressions;

namespace GpuCodecCompare.Core.Engines;

public sealed class FfmpegLocator
{
    public string? FfmpegPath { get; private set; }
    public string? FfprobePath { get; private set; }
    public string VersionSummary { get; private set; } = "未检测到 FFmpeg";
    public bool IsAvailable => !string.IsNullOrEmpty(FfmpegPath) && File.Exists(FfmpegPath);
    public bool HasCompleteToolchain => IsAvailable && !string.IsNullOrEmpty(FfprobePath) && File.Exists(FfprobePath);

    public FfmpegLocator(string? appBaseDir = null)
    {
        Locate(appBaseDir);
    }

    public void Locate(string? appBaseDir = null)
    {
        string baseDir = appBaseDir ?? AppContext.BaseDirectory;
        var candidates = new List<string>();

        // 1. Local app / repo ffmpeg folder
        foreach (string dir in new[] { baseDir, Path.GetFullPath(Path.Combine(baseDir, "..")), Directory.GetCurrentDirectory() })
        {
            candidates.Add(Path.Combine(dir, "ffmpeg", "bin", "ffmpeg.exe"));
            candidates.Add(Path.Combine(dir, "ffmpeg", "ffmpeg.exe"));
            candidates.Add(Path.Combine(dir, "ffmpeg.exe"));
        }

        // 2. Per-user LocalAppData fallback install dir
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "GpuCodecCompare", "ffmpeg", "bin", "ffmpeg.exe"));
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

        // 3. Temp tool cache used by legacy Download-FFmpeg.ps1 & common Windows install folders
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

        string? partialMatch = null;
        foreach (string cand in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(cand) && TestBinary(cand))
            {
                string? dir = Path.GetDirectoryName(cand);
                string probe = dir != null ? Path.Combine(dir, "ffprobe.exe") : "";
                if (File.Exists(probe))
                {
                    FfmpegPath = cand;
                    FfprobePath = probe;
                    VersionSummary = ReadVersionSummary(cand);
                    return;
                }
                partialMatch ??= cand;
            }
        }

        if (partialMatch != null)
        {
            FfmpegPath = partialMatch;
            FfprobePath = null;
            VersionSummary = ReadVersionSummary(partialMatch) + " (缺少 ffprobe)";
            return;
        }

        FfmpegPath = null;
        FfprobePath = null;
        VersionSummary = "未检测到 FFmpeg（点击「下载 FFmpeg」自动补齐）";
    }

    private static bool TestBinary(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (p == null) return false;
            string line = p.StandardOutput.ReadLine() ?? "";
            p.WaitForExit(3000);
            return line.Contains("ffmpeg version", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string ReadVersionSummary(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (p == null) return Path.GetFileName(exe);
            string first = p.StandardOutput.ReadLine() ?? "";
            p.WaitForExit(3000);
            var m = Regex.Match(first, @"ffmpeg version\s+([^\s]+)", RegexOptions.IgnoreCase);
            return m.Success ? $"FFmpeg {m.Groups[1].Value}" : first.Trim();
        }
        catch
        {
            return "FFmpeg (未知版本)";
        }
    }
}
