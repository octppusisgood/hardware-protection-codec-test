# 构建并校验 GpuPowerReader.dll 与全部 PowerShell 脚本
param(
    [switch]$CheckOnly,
    [string]$OutDir = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$destDir = if ($OutDir) { $OutDir } else { $root }
if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }

function Test-PsScript([string]$RelPath) {
    $full = Join-Path $root $RelPath
    if (-not (Test-Path -LiteralPath $full)) { throw "缺少脚本文件: $RelPath" }
    $bytes = [System.IO.File]::ReadAllBytes($full)
    $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    if (-not $hasBom) { throw "$RelPath 缺少 UTF-8 BOM（Windows PowerShell 5.1 需要 BOM 以避免中文解析异常）" }
    $tokens = $null; $errs = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($full, [ref]$tokens, [ref]$errs)
    if ($errs -and $errs.Count -gt 0) {
        $msg = ($errs | ForEach-Object { "第 $($_.Extent.StartLineNumber) 行: $($_.Message)" }) -join "`n"
        throw "$RelPath 存在语法错误:`n$msg"
    }
    Write-Host "[OK] $RelPath (UTF-8 BOM, 0 语法错误)"
}

foreach ($scriptFile in @('GpuCodecCompare.ps1', 'Download-FFmpeg.ps1', 'gensrc-worker.ps1', 'build.ps1')) {
    Test-PsScript $scriptFile
}

if ($CheckOnly) {
    Write-Host "仅校验模式完成。"
    exit 0
}

$cscCandidates = @(
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
)
$csc = $cscCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
if (-not $csc) {
    $cmd = Get-Command csc.exe -ErrorAction SilentlyContinue
    if ($cmd) { $csc = $cmd.Source }
}
if (-not $csc) { throw '未找到 .NET Framework csc.exe，无法编译 GpuPowerReader.dll。' }

$src = Join-Path $root 'GpuPowerReader.cs'
$out = Join-Path $destDir 'GpuPowerReader.dll'
Write-Host "使用编译器: $csc"
& $csc /nologo /target:library /optimize+ "/out:$out" "$src"
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $out)) {
    throw "编译 GpuPowerReader.dll 失败 (ExitCode=$LASTEXITCODE)；若目标文件被占用，请先关闭正在运行的测试工具窗口。"
}

Add-Type -Path $out -ErrorAction Stop
if (-not ('GpuCodecCompare.Power.Reader' -as [type])) {
    throw 'GpuPowerReader.dll 加载后未找到类型 GpuCodecCompare.Power.Reader'
}
$size = (Get-Item -LiteralPath $out).Length
Write-Host "[OK] GpuPowerReader.dll 编译并加载验证通过 ($size bytes)"
