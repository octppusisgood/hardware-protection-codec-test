using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GpuCodecCompare.Core.Engines;

public sealed record AppUpdateInfo(
    Version CurrentVersion,
    Version LatestVersion,
    string LatestTag,
    string ReleaseTitle,
    string ReleaseNotes,
    string HtmlUrl,
    string? AssetDownloadUrl,
    string? AssetFileName,
    long AssetSizeBytes)
{
    public bool HasUpdate => LatestVersion > CurrentVersion;
}

public sealed record AppUpdateProgress(string Stage, long ReceivedBytes, long TotalBytes)
{
    public double Percent => TotalBytes > 0 ? Math.Clamp(ReceivedBytes * 100.0 / TotalBytes, 0, 100) : 0;
}

public static class AppAutoUpdater
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/octppusisgood/hardware-protection-codec-test/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/octppusisgood/hardware-protection-codec-test/releases";

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetEntryAssembly()?.GetName().Version
             ?? Assembly.GetExecutingAssembly().GetName().Version
             ?? new Version(2, 3, 0);
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    public static Version? ParseVersionTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var m = Regex.Match(tag.Trim(), @"v?(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        int major = int.Parse(m.Groups[1].Value);
        int minor = int.Parse(m.Groups[2].Value);
        int patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        return new Version(major, minor, patch);
    }

    public static async Task<(bool Ok, AppUpdateInfo? Info, string Error)> CheckLatestReleaseAsync(CancellationToken ct)
    {
        Version current = GetCurrentVersion();
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true, UseProxy = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"GpuCodecCompare/{current}");
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await http.GetAsync(LatestReleaseApiUrl, ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"GitHub API 返回 HTTP {(int)resp.StatusCode}");

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? "") : "";
            Version? latest = ParseVersionTag(tag);
            if (latest == null)
                return (false, null, $"无法解析远端版本号: {tag}");

            string title = root.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? tag) : tag;
            string body = root.TryGetProperty("body", out var bEl) ? (bEl.GetString() ?? "") : "";
            string htmlUrl = root.TryGetProperty("html_url", out var hEl) ? (hEl.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;

            string? assetUrl = null;
            string? assetName = null;
            long assetSize = 0;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                    if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                        name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                    {
                        assetName = name;
                        assetUrl = a.TryGetProperty("browser_download_url", out var au) ? au.GetString() : null;
                        assetSize = a.TryGetProperty("size", out var asz) ? asz.GetInt64() : 0;
                        break;
                    }
                }
            }

            var info = new AppUpdateInfo(
                CurrentVersion: current,
                LatestVersion: latest,
                LatestTag: tag,
                ReleaseTitle: title,
                ReleaseNotes: body,
                HtmlUrl: htmlUrl,
                AssetDownloadUrl: assetUrl,
                AssetFileName: assetName,
                AssetSizeBytes: assetSize);

            return (true, info, "");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, null, $"检查更新失败: {ex.Message}");
        }
    }

    public static bool CanWriteAppDirectory()
    {
        try
        {
            string probe = Path.Combine(AppContext.BaseDirectory, ".update_write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(bool Ok, string ScriptPath, string Message)> DownloadAndStageUpdateAsync(
        AppUpdateInfo info,
        IProgress<AppUpdateProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(info.AssetDownloadUrl))
            return (false, "", "该版本尚未上传 win-x64 便携包（可能 GitHub Actions 仍在打包中，请稍后再试）");

        if (!CanWriteAppDirectory())
            return (false, "", $"程序目录不可写（{AppContext.BaseDirectory}），请以管理员身份运行或手动下载新版");

        string stageRoot = Path.Combine(Path.GetTempPath(), "gpu-codec-compare", "update-" + info.LatestTag + "-" + Guid.NewGuid().ToString("N")[..6]);
        string zipPath = Path.Combine(stageRoot, info.AssetFileName ?? "update.zip");
        string extractDir = Path.Combine(stageRoot, "extracted");
        Directory.CreateDirectory(extractDir);

        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true, UseProxy = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"GpuCodecCompare/{info.CurrentVersion}");
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

            log?.Invoke($"开始下载新版 {info.LatestTag}: {info.AssetDownloadUrl}");
            progress?.Report(new AppUpdateProgress($"正在连接 GitHub 下载 {info.LatestTag}...", 0, info.AssetSizeBytes));

            using (var resp = await http.GetAsync(info.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? info.AssetSizeBytes;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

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
                        string stage = total > 0
                            ? $"正在下载 {info.LatestTag} ({received / 1048576.0:F1} / {total / 1048576.0:F1} MB · {received * 100.0 / total:F0}%)"
                            : $"正在下载 {info.LatestTag} ({received / 1048576.0:F1} MB)";
                        progress?.Report(new AppUpdateProgress(stage, received, total));
                    }
                }
            }

            progress?.Report(new AppUpdateProgress($"正在解压 {info.LatestTag} 更新包...", 92, 100));
            await Task.Run(() =>
            {
                using var zip = ZipFile.OpenRead(zipPath);
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    // Flatten single top-level folder inside release zip (e.g. GpuCodecCompare-v2.3.0-win-x64/GpuCodecCompare.exe)
                    string destFile = Path.Combine(extractDir, entry.Name);
                    entry.ExtractToFile(destFile, overwrite: true);
                }
            }, ct);

            string stagedExe = Path.Combine(extractDir, "GpuCodecCompare.exe");
            if (!File.Exists(stagedExe) || new FileInfo(stagedExe).Length < 100_000)
                return (false, "", "更新包校验失败：未找到有效的 GpuCodecCompare.exe");

            string targetDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            string targetExe = Path.Combine(targetDir, "GpuCodecCompare.exe");
            int pid = Environment.ProcessId;
            string scriptPath = Path.Combine(stageRoot, "apply-update.cmd");

            // Self-updating batch script: wait for current process exit -> copy new files -> relaunch -> cleanup.
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 65001 >nul");
            sb.AppendLine("setlocal");
            sb.AppendLine($"set \"PID={pid}\"");
            sb.AppendLine($"set \"SRC={extractDir}\"");
            sb.AppendLine($"set \"DST={targetDir}\"");
            sb.AppendLine($"set \"EXE={targetExe}\"");
            sb.AppendLine("set /a tries=0");
            sb.AppendLine(":waitloop");
            sb.AppendLine("tasklist /FI \"PID eq %PID%\" 2>nul | find \"%PID%\" >nul");
            sb.AppendLine("if %errorlevel%==0 (");
            sb.AppendLine("  set /a tries+=1");
            sb.AppendLine("  if %tries% GEQ 30 goto do_copy");
            sb.AppendLine("  timeout /t 1 /nobreak >nul");
            sb.AppendLine("  goto waitloop");
            sb.AppendLine(")");
            sb.AppendLine(":do_copy");
            sb.AppendLine("timeout /t 1 /nobreak >nul");
            sb.AppendLine("xcopy \"%SRC%\\*\" \"%DST%\\\" /Y /Q >nul");
            sb.AppendLine("start \"\" \"%EXE%\"");
            sb.AppendLine($"rd /s /q \"{stageRoot}\" >nul 2>&1");

            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            progress?.Report(new AppUpdateProgress($"更新包已就绪，正在重启应用到 {info.LatestTag}...", 100, 100));
            return (true, scriptPath, $"已准备就绪，即将重启至 {info.LatestTag}");
        }
        catch (OperationCanceledException)
        {
            try { if (Directory.Exists(stageRoot)) Directory.Delete(stageRoot, true); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { if (Directory.Exists(stageRoot)) Directory.Delete(stageRoot, true); } catch { }
            return (false, "", $"下载或解压更新失败: {ex.Message}");
        }
    }

    public static void LaunchUpdaterScript(string scriptPath)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"\"{scriptPath}\"\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }
}
