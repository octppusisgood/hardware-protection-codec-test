$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$temp = Join-Path $env:TEMP ('codec-download-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
function Assert($value, [string]$message) { if (-not $value) { throw $message }; Write-Host "[OK] $message" }
try {
    $tokens = $null; $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'GpuCodecCompare.ps1'), [ref]$tokens, [ref]$parseErrors)
    foreach ($name in @('Test-FFBinary', 'Get-FFprobePath', 'Get-FFmpegVersionInfo')) {
        $functionAst = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
        . ([scriptblock]::Create($functionAst.Extent.Text))
    }
    . (Join-Path $root 'Download-FFmpeg.ps1')
    $Script:SoloMode = $true
    $Script:Samples = New-Object 'System.Collections.Generic.List[object]'
    $Script:CancelOnData = $false
    # 记录生产下载器报告的实际进度，不创建桌面窗口。
    function Update-FFmpegDownloadUi([string]$Status, [long]$Received = 0, [long]$Total = -1) {
        $Script:Samples.Add(@{ Received = $Received; Total = $Total })
        if ($Script:CancelOnData -and $Received -gt 0) { $Script:FFmpegDownloadCancelled = $true }
    }
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
public sealed class DownloadTestServer : IDisposable {
    readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    readonly string file;
    volatile bool running = true;
    public string Url { get; private set; }
    public DownloadTestServer(string file) {
        this.file = file; listener.Start();
        Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        new Thread(Serve) { IsBackground = true }.Start();
    }
    void Serve() {
        while (running) {
            try {
                using (TcpClient client = listener.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream()) {
                    var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, true);
                    string request = reader.ReadLine(), line;
                    while (!string.IsNullOrEmpty(line = reader.ReadLine())) { }
                    if (request.Contains("/error")) {
                        byte[] error = Encoding.ASCII.GetBytes("HTTP/1.0 404 Not Found\r\nContent-Length: 0\r\n\r\n");
                        stream.Write(error, 0, error.Length); continue;
                    }
                    using (var source = File.OpenRead(file)) {
                        string length = request.Contains("/unknown") ? "" : "Content-Length: " + source.Length + "\r\n";
                        byte[] header = Encoding.ASCII.GetBytes("HTTP/1.0 200 OK\r\n" + length + "Connection: close\r\n\r\n");
                        stream.Write(header, 0, header.Length);
                        byte[] buffer = new byte[16384]; int n;
                        while (running && (n = source.Read(buffer, 0, buffer.Length)) != 0) {
                            stream.Write(buffer, 0, n); Thread.Sleep(20);
                        }
                    }
                }
            } catch (IOException) { } catch (SocketException) { } catch (ObjectDisposedException) { }
        }
    }
    public void Dispose() { running = false; listener.Stop(); }
}
'@
    $payload = Join-Path $temp 'payload.bin'
    $bytes = New-Object byte[] 1048576
    (New-Object Random(42)).NextBytes($bytes)
    [IO.File]::WriteAllBytes($payload, $bytes)
    $server = New-Object DownloadTestServer($payload)
    $download = Join-Path $temp 'download.bin'
    Receive-FFmpegArchive ($server.Url + '/known') $download
    Assert (@($Script:Samples | Where-Object { $_.Received -gt 0 -and $_.Received -lt $_.Total }).Count -gt 0) 'Known length reports intermediate byte progress'
    Assert ($Script:Samples[$Script:Samples.Count - 1].Total -eq 1048576) 'Total size comes from the response'
    Assert ((Get-FileHash $payload).Hash -eq (Get-FileHash $download).Hash) 'Downloaded bytes match the source'

    $Script:Samples.Clear()
    Receive-FFmpegArchive ($server.Url + '/unknown') $download
    Assert (@($Script:Samples | Where-Object { $_.Received -gt 0 -and $_.Total -le 0 }).Count -gt 0) 'Unknown length reports bytes without a false percentage'
    $Script:CancelOnData = $true
    $cancelled = $false
    try { Receive-FFmpegArchive ($server.Url + '/known') $download } catch { $cancelled = $_.Exception.Message -match '已取消下载' }
    Assert $cancelled 'Cancellation stops an active transfer'
    $Script:CancelOnData = $false; $Script:FFmpegDownloadCancelled = $false
    $failed = $false
    try { Receive-FFmpegArchive ($server.Url + '/error') $download } catch { $failed = $true }
    Assert $failed 'HTTP errors are reported'

    # 最小可执行测试夹具用于验证解压、版本检查与安装，不连接外网。
    $fixture = Join-Path $temp 'fixture'
    $bin = Join-Path $fixture 'bin'
    New-Item -ItemType Directory -Path $bin | Out-Null
    Add-Type -TypeDefinition 'using System; using System.IO; using System.Reflection; public static class FixtureProgram { public static void Main() { Console.WriteLine(Path.GetFileNameWithoutExtension(Assembly.GetExecutingAssembly().Location) + " version 8.0-full_build-test"); } }' -OutputAssembly (Join-Path $bin 'ffmpeg.exe') -OutputType ConsoleApplication
    Copy-Item (Join-Path $bin 'ffmpeg.exe') (Join-Path $bin 'ffprobe.exe')
    $zipPath = Join-Path $temp 'fixture.zip'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Add-Type -AssemblyName System.IO.Compression
    $fixtureZip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in @('ffmpeg.exe', 'ffprobe.exe')) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($fixtureZip, (Join-Path $bin $name), ('ffmpeg-8.0-full_build/bin/' + $name)) | Out-Null
        }
    } finally { $fixtureZip.Dispose() }
    $server.Dispose()
    $server = New-Object DownloadTestServer($zipPath)
    $Script:Base = Join-Path $temp 'install'
    New-Item -ItemType Directory -Path $Script:Base | Out-Null
    $Script:AutoFFmpegHash = (Get-FileHash $zipPath).Hash
    $Script:AutoFFmpegUrls = @(($server.Url + '/error'), ($server.Url + '/known'))
    $installed = Invoke-AutoFFmpegDownload
    Assert ($installed -and (Test-FFBinary $installed) -and (Test-FFBinary (Get-FFprobePath $installed))) ("Fallback source installs both verified components: " + $Script:FFmpegMissing)
    $Script:AutoFFmpegUrls = @('http://127.0.0.1:1/not-needed')
    Assert ((Invoke-AutoFFmpegDownload) -eq $installed) 'Installed components are reused without network access'
    Remove-Item -LiteralPath (Get-FFprobePath $installed)
    $Script:AutoFFmpegUrls = @(($server.Url + '/known'))
    $installed = Invoke-AutoFFmpegDownload
    Assert (Test-FFBinary (Get-FFprobePath $installed)) 'Missing ffprobe is repaired'
    Remove-Item -LiteralPath (Get-FFprobePath $installed)
    $before = (Get-FileHash $installed).Hash
    $Script:AutoFFmpegHash = 'wrong-checksum'
    $invalid = Invoke-AutoFFmpegDownload
    Assert (-not $invalid -and $Script:FFmpegMissing -match '校验失败') 'Checksum failure blocks installation'
    Assert ((Get-FileHash $installed).Hash -eq $before) 'Failed download preserves existing components'
    Assert (@(Get-ChildItem -LiteralPath $Script:Base -Directory -Filter '.ffmpeg-download-*').Count -eq 0) 'Temporary download directories are cleaned'
} finally {
    if ($server) { $server.Dispose() }
    $resolved = [IO.Path]::GetFullPath($temp)
    if ([IO.Path]::GetDirectoryName($resolved) -eq [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') -and [IO.Path]::GetFileName($resolved) -like 'codec-download-test-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue
    }
}
