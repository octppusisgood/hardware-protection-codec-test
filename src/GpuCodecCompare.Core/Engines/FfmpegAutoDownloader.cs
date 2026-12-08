using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace GpuCodecCompare.Core.Engines;

public sealed record FfmpegDownloadProgress(string Stage, long ReceivedBytes, long TotalBytes)
{
    public double Percent => TotalBytes > 0 ? Math.Clamp(ReceivedBytes * 100.0 / TotalBytes, 0, 100) : 0;
}

public static class FfmpegAutoDownloader
{
    public const string DefaultSha256 = "48ca5e824d2660a94f89fd55287b7c35129b55bbe680c4330efeed5269c4820f";

    public static IReadOnlyList<string> GetDownloadUrls()
    {
        string? custom = Environment.GetEnvironmentVariable("AUTO_FFMPEG_URL");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            var list = custom.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (list.Length > 0) return list;
        }

        return
        [
            "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-8.0-full_build.zip",
            "https://github.com/GyanD/codexffmpeg/releases/download/8.0/ffmpeg-8.0-full_build.zip",
            "https://api.github.com/repos/GyanD/codexffmpeg/releases/assets/285130352"
        ];
    }

    public static async Task<(bool Ok, string Message)> DownloadAndInstallAsync(
        FfmpegLocator locator,
        IProgress<FfmpegDownloadProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        bool verifyHash = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUTO_FFMPEG_URL"));
        var urls = GetDownloadUrls();

        string destBinDir = ResolveWritableInstallDir();
        string stageDir = Path.Combine(Path.GetTempPath(), "gpu-codec-compare", ".ffmpeg-dl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stageDir);
        string archivePath = Path.Combine(stageDir, "ffmpeg.zip");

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
            http.DefaultRequestHeaders.UserAgent.ParseAdd("GpuCodecCompare/2.0");
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

            var errors = new List<string>();
            bool downloaded = false;

            foreach (string url in urls)
            {
                ct.ThrowIfCancellationRequested();
                log?.Invoke($"尝试下载 FFmpeg 8.0 完整版: {url}");
                progress?.Report(new FfmpegDownloadProgress($"正在连接下载源: {new Uri(url).Host}...", 0, -1));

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
                                    ? $"正在下载 FFmpeg 8.0 ({received / 1048576.0:F1} / {total / 1048576.0:F1} MB · {received * 100.0 / total:F0}%)"
                                    : $"正在下载 FFmpeg 8.0 ({received / 1048576.0:F1} MB)";
                                progress?.Report(new FfmpegDownloadProgress(sizeText, received, total));
                            }
                        }
                        progress?.Report(new FfmpegDownloadProgress("下载完成，正在校验 SHA256...", received, total > 0 ? total : received));
                    }

                    if (verifyHash)
                    {
                        string hash = await ComputeSha256Async(archivePath, ct);
                        if (!hash.Equals(DefaultSha256, StringComparison.OrdinalIgnoreCase))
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
                return (false, "所有 FFmpeg 下载源均失败: " + string.Join(" | ", errors));
            }

            progress?.Report(new FfmpegDownloadProgress("校验通过，正在解压 ffmpeg.exe 与 ffprobe.exe...", 95, 100));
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
                return (false, "压缩包内未找到完整的 ffmpeg.exe 与 ffprobe.exe");
            }

            Directory.CreateDirectory(destBinDir);
            foreach (string file in Directory.GetFiles(extractDir))
            {
                File.Copy(file, Path.Combine(destBinDir, Path.GetFileName(file)), overwrite: true);
            }

            locator.Locate();
            if (!locator.IsAvailable)
            {
                return (false, "解压完成但未能验证 ffmpeg.exe 可执行，请检查杀毒软件拦截");
            }

            progress?.Report(new FfmpegDownloadProgress($"FFmpeg 已就绪 ({locator.VersionSummary})", 100, 100));
            log?.Invoke($"FFmpeg 自动安装完成: {locator.FfmpegPath} ({locator.VersionSummary})");
            return (true, $"FFmpeg 已就绪: {locator.VersionSummary}");
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    private static string ResolveWritableInstallDir()
    {
        string appBin = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin");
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
                "GpuCodecCompare", "ffmpeg", "bin");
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
