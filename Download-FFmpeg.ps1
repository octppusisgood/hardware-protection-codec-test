# 下载准备页与测试界面共用同一个主窗口。
$Script:StartupForm = $null
$Script:DownloadUi = $null
$Script:FFmpegDownloadCancelled = $false
$Script:DownloadReceived = 0L
$Script:DownloadTotal = -1L

function Initialize-FFmpegDownloadUi {
    if ($Script:SoloMode -or $Script:StartupForm) { return }
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    [System.Windows.Forms.Application]::EnableVisualStyles()
    $Script:StartupForm = New-Object System.Windows.Forms.Form
    $window = $Script:StartupForm
    $window.Text = 'GPU 视频编解码测试工具'
    $window.ClientSize = New-Object System.Drawing.Size(900, 600)
    $window.MinimumSize = New-Object System.Drawing.Size(740, 590)
    $window.StartPosition = 'CenterScreen'
    $window.Font = New-Object System.Drawing.Font('Microsoft YaHei UI', 10)
    $window.BackColor = [Drawing.Color]::FromArgb(15, 23, 42)
    $window.ForeColor = [Drawing.Color]::FromArgb(226, 232, 240)
    $window.Add_FormClosing({ $Script:FFmpegDownloadCancelled = $true })

    $panel = New-Object System.Windows.Forms.Panel
    $panel.Dock = 'Fill'
    $panel.BackColor = $window.BackColor
    $panel.ForeColor = $window.ForeColor
    $panel.Font = $window.Font
    $window.Controls.Add($panel)
    $Script:DownloadUi = @{ Panel = $panel }
    $specs = @(
        @('Title', '准备运行组件', 30, 36),
        @('Contents', "FFmpeg 8.0 完整版`nffmpeg.exe：视频编解码测试引擎    ffprobe.exe：视频信息与像素格式校验", 84, 62),
        @('File', '下载文件：等待连接', 168, 28),
        @('Source', '下载来源：等待连接', 206, 56),
        @('Status', '正在连接下载服务器…', 286, 28),
        @('Bytes', '已下载 0 MB / 等待服务器返回总大小', 366, 28),
        @('Hint', '准备完成后将自动进入测试界面。组件保存在程序目录，下次无需重复下载。', 410, 52)
    )
    foreach ($spec in $specs) {
        $label = New-Object System.Windows.Forms.Label
        $label.Text = $spec[1]
        $label.Location = New-Object System.Drawing.Point(32, $spec[2])
        $label.Size = New-Object System.Drawing.Size(836, $spec[3])
        $label.Anchor = 'Top, Left, Right'
        $panel.Controls.Add($label)
        $Script:DownloadUi[$spec[0]] = $label
    }
    $Script:DownloadUi.Title.Font = New-Object System.Drawing.Font('Microsoft YaHei UI', 17, [Drawing.FontStyle]::Bold)
    $bar = New-Object System.Windows.Forms.ProgressBar
    $bar.Location = New-Object System.Drawing.Point(32, 328)
    $bar.Size = New-Object System.Drawing.Size(836, 24)
    $bar.Anchor = 'Top, Left, Right'
    $bar.Style = 'Marquee'
    $panel.Controls.Add($bar)
    $Script:DownloadUi.Bar = $bar

    $retry = New-Object System.Windows.Forms.Button
    $retry.Text = '重新下载'
    $retry.Location = New-Object System.Drawing.Point(32, 486)
    $retry.Size = New-Object System.Drawing.Size(120, 36)
    $retry.Visible = $false
    $retry.Add_Click({ $Script:FFmpegDownloadRetry = $true })
    $panel.Controls.Add($retry)
    $Script:DownloadUi.Retry = $retry
    $cancel = New-Object System.Windows.Forms.Button
    $cancel.Text = '取消并退出'
    $cancel.Location = New-Object System.Drawing.Point(172, 486)
    $cancel.Size = New-Object System.Drawing.Size(120, 36)
    $cancel.Add_Click({ $Script:StartupForm.Close() })
    $panel.Controls.Add($cancel)
    foreach ($button in @($retry, $cancel)) {
        $button.FlatStyle = 'Flat'
        $button.BackColor = [Drawing.Color]::FromArgb(30, 41, 59)
        $button.ForeColor = [Drawing.Color]::FromArgb(226, 232, 240)
        $button.FlatAppearance.BorderColor = [Drawing.Color]::FromArgb(71, 85, 105)
    }
    $window.Show()
    # EXE 启动器使用隐藏控制台模式，首次 Show 可能继承隐藏标记。
    $window.Hide()
    $window.Show()
    [System.Windows.Forms.Application]::DoEvents()
}

function Update-FFmpegDownloadUi([string]$Status, [long]$Received = -1, [long]$Total = -2) {
    if ($Received -lt 0) { $Received = $Script:DownloadReceived }
    if ($Total -eq -2) { $Total = $Script:DownloadTotal }
    $Script:DownloadReceived = $Received; $Script:DownloadTotal = $Total
    $percent = if ($Total -gt 0) { [int][math]::Min(100, [math]::Floor($Received * 100.0 / $Total)) } else { -1 }
    $size = if ($Total -gt 0) { '{0:N1} / {1:N1} MB · {2}%' -f ($Received / 1MB), ($Total / 1MB), $percent } else { '{0:N1} MB · 服务器未提供总大小' -f ($Received / 1MB) }
    if ($Script:DownloadUi -and -not $Script:StartupForm.IsDisposed) {
        $Script:DownloadUi.Status.Text = $Status
        $Script:DownloadUi.Bytes.Text = "已下载 $size"
        if ($Total -gt 0) { $Script:DownloadUi.Bar.Style = 'Blocks'; $Script:DownloadUi.Bar.Value = $percent }
        else { $Script:DownloadUi.Bar.Style = 'Marquee' }
        [System.Windows.Forms.Application]::DoEvents()
    } elseif ($Script:SoloMode) {
        Write-Progress -Activity '准备 FFmpeg 8.0 / ffprobe' -Status "$Status · $size" -PercentComplete $percent
    }
}

function Receive-FFmpegArchive([string]$Url, [string]$Path) {
    if (-not ('GpuCodecDownload.Transfer' -as [type])) {
        # 进度事件只记录 .NET 数值，避免后台线程执行 PowerShell 回调。
        Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
namespace GpuCodecDownload {
    public sealed class Transfer : IDisposable {
        private readonly WebClient client = new WebClient();
        private long received, total = -1;
        public long Received { get { return Interlocked.Read(ref received); } }
        public long Total { get { return Interlocked.Read(ref total); } }
        public Task Task { get; private set; }
        public Transfer(string url, string path) {
            client.Headers["User-Agent"] = "GpuCodecCompare/8.0";
            client.Headers["Accept"] = "application/octet-stream";
            client.DownloadProgressChanged += delegate(object sender, DownloadProgressChangedEventArgs e) {
                Interlocked.Exchange(ref received, e.BytesReceived);
                Interlocked.Exchange(ref total, e.TotalBytesToReceive);
            };
            Task = client.DownloadFileTaskAsync(new Uri(url), path);
        }
        public void Dispose() { client.CancelAsync(); client.Dispose(); }
    }
}
'@
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    if ($Script:DownloadUi) {
        $Script:DownloadUi.File.Text = '下载文件：ffmpeg-8.0-full_build.zip'
        $Script:DownloadUi.Source.Text = "下载来源：$Url"
    }
    Update-FFmpegDownloadUi '正在连接下载服务器…' 0 -1
    $transfer = New-Object GpuCodecDownload.Transfer($Url, $Path)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $lastBytes = 0L; $lastProgress = 0.0
    try {
        while (-not $transfer.Task.IsCompleted) {
            Update-FFmpegDownloadUi '正在下载 FFmpeg / ffprobe…' $transfer.Received $transfer.Total
            if ($Script:FFmpegDownloadCancelled) { throw '已取消下载' }
            if ($transfer.Received -gt $lastBytes) { $lastBytes = $transfer.Received; $lastProgress = $clock.Elapsed.TotalSeconds }
            if ($clock.Elapsed.TotalSeconds -gt 1800 -or ($clock.Elapsed.TotalSeconds - $lastProgress) -gt 90) { throw '连接或下载超时，请检查网络后重试' }
            Start-Sleep -Milliseconds 100
        }
        $transfer.Task.GetAwaiter().GetResult() | Out-Null
        if ($Script:FFmpegDownloadCancelled) { throw '已取消下载' }
        Update-FFmpegDownloadUi '下载完成，正在校验组件包…' $transfer.Received $transfer.Total
    } finally {
        $transfer.Dispose()
        # 完成取消回调后才能清理下载文件。
        $cancelClock = [Diagnostics.Stopwatch]::StartNew()
        while (-not $transfer.Task.IsCompleted -and $cancelClock.Elapsed.TotalSeconds -lt 5) {
            if ($Script:DownloadUi) { [System.Windows.Forms.Application]::DoEvents() }
            Start-Sleep -Milliseconds 50
        }
    }
}

function Invoke-AutoFFmpegDownload([string]$MissingProbeFor = '') {
    $cached = Join-Path $Script:Base 'ffmpeg\bin\ffmpeg.exe'
    if ((Test-FFBinary $cached) -and (Test-FFBinary (Get-FFprobePath $cached))) { return $cached }
    Initialize-FFmpegDownloadUi
    do {
        $stage = Join-Path $Script:Base ('.ffmpeg-download-' + [guid]::NewGuid().ToString('N'))
        try {
            New-Item -ItemType Directory -Path $stage -ErrorAction Stop | Out-Null
            $archive = Join-Path $stage 'ffmpeg.zip'
            $errors = @(); $verified = $false
            if ($Script:DownloadUi) {
                $Script:DownloadUi.Retry.Visible = $false
                $Script:DownloadUi.Hint.Text = '准备完成后将自动进入测试界面。组件保存在程序目录，下次无需重复下载。'
            }
            foreach ($url in $Script:AutoFFmpegUrls) {
                try {
                    Receive-FFmpegArchive $url $archive
                    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $Script:AutoFFmpegHash) { throw '下载文件校验失败，文件不完整或不是指定的 FFmpeg 8.0 完整包' }
                    $verified = $true; break
                } catch {
                    if ($Script:FFmpegDownloadCancelled) { return $null }
                    $errors += $_.Exception.Message
                }
            }
            if (-not $verified) { throw ($errors -join '；') }
            Update-FFmpegDownloadUi '校验通过，正在解压 ffmpeg.exe 和 ffprobe.exe…'
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($archive)
            $bin = Join-Path $stage 'bin'
            New-Item -ItemType Directory -Path $bin | Out-Null
            try {
                foreach ($entry in $zip.Entries) {
                    if ($entry.FullName -match '(^|/)bin/(ffmpeg|ffprobe)\.exe$' -or $entry.Name -in @('LICENSE', 'README.txt')) {
                        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $bin $entry.Name), $true)
                    }
                }
            } finally { $zip.Dispose() }
            $exe = Join-Path $bin 'ffmpeg.exe'
            $info = Get-FFmpegVersionInfo $exe
            if (-not $info.Ok -or $info.Major -ne 8 -or $info.Minor -ne 0 -or -not (Test-FFBinary (Get-FFprobePath $exe))) { throw '组件运行或版本校验失败，需要 FFmpeg 8.0 和配套 ffprobe' }
            if ($Script:FFmpegDownloadCancelled) { return $null }
            $dest = Join-Path $Script:Base 'ffmpeg\bin'
            New-Item -ItemType Directory -Path $dest -Force | Out-Null
            Get-ChildItem -LiteralPath $bin -File | Copy-Item -Destination $dest -Force -ErrorAction Stop
            $Script:FFmpegMissing = $null
            Update-FFmpegDownloadUi '组件已就绪，正在检测显卡并打开测试界面…' $Script:DownloadReceived $Script:DownloadReceived
            return (Join-Path $dest 'ffmpeg.exe')
        } catch {
            $Script:FFmpegMissing = 'FFmpeg 下载失败：' + $_.Exception.Message
            if (-not $Script:DownloadUi) { return $null }
            Update-FFmpegDownloadUi '下载失败，请检查网络或目录写入权限后重试'
            $Script:DownloadUi.Hint.Text = $Script:FFmpegMissing
            $Script:DownloadUi.Retry.Visible = $true
            $Script:DownloadUi.Bar.Style = 'Blocks'
            $Script:DownloadUi.Bar.Value = 0
        } finally {
            $baseFull = [IO.Path]::GetFullPath($Script:Base).TrimEnd('\')
            $stageFull = [IO.Path]::GetFullPath($stage)
            if ([IO.Path]::GetDirectoryName($stageFull) -eq $baseFull -and [IO.Path]::GetFileName($stageFull) -like '.ffmpeg-download-*') {
                Remove-Item -LiteralPath $stageFull -Recurse -Force -ErrorAction SilentlyContinue
            }
            if ($Script:SoloMode) { Write-Progress -Activity '准备 FFmpeg 8.0 / ffprobe' -Completed }
        }
        $Script:FFmpegDownloadRetry = $false
        while (-not $Script:FFmpegDownloadCancelled -and -not $Script:FFmpegDownloadRetry) {
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 100
        }
    } while (-not $Script:FFmpegDownloadCancelled)
    return $null
}
