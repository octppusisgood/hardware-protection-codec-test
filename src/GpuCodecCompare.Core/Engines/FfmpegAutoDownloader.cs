using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Engines;

public sealed record FfmpegDownloadProgress(string Stage, long ReceivedBytes, long TotalBytes)
{
    public double Percent => TotalBytes > 0 ? Math.Clamp(ReceivedBytes * 100.0 / TotalBytes, 0, 100) : 0;
}

public sealed record FfmpegVersionProfile(
    string VersionTag,
    int MaxCompatibleMajor,
    double MinNvidiaDriver,
    string NvencApiLabel,
    string[] DownloadUrls,
    string? Sha256 = null);

public static class FfmpegAutoDownloader
{
    public const string DefaultSha256 = "f9a83be8f97b8989a223a15e4af234accd0842bacf7c126af5a3aae759785e48";
    private const string Profile80Sha256 = "48ca5e824d2660a94f89fd55287b7c35129b55bbe680c4330efeed5269c4820f";

    private static FfmpegVersionProfile Release9(string version, long asset, string sha256) =>
        new(version, 9, 610.00, "NVENC 13.1", [
            $"https://github.com/GyanD/codexffmpeg/releases/download/{version}/ffmpeg-{version}-full_build.zip",
            $"https://api.github.com/repos/GyanD/codexffmpeg/releases/assets/{asset}"
        ], sha256);

    public static readonly FfmpegVersionProfile Profile91 = Release9("9.1", 770807294,
        DefaultSha256);
    public static readonly FfmpegVersionProfile Profile902 = Release9("9.0.2", 576200790,
        "759d0a9831c436a0eb331ad36f236c06cb04aaa0005da46571f0e9d3d9206f6b");
    public static readonly FfmpegVersionProfile Profile901 = Release9("9.0.1", 511432320,
        "2e8e28af97c2ae338ccef92e36da9b2a4cd21d0cad9dde093545606cb07f5b00");
    public static readonly FfmpegVersionProfile Profile90 = Release9("9.0", 501168599,
        "f42f0c4b04eae3ac918707ff66e3e0ff0cee527bfa6d322624d4bc1160d5055e");

    public static readonly FfmpegVersionProfile Profile80 = new(
        VersionTag: "8.0",
        MaxCompatibleMajor: 8,
        MinNvidiaDriver: 570.00,
        NvencApiLabel: "NVENC 13.0",
        DownloadUrls:
        [
            "https://github.com/GyanD/codexffmpeg/releases/download/8.0/ffmpeg-8.0-full_build.zip",
            "https://api.github.com/repos/GyanD/codexffmpeg/releases/assets/285130352",
            "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-8.0-full_build.zip"
        ],
        Sha256: Profile80Sha256);

    public static readonly FfmpegVersionProfile Profile71 = new(
        VersionTag: "7.1.1",
        MaxCompatibleMajor: 7,
        MinNvidiaDriver: 551.76,
        NvencApiLabel: "NVENC 12.2",
        DownloadUrls:
        [
            "https://github.com/GyanD/codexffmpeg/releases/download/7.1.1/ffmpeg-7.1.1-full_build.zip",
            "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-7.1.1-full_build.zip"
        ]);

    public static readonly FfmpegVersionProfile Profile61 = new(
        VersionTag: "6.1.1",
        MaxCompatibleMajor: 6,
        MinNvidiaDriver: 531.61,
        NvencApiLabel: "NVENC 12.1",
        DownloadUrls:
        [
            "https://github.com/GyanD/codexffmpeg/releases/download/6.1.1/ffmpeg-6.1.1-full_build.zip",
            "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-6.1.1-full_build.zip"
        ]);

    public static readonly FfmpegVersionProfile Profile51 = new(
        VersionTag: "5.1.2",
        MaxCompatibleMajor: 5,
        MinNvidiaDriver: 471.41,
        NvencApiLabel: "NVENC 11.1",
        DownloadUrls:
        [
            "https://github.com/GyanD/codexffmpeg/releases/download/5.1.2/ffmpeg-5.1.2-full_build.zip",
            "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-5.1.2-full_build.zip"
        ]);

    public static readonly IReadOnlyList<FfmpegVersionProfile> AllProfiles =
    [
        Profile91, Profile902, Profile901, Profile90,
        Profile80,
        Profile71,
        Profile61,
        Profile51
    ];

    public static FfmpegVersionProfile LatestProfile => AllProfiles.MaxBy(p => Version.Parse(p.VersionTag))!;

    public static double? ParseNvidiaDriverVersion(string? rawDriverVersion)
    {
        if (string.IsNullOrWhiteSpace(rawDriverVersion)) return null;
        string s = rawDriverVersion.Trim();

        // Windows WDDM registry format: e.g. "32.0.15.8278" -> last 5 digits "58278" -> 582.78
        var wddm = Regex.Match(s, @"^\d+\.\d+\.(\d+)\.(\d{1,4})$");
        if (wddm.Success)
        {
            string p3 = wddm.Groups[1].Value;
            string p4 = wddm.Groups[2].Value.PadLeft(4, '0');
            string digits = p3[^1] + p4;
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) && num >= 30000 && num <= 99999)
                return num / 100.0;
        }

        // Standard NVIDIA format: e.g. "582.78" or "551.86"
        var std = Regex.Match(s, @"^(\d{3}\.\d{1,2})");
        if (std.Success && double.TryParse(std.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ver))
            return ver;

        return null;
    }

    public static (FfmpegVersionProfile Profile, int MaxCompatibleMajor, double? NvidiaDriverVersion, string Reason) RecommendForTarget(GpuTargetInfo? target)
    {
        if (target == null || target.Vendor != GpuVendor.Nvidia)
        {
            // AMF and VPL depend on the installed vendor runtime. Neither has a universal
            // FFmpeg major-version ceiling derived from the Windows display driver number.
            string vendor = target?.Vendor switch
            {
                GpuVendor.Amd => "AMD AMF/D3D11",
                GpuVendor.Intel => "Intel QSV/oneVPL",
                GpuVendor.Software => "CPU 软件编解码",
                _ => "通用"
            };
            string driver = string.IsNullOrWhiteSpace(target?.DriverVersion) ? "" : $" · 驱动 {target.DriverVersion}";
            return (LatestProfile, 99, null,
                $"{vendor}{driver}，推荐最新 FFmpeg {LatestProfile.VersionTag} 完整版，硬件通路由启动预检验证");
        }

        double? nvVer = ParseNvidiaDriverVersion(target.DriverVersion);
        if (!nvVer.HasValue)
            return (Profile80, Profile80.MaxCompatibleMajor, null,
                "未能识别 NVIDIA 驱动版本号，暂按 FFmpeg 8.x 兼容范围推荐，硬件通路由启动预检验证");

        double v = nvVer.Value;
        // Each managed download carries the minimum driver for its NVENC SDK.
        var profile = AllProfiles.Where(p => v >= p.MinNvidiaDriver).MaxBy(p => Version.Parse(p.VersionTag));
        if (profile == null)
            return (Profile51, 4, v,
                $"NVIDIA 驱动 {v:F2} 低于已收录的最旧 FFmpeg {Profile51.VersionTag} 所需驱动 {Profile51.MinNvidiaDriver:F2}，需使用旧版工具或更新驱动");

        return (profile, profile.MaxCompatibleMajor, v,
            $"NVIDIA 驱动 {v:F2}，推荐最新兼容 FFmpeg {profile.VersionTag}（{profile.NvencApiLabel}）");
    }

    public static IReadOnlyList<string> GetDownloadUrls(FfmpegVersionProfile? profile = null)
    {
        string? custom = Environment.GetEnvironmentVariable("AUTO_FFMPEG_URL");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            var list = custom.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (list.Length > 0) return list;
        }

        return (profile ?? LatestProfile).DownloadUrls;
    }

    public static Task<(bool Ok, string Message)> DownloadAndInstallAsync(
        FfmpegLocator locator,
        IProgress<FfmpegDownloadProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        return DownloadAndInstallAsync(locator, target: null, profileOverride: null, progress, log, ct);
    }

    public static async Task<(bool Ok, string Message)> DownloadAndInstallAsync(
        FfmpegLocator locator,
        GpuTargetInfo? target,
        FfmpegVersionProfile? profileOverride,
        IProgress<FfmpegDownloadProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var rec = RecommendForTarget(target);
        var profile = profileOverride ?? rec.Profile;
        if (profileOverride == null && profile.MaxCompatibleMajor > rec.MaxCompatibleMajor)
            return (false, rec.Reason);

        bool hasCustomUrl = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUTO_FFMPEG_URL"));
        bool verifyHash = !hasCustomUrl && !string.IsNullOrEmpty(profile.Sha256);
        var urls = GetDownloadUrls(profile);

        string destBinDir = ResolveWritableInstallDir(profile.VersionTag);
        string stageDir = Path.Combine(Path.GetTempPath(), "gpu-codec-compare", ".ffmpeg-dl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stageDir);
        string archivePath = Path.Combine(stageDir, $"ffmpeg-{profile.VersionTag}.zip");

        try
        {
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                UseProxy = true
            };
            using var http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(30)
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("GpuCodecCompare/2.1");
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

            var errors = new List<string>();
            bool downloaded = false;

            foreach (string url in urls)
            {
                ct.ThrowIfCancellationRequested();
                log?.Invoke($"尝试下载 FFmpeg {profile.VersionTag} 完整版: {url}");
                progress?.Report(new FfmpegDownloadProgress($"正在连接下载源 ({new Uri(url).Host}) 下载 FFmpeg {profile.VersionTag}...", 0, -1));

                try
                {
                    if (File.Exists(archivePath)) File.Delete(archivePath);

                    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? -1;

                    await using (var netStream = await resp.Content.ReadAsStreamAsync(ct))
                    await using (var fs = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        var buf = new byte[81920];
                        long received = 0;
                        var lastReport = DateTime.UtcNow;
                        int read;
                        while ((read = await netStream.ReadAsync(buf, ct)) > 0)
                        {
                            await fs.WriteAsync(buf.AsMemory(0, read), ct);
                            received += read;
                            var now = DateTime.UtcNow;
                            if ((now - lastReport).TotalMilliseconds >= 150)
                            {
                                lastReport = now;
                                string sizeText = total > 0
                                    ? $"正在下载 FFmpeg {profile.VersionTag} ({received / 1048576.0:F1} / {total / 1048576.0:F1} MB · {received * 100.0 / total:F0}%)"
                                    : $"正在下载 FFmpeg {profile.VersionTag} ({received / 1048576.0:F1} MB)";
                                progress?.Report(new FfmpegDownloadProgress(sizeText, received, total));
                            }
                        }
                        progress?.Report(new FfmpegDownloadProgress(
                            verifyHash ? $"FFmpeg {profile.VersionTag} 下载完成，正在校验 SHA256..." : $"FFmpeg {profile.VersionTag} 下载完成，正在准备解压...",
                            received, total > 0 ? total : received));
                    }

                    if (verifyHash && !string.IsNullOrEmpty(profile.Sha256))
                    {
                        string hash = await ComputeSha256Async(archivePath, ct);
                        if (!hash.Equals(profile.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException($"SHA256 校验失败 (实测 {hash[..12]}...)");
                        }
                    }

                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    log?.Invoke($"下载源失败 ({new Uri(url).Host}): {ex.Message}");
                    errors.Add($"{new Uri(url).Host}: {ex.Message}");
                }
            }

            if (!downloaded)
            {
                return (false, $"FFmpeg {profile.VersionTag} 所有下载源均失败: " + string.Join(" | ", errors));
            }

            progress?.Report(new FfmpegDownloadProgress($"正在解压 FFmpeg {profile.VersionTag} (ffmpeg.exe / ffprobe.exe)...", 95, 100));
            string extractDir = Path.Combine(stageDir, "bin");
            Directory.CreateDirectory(extractDir);

            await Task.Run(() =>
            {
                using var zip = ZipFile.OpenRead(archivePath);
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    bool isTarget = entry.FullName.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase)
                                 || entry.FullName.EndsWith("/bin/ffprobe.exe", StringComparison.OrdinalIgnoreCase)
                                 || entry.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)
                                 || entry.Name.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase)
                                 || entry.Name.Equals("LICENSE", StringComparison.OrdinalIgnoreCase);
                    if (isTarget)
                    {
                        entry.ExtractToFile(Path.Combine(extractDir, entry.Name), overwrite: true);
                    }
                }
            }, ct);

            string stagedFfmpeg = Path.Combine(extractDir, "ffmpeg.exe");
            string stagedFfprobe = Path.Combine(extractDir, "ffprobe.exe");
            if (!File.Exists(stagedFfmpeg) || !File.Exists(stagedFfprobe))
            {
                return (false, $"FFmpeg {profile.VersionTag} 压缩包内未找到完整的 ffmpeg.exe 与 ffprobe.exe");
            }

            Directory.CreateDirectory(destBinDir);
            foreach (string file in Directory.GetFiles(extractDir))
            {
                File.Copy(file, Path.Combine(destBinDir, Path.GetFileName(file)), overwrite: true);
            }

            if (!locator.TryUseBinary(profile, Path.Combine(destBinDir, "ffmpeg.exe"), target))
                return (false, $"下载的程序未通过 FFmpeg {profile.VersionTag} 版本检查，未切换。");

            progress?.Report(new FfmpegDownloadProgress($"FFmpeg 已就绪 ({locator.VersionSummary})", 100, 100));
            log?.Invoke($"FFmpeg {profile.VersionTag} 自动安装完成: {locator.FfmpegPath} ({locator.VersionSummary})");
            return (true, $"FFmpeg 已就绪: {locator.VersionSummary}");
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    public static string ResolveWritableInstallDir(string versionTag)
    {
        string appBin = Path.Combine(AppContext.BaseDirectory, "ffmpeg", versionTag, "bin");
        try
        {
            Directory.CreateDirectory(appBin);
            string probe = Path.Combine(appBin, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return appBin;
        }
        catch
        {
            string localBin = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GpuCodecCompare", "ffmpeg", versionTag, "bin");
            Directory.CreateDirectory(localBin);
            return localBin;
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
