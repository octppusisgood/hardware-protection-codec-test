param(
    [string]$FFmpeg = "",
    [switch]$PowerProbe,
    [switch]$SelfTestSolo,
    [string]$SelfTestSoloTarget = "",
    [string[]]$SoloCodecs = @(),
    [string[]]$SoloComboList = @(),
    [string[]]$SoloResList = @(),
    [int]$SoloW = 0,
    [int]$SoloH = 0,
    [int]$SoloFps = 30,
    [int]$SoloFrames = 60,
    [int]$SoloQuality = 23,
    [string]$SoloPresetArg = "p4",
    [string]$BaseDir = "",
    [switch]$LayoutCheck,
    # AMD / 其他厂商走 D3D11VA 时, 指定 DXGI 适配器序号 (不传 = 按 PCI 厂商 ID 自动选, 再不行才用系统默认适配器)
    [int]$D3dAdapter = -1
)
$ErrorActionPreference = "Stop"
# PS7.4+ 直接跑本脚本时防止 ffmpeg 写 stderr 抛 NativeCommandError; PS5.1 无此变量, 赋值只是建个普通变量
$PSNativeCommandUseErrorActionPreference = $false
$Script:SoloCodecs = $SoloCodecs
$Script:SoloComboOverride = @($SoloComboList)
$Script:SoloResOverride = @($SoloResList)
$Script:D3dAdapter = $D3dAdapter
$Script:SoloMode = [bool]$SelfTestSolo

# 打包成 exe 时由启动器传入 exe 所在目录 (-BaseDir); 直接跑 .ps1 时用脚本所在目录。
# ps2exe 打包后 $PSScriptRoot / $PSCommandPath 均为空, 用进程 MainModule (exe 完整路径) 兜底,
# 保证 exe 无论从哪个目录启动都能定位到自己所在的文件夹 (自动下载的 ffmpeg 也落在 exe 旁边)。
$Script:Base = $PSScriptRoot
if (-not $Script:Base) {
    try {
        $exePath = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
        if ($exePath) { $Script:Base = Split-Path -Parent $exePath }
    } catch { }
}
if ($BaseDir) { try { $Script:Base = (Resolve-Path -LiteralPath $BaseDir -ErrorAction Stop).Path } catch { } }
if (-not $Script:Base) { $Script:Base = (Get-Location).Path }

# FFmpeg / ffprobe 路径与版本校验工具:
#   便携版优先用 exe/脚本目录里自带的完整 ffmpeg.exe + ffprobe.exe (锁定 8.0 发行版),
#   没有才退回 -FFmpeg 参数显式指定的路径, 再没有就找 PATH
function Get-FFprobePath([string]$ffPath) {
    if (-not $ffPath) { return '' }
    try {
        $dir = Split-Path -Parent $ffPath
        if ($dir) { return (Join-Path $dir 'ffprobe.exe') }
    } catch { }
    return ''
}
function Test-FFBinary([string]$exePath) {
    if (-not $exePath -or -not (Test-Path -LiteralPath $exePath)) { return $false }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $null = & $exePath -hide_banner -version 2>$null
        return ($LASTEXITCODE -eq 0)
    } catch { return $false } finally { $ErrorActionPreference = $old }
}
function Get-FFmpegVersionInfo([string]$ffPath) {
    $res = @{ Ok = $false; Raw = ''; Short = ''; Major = -1; Minor = -1; IsGit = $false }
    if (-not $ffPath -or -not (Test-Path -LiteralPath $ffPath)) { return $res }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $lines = @(& $ffPath -hide_banner -version 2>$null)
        if ($LASTEXITCODE -ne 0 -or -not $lines.Count) { return $res }
        $first = ([string]$lines[0]).Trim()
        if ($first -match '(?i)^ffmpeg\s+version\s+(\S+)') {
            $raw = $Matches[1]
            $res.Ok = $true
            $res.Raw = $raw
            if ($raw -match '(?i)^n?(\d+)\.(\d+)') {
                $res.Major = [int]$Matches[1]
                $res.Minor = [int]$Matches[2]
                $res.Short = "$($res.Major).$($res.Minor)"
            } else {
                $res.Short = $raw
                if ($raw -match '(?i)^N-\d+|git') { $res.IsGit = $true }
            }
        }
    } catch { } finally { $ErrorActionPreference = $old }
    return $res
}

$Script:FfFrom = ''
$Script:FFprobe = ''
$Script:FFmpegOk = $false
$Script:FFprobeOk = $false
$Script:FFmpegMissing = $null
$Script:FFmpegVersionWarn = ''
$Script:FfVersionText = '未知'
$Script:FfVersionInfo = $null
$partialFf = ''; $partialFrom = ''

foreach ($c in @((Join-Path $Script:Base 'ffmpeg.exe'),
                 (Join-Path $Script:Base 'ffmpeg\bin\ffmpeg.exe'),
                 (Join-Path $Script:Base 'bin\ffmpeg.exe'),
                 (Join-Path $Script:Base 'tools\ffmpeg\bin\ffmpeg.exe'))) {
    if (Test-Path -LiteralPath $c) {
        $fpCand = Get-FFprobePath $c
        if (Test-FFBinary $fpCand) {
            $FFmpeg = $c; $Script:FFprobe = $fpCand; $Script:FFprobeOk = $true; $Script:FfFrom = '程序目录'; break
        } elseif (-not $partialFf) {
            $partialFf = $c; $partialFrom = '程序目录'
        }
    }
}
if (-not $Script:FfFrom -and -not $partialFf) {
    if ($FFmpeg -and (Test-Path -LiteralPath $FFmpeg)) {
        $fpCand = Get-FFprobePath $FFmpeg
        if (Test-FFBinary $fpCand) {
            $Script:FFprobe = $fpCand; $Script:FFprobeOk = $true; $Script:FfFrom = '指定路径'
        } else {
            $partialFf = $FFmpeg; $partialFrom = '指定路径'
        }
    } else {
        $gff = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
        if ($gff) {
            $fpCand = Get-FFprobePath $gff.Source
            if (Test-FFBinary $fpCand) {
                $FFmpeg = $gff.Source; $Script:FFprobe = $fpCand; $Script:FFprobeOk = $true; $Script:FfFrom = 'PATH'
            } else {
                $partialFf = $gff.Source; $partialFrom = 'PATH'
            }
        }
    }
}

# =====================================================================
#  ffmpeg 8.0 自动获取 (锁定 8.0 GPL full 发行包, 同时补齐 ffmpeg.exe + ffprobe.exe)
# =====================================================================
$Script:AutoFFmpegUrls = @(
    'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n8.0-latest-win64-gpl-8.0.zip',
    'https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-8.0.1-full_build.7z',
    'https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-8.0-full_build.7z'
)
# 可用环境变量 AUTO_FFMPEG_URL 覆盖下载源 (分号分隔多个 URL; 供测试/内网镜像使用)
if ($env:AUTO_FFMPEG_URL) { $Script:AutoFFmpegUrls = @($env:AUTO_FFMPEG_URL -split ';' | Where-Object { $_ }) }

function Test-ConfirmAutoDownload([string]$MissingProbeFor = '') {
    # CLI 模式直接下载 (缺少 ffprobe 时的 CLI 场景在调用侧快速报错, 不走到这里); GUI 模式弹确认框
    if ($Script:SoloMode) { return $true }
    try { Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue } catch { return $true }
    $prompt = if ($MissingProbeFor) {
        "检测到 ffmpeg.exe，但同目录缺少可执行的 ffprobe.exe：`n$MissingProbeFor`n`n缺少 ffprobe.exe 会导致像素格式校验与素材生成全部失败（误判为不支持）。`n是否自动下载完整的 FFmpeg 8.0 发行包（含 ffmpeg.exe + ffprobe.exe，约 100-180 MB）到程序目录 ffmpeg\bin？"
    } else {
        "未检测到 FFmpeg 8.0。`n`n是否自动下载 FFmpeg 8.0 完整发行包（含 ffmpeg.exe + ffprobe.exe，约 100-180 MB，视网络情况可能需要几分钟）并解压到程序目录 ffmpeg\bin？`n`n下载失败时可手动下载 FFmpeg 8.0（请勿使用 9.x），将 ffmpeg.exe 与 ffprobe.exe 一并放入程序目录 ffmpeg\bin。"
    }
    $r = [System.Windows.Forms.MessageBox]::Show(
        $prompt,
        '硬件保护协会编解码测试', [System.Windows.Forms.MessageBoxButtons]::YesNo,
        [System.Windows.Forms.MessageBoxIcon]::Question)
    return ($r -eq 'Yes')
}

function Invoke-AutoFFmpegDownload([string]$MissingProbeFor = '') {
    # 已有缓存: 必须同时验证 ffmpeg.exe 与 ffprobe.exe 都可执行才复用
    $cachedFf = Join-Path $Script:Base 'ffmpeg\bin\ffmpeg.exe'
    $cachedFp = Join-Path $Script:Base 'ffmpeg\bin\ffprobe.exe'
    if ((Test-FFBinary $cachedFf) -and (Test-FFBinary $cachedFp)) {
        return $cachedFf
    }
    if (-not (Test-ConfirmAutoDownload $MissingProbeFor)) {
        $Script:FFmpegMissing = if ($MissingProbeFor) {
            "检测到 ffmpeg.exe ($MissingProbeFor)，但同目录缺少可执行的 ffprobe.exe（已取消自动补齐）。请将配套的 ffprobe.exe 放入同一目录，或将完整 FFmpeg 8.0 放入程序目录 ffmpeg\bin。"
        } else {
            '已取消自动下载 FFmpeg 8.0（程序目录须同时包含 ffmpeg.exe 与 ffprobe.exe）'
        }
        return $null
    }
    $dlRoot = Join-Path $env:TEMP 'gpu-codec-compare'
    $dlFile = Join-Path $dlRoot 'ffmpeg-auto-dl.bin'
    New-Item -ItemType Directory -Force -Path $dlRoot | Out-Null
    $ProgressPreference = 'SilentlyContinue'
    $got = $false
    foreach ($u in $Script:AutoFFmpegUrls) {
        Remove-Item -LiteralPath $dlFile -Force -ErrorAction SilentlyContinue
        try {
            Invoke-WebRequest -Uri $u -OutFile $dlFile -UseBasicParsing -TimeoutSec 1800 -UserAgent 'Mozilla/5.0' -ErrorAction Stop
            if ((Get-Item -LiteralPath $dlFile).Length -gt 10MB) { $got = $true; break }
        } catch { }
    }
    if (-not $got) { $Script:FFmpegMissing = '自动下载 FFmpeg 8.0 失败: 所有下载源均不可用 (请手动下载 FFmpeg 8.0 完整包，将 ffmpeg.exe 与 ffprobe.exe 放入程序目录 ffmpeg\bin)'; return $null }
    # 识别格式: PK = zip (Expand-Archive); 7z 魔数 37 7A BC (用 Win10+ 自带 tar.exe 解)
    $isZip = $false; $is7z = $false
    try {
        $fs = [IO.File]::OpenRead($dlFile)
        $head = New-Object byte[] 6; [void]$fs.Read($head, 0, 6); $fs.Close()
        if ($head[0] -eq 0x50 -and $head[1] -eq 0x4B) { $isZip = $true }
        if ($head[0] -eq 0x37 -and $head[1] -eq 0x7A -and $head[2] -eq 0xBC) { $is7z = $true }
    } catch { }
    $dest = Join-Path $Script:Base 'ffmpeg'
    Remove-Item -LiteralPath $dest -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    $ok = $false
    if ($isZip) {
        # Expand-Archive 按扩展名判断格式, 需先复制成 .zip
        $zipPath = Join-Path $dlRoot 'ffmpeg-auto-dl.zip'
        try { Copy-Item -LiteralPath $dlFile -Destination $zipPath -Force } catch { }
        try { Expand-Archive -Path $zipPath -DestinationPath $dest -Force; $ok = $true } catch { $ok = $false }
        Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
    } elseif ($is7z) {
        try { & tar.exe -xf $dlFile -C $dest 2>$null; if ($LASTEXITCODE -eq 0) { $ok = $true } } catch { $ok = $false }
    }
    Remove-Item -LiteralPath $dlFile -Force -ErrorAction SilentlyContinue
    if (-not $ok) { $Script:FFmpegMissing = '自动下载完成但解压失败 (请手动解压 FFmpeg 8.0 并将 ffmpeg.exe 与 ffprobe.exe 放入程序目录 ffmpeg\bin)'; return $null }
    # 定位 ffmpeg.exe 与 ffprobe.exe (解压包通常 1-2 层目录), 统一挪到 ffmpeg\bin\
    $found = Get-ChildItem -Path $dest -Recurse -Filter 'ffmpeg.exe' -File -ErrorAction SilentlyContinue | Where-Object { $_.FullName -notmatch '\\ffplay' } | Select-Object -First 1
    if (-not $found) { $Script:FFmpegMissing = '自动下载的包内未找到 ffmpeg.exe (请手动放入程序目录 ffmpeg\bin)'; return $null }
    $binDir = Join-Path $dest 'bin'
    New-Item -ItemType Directory -Force -Path $binDir | Out-Null
    if ($found.DirectoryName -ne $binDir) {
        $fp = Get-ChildItem -Path $found.DirectoryName -Filter 'ffprobe.exe' -File -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $fp) { $fp = Get-ChildItem -Path $dest -Recurse -Filter 'ffprobe.exe' -File -ErrorAction SilentlyContinue | Select-Object -First 1 }
        if ($fp) { try { Move-Item -LiteralPath $fp.FullName -Destination (Join-Path $binDir 'ffprobe.exe') -Force } catch { } }
        try { Move-Item -LiteralPath $found.FullName -Destination (Join-Path $binDir 'ffmpeg.exe') -Force } catch { $Script:FFmpegMissing = '自动下载完成但移动 ffmpeg.exe 失败'; return $null }
    }
    $exePath = Join-Path $binDir 'ffmpeg.exe'
    $probePath = Join-Path $binDir 'ffprobe.exe'
    if (-not (Test-FFBinary $exePath)) { $Script:FFmpegMissing = '自动下载的 ffmpeg.exe 无法运行 (版本校验失败)'; return $null }
    if (-not (Test-FFBinary $probePath)) { $Script:FFmpegMissing = '自动下载的包内缺少可执行的 ffprobe.exe (请手动下载 FFmpeg 8.0 完整包放入程序目录 ffmpeg\bin)'; return $null }
    return $exePath
}

# 缺失 ffmpeg.exe 或同目录缺失可执行 ffprobe.exe 时的自动补齐 / 显式拦截
if (-not $Script:FfFrom) {
    if ($partialFf) {
        $FFmpeg = $partialFf
        $Script:FfFrom = $partialFrom
        $Script:FFprobe = Get-FFprobePath $partialFf
        $Script:FFprobeOk = $false
        if (-not $Script:SoloMode -and -not $PowerProbe -and -not $LayoutCheck) {
            $Script:AutoDl = Invoke-AutoFFmpegDownload -MissingProbeFor $partialFf
            if ($Script:AutoDl) {
                $FFmpeg = $Script:AutoDl
                $Script:FFprobe = Get-FFprobePath $FFmpeg
                $Script:FFprobeOk = $true
                $Script:FfFrom = '自动下载 (补齐 ffprobe)'
                $Script:FFmpegMissing = $null
            }
        } else {
            $Script:FFmpegMissing = "检测到 ffmpeg.exe ($partialFf)，但同目录缺少可执行的 ffprobe.exe（$($Script:FFprobe)）。缺少 ffprobe.exe 会导致编码像素校验与素材生成全部失败，请将同版本 ffprobe.exe 放入同一目录或使用完整的 FFmpeg 8.0 发行包。"
        }
    } elseif (-not $PowerProbe -and -not $LayoutCheck) {
        $Script:AutoDl = Invoke-AutoFFmpegDownload
        if ($Script:AutoDl) {
            $FFmpeg = $Script:AutoDl
            $Script:FFprobe = Get-FFprobePath $FFmpeg
            $Script:FFprobeOk = $true
            $Script:FfFrom = '自动下载'
        }
    }
}

# 启动时校验 FFmpeg 可执行性与主版本号 (锁定 8.0 兼容性检查, 检测到 9.x 明确告警)
if ($FFmpeg -and (Test-Path -LiteralPath $FFmpeg)) {
    $Script:FfVersionInfo = Get-FFmpegVersionInfo $FFmpeg
    if ($Script:FfVersionInfo.Ok) {
        $Script:FFmpegOk = $true
        $Script:FfVersionText = $Script:FfVersionInfo.Raw
        if ($Script:FfVersionInfo.Major -ge 9) {
            $Script:FFmpegVersionWarn = "检测到当前 FFmpeg 版本为 $($Script:FfVersionInfo.Short)（$($Script:FfVersionInfo.Raw)，来源: $($Script:FfFrom)），本工具要求 FFmpeg 8.0。FFmpeg 9.x 需要更高版本显卡驱动，在旧版 NVIDIA 驱动等环境下会导致 NVENC/NVDEC 全部误判为『不支持』！建议将 FFmpeg 8.0 完整包（ffmpeg.exe 与 ffprobe.exe）放入程序目录 ffmpeg\bin。"
        } elseif ($Script:FfVersionInfo.IsGit) {
            $Script:FFmpegVersionWarn = "检测到当前 FFmpeg 为 Git 开发版（$($Script:FfVersionInfo.Raw)，来源: $($Script:FfFrom)），并非固定 8.0 发行版，在旧版驱动上可能存在编解码接口兼容风险。建议改用 FFmpeg 8.0 发行版。"
        } elseif ($Script:FfVersionInfo.Major -gt 0 -and $Script:FfVersionInfo.Major -lt 8) {
            $Script:FFmpegVersionWarn = "检测到当前 FFmpeg 版本为 $($Script:FfVersionInfo.Short)（低于推荐的 8.0），部分硬件编解码器与参数（如 AMF/AV1/VVC）可能异常，建议升级至 FFmpeg 8.0。"
        }
    } else {
        $Script:FFmpegOk = $false
        if (-not $Script:FFmpegMissing) {
            $Script:FFmpegMissing = "检测到 ffmpeg.exe ($FFmpeg)，但无法正常执行 -version 校验，请检查文件完整性或替换为 FFmpeg 8.0 64 位完整包。"
        }
    }
}

# =====================================================================
#  启动自检: 探测本机实际使用的是什么显卡 (不要写死 5070 / B580)
#  NVIDIA -> nvidia-smi --query-gpu=name (能列出来 = 驱动可用)
#  Intel  -> PnP/WMI 取名字 + ffmpeg -init_hw_device qsv 功能探测 (有卡但驱动坏了要能识别)
# =====================================================================
function Get-GpuShortName([string]$n) {
    if (-not $n) { return '' }
    $s = $n -replace '(?i)NVIDIA\s+GeForce\s+', 'NVIDIA '
    $s = $s -replace '\((R|TM)\)', ''
    $s = $s -replace '(?i)\s+Graphics\b', ''
    $s = $s -replace '\s{2,}', ' '
    return $s.Trim()
}
function Get-SafeLabel([string]$n) {
    if (-not $n) { return 'GPU' }
    $s = $n -replace '[\\/:*?"<>|\r\n\t]+', ' '
    $s = $s -replace '\s{2,}', ' '
    return $s.Trim()
}
function Get-NvGpuInfoList {
    $items = @()
    try {
        $o = & nvidia-smi --query-gpu=index,pci.bus,pci.device,name --format=csv,noheader,nounits 2>$null
        foreach ($ln in @($o)) {
            $s = ([string]$ln).Trim()
            if (-not $s) { continue }
            $p = @($s -split ',\s*', 4)
            if ($p.Count -ge 4) {
                $idx = -1; $bus = -1; $dev = -1
                [void][int]::TryParse($p[0].Trim(), [ref]$idx)
                try { $bus = [Convert]::ToInt32(($p[1].Trim() -replace '^0x',''), 16) } catch { }
                try { $dev = [Convert]::ToInt32(($p[2].Trim() -replace '^0x',''), 16) } catch { }
                if ($idx -ge 0) {
                    $items += [pscustomobject]@{ Index = $idx; Bus = $bus; Slot = $dev; Name = $p[3].Trim() }
                }
            }
        }
    } catch { }
    if (-not $items.Count) {
        try {
            $o2 = & nvidia-smi --query-gpu=name --format=csv,noheader 2>$null
            $idx2 = 0
            foreach ($ln2 in @($o2)) {
                $nm2 = ([string]$ln2).Trim()
                if ($nm2) { $items += [pscustomobject]@{ Index = $idx2; Bus = -1; Slot = -1; Name = $nm2 }; $idx2++ }
            }
        } catch { }
    }
    return $items
}
function Get-PnpPciLocation([string]$pnp) {
    $loc = @{ Pnp = $pnp; Bus = -1; Slot = -1; Function = -1 }
    if (-not $pnp) { return $loc }
    try {
        $props = @(Get-PnpDeviceProperty -InstanceId $pnp -KeyName DEVPKEY_Device_BusNumber,DEVPKEY_Device_Address -ErrorAction Stop)
        $bus = $props | Where-Object { $_.KeyName -eq 'DEVPKEY_Device_BusNumber' } | Select-Object -First 1
        $address = $props | Where-Object { $_.KeyName -eq 'DEVPKEY_Device_Address' } | Select-Object -First 1
        if ($null -ne $bus.Data -and $null -ne $address.Data) {
            $loc.Bus = [int]$bus.Data
            $loc.Slot = [int](([uint32]$address.Data -shr 16) -band 0xffff)
            $loc.Function = [int]([uint32]$address.Data -band 0xffff)
        }
    } catch { }
    return $loc
}
# ---- PCI 厂商 ID (PNPDeviceID 里的 VEN_xxxx) -> 内部厂商 key; 认不出来就按名字关键字猜, 再不行 = other ----
$Script:VendorByVen = @{
    '10DE' = 'nv'      # NVIDIA
    '1002' = 'amd'     # AMD / ATI (含 APU 核显)
    '1022' = 'amd'     # AMD
    '8086' = 'intel'   # Intel (核显 / Arc 独显)
    '1ED5' = 'meta'    # 摩尔线程 Moore Threads
    '1ED2' = 'meta'    # 摩尔线程 (旧 ID)
}
$Script:VendorLabel = @{ nv = 'NVIDIA'; amd = 'AMD'; intel = 'Intel'; meta = '摩尔线程'; other = '未识别厂商'; sw = 'CPU 软件' }

function Get-GpuVendor([string]$pnp, [string]$name) {
    if ($pnp -match '(?i)VEN_([0-9A-F]{4})') {
        $ven = $Matches[1].ToUpper()
        if ($Script:VendorByVen.ContainsKey($ven)) { return [string]$Script:VendorByVen[$ven] }
    }
    if ($name -match '(?i)\b(nvidia|geforce|quadro|tesla|rtx|gtx)\b') { return 'nv' }
    if ($name -match '(?i)\b(amd|radeon|ati|firepro)\b')             { return 'amd' }
    if ($name -match '(?i)\b(intel|iris|arc)\b')                     { return 'intel' }
    if ($name -match '(?i)(moore\s*thread|mthreads|mtt\s|摩尔线程)')  { return 'meta' }
    return 'other'
}
# 虚拟显示 / 基本显示 / 带外管理 (BMC) / 虚拟机显卡: 出现在设备管理器里但没法当硬件编解码被测
function Test-VirtualDisplay([string]$pnp, [string]$name) {
    if ($pnp -match '(?i)VEN_(1414|1A03|1234|80EE|15AD|1AF4|1B36)') { return $true }
    if ($name -match '(?i)(virtual|基本显示|basic (display|render)|remote display|indirect display|displaylink|usb display|spacedesk|gameviewer|idd\b)') { return $true }
    return $false
}
# WMI Win32_VideoController.AdapterRAM 是 UInt32, 显存 >4GB 会回绕出错;
# 优先从注册表 HardwareInformation.qwMemorySize (UInt64) 按 PNPDeviceID 前缀匹配取真实显存。
function Get-RegVram([string]$pnp) {
    if (-not $pnp) { return $null }
    $cls = 'HKLM:\SYSTEM\ControlSet001\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}'
    try {
        foreach ($sub in @(Get-ChildItem -LiteralPath $cls -ErrorAction SilentlyContinue)) {
            $mp = [string](Get-ItemProperty -LiteralPath $sub.PSPath -Name 'MatchingDeviceId' -ErrorAction SilentlyContinue).MatchingDeviceId
            if (-not $mp) { continue }
            if ($pnp -notmatch ("(?i)^" + [regex]::Escape($mp))) { continue }
            $q = (Get-ItemProperty -LiteralPath $sub.PSPath -Name 'HardwareInformation.qwMemorySize' -ErrorAction SilentlyContinue).'HardwareInformation.qwMemorySize'
            if ($q) { return [int64]$q }
        }
    } catch { }
    return $null
}
# 加载内置功耗与 DXGI/D3DKMT 模块: 若缺少 GpuPowerReader.dll 但同目录存在 GpuPowerReader.cs, 自动编译并加载
$Script:PowerAutoBuilt = $false
$Script:PowerAutoBuildNote = ''
function Initialize-GpuPowerReaderType {
    if ('GpuCodecCompare.Power.Reader' -as [type]) { return $true }
    $dllPath = Join-Path $Script:Base 'GpuPowerReader.dll'
    $csPath  = Join-Path $Script:Base 'GpuPowerReader.cs'
    if (Test-Path -LiteralPath $dllPath) {
        Add-Type -Path $dllPath -ErrorAction Stop
        return [bool]('GpuCodecCompare.Power.Reader' -as [type])
    }
    if (Test-Path -LiteralPath $csPath) {
        $builtToDisk = $false
        try {
            Add-Type -Path $csPath -OutputAssembly $dllPath -ErrorAction Stop
            if (Test-Path -LiteralPath $dllPath) {
                Add-Type -Path $dllPath -ErrorAction Stop
                $builtToDisk = $true
            }
        } catch {
            try { Remove-Item -LiteralPath $dllPath -Force -ErrorAction SilentlyContinue } catch { }
        }
        if (-not ('GpuCodecCompare.Power.Reader' -as [type])) {
            Add-Type -Path $csPath -ErrorAction Stop
        }
        $Script:PowerAutoBuilt = $true
        $Script:PowerAutoBuildNote = if ($builtToDisk) { "已从 GpuPowerReader.cs 自动编译并加载 GpuPowerReader.dll" } else { "已从 GpuPowerReader.cs 内存动态编译加载（目录只读）" }
        return [bool]('GpuCodecCompare.Power.Reader' -as [type])
    }
    throw "未找到 $dllPath（且同目录缺少 GpuPowerReader.cs 无法自动编译）"
}

# 枚举在位的显示适配器。PnP 能列出驱动没起来的卡, WMI 只列驱动正常的; 两边并起来按名字去重。
# PnP Status 不是 OK 的 = 换卡后残留的幽灵设备 (未在位), 不计入测试对象, 只在自检里提示。
function Get-GpuAdapters {
    $list = New-Object System.Collections.ArrayList
    $ghosts = @()
    $pnpList = @()
    try { $pnpList = @(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue) } catch { }
    foreach ($d in $pnpList) {
        $nm = [string]$d.FriendlyName
        if (-not $nm) { continue }
        if ($d.Status -ne 'OK') { $ghosts += $nm; continue }
        $ploc = Get-PnpPciLocation ([string]$d.InstanceId)
        [void]$list.Add([pscustomobject]@{
            Name = $nm; Pnp = [string]$d.InstanceId; Vram = [int64]0; Driver = ''; Src = 'PnP'
            DxgiIndex = -1; Bus = $ploc.Bus; Slot = $ploc.Slot; Fn = $ploc.Function; VendorHint = ''
        })
    }
    $cimList = @()
    try { $cimList = @(Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue) } catch { }
    foreach ($v in $cimList) {
        $nm = [string]$v.Name
        if (-not $nm) { continue }
        $vram = Get-RegVram ([string]$v.PNPDeviceID)
        if ($null -eq $vram) {
            $vram = [int64]$v.AdapterRAM
            if ($vram -lt 0) { $vram += 4294967296 }    # AdapterRAM 被解释成有符号 int32 负数时还原
        }
        $hit = $null
        foreach ($it in $list) { if ($it.Name -eq $nm) { $hit = $it; break } }
        if ($hit) {
            if (-not $hit.Pnp) { $hit.Pnp = [string]$v.PNPDeviceID }
            $hit.Vram = $vram
            $hit.Driver = [string]$v.DriverVersion
        } else {
            $cloc = Get-PnpPciLocation ([string]$v.PNPDeviceID)
            [void]$list.Add([pscustomobject]@{
                Name = $nm; Pnp = [string]$v.PNPDeviceID; Vram = $vram; Driver = [string]$v.DriverVersion; Src = 'WMI'
                DxgiIndex = -1; Bus = $cloc.Bus; Slot = $cloc.Slot; Fn = $cloc.Function; VendorHint = ''
            })
        }
    }
    # DXGI + D3DKMT 底层适配器枚举兜底与精确补全: 即使精简版系统禁用/损坏 WMI/CIM 服务, 仍能 100% 识别显卡及精确 PCI/DXGI 索引
    try {
        [void](Initialize-GpuPowerReaderType)
        if ('GpuCodecCompare.Power.Reader' -as [type]) {
            foreach ($dx in @([GpuCodecCompare.Power.Reader]::ListDxgiAdapters())) {
                if (-not $dx -or -not $dx.Name) { continue }
                $hitDx = $null
                foreach ($it in $list) {
                    if ($dx.Bus -ge 0 -and $it.Bus -ge 0 -and $dx.Bus -eq $it.Bus -and $dx.Slot -eq $it.Slot -and $dx.Function -eq $it.Fn) { $hitDx = $it; break }
                    if ($it.Name -eq $dx.Name -and $it.DxgiIndex -lt 0) { $hitDx = $it; break }
                }
                if ($hitDx) {
                    $hitDx.DxgiIndex = [int]$dx.Index
                    if ($hitDx.Bus -lt 0 -and $dx.Bus -ge 0) { $hitDx.Bus = [int]$dx.Bus; $hitDx.Slot = [int]$dx.Slot; $hitDx.Fn = [int]$dx.Function }
                    if ($hitDx.Vram -le 0 -and $dx.VideoMemory -gt 0) { $hitDx.Vram = [int64]$dx.VideoMemory }
                    if (-not $hitDx.VendorHint -and $dx.Vendor) { $hitDx.VendorHint = [string]$dx.Vendor }
                } else {
                    [void]$list.Add([pscustomobject]@{
                        Name = [string]$dx.Name; Pnp = ''; Vram = [int64]$dx.VideoMemory; Driver = ''; Src = 'DXGI'
                        DxgiIndex = [int]$dx.Index; Bus = [int]$dx.Bus; Slot = [int]$dx.Slot; Fn = [int]$dx.Function; VendorHint = [string]$dx.Vendor
                    })
                }
            }
        }
    } catch { }
    $gpus = @(); $skip = @()
    foreach ($a in $list) {
        if (Test-VirtualDisplay $a.Pnp $a.Name) { $skip += "$($a.Name)  (虚拟/基本显示适配器, 不参与测试)"; continue }
        $vdr = if ($a.VendorHint -and $a.VendorHint -ne 'other') { [string]$a.VendorHint } else { Get-GpuVendor $a.Pnp $a.Name }
        $gpus += [pscustomobject]@{
            Name = $a.Name; Pnp = $a.Pnp; Vram = $a.Vram; Driver = $a.Driver; Src = $a.Src
            Vendor = $vdr; DxgiIndex = $a.DxgiIndex; Bus = $a.Bus; Slot = $a.Slot; Fn = $a.Fn
        }
    }
    return @{ Gpus = @($gpus); Skip = @($skip); Ghosts = @($ghosts) }
}
# 通用 ffmpeg 硬件初始化探测 (64x64 / 1 帧, 只看能不能起来)
function Test-HwProbe([string]$ff, [string[]]$ProbeArgs) {
    if (-not $ff -or -not (Test-Path -LiteralPath $ff)) { return $false }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'      # ffmpeg 失败时会往 stderr 写, 别让它变成终止错误
    try {
        $null = & $ff -hide_banner -loglevel error @ProbeArgs -f lavfi -i "testsrc2=s=64x64:d=0.04" -f null - 2>&1
        return ($LASTEXITCODE -eq 0)
    } catch { return $false } finally { $ErrorActionPreference = $old }
}
function Test-IntelQsv([string]$ff) { return (Test-HwProbe $ff @('-init_hw_device', 'qsv')) }
function Test-D3d11([string]$ff)    { return (Test-HwProbe $ff @('-init_hw_device', 'd3d11va')) }
# AMD AMF 编码器能不能初始化 (Adrenalin 驱动自带 AMF 运行时)
function Test-AmfEnc([string]$ff) {
    if (-not $ff -or -not (Test-Path -LiteralPath $ff)) { return $false }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $null = & $ff -hide_banner -loglevel error -f lavfi -i "testsrc2=s=64x64:d=0.04" -frames:v 1 -c:v h264_amf -f null - 2>&1
        return ($LASTEXITCODE -eq 0)
    } catch { return $false } finally { $ErrorActionPreference = $old }
}

# =====================================================================
#  组装测试对象: 每张在位显卡 (名字来自检测结果, 不写死型号) + CPU 软件对照
#  key 规则: 每个厂商第一个用厂商 key (nv/amd/intel/meta/other), 同厂商第二张起加序号 (amd2…)
#  旧代码里的 'nv' / 'in' 语义保留 = 第一张 NVIDIA / 第一张 Intel (无则 HasNv/HasIn = false)
# =====================================================================
$Script:GpuScan     = Get-GpuAdapters
$Script:GpuNvInfos  = @(Get-NvGpuInfoList)
$Script:GpuNvNames  = @($Script:GpuNvInfos | ForEach-Object { $_.Name })
$Script:HasNvDriver = ($Script:GpuNvInfos.Count -gt 0)     # nvidia-smi 能列出 = NVIDIA 驱动可用
$Script:Targets     = @()
$Script:TargetByKey = @{}
$Script:NameOf      = @{}
$Script:SkipNote    = @($Script:GpuScan.Skip)
$Script:GhostNote   = @($Script:GpuScan.Ghosts)

$cands = @()
foreach ($g in $Script:GpuScan.Gpus) { $cands += $g }
foreach ($ni in $Script:GpuNvInfos) {
    $dup = $false
    foreach ($g in $Script:GpuScan.Gpus) {
        if ($ni.Bus -ge 0 -and $g.Bus -ge 0 -and $ni.Bus -eq $g.Bus -and $ni.Slot -eq $g.Slot) { $dup = $true; break }
        if ((Get-GpuShortName $g.Name) -eq (Get-GpuShortName $ni.Name)) { $dup = $true; break }
    }
    if (-not $dup) { $cands += [pscustomobject]@{ Name = [string]$ni.Name; Pnp = ''; Vram = [int64]0; Driver = ''; Src = 'nvidia-smi'; Vendor = 'nv'; DxgiIndex = -1; Bus = $ni.Bus; Slot = $ni.Slot; Fn = 0 } }
}
$used = @{}
$usedSmi = @{}
foreach ($g in $cands) {
    $vend = [string]$g.Vendor
    $key  = $vend
    if ($used.ContainsKey($key)) { $n = 2; while ($used.ContainsKey("$vend$n")) { $n++ }; $key = "$vend$n" }
    $used[$key] = $true
    $full  = [string]$g.Name
    $short = Get-GpuShortName $full
    $pciLoc = if ($null -ne $g.Bus -and $g.Bus -ge 0) { @{ Bus = [int]$g.Bus; Slot = [int]$g.Slot; Function = [int]$g.Fn } } else { Get-PnpPciLocation ([string]$g.Pnp) }
    $initDxgi = if ($null -ne $g.DxgiIndex) { [int]$g.DxgiIndex } else { -1 }
    $usable = $true; $note = ''; $d3d = $false; $amf = $false; $smi = -1
    if ($vend -eq 'nv') {
        $usable = $Script:HasNvDriver
        foreach ($ni in $Script:GpuNvInfos) {
            if ($ni.Bus -ge 0 -and $pciLoc.Bus -ge 0 -and $ni.Bus -eq $pciLoc.Bus -and $ni.Slot -eq $pciLoc.Slot) {
                $smi = $ni.Index; $usedSmi[$smi] = $true; break
            }
        }
        if ($smi -lt 0) {
            foreach ($ni in $Script:GpuNvInfos) {
                if (-not $usedSmi.ContainsKey($ni.Index) -and (Get-GpuShortName $ni.Name) -eq $short) {
                    $smi = $ni.Index; $usedSmi[$smi] = $true; break
                }
            }
        }
        if (-not $usable) { $note = '检测到 NVIDIA 显卡, 但 nvidia-smi 不可用 (驱动未安装/异常)' }
        elseif ($smi -lt 0 -and $Script:GpuNvInfos.Count -gt 1) { $note = "nvidia-smi 里有 $($Script:GpuNvInfos.Count) 张卡但没匹配到本卡索引, 功耗/指定卡可能不准" }
    } elseif ($vend -eq 'intel') {
        $usable = (Test-IntelQsv $FFmpeg)
        if (-not $usable) { $note = '检测到显卡, 但 QSV 初始化失败: 驱动/连接异常 (默认不勾选, 仍要测可手动勾选)' }
    } elseif ($vend -eq 'amd') {
        $d3d = (Test-D3d11 $FFmpeg); $amf = (Test-AmfEnc $FFmpeg)
        $usable = ($d3d -or $amf)
        if (-not $usable) { $note = '检测到显卡, 但 D3D11VA / AMF 都初始化失败: 驱动异常 (默认不勾选, 仍要测可手动勾选)' }
        elseif (-not $amf) { $note = 'D3D11VA 解码可用; AMF 编码器初始化失败 (编码行会判不支持)' }
    } else {
        $d3d = (Test-D3d11 $FFmpeg)
        $usable = $d3d
        if (-not $usable) { $note = '检测到显卡, 但 D3D11VA 初始化失败: 无 ffmpeg 硬件编解码通路 (仍要测可手动勾选)' }
        else { $note = '通用 D3D11VA 解码 (该厂商无 ffmpeg 硬件编码器, 编码行判不支持)' }
    }
    $t = [pscustomobject]@{
        Key = $key; Vendor = $vend; VendorLabel = [string]$Script:VendorLabel[$vend]; Full = $full; Short = $short
        Driver = [string]$g.Driver; Kind = 'gpu'; Usable = $usable; Note = $note
        D3d = $d3d; Amf = $amf; SmiIndex = $smi; DxgiIndex = $initDxgi; Src = [string]$g.Src; Pnp = [string]$g.Pnp
        PciBus = $pciLoc.Bus; PciSlot = $pciLoc.Slot; PciFn = $pciLoc.Function
    }
    $Script:Targets += $t
    $Script:TargetByKey[$key] = $t
    $Script:NameOf[$key] = (Get-SafeLabel $short)
}
$Script:GpuSw = 'CPU 软件'
$swT = [pscustomobject]@{
    Key = 'sw'; Vendor = 'sw'; VendorLabel = 'CPU 软件'; Full = $Script:GpuSw; Short = $Script:GpuSw
    Driver = ''; Kind = 'sw'; Usable = $true; Note = ''; D3d = $false; Amf = $false; SmiIndex = -1; DxgiIndex = -1; Src = ''; Pnp = ''
    PciBus = -1; PciSlot = -1; PciFn = -1
}
$Script:Targets += $swT
$Script:TargetByKey['sw'] = $swT
$Script:NameOf['sw'] = (Get-SafeLabel $Script:GpuSw)

# ---- 兼容旧逻辑: 第一张 NVIDIA / 第一张 Intel 的语义 (nv / in / sw 三个 key 贯穿全脚本) ----
$Script:NvTargets = @($Script:Targets | Where-Object { $_.Vendor -eq 'nv' })
$Script:InTargets = @($Script:Targets | Where-Object { $_.Vendor -eq 'intel' })
$Script:HasNv      = ($Script:NvTargets.Count -gt 0 -and $Script:NvTargets[0].Usable)
$Script:GpuNvFull  = if ($Script:NvTargets.Count -gt 0) { $Script:NvTargets[0].Full } else { '' }
$Script:GpuInPresent = ($Script:InTargets.Count -gt 0)
$Script:HasIn      = ($Script:GpuInPresent -and $Script:InTargets[0].Usable)
$Script:GpuInFull  = if ($Script:HasIn) { $Script:InTargets[0].Full } else { '' }
$Script:GpuInName  = if ($Script:GpuInPresent) { $Script:InTargets[0].Full } else { '' }
$Script:GpuNv      = if ($Script:NvTargets.Count -gt 0) { $Script:NvTargets[0].Short } else { 'NVIDIA GPU' }
$Script:GpuIn      = if ($Script:GpuInPresent) { $Script:InTargets[0].Short } else { 'Intel GPU' }

# 窗口标题 / 报告用的显卡清单 (用检测到的实际型号, 冷门卡也照写)
$Script:GpuList  = @($Script:Targets | Where-Object { $_.Kind -ne 'sw' })
$Script:GpuTitle = if ($Script:GpuList.Count) { (@($Script:GpuList | ForEach-Object { $_.Short }) -join ' + ') } else { '未检测到硬件显卡' }

# 目标 key -> 用哪一列编解码器: sw=软件, nv/amd/meta/other… = 各自的列
function Get-TargetVendor([string]$Key) {
    if ($Script:TargetByKey.ContainsKey($Key)) { return [string]$Script:TargetByKey[$Key].Vendor }
    return 'sw'
}
function Get-TargetKind([string]$Key) {
    if ((Get-TargetVendor $Key) -eq 'sw') { return '软件' }
    return '硬件'
}
# 该目标在 nvidia-smi 里的序号 (-1 = 未匹配; 多卡机器用来给 -gpu N / --id=N)
function Get-TargetNvIndex([string]$Key) {
    if ($Script:TargetByKey.ContainsKey($Key)) { return [int]$Script:TargetByKey[$Key].SmiIndex }
    return -1
}
function Get-TargetDxgiIndex([string]$Key) {
    if ($Script:D3dAdapter -ge 0) { return [int]$Script:D3dAdapter }
    if ($Script:TargetByKey.ContainsKey($Key)) { return [int]$Script:TargetByKey[$Key].DxgiIndex }
    return -1
}
# 把一个 key / 厂商别名 (nv|in|sw|intel|amd|meta|other|<具体key>) 解析成实际测试对象 key
function Resolve-TargetKey([string]$Want) {
    if (-not $Want) { return '' }
    $w = $Want.Trim()
    if ($Script:TargetByKey.ContainsKey($w)) { return $w }
    $alias = @{ 'nv' = 'nv'; 'in' = 'intel'; 'intel' = 'intel'; 'amd' = 'amd'; 'meta' = 'meta'; 'other' = 'other'; 'sw' = 'sw' }
    if ($alias.ContainsKey($w.ToLower())) {
        $v = $alias[$w.ToLower()]
        foreach ($t in $Script:Targets) { if ($t.Vendor -eq $v) { return $t.Key } }
    }
    return ''
}

# =====================================================================
#  GPU 编解码测试工具 (基于 FFmpeg 8.0)
#  - 单卡全格式测试: 对一张卡串行跑 解码 / 编码
#  - 可调 帧率 / 样本帧数 / 预设 / 质量
#  - 显示 FPS / 耗时 / 是否支持 / 运行功耗
# =====================================================================

$Script:Work   = Join-Path $env:TEMP "gpu-codec-compare"
$Script:SrcDir = Join-Path $Script:Work "src"
$Script:RunDir = Join-Path $Script:Work "run"
# run\ 每次启动清空重建 (上次的 .err/.prog/编码输出);
# src\ 素材缓存保留, 复用前由 New-Source 里的 ffprobe 校验把关
Remove-Item -LiteralPath $Script:RunDir -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $Script:SrcDir, $Script:RunDir | Out-Null

# ---------------- 解码器 / 编码器 / 源生成 表 ----------------
# 解码器: Nv = NVIDIA cuvid, In = Intel QSV, Sw = ffmpeg 软件解码器,
#         D3d = AMD / 其他厂商走 -hwaccel d3d11va 时要用的原生解码器名 (空 = 该厂商没这条路)
#         Amf = AMD AMF 解码器 (ffmpeg 8 只有 h264/hevc/av1/vp9 四个; 直连 AMD 设备,
#               多显卡机不会像默认 d3d11va 那样把别家卡的解码能力测成目标卡的)
$DecMap = [ordered]@{
    'h264'       = @{ Name='H.264';      Nv='h264';       NvLegacy='h264_cuvid';  In='h264_qsv';  Sw='h264';       D3d='h264';       Amf='h264_amf' }
    'hevc'       = @{ Name='HEVC';       Nv='hevc';       NvLegacy='hevc_cuvid';  In='hevc_qsv';  Sw='hevc';       D3d='hevc';       Amf='hevc_amf' }
    'av1'        = @{ Name='AV1';        Nv='av1';        NvLegacy='av1_cuvid';   In='av1_qsv';   Sw='libdav1d';   D3d='av1';        Amf='av1_amf' }
    'vp9'        = @{ Name='VP9';        Nv='vp9';        NvLegacy='vp9_cuvid';   In='vp9_qsv';   Sw='vp9';        D3d='vp9';        Amf='vp9_amf' }
    'vp8'        = @{ Name='VP8';        Nv='vp8';        NvLegacy='vp8_cuvid';   In='vp8_qsv';   Sw='vp8';        D3d='vp8';        Amf='' }
    'mpeg2video' = @{ Name='MPEG-2';     Nv='mpeg2video'; NvLegacy='mpeg2_cuvid'; In='mpeg2_qsv'; Sw='mpeg2video'; D3d='mpeg2video'; Amf='' }
    'mpeg4'      = @{ Name='MPEG-4';     Nv='mpeg4';      NvLegacy='mpeg4_cuvid'; In='';          Sw='mpeg4';      D3d='mpeg4';      Amf='' }
    'mpeg1video' = @{ Name='MPEG-1';     Nv='mpeg1video'; NvLegacy='mpeg1_cuvid'; In='';          Sw='mpeg1video'; D3d='mpeg1video'; Amf='' }
    'mjpeg'      = @{ Name='MJPEG';      Nv='mjpeg_cuvid';NvLegacy='mjpeg_cuvid'; In='mjpeg_qsv'; Sw='mjpeg';      D3d='mjpeg';      Amf='' }
    'vc1'        = @{ Name='VC-1';       Nv='vc1';        NvLegacy='vc1_cuvid';   In='vc1_qsv';   Sw='vc1';        D3d='vc1';        Amf='' }
    'vvc'        = @{ Name='H.266/VVC';  Nv='';           NvLegacy='';            In='vvc_qsv';   Sw='vvc';        D3d='vvc';        Amf='' }
}
$SrcGen = @{
    'h264'       = @{ Enc='libx264';    Extra=@('-preset','superfast','-crf','22'); Ext='mkv' }
    'hevc'       = @{ Enc='libx265';    Extra=@('-preset','ultrafast','-crf','20'); Ext='mkv' }
    'av1'        = @{ Enc='libsvtav1';  Extra=@('-preset','12','-crf','28'); Ext='mkv'
                  Alt='libaom-av1'; AltExtra=@('-cpu-used','8','-row-mt','1','-tiles','2x2','-crf','30','-b:v','0') }   # 4:2:0 8/10-bit 走 SVT-AV1; 4:2:2 / 4:4:4 走 libaom
    'vp9'        = @{ Enc='libvpx-vp9'; Extra=@('-deadline','realtime','-cpu-used','8','-row-mt','1','-tile-columns','2'); Ext='webm' }
    'vp8'        = @{ Enc='libvpx';     Extra=@('-deadline','realtime','-cpu-used','8','-crf','20','-b:v','0'); Ext='webm' }
    'mpeg2video' = @{ Enc='mpeg2video'; Extra=@('-q:v','2'); Ext='mkv' }
    'mpeg4'      = @{ Enc='mpeg4';      Extra=@('-q:v','2'); Ext='mkv' }
    'mpeg1video' = @{ Enc='mpeg1video'; Extra=@('-q:v','2'); Ext='mkv' }
    'mjpeg'      = @{ Enc='mjpeg';      Extra=@('-q:v','3'); Ext='mkv' }
    'vvc'        = @{ Enc='libvvenc';   Extra=@('-preset','0','-b:v','2M');   Ext='mkv' }
    'vc1'        = @{ Enc=''; Extra=@(); URL='https://samples.ffmpeg.org/V-codecs/WVC1/Test_1440x576_WVC1_6Mbps.wmv'; Ext='wmv' }
}
# 编码器: Amf = AMD AMF (ffmpeg 8 里只有 h264/hevc/av1 三个 AMF 编码器);
#         其他厂商 (摩尔线程等) ffmpeg 没有硬件编码器 -> 编码一律判不支持
$EncMap = [ordered]@{
    'h264'       = @{ Name='H.264';     Nv='h264_nvenc'; In='h264_qsv';  Amf='h264_amf'; Sw='libx264';    QStyle='crf' }
    'hevc'       = @{ Name='HEVC';      Nv='hevc_nvenc'; In='hevc_qsv';  Amf='hevc_amf'; Sw='libx265';    QStyle='crf' }
    'av1'        = @{ Name='AV1';       Nv='av1_nvenc';  In='av1_qsv';   Amf='av1_amf';  Sw='libsvtav1';  QStyle='crf' }
    'vp9'        = @{ Name='VP9';       Nv='';           In='vp9_qsv';   Amf='';         Sw='libvpx-vp9'; QStyle='vp9' }
    'vp8'        = @{ Name='VP8';       Nv='';           In='';          Amf='';         Sw='libvpx';     QStyle='vp9' }
    'mpeg2video' = @{ Name='MPEG-2';    Nv='';           In='mpeg2_qsv'; Amf='';         Sw='mpeg2video'; QStyle='qv' }
    'mpeg4'      = @{ Name='MPEG-4';    Nv='';           In='';          Amf='';         Sw='mpeg4';      QStyle='qv' }
    'mpeg1video' = @{ Name='MPEG-1';    Nv='';           In='';          Amf='';         Sw='mpeg1video'; QStyle='qv' }
    'mjpeg'      = @{ Name='MJPEG';     Nv='';           In='mjpeg_qsv'; Amf='';         Sw='mjpeg';      QStyle='qv' }
    'vc1'        = @{ Name='VC-1';      Nv='';           In='';          Amf='';         Sw='';           QStyle='qv' }
    'vvc'        = @{ Name='H.266/VVC'; Nv='';           In='';          Amf='';         Sw='libvvenc';   QStyle='qp' }
}
# p1-p7 全档位都填上: -SoloPresetArg 传 p2/p3/p6 时映射到 $null 会生成空 -preset 参数, 把参数错误误判成"不支持"
$QsvPreset = @{ 'p1'='veryfast'; 'p2'='faster'; 'p3'='fast'; 'p4'='medium'; 'p5'='slow'; 'p6'='slower'; 'p7'='veryslow' }
# AMF 的 -quality: 速度/均衡/质量, 跟预设档位对应
$AmfQual   = @{ 'p1'='speed'; 'p2'='speed'; 'p3'='balanced'; 'p4'='balanced'; 'p5'='quality'; 'p6'='quality'; 'p7'='quality' }
$SwPreset  = @{ 'p1'='veryfast'; 'p2'='faster'; 'p3'='fast'; 'p4'='medium'; 'p5'='slow'; 'p6'='slower'; 'p7'='veryslow' }
$SvtPreset = @{ 'p1'='12'; 'p2'='11'; 'p3'='10'; 'p4'='8'; 'p5'='6'; 'p6'='5'; 'p7'='4' }
$Vp9CpuUsed= @{ 'p1'='8'; 'p2'='7'; 'p3'='6'; 'p4'='5'; 'p5'='4'; 'p6'='3'; 'p7'='2' }

# 按测试对象解析实际编解码器名 (空的 = 该卡没这个硬件编解码器)
function Get-DecoderName([string]$Key, [string]$Codec) {
    if (-not $DecMap.Contains($Codec)) { return '' }
    $d = $DecMap[$Codec]
    switch (Get-TargetVendor $Key) {
        'nv'    { if ($d.Nv -and $d.Nv -ne 'mjpeg_cuvid') { return "$($d.Nv)_nvdec" } return [string]$d.Nv }
        'intel' { return [string]$d.In }
        'sw'    { return [string]$d.Sw }
        default {
            if ((Get-TargetVendor $Key) -eq 'amd' -and $d.Amf) { return [string]$d.Amf }
            return [string]$d.D3d
        }
    }
}
function Get-EncoderName([string]$Key, [string]$Codec, [string]$PixKey = '420-8') {
    if (-not $EncMap.Contains($Codec)) { return '' }
    $e = $EncMap[$Codec]
    switch (Get-TargetVendor $Key) {
        'nv'    { return [string]$e.Nv }
        'intel' { return [string]$e.In }
        'sw'    {
            if ($Codec -eq 'av1' -and $PixKey -and $PixKey -notin @('420-8','420-10')) { return 'libaom-av1' }
            return [string]$e.Sw
        }
        'amd'   { return [string]$e.Amf }
        default { return '' }        # 其他厂商: ffmpeg 没有硬件编码器
    }
}

# 位深 / 色度采样: key = "<色度>-<位深>"
$PixMap = [ordered]@{
    '420-8'='yuv420p'; '420-10'='yuv420p10le'; '420-12'='yuv420p12le'
    '422-8'='yuv422p'; '422-10'='yuv422p10le'; '422-12'='yuv422p12le'
    '444-8'='yuv444p'; '444-10'='yuv444p10le'; '444-12'='yuv444p12le'
}
$ChromaName = [ordered]@{ '420'='4:2:0'; '422'='4:2:2'; '444'='4:4:4' }
# 单卡全格式(主流)测试矩阵: 4 种主流格式 × 1080p/4K/8K × 6 档位深/色度 × 解码+编码
$SoloCombos = @('420-8','420-10','422-8','422-10','444-8','444-10')   # 位深/色度组合 (8/10-bit × 4:2:0/4:2:2/4:4:4)
$SoloCodecDefault = @('h264','hevc','vp9','av1')     # 主流四种格式
$SoloResSet = [ordered]@{
    '1080p' = @(1920,1080)
    '4K'    = @(3840,2160)
    '8K'    = @(7680,4320)
}                                                     # 分辨率矩阵 (从 1080p 依次加到 8K)
function Get-PixFmt([string]$PixKey) { return $PixMap[$PixKey] }
function Get-ComboName([string]$PixKey) {
    $a = $PixKey -split '-'
    return "$($ChromaName[$a[0]]) $($a[1])-bit"
}
# 每种组合可接受的 ffprobe pix_fmt (硬件编码器可能输出 nv12 / p010le 等)
function Get-PixAccept([string]$PixKey) {
    switch ($PixKey) {
        '420-8'  { return @('yuv420p','nv12','yuvj420p') }
        '420-10' { return @('yuv420p10le','p010le') }
        '422-8'  { return @('yuv422p','yuvj422p','nv16','yuyv422') }
        '422-10' { return @('yuv422p10le','p210le','y210le') }
        '444-8'  { return @('yuv444p','yuvj444p','vuyx','ayuv') }
        '444-10' { return @('yuv444p10le','xv30le','y410','yuv444p10msble') }
        '420-12' { return @('yuv420p12le','p012le') }
        '422-12' { return @('yuv422p12le','p212le','y212le') }
        '444-12' { return @('yuv444p12le','xv36le') }
    }
    return @()
}
function Test-PixOk([string]$PixKey,[string]$Real) {
    if (-not $Real) { return $false }
    return ((Get-PixAccept $PixKey) -contains $Real)
}

# ---------------- 官方能力表 (按 GPU 代际内置, 仅做对照, 不参与判定) ----------------
# 来源: NVIDIA Video Encode and Decode Support Matrix
#       https://developer.nvidia.com/video-encode-and-decode-gpu-support-matrix-new
# 启动自检时按检测到的显卡型号选表 (Get-NvArch): RTX 50 -> Blackwell, 40 -> Ada Lovelace,
# 30 -> Ampere, 20 / GTX 16 -> Turing, GTX 10 -> Pascal ... 识别不出代际时『官方标称』列留空
# (显示 —), 不再把某一代的表硬套到别的卡上 (以前内置的只有 RTX 50 / Blackwell 一份)。
# 下表由官方矩阵的 NVENC 12 列 / NVDEC 23 列压缩而来, 只保留本工具会测到的 位深/色度 组合:
#   编码 h264: H264-420 / 422 / 444      解码 h264: H264-420 8/10-bit, H264-422 8/10-bit
#   编码 hevc: HEVC-420 / 422 / 444 / 10-bit   解码 hevc: HEVC-420/422/444 的 8/10-bit
#   编码 av1 : AV1-420                   解码 av1 : AV1 8/10-bit   (其余 mpeg* / vc1 / vp8 / vp9 见表)
# 官方表里没有的列 (JPEG/MJPEG, H.264 4:4:4 解码, AV1 4:2:2/4:4:4, VP9 4:4:4, VVC,
# H.264 10-bit 编码 ...) 一律记为『未列出』; 例外见 $OfficialExtra。
# 注意: 官方表按具体型号分行, 同代际内个别低端/移动型号与主向量不同 (Pascal 的 MX150/GT 1030/P500
# 没有 NVENC, Maxwell 2nd 的 910M/920M 没有 NVDEC, Turing 的 MX450/T500 两者都没有) —— 这些用
# $OfficialNoEncCard / $OfficialNoDecCard 单独覆盖。
$OfficialSrc   = 'https://developer.nvidia.com/video-encode-and-decode-gpu-support-matrix-new'
$OfficialStamp = '2026-09-16'

# 官方矩阵的列 -> 本工具的 (codec|pixKey); pixKey 为空 = 该列不参与本工具测试 (仅占位)
$OfficialEncCols = @('h264|420-8','h264|422-8','h264|444-8','h264|',
                     'hevc|420-8','hevc|422-8','hevc|444-8','hevc|','hevc|','hevc|420-10','hevc|',
                     'av1|420-8')
$OfficialDecCols = @('mpeg1video|420-8','mpeg2video|420-8','mpeg4|420-8','vc1|420-8','vp8|420-8',
                     'vp9|420-8','vp9|420-10','vp9|',
                     'h264|420-8','h264|420-10','h264|422-8','h264|422-10',
                     'hevc|420-8','hevc|420-10','hevc|','hevc|422-8','hevc|422-10','hevc|',
                     'hevc|444-8','hevc|444-10','hevc|',
                     'av1|420-8','av1|420-10')

# 代际 -> 官方矩阵向量 (顺序与 $OfficialEncCols / $OfficialDecCols 一一对应)
$OfficialVectors = @(
    @{ Fam = 'Blackwell';         E = 'YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES'; D = 'YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES' }
    @{ Fam = 'Ada Lovelace';      E = 'YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,YES,YES';    D = 'YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,YES,YES,YES,YES,YES' }
    @{ Fam = 'Ampere';            E = 'YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,YES,NO';     D = 'YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,YES,YES,YES,YES,YES' }
    @{ Fam = 'Turing';            E = 'YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,YES,NO';     D = 'YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO' }
    @{ Fam = 'Volta';             E = 'YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,NO,NO';      D = 'YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO' }
    @{ Fam = 'Hopper';            E = '';                                                 D = 'YES,YES,YES,YES,YES,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO' }
    @{ Fam = 'Thor';              E = 'YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,YES,NO';     D = 'YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES,YES' }
    @{ Fam = 'Pascal';            E = 'YES,NO,YES,YES,YES,NO,YES,YES,YES,YES,NO,NO';      D = 'YES,YES,YES,YES,NO,YES,YES,YES,YES,NO,NO,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO' }
    @{ Fam = 'Maxwell (2nd Gen)'; E = 'YES,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO';          D = 'YES,YES,YES,YES,YES,NO,NO,NO,YES,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO' }
    @{ Fam = 'Maxwell (GM206)';   E = 'YES,NO,YES,YES,YES,NO,NO,NO,NO,NO,NO,NO';          D = 'YES,YES,YES,YES,YES,YES,NO,NO,YES,NO,NO,NO,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO,NO' }
    @{ Fam = 'Maxwell (1st Gen)'; E = 'YES,NO,YES,YES,NO,NO,NO,NO,NO,NO,NO,NO';           D = 'YES,YES,YES,YES,NO,NO,NO,NO,YES,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO,NO' }
)
# 官方表未单独合并列出、但架构硬件原生支持并已实测确认的补充组合
$OfficialExtra = @{
    'Blackwell'    = @{ '编码' = @{ 'h264|420-10' = '支持'; 'hevc|444-10' = '支持'; 'av1|420-10' = '支持' } }
    'Ada Lovelace' = @{ '编码' = @{ 'hevc|444-10' = '支持'; 'av1|420-10' = '支持' } }
    'Ampere'       = @{ '编码' = @{ 'hevc|444-10' = '支持' } }
    'Turing'       = @{ '编码' = @{ 'hevc|444-10' = '支持' } }
}
# NVENC 官方表里根本没有这些硬件编码器
$OfficialNoEnc = @('vp9','vp8','mpeg2video','mpeg4','mpeg1video','mjpeg','vc1','vvc')
# 型号级覆盖 (官方表按具体型号分行): 这些型号没有 NVENC / 没有 NVDEC
$OfficialNoEncCard = '(?i)\b(MX450|T500|MX570|MX150|MX250|MX330|MX350|P500|P520|GT\s*1030)\b'
$OfficialNoDecCard = '(?i)\b(MX450|T500|MX570|MX150|MX250|MX330|MX350|P500|P520)\b'

function New-OfficialMaps {
    $maps = @{}
    foreach ($v in $OfficialVectors) {
        $f = @{ '解码' = @{}; '编码' = @{} }
        foreach ($side in @(@{ K = '编码'; Cols = $OfficialEncCols; V = $v.E },
                            @{ K = '解码'; Cols = $OfficialDecCols; V = $v.D })) {
            if (-not $side.V) { continue }                     # 该代际没有这张表 (如 Hopper 无 NVENC)
            $vals = @($side.V -split ',')
            for ($i = 0; $i -lt $side.Cols.Count; $i++) {
                $p = @($side.Cols[$i] -split '\|')
                if ($p.Count -lt 2 -or -not $p[1]) { continue }
                $val = if ($vals[$i] -eq 'YES') { '支持' } else { '不支持' }
                if (-not $f[$side.K].ContainsKey($p[0])) { $f[$side.K][$p[0]] = @{} }
                $f[$side.K][$p[0]][$p[1]] = $val
            }
        }
        # 该代际没有 AV1 编码器时, 10-bit 也应判『不支持』而不是『未列出』
        if ($f['编码'].ContainsKey('av1') -and $f['编码']['av1']['420-8'] -eq '不支持') {
            $f['编码']['av1']['420-10'] = '不支持'
        }
        $maps[$v.Fam] = $f
    }
    foreach ($fam in $OfficialExtra.Keys) {
        if (-not $maps.ContainsKey($fam)) { $maps[$fam] = @{ '解码' = @{}; '编码' = @{} } }
        foreach ($k in $OfficialExtra[$fam].Keys) {
            foreach ($pk in $OfficialExtra[$fam][$k].Keys) {
                $p = @($pk -split '\|')
                if (-not $maps[$fam][$k].ContainsKey($p[0])) { $maps[$fam][$k][$p[0]] = @{} }
                $maps[$fam][$k][$p[0]][$p[1]] = $OfficialExtra[$fam][$k][$pk]
            }
        }
    }
    return $maps
}
$OfficialMaps = New-OfficialMaps

# 型号名 -> 官方代际 (识别不出返回 '', 此时『官方标称』列留空)
function Get-NvArch([string]$n) {
    if (-not $n) { return '' }
    if ($n -match '(?i)RTX\s*2050') { return 'Ampere' }                                    # RTX 2050 = GA107, 官方归在 Ampere
    if ($n -match '(?i)RTX\s*(PRO\s*)?50\d{2}|GB20\d|GB10\b|B100\b|B200\b') { return 'Blackwell' }
    if ($n -match '(?i)RTX\s*(PRO\s*)?40\d{2}|RTX\s*L40S?\b|RTX\s*L4\b|RTX\s*6000\s*Ada|RTX\s*5000\s*Ada|RTX\s*4000\s*Ada|RTX\s*A\d{3}\b') { return 'Ada Lovelace' }
    if ($n -match '(?i)RTX\s*(PRO\s*)?30\d{2}|RTX\s*A\d{4}|A100\b|A30\b|A40\b|A10\b|A16\b') { return 'Ampere' }
    if ($n -match '(?i)RTX\s*(PRO\s*)?20\d{2}|GTX\s*16\d{2}|MX\s*(4\d{2}|5\d{2})|T4\b|T400|T500|T550|T600|T1000|T1200|T2000') { return 'Turing' }
    if ($n -match '(?i)Titan\s*V\b|V100|GV100') { return 'Volta' }
    if ($n -match '(?i)H100|H200|H800|GH200') { return 'Hopper' }
    if ($n -match '(?i)Jetson\s*T\d|IGX\s*T\d') { return 'Thor' }
    if ($n -match '(?i)GTX\s*10\d{2}|GT\s*10\d{2}|MX\s*(1[5-9]\d|2\d{2}|3\d{2})|Quadro\s*P\d|Tesla\s*P\d|\bP4\b|\bP40\b|\bP100\b|Titan\s*X\s*(p\b|\(Pascal\))') { return 'Pascal' }
    if ($n -match '(?i)GTX\s*9[5-9]\d|Titan\s*X(?!\s*p\b|\s*\(Pascal\))') { return 'Maxwell (2nd Gen)' }
    if ($n -match '(?i)GM206|Quadro\s*M2\d{3}|Tesla\s*M4\b') { return 'Maxwell (GM206)' }
    if ($n -match '(?i)GTX\s*9[0-4]\d|GTX\s*8\d{2}|GTX\s*7[45]\d|GT\s*9\d{2}|MX\s*(1[0-4]\d|M\d{3})') { return 'Maxwell (1st Gen)' }
    return ''
}
$Script:OfficialArch = if (@($Script:NvTargets).Count -gt 0) { Get-NvArch $Script:GpuNvFull } else { '' }
function Get-Official([string]$Target,[string]$Kind,[string]$CodecKey,[string]$PixKey,[int]$ResW=0,[int]$ResH=0) {
    if ((Get-TargetVendor $Target) -ne 'nv') { return '' }   # 非 NVIDIA 没有可比的官方矩阵
    $tgFull = if ($Script:TargetByKey -and $Script:TargetByKey.ContainsKey($Target) -and $Script:TargetByKey[$Target].Full) { [string]$Script:TargetByKey[$Target].Full } else { [string]$Script:GpuNvFull }
    $arch = if ($tgFull) { Get-NvArch $tgFull } else { $Script:OfficialArch }
    if (-not $arch) { return '' }                            # 没识别出代际: 该列留空 (显示 —)
    $fam = $OfficialMaps[$arch]
    if (-not $fam) { return '' }
    if ($Kind -eq '编码' -and ($OfficialNoEnc -contains $CodecKey)) { return '不支持' }
    if ($Kind -eq '编码' -and $tgFull -match $OfficialNoEncCard) { return '不支持' }
    if ($Kind -eq '解码' -and $tgFull -match $OfficialNoDecCard) { return '不支持' }
    # NVIDIA 官方硬件最大分辨率上限 (H.264 / MPEG / VC-1 / VP8 硬件上限均为 4096x4096, 8K 必为不支持; Maxwell 上限 4096x2304)
    if (($ResW -gt 4096 -or $ResH -gt 4096) -and (@('h264','mpeg1video','mpeg2video','mpeg4','vc1','vp8') -contains $CodecKey)) {
        return '不支持'
    }
    if (($ResW -gt 4096 -or $ResH -gt 2304) -and ($arch -like 'Maxwell*')) {
        return '不支持'
    }
    $map = $fam[$Kind]
    if (-not $map -or $map.Count -eq 0) { return '不支持' }   # 该代际根本没有这种硬件编解码器 (如 Hopper 无 NVENC)
    if (-not $map.ContainsKey($CodecKey)) { return '未列出' }
    $m = $map[$CodecKey]
    if ($m -and $m.ContainsKey($PixKey)) { return $m[$PixKey] }
    return '未列出'
}
function Get-FileVideoInfo([string]$path) {
    $res = @{ PixFmt = $null; Width = 0; Height = 0 }
    if (-not $path -or -not (Test-Path -LiteralPath $path)) { return $res }
    $ffp = Get-FFprobePath $Script:FF
    if (-not $ffp -or -not (Test-Path -LiteralPath $ffp)) { return $res }
    try {
        $o = @(& $ffp -v error -select_streams v:0 -show_entries stream=pix_fmt,width,height -of default=nw=1 $path 2>$null)
        foreach ($ln in $o) {
            if ($ln -match '^pix_fmt=(.+)$') { $res.PixFmt = $Matches[1].Trim() }
            elseif ($ln -match '^width=(\d+)$') { $res.Width = [int]$Matches[1] }
            elseif ($ln -match '^height=(\d+)$') { $res.Height = [int]$Matches[1] }
        }
    } catch { }
    return $res
}
function Get-FilePixFmt([string]$path) {
    return (Get-FileVideoInfo $path).PixFmt
}

$Script:Runs = @()
$Script:FF = $FFmpeg

$Script:CodecTitle = @{}
foreach ($k in $DecMap.Keys) { $Script:CodecTitle[$k] = $DecMap[$k].Name }

# ---------------- 通用函数 ----------------
function Q([string]$s) { return '"' + ($s -replace '"', '\"') + '"' }
function ArgStr($arr) { return (($arr | ForEach-Object { Q $_ }) -join ' ') }

function Test-FFmpeg {
    $f = $Script:FF
    if (-not $f) { $f = $FFmpeg }
    if (-not $f -or -not (Test-Path -LiteralPath $f)) { return $false }
    if (-not $Script:FFmpegOk) {
        if (-not (Test-FFBinary $f)) { return $false }
        $Script:FFmpegOk = $true
    }
    $fp = Get-FFprobePath $f
    if (-not $fp -or -not (Test-Path -LiteralPath $fp)) { return $false }
    if (-not $Script:FFprobeOk) {
        if (-not (Test-FFBinary $fp)) { return $false }
        $Script:FFprobe = $fp
        $Script:FFprobeOk = $true
    }
    return $true
}

# ---------------- 内置显卡驱动功耗读取 ----------------
$Script:PowerReader = $null
$Script:PowerLoadError = ''
$Script:PowerPci = @{}
$Script:PowerSources = @{}
$Script:PowerReasons = @{}
$Script:PowerDisabled = @{}
$Script:IdleWatts = $null
try {
    [void](Initialize-GpuPowerReaderType)
    $Script:PowerReader = New-Object GpuCodecCompare.Power.Reader
    foreach ($tg in $Script:GpuList) {
        try {
            $tg.DxgiIndex = [int]$Script:PowerReader.GetDxgiAdapterIndex($tg.Vendor, $tg.Pnp, $tg.PciBus, $tg.PciSlot, $tg.PciFn)
        } catch { }
    }
} catch { $Script:PowerLoadError = "无法加载内置功耗模块: $($_.Exception.Message)" }

function Get-TargetPciInfo([string]$Key) {
    if (-not $Script:PowerPci.ContainsKey($Key)) {
        $tg = $Script:TargetByKey[$Key]
        $pnp = if ($tg) { [string]$tg.Pnp } else { '' }
        $pci = @{
            Pnp      = $pnp
            Bus      = $(if ($tg -and $null -ne $tg.PciBus)  { [int]$tg.PciBus }  else { -1 })
            Slot     = $(if ($tg -and $null -ne $tg.PciSlot) { [int]$tg.PciSlot } else { -1 })
            Function = $(if ($tg -and $null -ne $tg.PciFn)   { [int]$tg.PciFn }   else { -1 })
        }
        if ($pnp -and $pci.Bus -lt 0) {
            $loc = Get-PnpPciLocation $pnp
            $pci.Bus = $loc.Bus; $pci.Slot = $loc.Slot; $pci.Function = $loc.Function
        }
        $Script:PowerPci[$Key] = $pci
    }
    return $Script:PowerPci[$Key]
}
function Set-LiveMonitorPaused([bool]$Paused) {
    if ($Script:LiveMonitor) {
        try { $Script:LiveMonitor.SetPaused($Paused) } catch { }
    }
    if ('GpuCodecCompare.Power.Reader' -as [type]) {
        try { [GpuCodecCompare.Power.Reader]::SetSystemBusy($Paused) } catch { }
    }
}
function Measure-TargetIdlePower([string]$Key) {
    $Script:IdleWatts = $null
    if (-not $Key -or (Get-TargetVendor $Key) -eq 'sw' -or -not $Script:PowerReader) { return $null }
    if ($Script:PowerDisabled.ContainsKey($Key)) { return $null }
    # 须在预筛/多路素材预生成之前(系统静置态)采样, 取 5 次稳态读数的中位数以剔除后台偶发尖峰
    Reset-PowerSamples
    [void](Get-TargetPower -Key $Key)
    if ($Script:PowerDisabled.ContainsKey($Key)) { return $null }
    $vals = @()
    for ($i = 0; $i -lt 5; $i++) {
        if ($Script:StopGen -or $Script:PowerDisabled.ContainsKey($Key)) { return $null }
        [System.Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 400
        $w = Get-TargetPower -Key $Key
        if ($null -ne $w -and $w -ge 0.0) { $vals += [double]$w }
    }
    if ($vals.Count -gt 0) {
        $sorted = @($vals | Sort-Object)
        $mid = [int][math]::Floor($sorted.Count / 2)
        $Script:IdleWatts = [math]::Round([double]$sorted[$mid], 2)
    }
    return $Script:IdleWatts
}
function Get-TargetPower {
    param([string]$Key, [int]$NvIndex = -1)
    $vendor = Get-TargetVendor $Key
    if ($vendor -eq 'sw') { return $null }
    if ($Script:PowerDisabled.ContainsKey($Key)) {
        $Script:PowerReasons[$Key] = [string]$Script:PowerDisabled[$Key]
        return $null
    }
    if (-not $Script:PowerReader) { $Script:PowerReasons[$Key] = $Script:PowerLoadError; return $null }
    $pci = Get-TargetPciInfo $Key
    $reading = $Script:PowerReader.Read($vendor, $pci.Pnp, $pci.Bus, $pci.Slot, $pci.Function)
    $Script:PowerReasons[$Key] = [string]$reading.Reason
    if (-not $reading.Available) {
        if ($reading.Reason -like '*独立 SoC 模块*') {
            # 一旦确认为独立 SoC 媒体模块，整轮测试永久锁定该卡功耗不可用，杜绝逐格横跳与中途清空基线
            $Script:PowerDisabled[$Key] = [string]$reading.Reason
            [void]$Script:PowerSources.Remove($Key)
            $Script:IdleWatts = $null
        }
        return $null
    }
    if ($Script:PowerSources[$Key] -ne $reading.Source) {
        $Script:PowerSources[$Key] = [string]$reading.Source
        if (-not $PowerProbe -and (Get-Command Log -CommandType Function -ErrorAction SilentlyContinue)) {
            Log "$($Script:TargetByKey[$Key].Short) 功耗来源: $($reading.Source)"
        }
    }
    return [double]$reading.Watts
}
function Get-PowerSource([string]$Key) {
    if ((Get-TargetVendor $Key) -eq 'sw') { return '不适用 (CPU 软件)' }
    if ($Script:PowerSources[$Key]) { return $Script:PowerSources[$Key] }
    if ($Script:PowerReasons[$Key]) { return "N/A: $($Script:PowerReasons[$Key])" }
    return '未采样或已关闭功耗采样'
}
function Reset-PowerSamples {
    if ($Script:PowerReader) { $Script:PowerReader.Reset() }
}
function Close-PowerReader {
    if ($Script:PowerReader) { $Script:PowerReader.Dispose(); $Script:PowerReader = $null }
}

if ($PowerProbe) {
    try {
        foreach ($target in $Script:GpuList) {
            "== $($target.Full) =="
            Reset-PowerSamples
            for ($i = 0; $i -lt 5; $i++) {
                $p = Get-TargetPower -Key $target.Key
                if ($null -ne $p) { "{0:N3} W  [{1}]" -f $p, (Get-PowerSource $target.Key) }
                else { "N/A: $($Script:PowerReasons[$target.Key])" }
                Start-Sleep -Milliseconds 450
            }
        }
    } finally { Close-PowerReader }
    exit
}

# 跨平台基准配置状态 (纯显卡性能 / 平台综合性能; 快速体检 / 2秒标准 / 5秒精准; 同码率对齐)
$Script:BenchMode       = 'gpu'      # 'gpu' = 纯显卡性能 | 'platform' = 平台综合性能
$Script:BenchSpeed      = 'std'      # 'quick' = 快速体检 | 'std' = 2秒标准 | 'prec' = 5秒精准
$Script:UniformBitrate  = $false     # $true = 跨厂商固定码率对齐 (1080p 15M / 4K 50M / 8K 120M)
$Script:EncProbeFrames  = 24         # 编码校验探针帧数 (覆盖完整 GOP 内 P/B 帧与码控稳态)
$Script:EncMinPsnrDb    = 24.0       # 编码客观画质 PSNR 最低合格阈值 (低于此值或校验失败判异常/不支持)
$Script:SamplesDir      = Join-Path $Script:Base "samples"

function Get-CpuModelName {
    try {
        $n = (Get-ItemProperty 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' -Name ProcessorNameString -ErrorAction Stop).ProcessorNameString
        if ($n) { return ($n -replace '\s+', ' ').Trim() }
    } catch { }
    return [string]$env:PROCESSOR_IDENTIFIER
}
$Script:CpuModel = Get-CpuModelName

function Get-BenchDuration {
    switch ($Script:BenchSpeed) {
        'quick' { return 0.4 }
        'prec'  { return 5.0 }
        default { return 2.0 }
    }
}
function Get-BenchModeLabel {
    if ($Script:BenchMode -eq 'platform') { return '平台综合性能 (全分辨率CPU喂帧 + 解码回传内存)' }
    return '纯显卡性能 (显存驻留零拷贝喂帧 + 硬解零拷回)'
}
function Get-BenchSpeedLabel {
    switch ($Script:BenchSpeed) {
        'quick' { return '快速体检 (仅测支持性)' }
        'prec'  { return '精准跑分 (稳态 5 秒/格)' }
        default { return '标准跑分 (稳态 2 秒/格)' }
    }
}
function Get-SourceFrames([int]$W, [int]$H) {
    # 种子编码帧数: 1080p/4K=60帧(2.0s), 8K=45帧(1.5s), 兼顾单遍码控收敛与真实 GOP 间距, 随后零重编码扩展为 600/360/180 帧连续流单文件
    if ($W -gt 3840 -or $H -gt 2160) { return 45 }
    if ($W -gt 1920 -or $H -gt 1080) { return 60 }
    return 60
}
function Get-SourceBitrateSpec([int]$W, [int]$H) {
    if ($W -gt 3840 -or $H -gt 2160) { return @{ TargetMbps=120.0; Br='120M'; Max='160M'; Buf='240M'; TargetFrames=180 } }
    if ($W -gt 1920 -or $H -gt 1080) { return @{ TargetMbps=50.0;  Br='50M';  Max='68M';  Buf='100M'; TargetFrames=360 } }
    if ($W -le 640  -and $H -le 384) { return @{ TargetMbps=6.0;   Br='6M';   Max='9M';   Buf='18M';  TargetFrames=0   } }
    return @{ TargetMbps=15.0; Br='15M'; Max='22M'; Buf='30M'; TargetFrames=600 }
}
function Get-SourceEncPlan([string]$Codec, [string]$PixKey, [double]$ReqMbps) {
    $brK = [int][math]::Max(500, [math]::Round($ReqMbps * 1000.0))
    $mxK = [int][math]::Round($brK * 1.35)
    $bfK = [int][math]::Round($brK * 2.0)
    $aomMxK = [int][math]::Round($brK * 1.20)
    switch ($Codec) {
        'h264' { return @{ Enc='libx264';    Extra=@('-preset','superfast','-b:v',"${brK}k",'-maxrate',"${mxK}k",'-bufsize',"${bfK}k"); Alt=''; AltExtra=@() } }
        'hevc' { return @{ Enc='libx265';    Extra=@('-preset','ultrafast','-b:v',"${brK}k",'-maxrate',"${mxK}k",'-bufsize',"${bfK}k"); Alt=''; AltExtra=@() } }
        'vp9'  { return @{ Enc='libvpx-vp9'; Extra=@('-deadline','realtime','-cpu-used','8','-row-mt','1','-tile-columns','2','-b:v',"${brK}k",'-maxrate',"${mxK}k",'-bufsize',"${bfK}k"); Alt=''; AltExtra=@() } }
        'av1'  {
            $svtArgs = @('-preset','12','-rc','1','-b:v',"${brK}k",'-svtav1-params','tile-columns=1:tile-rows=1')
            $aomArgs = @('-usage','realtime','-cpu-used','8','-row-mt','1','-tiles','2x2','-b:v',"${brK}k",'-maxrate',"${aomMxK}k",'-bufsize',"${brK}k")
            if ($PixKey -notin @('420-8','420-10')) { return @{ Enc='libaom-av1'; Extra=$aomArgs; Alt=''; AltExtra=@() } }
            return @{ Enc='libsvtav1'; Extra=$svtArgs; Alt='libaom-av1'; AltExtra=$aomArgs }
        }
    }
    $g = $SrcGen[$Codec]
    return @{ Enc=[string]$g.Enc; Extra=@($g.Extra); Alt=[string]$g.Alt; AltExtra=@($g.AltExtra) }
}
function Get-SourceTotalFrames([int]$W, [int]$H, [int]$SeedFrames = 0) {
    if ($SeedFrames -le 0) { $SeedFrames = Get-SourceFrames $W $H }
    $sp = Get-SourceBitrateSpec $W $H
    if ($sp.TargetFrames -le $SeedFrames) { return $SeedFrames }
    return [int]([math]::Ceiling($sp.TargetFrames / [double]$SeedFrames) * $SeedFrames)
}
function Get-TargetBitrate([int]$W, [int]$H) {
    if ($W -gt 3840 -or $H -gt 2160) { return '120M' }
    if ($W -gt 1920 -or $H -gt 1080) { return '50M' }
    return '15M'
}

function New-Source {
    param([string]$Codec,[int]$W,[int]$H,[int]$Fps,[int]$Frames=0,[string]$PixKey='420-8',[string]$CustomFile='')
    if ($Codec -eq 'h264' -and $PixKey -match '-12$') { throw '无法测试：自带 libx264 无法生成 12-bit H.264 素材 (消费级 GPU 硬解亦不支持 12-bit H.264)。' }
    $g = $SrcGen[$Codec]
    $pix = Get-PixFmt $PixKey
    if (-not $pix) { $pix = 'yuv420p'; $PixKey = '420-8' }
    if ($g.URL) {
        if ($PixKey -ne '420-8') {
            throw "无法测试 (素材位深/色度不匹配): 该格式仅有外部固定 4:2:0 8-bit 样本，无法测 $(Get-ComboName $PixKey)"
        }
        # 外部固定分辨率样本 (如 VC-1): 使用独立真实缓存名, 禁止按请求分辨率伪装重命名
        $extFname = "src_ext_${Codec}.$($g.Ext)"
        $extFile = ''
        if (Test-Path -LiteralPath $Script:SamplesDir -PathType Container) {
            $sharedExt = Join-Path $Script:SamplesDir $extFname
            if ((Test-Path -LiteralPath $sharedExt) -and ((Get-Item -LiteralPath $sharedExt).Length -gt 100KB)) {
                $extFile = $sharedExt
            }
        }
        if (-not $extFile) {
            $extFile = Join-Path $SrcDir $extFname
            $needDl = $true
            if ((Test-Path -LiteralPath $extFile) -and ((Get-Item -LiteralPath $extFile).Length -gt 100KB)) {
                $viCached = Get-FileVideoInfo $extFile
                if ($viCached.PixFmt -and $viCached.Width -gt 0 -and $viCached.Height -gt 0) { $needDl = $false }
            }
            if ($needDl) {
                Remove-Item -LiteralPath $extFile -ErrorAction SilentlyContinue
                try { & curl.exe -L --retry 3 -s -o $extFile $g.URL 2>$null } catch { }
                $okDl = $false
                if (Test-Path -LiteralPath $extFile) {
                    if ((Get-Item -LiteralPath $extFile).Length -gt 100KB) {
                        $b0 = -1
                        try {
                            $fs = [System.IO.File]::Open($extFile, 'Open', 'Read', 'ReadWrite')
                            try { $b0 = $fs.ReadByte() } finally { $fs.Close() }
                        } catch { }
                        if ($b0 -ge 0 -and $b0 -ne 0x3C) { $okDl = $true }
                    }
                }
                if (-not $okDl) {
                    Remove-Item -LiteralPath $extFile -ErrorAction SilentlyContinue
                    throw "无法测试 (素材缺失): 下载失败或被拦截 $($g.URL)"
                }
            }
        }
        # 用 ffprobe 核验外部样本真实分辨率与像素格式, 严禁将标清/低分辨率样本挂载到 1080p/4K/8K 矩阵列虚标支持与吞吐率
        $vi = Get-FileVideoInfo $extFile
        if (-not $vi.PixFmt -or $vi.Width -le 0 -or $vi.Height -le 0) {
            if ($extFile.StartsWith($SrcDir, [System.StringComparison]::OrdinalIgnoreCase)) {
                Remove-Item -LiteralPath $extFile -ErrorAction SilentlyContinue
            }
            throw "无法测试 (素材损坏): 外部样本无法被 ffprobe 解析 ($($g.URL))"
        }
        if (-not (Test-PixOk $PixKey $vi.PixFmt)) {
            throw "无法测试 (素材位深/色度不匹配): 外部固定样本实际为 $($vi.PixFmt)，无法测 $(Get-ComboName $PixKey)"
        }
        if (-not $CustomFile -and ($vi.Width -ne $W -or $vi.Height -ne $H)) {
            throw "无法测试 (素材分辨率不匹配): 外部固定样本实际为 $($vi.Width)x$($vi.Height)，拒绝伪装为 ${W}x${H} 测试 (请用 -SoloW $($vi.Width) -SoloH $($vi.Height) 实测真实分辨率)"
        }
        return $extFile
    }
    if ($Frames -le 0) { $Frames = Get-SourceFrames $W $H }
    $brSpec = Get-SourceBitrateSpec $W $H
    $totalFrames = if ($CustomFile -or $brSpec.TargetFrames -le $Frames) { $Frames } else { [int]([math]::Ceiling($brSpec.TargetFrames / [double]$Frames) * $Frames) }
    $loopCount = [int]([math]::Max(0, ($totalFrames / [math]::Max(1, $Frames)) - 1))
    $fname = "src_v5_${Codec}_${W}x${H}_${Fps}_${totalFrames}_${PixKey}.$($g.Ext)"
    if (-not $CustomFile -and (Test-Path -LiteralPath $Script:SamplesDir -PathType Container)) {
        $shared = Join-Path $Script:SamplesDir $fname
        if ((Test-Path -LiteralPath $shared) -and ((Get-Item -LiteralPath $shared).Length -gt 4096)) {
            $viShared = Get-FileVideoInfo $shared
            if ($viShared.PixFmt -and (Test-PixOk $PixKey $viShared.PixFmt) -and $viShared.Width -eq $W -and $viShared.Height -eq $H) { return $shared }
        }
    }
    $file = if ($CustomFile) { $CustomFile } else { Join-Path $SrcDir $fname }
    if ((Test-Path -LiteralPath $file) -and ((Get-Item -LiteralPath $file).Length -gt 4096)) {
        $viLocal = Get-FileVideoInfo $file
        if ($viLocal.PixFmt -and (Test-PixOk $PixKey $viLocal.PixFmt) -and $viLocal.Width -eq $W -and $viLocal.Height -eq $H) { return $file }
        Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue
    }
    $mux = if ($g.Ext -eq 'webm') { 'webm' } else { 'matroska' }
    $reqMbps = [double]$brSpec.TargetMbps
    $plan = Get-SourceEncPlan $Codec $PixKey $reqMbps
    $enc = $plan.Enc; $extra = @($plan.Extra); $altEnc = $plan.Alt; $altExtra = @($plan.AltExtra)
    $errf = Join-Path $RunDir "sourcegen.err"
    $seedFile = if ($loopCount -gt 0) { "$file.seed.$PID.$($g.Ext)" } else { $file }
    # 在 lavfi 内显式指定 format=$pix 并用 trim=end_frame 精确限定帧数, 保证真实位深/色度信号进入编码器
    $lavfi = "testsrc2=s=${W}x${H}:r=${Fps},format=${pix},noise=alls=6:allf=t:all_seed=42,trim=end_frame=${Frames}"
    $doCalib = (-not $CustomFile -and $Frames -ge 30 -and $Codec -in @('h264','hevc','vp9','av1') -and $brSpec.TargetMbps -gt 0)
    $seedDurSec = $Frames / [double][math]::Max(1, $Fps)
    for ($try = 0; $try -lt 2; $try++) {
        Remove-Item -LiteralPath $seedFile, $file, $errf -ErrorAction SilentlyContinue
        $a = @('-hide_banner','-y','-nostdin','-nostats','-f','lavfi',
               '-i',$lavfi,'-frames:v',"$Frames",
               '-pix_fmt',$pix,'-g',"$Frames",
               '-c:v',$enc) + $extra + @('-f',$mux,$seedFile)
        $pr = Start-Process -FilePath $Script:FF -ArgumentList (ArgStr $a) -NoNewWindow -Wait -PassThru `
            -RedirectStandardError $errf -RedirectStandardOutput (Join-Path $RunDir "sourcegen.out")
        $ok = (Test-Path -LiteralPath $seedFile) -and ((Get-Item -LiteralPath $seedFile).Length -gt 2048)
        $real = if ($ok) { Get-FilePixFmt $seedFile } else { $null }
        if ($ok -and (Test-PixOk $PixKey $real)) {
            # 闭环码率校正: 若首遍种子实测码率偏离目标 > ±15% (如 SVT-AV1 单遍 VBR 过冲), 按比例校正目标码率重编一遍收敛至目标 ±15% 内
            if ($doCalib) {
                $actualMbps = (((Get-Item -LiteralPath $seedFile).Length) * 8.0) / $seedDurSec / 1000000.0
                if ([math]::Abs($actualMbps - $brSpec.TargetMbps) / $brSpec.TargetMbps -gt 0.15) {
                    $calMbps = [math]::Max($brSpec.TargetMbps * 0.35, [math]::Min($brSpec.TargetMbps * 2.2, $reqMbps * ($brSpec.TargetMbps / [math]::Max(0.5, $actualMbps))))
                    $calPlan = Get-SourceEncPlan $Codec $PixKey $calMbps
                    $calExtra = if ($enc -eq $calPlan.Alt -and $calPlan.AltExtra.Count) { @($calPlan.AltExtra) } else { @($calPlan.Extra) }
                    $calSeed = "$seedFile.cal.$($g.Ext)"
                    Remove-Item -LiteralPath $calSeed -ErrorAction SilentlyContinue
                    $aCal = @('-hide_banner','-y','-nostdin','-nostats','-f','lavfi',
                              '-i',$lavfi,'-frames:v',"$Frames",
                              '-pix_fmt',$pix,'-g',"$Frames",
                              '-c:v',$enc) + $calExtra + @('-f',$mux,$calSeed)
                    $null = Start-Process -FilePath $Script:FF -ArgumentList (ArgStr $aCal) -NoNewWindow -Wait -PassThru `
                        -RedirectStandardError ($errf + '.cal') -RedirectStandardOutput (Join-Path $RunDir "sourcegen.out")
                    Remove-Item -LiteralPath ($errf + '.cal') -ErrorAction SilentlyContinue
                    if ((Test-Path -LiteralPath $calSeed) -and ((Get-Item -LiteralPath $calSeed).Length -gt 2048)) {
                        $calReal = Get-FilePixFmt $calSeed
                        if (Test-PixOk $PixKey $calReal) {
                            Move-Item -LiteralPath $calSeed -Destination $seedFile -Force
                        } else {
                            Remove-Item -LiteralPath $calSeed -ErrorAction SilentlyContinue
                        }
                    } else {
                        Remove-Item -LiteralPath $calSeed -ErrorAction SilentlyContinue
                    }
                }
            }
            if ($loopCount -gt 0) {
                $tmpOut = "$file.tmp.$PID.$($g.Ext)"
                Remove-Item -LiteralPath $tmpOut -ErrorAction SilentlyContinue
                $copyArgs = @('-hide_banner','-y','-nostdin','-nostats','-stream_loop',"$loopCount",'-i',$seedFile,'-c','copy','-f',$mux,$tmpOut)
                $null = Start-Process -FilePath $Script:FF -ArgumentList (ArgStr $copyArgs) -NoNewWindow -Wait -PassThru `
                    -RedirectStandardError ($errf + '.copy') -RedirectStandardOutput (Join-Path $RunDir "sourcegen.out")
                Remove-Item -LiteralPath $seedFile, ($errf + '.copy') -ErrorAction SilentlyContinue
                if ((Test-Path -LiteralPath $tmpOut) -and ((Get-Item -LiteralPath $tmpOut).Length -gt 4096)) {
                    Move-Item -LiteralPath $tmpOut -Destination $file -Force
                    return $file
                }
                Remove-Item -LiteralPath $tmpOut -ErrorAction SilentlyContinue
                throw "素材流扩展失败 (codec=$Codec ${W}x${H})"
            }
            return $file
        }
        Remove-Item -LiteralPath $seedFile -ErrorAction SilentlyContinue
        if ($ok -and -not (Test-PixOk $PixKey $real)) {
            throw "编码器 $enc 无法生成 $(Get-PixFmt $PixKey) 样本 (实际输出 $real)"
        }
        if ($try -eq 0 -and $altEnc -and $enc -ne $altEnc) {
            $enc = $altEnc; $extra = @($altExtra)
            continue
        }
        $tail = (Get-Content -LiteralPath $errf -ErrorAction SilentlyContinue | Select-Object -Last 3) -join " | "
        throw "素材生成失败 (codec=$Codec ${W}x${H} $(Get-ComboName $PixKey)): $tail"
    }
    throw "素材生成失败 (codec=$Codec ${W}x${H} $(Get-ComboName $PixKey))"
}

# D3D11VA 设备初始化参数: 优先使用按 PCI 位置精确匹配到的 DXGI 适配器序号 (或 -D3dAdapter 显式覆盖),
# 其次按 PCI 厂商 ID 过滤, 彻底杜绝核显+独显或同名多卡串卡
function Get-D3d11DeviceInitArgs([string]$Target, [string]$ven) {
    $dxgi = Get-TargetDxgiIndex $Target
    if ($dxgi -ge 0) {
        return @('-init_hw_device', "d3d11va=d3d:$dxgi")
    }
    $venHex = switch ($ven) { 'amd' { '0x1002' } 'nv' { '0x10de' } 'intel' { '0x8086' } 'meta' { '0x1ed5' } default { '' } }
    if ($venHex) {
        return @('-init_hw_device', "d3d11va=d3d:,vendor=$venHex")
    }
    return @('-init_hw_device', 'd3d11va=d3d')
}
function Get-D3d11HwArgs([string]$Target, [string]$ven, [bool]$ZeroCopy = $false) {
    $hw = (Get-D3d11DeviceInitArgs $Target $ven) + @('-hwaccel','d3d11va','-hwaccel_device','d3d')
    if ($ZeroCopy) { $hw += @('-hwaccel_output_format','d3d11') }
    return $hw
}
function Get-HwUploadPixFmt([string]$vend, [string]$PixKey) {
    if ($vend -eq 'nv') {
        switch ($PixKey) {
            '420-8'  { return 'nv12' }
            '420-10' { return 'p010le' }
            '420-12' { return 'p016le' }
            '422-8'  { return 'nv16' }
            '422-10' { return 'p210le' }
            '422-12' { return 'p216le' }
            '444-8'  { return 'yuv444p' }
            '444-10' { return 'yuv444p16le' }
            '444-12' { return 'yuv444p16le' }
        }
    } else {
        switch ($PixKey) {
            '420-8'  { return 'nv12' }
            '420-10' { return 'p010le' }
            '420-12' { return 'p012le' }
            '422-8'  { return 'yuyv422' }
            '422-10' { return 'y210le' }
            '422-12' { return 'y212le' }
            '444-8'  { return 'vuyx' }
            '444-10' { return 'xv30le' }
            '444-12' { return 'xv36le' }
        }
    }
    return 'nv12'
}

function New-ConcatLoopFile([string]$SrcFile, [int]$Repeat = 80) {
    $safe = ([System.IO.Path]::GetFileNameWithoutExtension($SrcFile) -replace '[^A-Za-z0-9_\-]', '_')
    $listPath = Join-Path $Script:RunDir ("concat_${safe}.txt")
    $escaped = ($SrcFile -replace '\\', '/') -replace "'", "'\''"
    $line = "file '$escaped'"
    $lines = New-Object System.Collections.Generic.List[string]($Repeat)
    for ($i = 0; $i -lt $Repeat; $i++) { $lines.Add($line) }
    [System.IO.File]::WriteAllLines($listPath, $lines, (New-Object System.Text.UTF8Encoding($false)))
    return $listPath
}

function Get-DecodeArgs {
    param([string]$Target,[string]$Codec,[string]$File,[int]$Loop,[int]$Trim,[switch]$XErr,[int]$MaxFrames = 0,[int]$GpuIndex = -1,[bool]$ZeroCopy = $true,[switch]$LegacyNv,[switch]$ForceD3d)
    $d = $DecMap[$Codec]
    $vend = Get-TargetVendor $Target
    $decCheck = Get-DecoderName $Target $Codec
    if (-not $decCheck) { return $null }
    $a = @('-hide_banner','-nostdin','-nostats','-benchmark')
    if ($XErr) { $a += '-xerror' }
    switch ($vend) {
        'nv' {
            $nvIdx = if ($GpuIndex -ge 0) { $GpuIndex } else { 0 }
            $useCuvid = ($LegacyNv -or $d.Nv -eq 'mjpeg_cuvid')
            if ($useCuvid) {
                $cuvidDec = [string]$d.NvLegacy
                if (-not $cuvidDec) { return $null }
                if ($ZeroCopy) {
                    $a += @('-init_hw_device',"cuda=cu:$nvIdx",'-hwaccel','cuda','-hwaccel_device','cu','-hwaccel_output_format','cuda')
                }
                $a += @('-gpu', "$nvIdx", '-c:v', $cuvidDec)
            } else {
                # 现代 NVDEC 硬件解码通路 (支持 Blackwell 4:2:2 / H.264 10-bit / HEVC 4:4:4 等全部硬件原生规格)
                $a += @('-init_hw_device',"cuda=cu:$nvIdx",'-hwaccel','cuda','-hwaccel_device','cu')
                if ($ZeroCopy) { $a += @('-hwaccel_output_format','cuda') }
                $a += @('-c:v', [string]$d.Nv)
            }
        }
        'intel' {
            # 通过 D3D11VA DXGI 序号显式派生 QSV 设备, 解决核显 + Arc 独显双 Intel 卡串卡问题
            $a += (Get-D3d11DeviceInitArgs $Target 'intel') + @('-init_hw_device','qsv=hw@d3d')
            if ($ZeroCopy) { $a += @('-hwaccel','qsv','-hwaccel_device','hw','-hwaccel_output_format','qsv') }
            $a += @('-c:v', [string]$d.In)
        }
        'sw'    { $a += @('-c:v', [string]$d.Sw) }
        default {
            if ($vend -eq 'amd' -and $d.Amf -and -not $ForceD3d) {
                $a += (Get-D3d11DeviceInitArgs $Target 'amd') + @('-init_hw_device','amf=hw@d3d')
                if ($ZeroCopy) { $a += @('-hwaccel','amf','-hwaccel_device','hw','-hwaccel_output_format','amf') }
                $a += @('-c:v', [string]$d.Amf)
            } else {
                $a += (Get-D3d11HwArgs $Target $vend -ZeroCopy:$ZeroCopy) + @('-c:v', [string]$d.D3d)
            }
        }
    }
    if ($Loop -gt 1) {
        # src_v4 单文件已内含 600/360/180 连续帧, concat 仅重复 80 次即可提供 14,400~48,000 帧并降低 95% 文件重开开销
        $concatFile = New-ConcatLoopFile -SrcFile $File -Repeat ([math]::Min(80, $Loop))
        $a += @('-f', 'concat', '-safe', '0', '-i', $concatFile)
    } else {
        $a += @('-i', $File)
    }
    if ($Trim -gt 0) { $a += @('-t', $Trim) }
    if ($MaxFrames -gt 0) { $a += @('-frames:v', "$MaxFrames") }
    $a += @('-an', '-f', 'null', '-')
    return $a
}

function Get-EncodeArgs {
    param([string]$Target,[string]$Codec,[int]$W,[int]$H,[int]$Fps,[int]$Frames,[string]$Preset,[int]$Q,[string]$File,[int]$Trim,[string]$PixKey='420-8',[int]$GpuIndex = -1,[bool]$NoDisk = $true,[string]$BenchMode = 'gpu',[bool]$UniformBitrate = $false,[string]$FeedMode = 'auto')
    $e = $EncMap[$Codec]
    $vend = Get-TargetVendor $Target
    $enc = Get-EncoderName $Target $Codec $PixKey
    if (-not $enc) { return @{ Args=$null; Out=$null; ProbeArgs=$null; ProbeOut=$null; ProbeFrames=0; ProbeLavfi=''; SeedFrames=0; FeedLabel='' } }
    $pix = Get-PixFmt $PixKey
    $probeExt = if ($Codec -in @('vp8','vp9')) { 'webm' } else { 'mkv' }
    $probeMux = if ($Codec -in @('vp8','vp9')) { 'webm' } else { 'matroska' }
    $out = Join-Path $RunDir ("enc_$Target`_$Codec`_${PixKey}_$W`x$H`_$Preset.$probeExt")
    $nvIdx = if ($GpuIndex -ge 0) { $GpuIndex } else { 0 }

    # 硬件设备显式绑定参数 (确保多显卡机器精确命中被测卡)
    $hwDevArgs = switch ($vend) {
        'nv'    { @('-init_hw_device', "cuda=cu:$nvIdx") }
        'intel' { (Get-D3d11DeviceInitArgs $Target 'intel') + @('-init_hw_device', 'qsv=hw@d3d') }
        'amd'   { (Get-D3d11DeviceInitArgs $Target 'amd') }
        default { @() }
    }

    # 编码器与码率控制参数
    $br = if ($UniformBitrate) { Get-TargetBitrate $W $H } else { '' }
    $encArgs = @()
    switch ($vend) {
        'nv' {
            $encArgs += @('-gpu', "$nvIdx")
            if ($br) { $encArgs += @('-c:v',$enc,'-preset',$Preset,'-rc','vbr','-b:v',$br,'-maxrate',$br) }
            else     { $encArgs += @('-c:v',$enc,'-preset',$Preset,'-rc','vbr','-cq',$Q,'-b:v','0') }
            # HEVC 显式启用 High Tier, 解除 Main Tier 固定码率封顶 (12M/25M/60M), 让 4:4:4 与 10-bit 按真实质量档编码
            if ($Codec -eq 'hevc') { $encArgs += @('-tier', 'high') }
        }
        'intel' {
            if ($br) {
                $encArgs += @('-c:v',$enc,'-preset',$QsvPreset[$Preset],'-b:v',$br,'-maxrate',$br)
            } elseif ($Codec -eq 'vp9') {
                # Intel oneVPL vp9_qsv 的 ICQ 模式在第 15 帧后存在驱动级码率塌缩 (~0.2-0.5Mbps), 改用标准 VBR 码率档确保稳态码率与画质正常
                $vp9Br = Get-TargetBitrate $W $H
                $encArgs += @('-c:v',$enc,'-preset',$QsvPreset[$Preset],'-b:v',$vp9Br)
            } else {
                $encArgs += @('-c:v',$enc,'-preset',$QsvPreset[$Preset],'-global_quality',$Q)
            }
        }
        'amd' {
            if ($br) {
                $encArgs += @('-c:v',$enc,'-rc','vbr_peak','-b:v',$br,'-maxrate',$br,'-quality',$AmfQual[$Preset])
            } elseif ($Codec -eq 'hevc') {
                $encArgs += @('-c:v',$enc,'-rc','cqp','-qp_i',"$Q",'-qp_p',"$Q",'-quality',$AmfQual[$Preset])
            } elseif ($Codec -eq 'av1') {
                $encArgs += @('-c:v',$enc,'-rc','qvbr','-qvbr_quality_level',"$Q",'-quality',$AmfQual[$Preset])
            } else {
                $encArgs += @('-c:v',$enc,'-rc','cqp','-qp_i',"$Q",'-qp_p',"$Q",'-qp_b',"$Q",'-quality',$AmfQual[$Preset])
            }
        }
        'sw' {
            $vp9Cu = if ($Vp9CpuUsed.ContainsKey($Preset)) { $Vp9CpuUsed[$Preset] } else { '5' }
            if ($br) {
                if ($enc -eq 'libsvtav1')     { $encArgs += @('-c:v',$enc,'-preset',$SvtPreset[$Preset],'-rc','1','-b:v',$br,'-svtav1-params','tile-columns=1:tile-rows=1') }
                elseif ($enc -eq 'libaom-av1'){ $encArgs += @('-c:v',$enc,'-cpu-used','8','-row-mt','1','-tiles','2x2','-b:v',$br) }
                elseif ($Codec -in @('vp9','vp8')) { $encArgs += @('-c:v',$enc,'-deadline','good','-cpu-used',$vp9Cu,'-row-mt','1','-tile-columns','2','-b:v',$br) }
                else { $encArgs += @('-c:v',$enc,'-preset',$SwPreset[$Preset],'-b:v',$br) }
            } else {
                switch ($e.QStyle) {
                    'crf' {
                        if ($enc -eq 'libsvtav1')      { $encArgs += @('-c:v',$enc,'-preset',$SvtPreset[$Preset],'-crf',$Q,'-svtav1-params','tile-columns=1:tile-rows=1') }
                        elseif ($enc -eq 'libaom-av1') { $encArgs += @('-c:v',$enc,'-cpu-used','8','-row-mt','1','-tiles','2x2','-crf',$Q,'-b:v','0') }
                        else { $encArgs += @('-c:v',$enc,'-preset',$SwPreset[$Preset],'-crf',$Q) }
                    }
                    'vp9' { $encArgs += @('-c:v',$enc,'-deadline','good','-cpu-used',$vp9Cu,'-row-mt','1','-tile-columns','2','-crf',$Q,'-b:v','0') }
                    'qv'  { $encArgs += @('-c:v',$enc,'-q:v',([math]::Round($Q / 51 * 29) + 2)) }
                    'qp'  { $encArgs += @('-c:v',$enc,'-qp',$Q) }
                }
            }
        }
    }

    # 24 帧能力与客观画质校验探针: 原生全分辨率 + 真位深/色度 + 标准动态噪点, 覆盖完整 GOP 内 P/B 帧;
    # 在 lavfi 内用 trim=end_frame 精确限定帧数, 避免 d=Round(N/Fps) 四舍五入多出尾部帧
    $probeFrames = $Script:EncProbeFrames
    $probeLavfi = "testsrc2=s=${W}x${H}:r=${Fps},format=${pix},noise=alls=6:allf=t:all_seed=42,trim=end_frame=${probeFrames}"
    $probeOut = Join-Path $RunDir ("probe_$Target`_$Codec`_${PixKey}_$W`x$H`_$Preset.$probeExt")
    $probeArgs = @('-hide_banner','-y','-nostdin','-nostats') + $hwDevArgs + @('-f','lavfi','-i',$probeLavfi,'-frames:v',"$probeFrames")
    if ($pix) { $probeArgs += @('-pix_fmt', $pix) }
    $probeArgs += $encArgs + @('-f', $probeMux, $probeOut)

    # 正式测速输入流水线: 软硬件使用完全一致的全分辨率动态噪点源, 杜绝低分辨率马赛克放大作弊
    $effFeed = if ($FeedMode -ne 'auto') { $FeedMode } elseif ($BenchMode -eq 'gpu' -and $vend -ne 'sw') { 'vram' } else { 'cpu' }
    $seedN = if ($W -ge 7680 -or $H -ge 4320) { 6 } else { 12 }
    $seedDur = [math]::Round($seedN / [double][math]::Max(1, $Fps), 3)
    $baseHdr = @('-hide_banner','-y','-nostdin','-nostats','-benchmark') + $hwDevArgs
    $feedLabel = ''
    $useSeedFrames = 0

    if ($File) {
        $a = @($baseHdr)
        switch ($vend) {
            'nv'    { $a += @('-hwaccel','cuda','-hwaccel_device','cu','-hwaccel_output_format','cuda') }
            'intel' { $a += @('-hwaccel','qsv','-hwaccel_device','hw','-hwaccel_output_format','qsv') }
            'sw'    { }
            default { $a += @('-hwaccel','d3d11va','-hwaccel_device','d3d','-hwaccel_output_format','d3d11') }
        }
        $a += @('-i', $File)
        if ($Trim -gt 0) { $a += @('-t', $Trim) }
        if ($pix -and $vend -eq 'sw') { $a += @('-pix_fmt', $pix) }
        $feedLabel = '文件转码'
    } elseif ($effFeed -eq 'vram' -and $vend -in @('nv','intel','amd')) {
        # 纯显卡模式: 预生成少量原生全分辨率高复杂度种子帧并上传驻留显存, 稳态期零 CPU swscale / 零 PCIe 传输
        $upFmt = Get-HwUploadPixFmt $vend $PixKey
        $srcLavfi = "testsrc2=s=${W}x${H}:r=${Fps}:d=${seedDur},format=${pix},noise=alls=6:allf=t:all_seed=42"
        $vfChain = switch ($vend) {
            'nv'    { "format=${upFmt},hwupload,loop=loop=-1:size=${seedN}:start=0" }
            'intel' { "format=${upFmt},hwupload,loop=loop=-1:size=${seedN}:start=0,hwmap=derive_device=qsv,format=qsv" }
            'amd'   { "format=${upFmt},hwupload,loop=loop=-1:size=${seedN}:start=0" }
        }
        $fltDev = if ($vend -eq 'nv') { 'cu' } else { 'd3d' }
        $a = @($baseHdr) + @('-filter_hw_device',$fltDev,'-f','lavfi','-i',$srcLavfi,'-vf',$vfChain)
        $useSeedFrames = $seedN
        $feedLabel = '显存驻留零拷贝'
    } elseif ($effFeed -eq 'ramloop') {
        # 显存纹理格式受限时的回退通道: 在系统内存预转换种子帧后循环喂帧, 稳态期仍消除逐帧 CPU 渲染与 swscale
        $upFmt2 = if ($vend -in @('nv','intel','amd')) { Get-HwUploadPixFmt $vend $PixKey } else { $pix }
        $srcLavfi2 = "testsrc2=s=${W}x${H}:r=${Fps}:d=${seedDur},format=${pix},noise=alls=6:allf=t:all_seed=42"
        $a = @($baseHdr) + @('-f','lavfi','-i',$srcLavfi2,'-vf',"format=${upFmt2},loop=loop=-1:size=${seedN}:start=0")
        if ($pix) { $a += @('-pix_fmt', $pix) }
        $useSeedFrames = $seedN
        $feedLabel = '预渲染内存环喂帧'
    } else {
        # 平台综合模式 / CPU 软件编码: 原生全分辨率 + 真位深色度 + 动态噪点实时 CPU 喂帧
        $fullLavfi = "testsrc2=s=${W}x${H}:r=${Fps},format=${pix},noise=alls=6:allf=t:all_seed=42"
        $a = @($baseHdr) + @('-f','lavfi','-i',$fullLavfi)
        if ($pix) { $a += @('-pix_fmt', $pix) }
        $feedLabel = if ($vend -eq 'sw') { 'CPU 原生喂帧' } else { '平台综合·全分辨率CPU喂帧' }
    }

    if ($NoDisk) {
        # 输出至内核空设备 NUL: VP8/VP9 使用零簇缓冲的 IVF 逐帧封装, 其他格式用 100ms 簇刷新 Matroska, 确保零写盘同时 -progress 精确统计实测码率
        if ($Codec -in @('vp8','vp9')) {
            $benchArgs = @($a) + $encArgs + @('-flush_packets', '1', '-f', 'ivf', 'NUL')
        } else {
            $benchArgs = @($a) + $encArgs + @('-flush_packets', '1', '-cluster_size_limit', '32768', '-cluster_time_limit', '100', '-f', $probeMux, 'NUL')
        }
        return @{ Args=$benchArgs; Out=$null; ProbeArgs=$probeArgs; ProbeOut=$probeOut; ProbeFrames=$probeFrames; SeedFrames=$useSeedFrames; FeedLabel=$feedLabel; ProbeLavfi=$probeLavfi }
    }
    $a += $encArgs + @('-f', $probeMux, $out)
    return @{ Args=$a; Out=$out; ProbeArgs=$probeArgs; ProbeOut=$probeOut; ProbeFrames=$probeFrames; SeedFrames=$useSeedFrames; FeedLabel=$feedLabel; ProbeLavfi=$probeLavfi }
}

# 硬件解码防静默回退软解检测:
# 1) 检查 stderr 中的 hwaccel 失败 / 回退提示
# 2) 在 ZeroCopy 硬解模式下核对 Output #0 的实际输出表面格式: 若输出不是硬件表面 (cuda/qsv/d3d11/amf/dxva2_vld), 说明 FFmpeg 静默走了 CPU 软解!
function Test-DecodeSwFallback([string]$ErrText, [bool]$ExpectHwSurface = $false) {
    if (-not $ErrText) { return $false }
    if ($ErrText -match '(?i)Failed setup for format (d3d11|cuda|qsv|amf)|hwaccel initialisation returned error|Falling back to software|No support for codec .* on device') {
        return $true
    }
    if ($ExpectHwSurface -and $ErrText -match 'Output #0[\s\S]*?Stream #0:0:\s*Video:\s*wrapped_avframe,\s*([A-Za-z0-9_]+)') {
        $outSurf = $Matches[1].ToLowerInvariant()
        if ($outSurf -notin @('cuda','qsv','d3d11','dxva2_vld','amf','amf_surface','vulkan','vaapi','d3d12')) {
            return $true
        }
    }
    return $false
}

function Measure-PairPsnr(
    [string]$CodedFile,
    [string]$RefLavfi,
    [string]$RefFile,
    [string[]]$HwDecArgs,
    [string]$PixFmt = '',
    [int]$MaxFrames = 0,
    [int]$TimeoutSec = 30
) {
    $psnrErr = Join-Path $Script:RunDir ("psnr_" + [guid]::NewGuid().ToString("N").Substring(0,8) + ".err")
    try {
        $pa = @('-hide_banner','-nostdin')
        if ($HwDecArgs -and $HwDecArgs.Count) {
            $pa += $HwDecArgs + @('-i', $CodedFile, '-i', $RefFile)
        } elseif ($RefLavfi) {
            $pa += @('-i', $CodedFile, '-f', 'lavfi', '-i', $RefLavfi)
        } else {
            return $null
        }
        # 强制按帧序号对齐 (消除容器 1/1000 与 lavfi 1/30 时基错位), 并在目标平面像素格式下比对以避免色度位置重采样污染
        $cmpPix = if ($PixFmt) { $PixFmt } else { 'yuv444p16le' }
        $fc = "[0:v]settb=AVTB,setpts=N,format=${cmpPix}[a];[1:v]settb=AVTB,setpts=N,format=${cmpPix}[b];[a][b]psnr=shortest=1"
        $pa += @('-filter_complex', $fc)
        if ($MaxFrames -gt 0) { $pa += @('-frames:v', "$MaxFrames") }
        $pa += @('-f','null','-')
        $p = Start-Process -FilePath $Script:FF -ArgumentList (ArgStr $pa) -NoNewWindow -PassThru `
            -RedirectStandardError $psnrErr -RedirectStandardOutput ($psnrErr + '.out')
        try { $null = $p.Handle } catch { }
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $waitSec = [math]::Max(6, $TimeoutSec)
        $timedOut = $false
        while (-not $p.HasExited) {
            if ('System.Windows.Forms.Application' -as [type]) {
                try { [System.Windows.Forms.Application]::DoEvents() } catch { }
            }
            Start-Sleep -Milliseconds 15
            if ($Script:StopGen) { try { $p.Kill() } catch { }; break }
            if ($sw.Elapsed.TotalSeconds -gt $waitSec) { $timedOut = $true; try { $p.Kill() } catch { }; break }
        }
        try { $p.WaitForExit() } catch { }
        if ($Script:StopGen -or $timedOut) { return $null }
        $txt = Read-ErrText $psnrErr 32768
        if ($txt -match 'PSNR\s+y:\S+.*?\baverage:([0-9\.]+|inf)') {
            $v = $Matches[1]
            if ($v -eq 'inf') { return 99.9 }
            $d = 0.0
            if ([double]::TryParse($v, [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$d)) {
                return [math]::Round($d, 1)
            }
        }
        return $null
    } catch { return $null }
    finally { Remove-Item -LiteralPath $psnrErr, ($psnrErr + '.out') -Force -ErrorAction SilentlyContinue }
}

# 编码实测校验探针: 实际编出完整 GOP 探针码流, 用 ffprobe 校验真实像素格式 + 全帧客观画质 PSNR (dB) 阈值拦截
function Invoke-EncodePixProbe($Run) {
    if (-not $Run.ProbeArgs -or -not $Run.ProbeOut) { return @{ Ok=$false; Pix=$null; Psnr=$null; Reason='缺少编码探针参数'; Sec=0 } }
    $probeErr = $Run.ErrFile + '.probe'
    Remove-Item -LiteralPath $Run.ProbeOut, $probeErr, ($probeErr + '.out') -Force -ErrorAction SilentlyContinue
    $swp = [Diagnostics.Stopwatch]::StartNew()
    try {
        $p = Start-Process -FilePath $Script:FF -ArgumentList (ArgStr $Run.ProbeArgs) `
            -NoNewWindow -PassThru -RedirectStandardError $probeErr -RedirectStandardOutput ($probeErr + '.out')
        try { $null = $p.Handle } catch { }
        while (-not $p.HasExited) {
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 20
            if ($Script:StopGen -or $swp.Elapsed.TotalSeconds -gt 45) { try { $p.Kill() } catch { }; break }
        }
        try { $p.WaitForExit() } catch { }
        $swp.Stop()
        if ($Script:StopGen) { return @{ Ok=$false; Pix=$null; Psnr=$null; Reason='测试已手动停止'; Sec=[math]::Round($swp.Elapsed.TotalSeconds, 2) } }
        $exitCode = -1
        try { $exitCode = [int]$p.ExitCode } catch { }
        $txt = Read-ErrText $probeErr 65536
        $real = Get-FilePixFmt $Run.ProbeOut
        if ($exitCode -ne 0 -or -not $real) {
            $why = Get-ErrReason $txt
            if (-not $why) { $why = '编码器无法输出有效码流' }
            return @{ Ok=$false; Pix=$real; Psnr=$null; Reason=$why; Sec=[math]::Round($swp.Elapsed.TotalSeconds, 2) }
        }
        if (-not (Test-PixOk $Run.Combo $real)) {
            return @{ Ok=$false; Pix=$real; Psnr=$null; Reason="编码器不支持 $(Get-PixFmt $Run.Combo)，实测输出 $real"; Sec=[math]::Round($swp.Elapsed.TotalSeconds, 2) }
        }
        $psnrDb = $null
        if ($Script:BenchSpeed -ne 'quick' -and $Run.PSObject.Properties['ProbeLavfi'] -and $Run.ProbeLavfi) {
            $targetPix = Get-PixFmt $Run.Combo
            $psnrDb = Measure-PairPsnr -CodedFile $Run.ProbeOut -RefLavfi $Run.ProbeLavfi -RefFile '' -HwDecArgs @() -PixFmt $targetPix -MaxFrames 0 -TimeoutSec 30
            if ($Script:StopGen) {
                return @{ Ok=$false; Pix=$real; Psnr=$null; Reason='测试已手动停止'; Sec=[math]::Round($swp.Elapsed.TotalSeconds, 2) }
            }
            if ($null -eq $psnrDb) {
                return @{ Ok=$false; Pix=$real; Psnr=$null; Reason='编码画质校验失败 (PSNR 计算异常或解码超时)'; Sec=[math]::Round($swp.Elapsed.TotalSeconds, 2) }
            }
            if ($psnrDb -lt $Script:EncMinPsnrDb) {
                return @{ Ok=$false; Pix=$real; Psnr=$psnrDb; Reason="编码画面失真异常 (PSNR ${psnrDb}dB < $($Script:EncMinPsnrDb)dB)"; Sec=[math]::Round($swp.Elapsed.TotalSeconds, 2) }
            }
        }
        $probeMbps = $null
        try {
            $pLen = (Get-Item -LiteralPath $Run.ProbeOut -ErrorAction Stop).Length
            $probeN = if ($Run.PSObject.Properties['ProbeFrames'] -and $Run.ProbeFrames -gt 0) { [double]$Run.ProbeFrames } else { [double]$Script:EncProbeFrames }
            $pDur = $probeN / [double][math]::Max(1, $Script:SoloFps)
            if ($pLen -gt 256 -and $pDur -gt 0.01) {
                $probeMbps = [math]::Round(($pLen * 8.0) / $pDur / 1000000.0, 2)
            }
        } catch { }
        return @{ Ok=$true; Pix=$real; Psnr=$psnrDb; ProbeMbps=$probeMbps; Reason=''; Sec=[math]::Round($swp.Elapsed.TotalSeconds, 2) }
    } catch {
        return @{ Ok=$false; Pix=$null; Psnr=$null; Reason="编码校验异常: $($_.Exception.Message)"; Sec=[math]::Round($swp.Elapsed.TotalSeconds, 2) }
    } finally {
        Remove-Item -LiteralPath $Run.ProbeOut, $probeErr, ($probeErr + '.out') -Force -ErrorAction SilentlyContinue
    }
}

function Start-FFRun {
    param($Run, [switch]$NoUiUpdate)
    if ($Run.Args -eq $null) { return }
    Remove-Item -LiteralPath $Run.ErrFile, $Run.ProgFile -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath ($Run.ErrFile + ".out") -ErrorAction SilentlyContinue
    $runArgs = @($Run.Args)
    if (-not ($runArgs -contains '-stats_period')) {
        $runArgs = @('-stats_period', '0.1') + $runArgs
    }
    if (-not ($runArgs -contains '-progress')) {
        $runArgs = @('-progress', $Run.ProgFile) + $runArgs
    }
    $Run.Sw = [Diagnostics.Stopwatch]::StartNew()
    $Run.Proc = Start-Process -FilePath $Script:FF -ArgumentList (ArgStr $runArgs) `
        -NoNewWindow -PassThru -RedirectStandardError $Run.ErrFile `
        -RedirectStandardOutput ($Run.ErrFile + ".out")
    try { $null = $Run.Proc.Handle } catch { }
    # ---- 稳态差值编解码窗口 (快速体检 0.4s / 标准 2.0s / 精准 5.0s) ----
    # 1) 在循环内直接完成 UI 帧率刷新与固定周期功耗采样, 彻底解除对 Timer_Tick 重入的依赖
    # 2) 将超时与稳态窗口脱钩: 只要帧数仍在正常推进, 必须等 frame >= $minWarmFrames (越过全部种子帧上传与 Lookahead) 锁定 $baseLocked 后再计 $win 秒稳态窗口
    # 3) 极慢任务优先在“新帧刚产出”的帧边界截断; 若确需在两帧之间强杀, 分母必须取实际截止时间 $killSec 而不是旧帧时间戳 $lastSec
    $win = Get-BenchDuration
    $isQuick = ($Script:BenchSpeed -eq 'quick')
    $warmup = if ($isQuick) { 0.0 } else { 0.30 }
    $seedWarm = if ($Run.PSObject.Properties['SeedFrames'] -and $Run.SeedFrames -gt 0) { [int]$Run.SeedFrames } else { 0 }
    $minWarmFrames = if ($seedWarm -gt 0) { $seedWarm + 2 } else { 2 }
    $stallLimit = 20.0                                          # 出帧后连续无新帧推进的卡死保护阈值 (兼容长 Lookahead 缓冲)
    $maxWarmSec = [math]::Max(45.0, $win + 30.0)                # 极慢任务预热上限 (仍推进帧数时不因 $win 提前强杀)
    $maxSlowSteadyGrace = [math]::Max(15.0, $win + 12.0)        # 极慢任务稳态窗口等待下一帧边界的宽限上限
    $measSw = [Diagnostics.Stopwatch]::StartNew()
    $powSw  = [Diagnostics.Stopwatch]::StartNew()
    $uiSw   = [Diagnostics.Stopwatch]::StartNew()
    $started = $false; $firstFrames = 0; $firstSec = 0.0; $firstBytes = [int64]0
    $baseLocked = $false; $baseFrames = 0; $baseSec = 0.0; $baseBytes = [int64]0
    $lastFrames = 0; $lastSec = 0.0; $lastBytes = [int64]0
    $powPrimed = $false
    $killedByUs = $false
    $stoppedOnFrameEdge = $false
    $sampler = $null
    if ('GpuCodecCompare.ProgressSampler' -as [type]) {
        try {
            $sampler = New-Object GpuCodecCompare.ProgressSampler($Run.ProgFile, $measSw, $warmup, $minWarmFrames)
        } catch { $sampler = $null }
    }
    try {
    while ($true) {
        [System.Windows.Forms.Application]::DoEvents()
        if ($Script:StopGen) {
            $killedByUs = $true
            try { $Run.Proc.Kill() } catch { }
            break
        }
        Start-Sleep -Milliseconds 20
        $exitedNow = $Run.Proc.HasExited
        if ($sampler) {
            $snap = $sampler.GetSnapshot()
            $f = [int]$snap.LatestFrames
            $b = [int64]$snap.LatestBytes
            $frameAdvanced = ($f -gt $lastFrames)
            if ($snap.Started -and -not $started) {
                $started = $true
                $firstFrames = [int]$snap.FirstFrames
                $firstSec    = [double]$snap.FirstSec
                $firstBytes  = [int64]$snap.FirstBytes
                if ($frameAdvanced) {
                    $lastFrames = $f; $lastSec = [double]$snap.LatestSec; if ($b -gt $lastBytes) { $lastBytes = $b }
                }
                if ($isQuick) {
                    $killedByUs = $true
                    $stoppedOnFrameEdge = $true
                    try { $Run.Proc.Kill() } catch { }
                    break
                }
            } elseif ($frameAdvanced) {
                $lastFrames = $f; $lastSec = [double]$snap.LatestSec; if ($b -gt $lastBytes) { $lastBytes = $b }
            }
            if ($snap.BaseLocked -and -not $baseLocked) {
                $baseLocked = $true
                $baseFrames = [int]$snap.BaseFrames
                $baseSec    = [double]$snap.BaseSec
                $baseBytes  = [int64]$snap.BaseBytes
                # 锁定稳态窗口(种子帧全部上传显存、CPU 预热回落)后再重置并预热能量计数器基线, 彻底杜绝 CPU 种子生成瞬时尖峰污染显卡功耗
                if ($ckPow.Checked) {
                    $Run.Power = @()
                    Reset-PowerSamples
                    [void](Get-TargetPower -Key $Run.Target -NvIndex $Run.SmiIndex)
                    $powSw.Restart()
                    $powPrimed = $true
                }
            }
        } else {
            $prog = Read-Progress -Run $Run
            $f = [int]$prog.Frames
            $b = [int64]$prog.Bytes
            $frameAdvanced = ($f -gt $lastFrames)
            if ($frameAdvanced) {
                $nowSec = $measSw.Elapsed.TotalSeconds
                $lastFrames = $f; $lastSec = $nowSec; if ($b -gt $lastBytes) { $lastBytes = $b }
                if (-not $started) {
                    $started = $true; $firstFrames = $f; $firstSec = $nowSec; $firstBytes = $b
                    if ($isQuick) {
                        $killedByUs = $true
                        $stoppedOnFrameEdge = $true
                        try { $Run.Proc.Kill() } catch { }
                        break
                    }
                } elseif (-not $baseLocked) {
                    $elWarm = $nowSec - $firstSec
                    if ($elWarm -ge $warmup -and $f -ge $minWarmFrames) {
                        $baseLocked = $true; $baseFrames = $f; $baseSec = $nowSec; $baseBytes = $b
                        if ($ckPow.Checked) {
                            $Run.Power = @()
                            Reset-PowerSamples
                            [void](Get-TargetPower -Key $Run.Target -NvIndex $Run.SmiIndex)
                            $powSw.Restart()
                            $powPrimed = $true
                        }
                    }
                }
            }
        }
        if ($exitedNow) { break }

        # 极慢任务兜底: 若首帧后 0.8s 仍未锁定稳态基线, 则开始预热并采样
        if ($ckPow.Checked -and $started -and -not $powPrimed -and ($measSw.Elapsed.TotalSeconds - $firstSec) -ge 0.80) {
            Reset-PowerSamples
            [void](Get-TargetPower -Key $Run.Target -NvIndex $Run.SmiIndex)
            $powSw.Restart()
            $powPrimed = $true
        }
        if ($ckPow.Checked -and $powPrimed -and $powSw.ElapsedMilliseconds -ge 350) {
            $powSw.Restart()
            $pw = Get-TargetPower -Key $Run.Target -NvIndex $Run.SmiIndex
            if ($null -ne $pw) { $Run.Power += $pw }
            elseif ($Script:PowerReasons[$Run.Target] -like '*独立 SoC 模块*') { $Run.Power = @() }
        }
        if ($started -and $uiSw.ElapsedMilliseconds -ge 250) {
            $uiSw.Restart()
            if ($Run.RowIndex -ge 0 -and $Run.ColIndex -gt 0 -and $Run.RowIndex -lt $grid.Rows.Count -and $Run.ColIndex -lt $grid.Columns.Count) {
                $gc = $grid.Rows[$Run.RowIndex].Cells[$Run.ColIndex]
                $liveFps = if ($baseLocked -and ($measSw.Elapsed.TotalSeconds - $baseSec) -gt 0.15) {
                    [math]::Round(($lastFrames - $baseFrames) / ($measSw.Elapsed.TotalSeconds - $baseSec), 1)
                } else {
                    [math]::Round($lastFrames / [math]::Max(0.1, $measSw.Elapsed.TotalSeconds), 1)
                }
                $gc.Value = if ($isQuick) { "检测中..." } else { "$liveFps" }
                Set-CellVisualState $gc 'run'
            }
        }

        $now = $measSw.Elapsed.TotalSeconds
        if ($baseLocked) {
            # 稳态窗口已达标: 优先在刚产出新帧的帧边界截断; 若处于两帧之间则等待下一帧落地 (不超过宽限或卡死阈值)
            if ($frameAdvanced -and $lastFrames -gt $baseFrames -and ($lastSec - $baseSec) -ge ($win - 0.05)) {
                $killedByUs = $true
                $stoppedOnFrameEdge = $true
                try { $Run.Proc.Kill() } catch { }
                break
            }
            if (($now - $baseSec) -ge $maxSlowSteadyGrace -or ($now - $lastSec) -ge $stallLimit) {
                $killedByUs = $true
                try { $Run.Proc.Kill() } catch { }
                break
            }
        } elseif ($started) {
            # 预热阶段与 $win 脱钩: 只要帧数在推进就不强杀, 等待越过 $minWarmFrames 锁定 $baseLocked; 仅在长时无新帧卡死或超过预热硬上限时中止
            if (($now - $lastSec) -ge $stallLimit -or ($now - $firstSec) -ge $maxWarmSec) {
                $killedByUs = $true
                try { $Run.Proc.Kill() } catch { }
                break
            }
        } else {
            if ($Run.Sw.Elapsed.TotalSeconds -gt 60) {
                try { $Run.Proc.Kill() } catch { }
                break
            }
            $t = Read-ErrText $Run.ErrFile 65536
            if ($t -and (Get-ErrReason $t)) {
                try { $Run.Proc.Kill() } catch { }
                break
            }
        }
    }
    $killSec = $measSw.Elapsed.TotalSeconds
    if (-not $Run.Proc.HasExited) { try { $Run.Proc.WaitForExit(3000) } catch { } }
    $Run.Sw.Stop()
    if (-not $killedByUs) {
        if ($sampler) {
            $sampler.PollOnce()
            $snapEnd = $sampler.GetSnapshot()
            if ($snapEnd.Started -and -not $started) {
                $started = $true; $firstFrames = [int]$snapEnd.FirstFrames; $firstSec = [double]$snapEnd.FirstSec; $firstBytes = [int64]$snapEnd.FirstBytes
            }
            if ($snapEnd.BaseLocked -and -not $baseLocked) {
                $baseLocked = $true; $baseFrames = [int]$snapEnd.BaseFrames; $baseSec = [double]$snapEnd.BaseSec; $baseBytes = [int64]$snapEnd.BaseBytes
            }
            if ([int]$snapEnd.LatestFrames -gt $lastFrames) {
                $lastFrames = [int]$snapEnd.LatestFrames
                $lastSec    = [double]$snapEnd.LatestSec
                if ([int64]$snapEnd.LatestBytes -gt $lastBytes) { $lastBytes = [int64]$snapEnd.LatestBytes }
            }
        } else {
            $pFinal = Read-Progress -Run $Run
            if ($pFinal.Frames -gt $lastFrames) {
                $lastFrames = [int]$pFinal.Frames
                $lastSec = $killSec
                if ($pFinal.Bytes -gt $lastBytes) { $lastBytes = [int64]$pFinal.Bytes }
            }
        }
    }
    } finally {
        if ($sampler) { try { $sampler.Dispose() } catch { } }
    }
    if ($ckPow.Checked -and $Run.Power.Count -eq 0 -and $started -and ($Script:PowerReasons[$Run.Target] -notlike '*独立 SoC 模块*')) {
        $pwLast = Get-TargetPower -Key $Run.Target -NvIndex $Run.SmiIndex
        if ($null -ne $pwLast) { $Run.Power += $pwLast }
    }

    $timingNote = ''
    $usedDF = 0; $usedBytes = [int64]0
    # 若并非在帧边界截断 (两帧之间被迫超时强杀), 用实际截止时间 $killSec 作为窗口末端, 严禁用旧帧时间戳 $lastSec 虚高 FPS
    $midFrameKilled = ($killedByUs -and -not $stoppedOnFrameEdge -and (($killSec - $lastSec) -gt 0.20))
    $effEndSec = if ($midFrameKilled) { $killSec } else { $lastSec }
    if ($Script:StopGen) {
        $Run.Frames = 0; $Run.RTime = 0; $Run.FPS = $null
        $timingNote = '已手动停止'
    } elseif ($isQuick) {
        $Run.Frames = 0
        $Run.RTime = [math]::Round($Run.Sw.Elapsed.TotalSeconds, 2)
        $Run.FPS = $null
        $timingNote = "快速体检 (已确认出帧: $lastFrames 帧)"
    } elseif ($baseLocked -and $lastFrames -gt $baseFrames -and ($effEndSec - $baseSec) -ge 0.25) {
        $dF = $lastFrames - $baseFrames
        $dT = $effEndSec - $baseSec
        $rawFps = $dF / $dT
        $fps = [math]::Round($rawFps, $(if ($rawFps -lt 1.0) { 2 } else { 1 }))
        $Run.Frames = [int][math]::Max(1, [math]::Round($fps * 2.0))
        $Run.RTime = [math]::Round($dT, 2)
        $Run.FPS = $fps
        $usedDF = $dF; $usedBytes = [math]::Max([int64]0, ($lastBytes - $baseBytes))
        $timingNote = "稳态差值 +$dF 帧 / $([math]::Round($dT, 2))s"
    } elseif ($started -and $lastFrames -gt $firstFrames -and ($effEndSec - $firstSec) -ge 0.25) {
        $dF = $lastFrames - $firstFrames
        $dT = $effEndSec - $firstSec
        $rawFps = $dF / $dT
        $fps = [math]::Round($rawFps, $(if ($rawFps -lt 1.0) { 2 } else { 1 }))
        $Run.Frames = [int][math]::Max(1, [math]::Round($fps * 2.0))
        $Run.RTime = [math]::Round($dT, 2)
        $Run.FPS = $fps
        $usedDF = $dF; $usedBytes = [math]::Max([int64]0, ($lastBytes - $firstBytes))
        $timingNote = "差值 +$dF 帧 / $([math]::Round($dT, 2))s"
    } elseif ($started -and $lastFrames -gt 0) {
        $dT = [math]::Max(0.2, [math]::Max($lastSec, $killSec))
        $rawFps = $lastFrames / $dT
        $fps = [math]::Round($rawFps, $(if ($rawFps -lt 1.0) { 2 } else { 1 }))
        $Run.Frames = [int][math]::Max(1, [math]::Round($fps * 2.0))
        $Run.RTime = [math]::Round($dT, 2)
        $Run.FPS = $fps
        $usedDF = $lastFrames; $usedBytes = $lastBytes
        $timingNote = "单次采样 $lastFrames 帧 / $([math]::Round($dT, 2))s"
    } else {
        $Run.Frames = 0
        $Run.RTime = [math]::Round($Run.Sw.Elapsed.TotalSeconds, 2)
        $Run.FPS = $null
    }
    $Run | Add-Member -NotePropertyName TimingNote -NotePropertyValue $timingNote -Force

    $brMbps = $null
    if ($Run.Kind -eq '编码') {
        if ($usedDF -gt 0 -and $usedBytes -gt 0) {
            $vidSec = $usedDF / [double][math]::Max(1, $Script:SoloFps)
            if ($vidSec -gt 0.01) { $brMbps = [math]::Round(($usedBytes * 8.0) / $vidSec / 1000000.0, 2) }
        }
        if ($null -eq $brMbps -and $started -and $lastFrames -gt 0 -and $Run.PSObject.Properties['ProbeMbps'] -and $null -ne $Run.ProbeMbps) {
            $brMbps = $Run.ProbeMbps
        }
    }
    $Run | Add-Member -NotePropertyName BitrateMbps -NotePropertyValue $brMbps -Force

    # ---- 支持判定 (纯实测, 禁止静默回退软解或把中途崩溃的残缺结果当有效帧率) ----
    $t = Read-ErrText $Run.ErrFile
    $isHwDec = ($Run.Kind -eq '解码' -and (Get-TargetVendor $Run.Target) -ne 'sw')
    $expectHw = [bool]($isHwDec -and $Run.PSObject.Properties['ExpectHwSurface'] -and $Run.ExpectHwSurface)
    $swFallback = ($isHwDec -and (Test-DecodeSwFallback $t $expectHw))
    $earlyCrash = (-not $killedByUs -and -not $isQuick -and ($t -match '(?i)Error reinitializing filters|Impossible to convert|Reconfiguring filter graph|Conversion failed|Error (submitting|processing) packet|Failed to upload frame'))
    $Run | Add-Member -NotePropertyName EarlyCrash -NotePropertyValue $earlyCrash -Force
    $Run.Supported = (-not $Script:StopGen -and $started -and $lastFrames -gt 0 -and -not $swFallback -and -not $earlyCrash)
    if (-not $Run.Supported) {
        $Run.Frames = 0; $Run.FPS = $null; $Run.BitrateMbps = $null; $Run.PsnrDb = $null
        if ($Script:StopGen) {
            $Run.Note = '测试已手动停止'
        } elseif ($swFallback) {
            $Run.Note = "硬件解码失败并回退软解 (判定不支持)"
        } else {
            $Run.Note = Get-ErrReason $t
            if (-not $Run.Note) { $Run.Note = "无输出 (不支持或参数错误)" }
            if (($Run.Kind -eq '解码') -and ($Run.Note -match '^Conversion failed')) {
                $Run.Note = "解码器无输出 (不支持该位深/色度 或被驱动拒绝)"
            }
        }
    } else {
        if ($Run.Kind -eq '编码') {
            $vPix = if ($Run.PSObject.Properties['VerifiedPix'] -and $Run.VerifiedPix) { [string]$Run.VerifiedPix } else { '' }
            $feedLbl = if ($Run.PSObject.Properties['FeedLabel'] -and $Run.FeedLabel) { [string]$Run.FeedLabel } else { '无写盘测速' }
            $psnrTxt = if ($Run.PSObject.Properties['PsnrDb'] -and $null -ne $Run.PsnrDb) { " · PSNR $($Run.PsnrDb)dB" } else { '' }
            $brTxt   = if ($null -ne $Run.BitrateMbps) { " · 码率 $($Run.BitrateMbps)Mbps" } else { '' }
            if ($vPix) {
                $Run.Note = "实测输出 $vPix · $feedLbl$brTxt$psnrTxt"
            } elseif ($Run.ProbeArgs -and $Run.ProbeOut) {
                $pr = Invoke-EncodePixProbe $Run
                if (-not $pr.Ok) {
                    $Run.Supported = $false; $Run.Frames = 0; $Run.FPS = $null; $Run.BitrateMbps = $null; $Run.PsnrDb = $pr.Psnr; $Run.Note = $pr.Reason
                } else {
                    $Run.VerifiedPix = $pr.Pix
                    $Run.PsnrDb = $pr.Psnr
                    $psnrTxt = if ($null -ne $pr.Psnr) { " · PSNR $($pr.Psnr)dB" } else { '' }
                    $Run.Note = "实测输出 $($pr.Pix) · $feedLbl$brTxt$psnrTxt"
                }
            } elseif ($Run.OutFile) {
                $real = Get-FilePixFmt $Run.OutFile
                if (-not $real -or -not (Test-PixOk $Run.Combo $real)) {
                    $Run.Supported = $false; $Run.Frames = 0; $Run.FPS = $null
                    $Run.Note = if ($real) { "编码器不支持 $(Get-PixFmt $Run.Combo)，实测输出 $real" } else { "编码器未输出有效码流" }
                } else { $Run.Note = "输出 $real$brTxt" }
            }
        } elseif ($Run.DecodePath) {
            $psnrDec = if ($Run.PSObject.Properties['PsnrDb'] -and $null -ne $Run.PsnrDb) { " · 校验PSNR $($Run.PsnrDb)dB" } else { '' }
            $Run.Note = "$($Run.DecodePath)$psnrDec"
        }
    }
    if (-not $NoUiUpdate) {
        $Run.Done = $true
        Update-RunRow $Run
    }
}

# 独立后台高精度 -progress 采样器:
#   1) 仅解析已以换行符完整落盘、且带 progress=continue / progress=end 结束标记的完整快照块，彻底杜绝尾部半行竞争截断
#   2) 在独立后台线程每 10ms 轮询并直接用 Stopwatch 打戳，与主 UI 线程 DoEvents() 及同步功耗 API 阻塞完全解耦
if (-not ('GpuCodecCompare.ProgressSampler' -as [type])) {
    try {
        $progSamplerCs = @'
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace GpuCodecCompare
{
    public sealed class ProgressSnapshot
    {
        public bool Started;
        public int FirstFrames;
        public double FirstSec;
        public long FirstBytes;
        public bool BaseLocked;
        public int BaseFrames;
        public double BaseSec;
        public long BaseBytes;
        public int LatestFrames;
        public double LatestSec;
        public long LatestBytes;
    }

    public sealed class ProgressSampler : IDisposable
    {
        private readonly string _path;
        private readonly Stopwatch _sw;
        private readonly double _warmupSec;
        private readonly int _minWarmFrames;
        private readonly object _gate = new object();
        private readonly Thread _thread;
        private volatile bool _stop;
        private long _lastLen = -1;

        private bool _started;
        private int _firstFrames;
        private double _firstSec;
        private long _firstBytes;
        private bool _baseLocked;
        private int _baseFrames;
        private double _baseSec;
        private long _baseBytes;
        private int _latestFrames;
        private double _latestSec;
        private long _latestBytes;

        public ProgressSampler(string path, Stopwatch sw, double warmupSec, int minWarmFrames)
        {
            _path = path ?? "";
            _sw = sw;
            _warmupSec = warmupSec;
            _minWarmFrames = minWarmFrames;
            _thread = new Thread(RunLoop) { IsBackground = true, Name = "FFProgressSampler" };
            _thread.Start();
        }

        public static bool ParseLatestCompleteBlock(string path, out int frames, out long bytes)
        {
            frames = 0;
            bytes = 0;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                string raw;
                bool seeked = false;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length <= 0) return false;
                    if (fs.Length > 8192)
                    {
                        fs.Seek(-8192, SeekOrigin.End);
                        seeked = true;
                    }
                    using (var sr = new StreamReader(fs, Encoding.UTF8, false, 4096, true))
                    {
                        raw = sr.ReadToEnd();
                    }
                }
                if (string.IsNullOrEmpty(raw)) return false;
                // 仅处理以换行符完整结束的内容，丢弃文件尾部可能正在写入的半行
                int lastNl = raw.LastIndexOf('\n');
                if (lastNl < 0) return false;
                int startIdx = 0;
                if (seeked)
                {
                    int firstNl = raw.IndexOf('\n');
                    if (firstNl < 0 || firstNl >= lastNl) return false;
                    startIdx = firstNl + 1;
                }
                string complete = raw.Substring(startIdx, lastNl - startIdx);
                string[] lines = complete.Split('\n');
                bool foundBlock = false;
                bool hasFrame = false;
                int curF = 0;
                long curB = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i].Trim();
                    if (ln.Length == 0) continue;
                    if (ln.StartsWith("frame=", StringComparison.Ordinal))
                    {
                        int v;
                        if (int.TryParse(ln.Substring(6).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                        {
                            curF = v;
                            hasFrame = true;
                        }
                    }
                    else if (ln.StartsWith("total_size=", StringComparison.Ordinal))
                    {
                        long bv;
                        if (long.TryParse(ln.Substring(11).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out bv) && bv >= 0)
                        {
                            curB = bv;
                        }
                    }
                    else if (ln == "progress=continue" || ln == "progress=end")
                    {
                        if (hasFrame)
                        {
                            frames = curF;
                            bytes = curB;
                            foundBlock = true;
                        }
                        hasFrame = false;
                        curF = 0;
                        curB = 0;
                    }
                }
                return foundBlock;
            }
            catch
            {
                return false;
            }
        }

        public void PollOnce()
        {
            if (string.IsNullOrEmpty(_path)) return;
            try
            {
                if (!File.Exists(_path)) return;
                long len;
                using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    len = fs.Length;
                }
                if (len <= 0 || len == _lastLen) return;
                int f;
                long b;
                if (!ParseLatestCompleteBlock(_path, out f, out b)) return;
                _lastLen = len;
                double nowSec = _sw.Elapsed.TotalSeconds;
                lock (_gate)
                {
                    if (f > _latestFrames)
                    {
                        _latestFrames = f;
                        _latestSec = nowSec;
                        if (b > _latestBytes) _latestBytes = b;
                        if (!_started)
                        {
                            _started = true;
                            _firstFrames = f;
                            _firstSec = nowSec;
                            _firstBytes = b;
                        }
                        else if (!_baseLocked)
                        {
                            double elWarm = nowSec - _firstSec;
                            if (elWarm >= _warmupSec && f >= _minWarmFrames)
                            {
                                _baseLocked = true;
                                _baseFrames = f;
                                _baseSec = nowSec;
                                _baseBytes = b;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private void RunLoop()
        {
            while (!_stop)
            {
                PollOnce();
                if (_stop) break;
                Thread.Sleep(10);
            }
        }

        public ProgressSnapshot GetSnapshot()
        {
            lock (_gate)
            {
                return new ProgressSnapshot
                {
                    Started = _started,
                    FirstFrames = _firstFrames,
                    FirstSec = _firstSec,
                    FirstBytes = _firstBytes,
                    BaseLocked = _baseLocked,
                    BaseFrames = _baseFrames,
                    BaseSec = _baseSec,
                    BaseBytes = _baseBytes,
                    LatestFrames = _latestFrames,
                    LatestSec = _latestSec,
                    LatestBytes = _latestBytes
                };
            }
        }

        public void Dispose()
        {
            _stop = true;
            try { if (_thread != null && _thread.IsAlive) _thread.Join(200); } catch { }
        }
    }
}
'@
        Add-Type -TypeDefinition $progSamplerCs -ErrorAction Stop
    } catch { }
}

function Read-Progress {
    param($Run)
    $frames = 0; $bytes = [int64]0
    if (-not $Run -or -not $Run.ProgFile -or -not (Test-Path -LiteralPath $Run.ProgFile)) {
        return @{ Frames = 0; Bytes = [int64]0 }
    }
    if ('GpuCodecCompare.ProgressSampler' -as [type]) {
        $fOut = 0; $bOut = [int64]0
        if ([GpuCodecCompare.ProgressSampler]::ParseLatestCompleteBlock($Run.ProgFile, [ref]$fOut, [ref]$bOut)) {
            return @{ Frames = $fOut; Bytes = $bOut }
        }
        return @{ Frames = 0; Bytes = [int64]0 }
    }
    # 纯 PowerShell 完整块回退解析 (仅提交以 progress=continue / progress=end 结尾的完整快照块)
    try {
        $fs = [System.IO.File]::Open($Run.ProgFile, 'Open', 'Read', 'ReadWrite')
        try {
            $seeked = $false
            if ($fs.Length -gt 8192) { [void]$fs.Seek(-8192, 'End'); $seeked = $true }
            $sr = New-Object System.IO.StreamReader($fs)
            try {
                $raw = $sr.ReadToEnd()
                $lastNl = $raw.LastIndexOf("`n")
                if ($lastNl -ge 0) {
                    $startIdx = 0
                    if ($seeked) {
                        $firstNl = $raw.IndexOf("`n")
                        if ($firstNl -ge 0 -and $firstNl -lt $lastNl) { $startIdx = $firstNl + 1 }
                        else { $startIdx = -1 }
                    }
                    if ($startIdx -ge 0) {
                        $curF = 0; $curB = [int64]0; $hasF = $false
                        foreach ($rawLn in ($raw.Substring($startIdx, $lastNl - $startIdx) -split "`n")) {
                            $ln = $rawLn.Trim()
                            if (-not $ln) { continue }
                            if ($ln.StartsWith('frame=')) {
                                $v = 0
                                if ([int]::TryParse($ln.Substring(6).Trim(), [ref]$v)) { $curF = $v; $hasF = $true }
                            } elseif ($ln.StartsWith('total_size=')) {
                                $bv = [int64]0
                                if ([int64]::TryParse($ln.Substring(11).Trim(), [ref]$bv) -and $bv -ge 0) { $curB = $bv }
                            } elseif ($ln -eq 'progress=continue' -or $ln -eq 'progress=end') {
                                if ($hasF) { $frames = $curF; $bytes = $curB }
                                $curF = 0; $curB = [int64]0; $hasF = $false
                            }
                        }
                    }
                }
            } finally { $sr.Dispose() }
        } finally { $fs.Dispose() }
    } catch { }
    return @{ Frames = $frames; Bytes = $bytes }
}
function Cut([string]$s, [int]$n = 140) {
    if (-not $s) { return "" }
    $s = ($s -replace '\s+', ' ').Trim()
    if ($s.Length -gt $n) { return $s.Substring(0, $n) + ' ...' }
    return $s
}

# 读取日志: 文件很大时只取 头部 + 尾部 (避免 100MB+ 的错误日志把界面卡死)
function Read-ErrText([string]$path, [int]$maxBytes = 262144) {
    try {
        if (-not (Test-Path -LiteralPath $path)) { return "" }
        $len = (Get-Item -LiteralPath $path).Length
        if ($len -le ($maxBytes * 2)) { return (Get-Content -LiteralPath $path -Raw -ErrorAction SilentlyContinue) }
        $fs = [System.IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
        try {
            $head = New-Object byte[] $maxBytes
            $hn = $fs.Read($head, 0, $maxBytes)
            [void]$fs.Seek(-$maxBytes, 'End')
            $tail = New-Object byte[] $maxBytes
            $tn = $fs.Read($tail, 0, $maxBytes)
            return ([System.Text.Encoding]::UTF8.GetString($head, 0, $hn) + "`r`n...`r`n" + [System.Text.Encoding]::UTF8.GetString($tail, 0, $tn))
        } finally { $fs.Close() }
    } catch { return "" }
}

function Get-ErrReason([string]$t) {
    if (-not $t) { return '' }
    $lines = @($t -split "[\r\n]+" |
        Where-Object { $_ -match '\S' } |
        # 良性警告不算失败 (AMF cqp 码控自动关掉 VBAQ 等, 这类行只是提示, 不是编码失败)
        Where-Object { $_ -notmatch '(?i)automatically disabled' } |
        # 自动选择像素存储格式不等于编码失败；位深/色度降级由输出 pix_fmt 校验判定。
        Where-Object { $_ -notmatch "(?i)Incompatible pixel format '[^']+' for codec '[^']+', auto-selecting format '[^']+'" } |
        # null 输出正常结束时的统计行含 unknown，不是未知错误。
        Where-Object { $_ -notmatch '(?i)video:\S+\s+audio:\S+.*muxing overhead:\s+unknown\s*$' } |
        ForEach-Object { ($_ -replace '^\s*\[[^\]]+\]\s*','').Trim() })
    # CUDA 驱动层错误: 只保留 CUDA_ERROR 之后的信息 (如 CUDA_ERROR_NO_DEVICE: no CUDA-capable device is detected)
    $cu = @($lines | Where-Object { $_ -match 'CUDA_ERROR' } | Select-Object -First 1)
    if ($cu.Count) {
        $i = $cu[0].IndexOf('CUDA_ERROR')
        if ($i -ge 0) { return (Cut $cu[0].Substring($i)) }
    }
    $pats = @(
        'not supported with this chroma format',
        'Incompatible pixel format',
        '[A-Za-z0-9_]+ ?(pix_fmt|format)? ?not supported',
        'not supported',
        'InitializeEncoder failed',
        'No capable devices found',
        'Impossible to convert between the formats',
        'Error reinitializing filters',
        'Reconfiguring filter graph',
        'Error (submitting|processing) packet in decoder',
        'Error while opening (encoder|decoder)',
        'Conversion failed',
        'Invalid argument'
    )
    foreach ($p in $pats) {
        $hit = @($lines | Where-Object { $_ -match $p } | Select-Object -Last 1)
        if ($hit.Count) { return (Cut $hit[0]) }
    }
    $any = @($lines | Where-Object { $_ -match 'Error|Invalid|failed|Unknown' } | Select-Object -Last 1)
    if ($any.Count) { return (Cut $any[0]) }
    return ''
}

# =====================================================================
#  GUI (Modern Fluent / Slate Theme)
# =====================================================================
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

if (-not ('GpuCodecUi.UiNative' -as [type])) {
    $modernUiCs = @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GpuCodecUi {
    public static class UiNative {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public static void ApplyTitleBar(IntPtr hwnd, bool dark) {
            if (hwnd == IntPtr.Zero) return;
            try {
                int val = dark ? 1 : 0;
                if (DwmSetWindowAttribute(hwnd, 20, ref val, sizeof(int)) != 0) {
                    DwmSetWindowAttribute(hwnd, 19, ref val, sizeof(int));
                }
                int corner = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int));
            } catch { }
        }

        public static void EnableDoubleBuffer(Control c) {
            if (c == null) return;
            try {
                PropertyInfo pi = typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic);
                if (pi != null) pi.SetValue(c, true, null);
            } catch { }
        }

        public static GraphicsPath RoundedRect(RectangleF r, float radius) {
            GraphicsPath path = new GraphicsPath();
            float d = radius * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            if (d <= 0.5f) {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    public class ModernCard : Panel {
        public Color FillColor { get; set; }
        public Color BorderColor { get; set; }
        public int CornerRadius { get; set; }

        public ModernCard() {
            this.DoubleBuffered = true;
            this.ResizeRedraw = true;
            this.FillColor = Color.FromArgb(30, 41, 59);
            this.BorderColor = Color.FromArgb(51, 65, 85);
            this.CornerRadius = 10;
            this.BackColor = Color.Transparent;
        }

        protected override void OnPaintBackground(PaintEventArgs e) {
            Color parentBg = (this.Parent != null) ? this.Parent.BackColor : Color.FromArgb(15, 23, 42);
            if (parentBg == Color.Transparent && this.Parent != null && this.Parent.Parent != null) {
                parentBg = this.Parent.Parent.BackColor;
            }
            using (SolidBrush pb = new SolidBrush(parentBg)) {
                e.Graphics.FillRectangle(pb, this.ClientRectangle);
            }
        }

        protected override void OnPaint(PaintEventArgs e) {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF rect = new RectangleF(0.5f, 0.5f, this.Width - 1.5f, this.Height - 1.5f);
            using (GraphicsPath path = UiNative.RoundedRect(rect, this.CornerRadius))
            using (SolidBrush fill = new SolidBrush(this.FillColor))
            using (Pen pen = new Pen(this.BorderColor, 1f)) {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(pen, path);
            }
        }
    }

    public class ModernButton : Button {
        public Color NormalBg { get; set; }
        public Color HoverBg { get; set; }
        public Color PressBg { get; set; }
        public Color DisabledBg { get; set; }
        public Color BorderCol { get; set; }
        public Color TextCol { get; set; }
        public Color DisabledTextCol { get; set; }
        public int CornerRadius { get; set; }
        private bool _hover = false;
        private bool _down = false;

        public ModernButton() {
            this.SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.FlatStyle = FlatStyle.Flat;
            this.FlatAppearance.BorderSize = 0;
            this.Cursor = Cursors.Hand;
            this.CornerRadius = 8;
            this.NormalBg = Color.FromArgb(16, 185, 129);
            this.HoverBg = Color.FromArgb(5, 150, 105);
            this.PressBg = Color.FromArgb(4, 120, 87);
            this.DisabledBg = Color.FromArgb(51, 65, 85);
            this.BorderCol = Color.Transparent;
            this.TextCol = Color.White;
            this.DisabledTextCol = Color.FromArgb(148, 163, 184);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; this.Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; this.Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs mevent) { _down = true; this.Invalidate(); base.OnMouseDown(mevent); }
        protected override void OnMouseUp(MouseEventArgs mevent) { _down = false; this.Invalidate(); base.OnMouseUp(mevent); }

        protected override void OnPaint(PaintEventArgs pevent) {
            Graphics g = pevent.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color parentBg = (this.Parent is ModernCard) ? ((ModernCard)this.Parent).FillColor : (this.Parent != null ? this.Parent.BackColor : Color.FromArgb(15, 23, 42));
            using (SolidBrush pb = new SolidBrush(parentBg)) {
                g.FillRectangle(pb, this.ClientRectangle);
            }

            Color bg = !this.Enabled ? this.DisabledBg : (_down ? this.PressBg : (_hover ? this.HoverBg : this.NormalBg));
            Color fg = this.Enabled ? this.TextCol : this.DisabledTextCol;

            RectangleF rect = new RectangleF(0.5f, 0.5f, this.Width - 1.5f, this.Height - 1.5f);
            using (GraphicsPath path = UiNative.RoundedRect(rect, this.CornerRadius))
            using (SolidBrush fill = new SolidBrush(bg)) {
                g.FillPath(fill, path);
                if (this.BorderCol != Color.Transparent) {
                    using (Pen pen = new Pen(this.BorderCol, 1f)) {
                        g.DrawPath(pen, path);
                    }
                }
            }

            TextRenderer.DrawText(g, this.Text, this.Font, this.ClientRectangle, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    public class ModernPillCheck : CheckBox {
        public Color UncheckedBg { get; set; }
        public Color UncheckedHoverBg { get; set; }
        public Color UncheckedBorder { get; set; }
        public Color UncheckedText { get; set; }
        public Color CheckedBg { get; set; }
        public Color CheckedBorder { get; set; }
        public Color CheckedText { get; set; }
        public Color DotColor { get; set; }
        public bool IsWarning { get; set; }
        public int CornerRadius { get; set; }
        private bool _hover = false;

        public ModernPillCheck() {
            this.SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.AutoSize = false;
            this.Cursor = Cursors.Hand;
            this.CornerRadius = 7;
            this.UncheckedBg = Color.FromArgb(15, 23, 42);
            this.UncheckedHoverBg = Color.FromArgb(30, 41, 59);
            this.UncheckedBorder = Color.FromArgb(51, 65, 85);
            this.UncheckedText = Color.FromArgb(203, 213, 225);
            this.CheckedBg = Color.FromArgb(23, 52, 92);
            this.CheckedBorder = Color.FromArgb(59, 130, 246);
            this.CheckedText = Color.FromArgb(248, 250, 252);
            this.DotColor = Color.FromArgb(59, 130, 246);
            this.IsWarning = false;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; this.Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; this.Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs pevent) {
            Graphics g = pevent.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color parentBg = (this.Parent is ModernCard) ? ((ModernCard)this.Parent).FillColor : (this.Parent != null ? this.Parent.BackColor : Color.FromArgb(30, 41, 59));
            using (SolidBrush pb = new SolidBrush(parentBg)) {
                g.FillRectangle(pb, this.ClientRectangle);
            }

            Color bg = this.Checked ? this.CheckedBg : (_hover && this.Enabled ? this.UncheckedHoverBg : this.UncheckedBg);
            Color bd = this.Checked ? this.CheckedBorder : this.UncheckedBorder;
            Color fg = this.Checked ? this.CheckedText : this.UncheckedText;
            if (this.IsWarning && !this.Checked) {
                fg = Color.FromArgb(248, 113, 113);
                bd = Color.FromArgb(127, 29, 29);
            }
            if (!this.Enabled) {
                fg = Color.FromArgb(100, 116, 139);
            }

            RectangleF rect = new RectangleF(0.5f, 0.5f, this.Width - 1.5f, this.Height - 1.5f);
            using (GraphicsPath path = UiNative.RoundedRect(rect, this.CornerRadius))
            using (SolidBrush fill = new SolidBrush(bg))
            using (Pen pen = new Pen(bd, this.Checked ? 1.4f : 1f)) {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            // Small status dot on left
            int dotSize = 7;
            int dotX = 10;
            int dotY = (this.Height - dotSize) / 2;
            Color dc = this.Checked ? this.DotColor : (this.IsWarning ? Color.FromArgb(239, 68, 68) : this.UncheckedBorder);
            using (SolidBrush db = new SolidBrush(dc)) {
                g.FillEllipse(db, dotX, dotY, dotSize, dotSize);
            }

            Rectangle textRect = new Rectangle(dotX + dotSize + 5, 0, Math.Max(10, this.Width - (dotX + dotSize + 10)), this.Height);
            TextRenderer.DrawText(g, this.Text, this.Font, textRect, fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    public class ModernBar : Control {
        private double _value = 0;
        public double Value {
            get { return _value; }
            set {
                double v = Math.Max(0.0, Math.Min(100.0, value));
                if (Math.Abs(v - _value) > 0.05) { _value = v; this.Invalidate(); }
            }
        }
        public Color TrackColor { get; set; }
        public Color FillColor { get; set; }

        public ModernBar() {
            this.SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.TrackColor = Color.FromArgb(30, 41, 59);
            this.FillColor = Color.FromArgb(59, 130, 246);
            this.Height = 6;
        }

        protected override void OnPaint(PaintEventArgs e) {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color parentBg = (this.Parent is ModernCard) ? ((ModernCard)this.Parent).FillColor : (this.Parent != null ? this.Parent.BackColor : Color.FromArgb(20, 30, 48));
            using (SolidBrush pb = new SolidBrush(parentBg)) {
                g.FillRectangle(pb, this.ClientRectangle);
            }
            float r = Math.Max(1f, this.Height / 2f);
            RectangleF track = new RectangleF(0.5f, 0.5f, Math.Max(1, this.Width - 1.5f), Math.Max(1, this.Height - 1.5f));
            using (GraphicsPath tp = UiNative.RoundedRect(track, r))
            using (SolidBrush tb = new SolidBrush(this.TrackColor)) {
                g.FillPath(tb, tp);
            }
            if (_value > 0.2) {
                float fw = (float)(track.Width * (_value / 100.0));
                if (fw < this.Height) fw = Math.Min(track.Width, this.Height);
                RectangleF fillRect = new RectangleF(0.5f, 0.5f, fw, track.Height);
                using (GraphicsPath fp = UiNative.RoundedRect(fillRect, r))
                using (SolidBrush fb = new SolidBrush(this.FillColor)) {
                    g.FillPath(fb, fp);
                }
            }
        }
    }
}
'@
    Add-Type -TypeDefinition $modernUiCs -ReferencedAssemblies System.Windows.Forms, System.Drawing
}

$Script:Themes = @{
    Dark = @{
        IsDark          = $true
        Canvas          = [System.Drawing.Color]::FromArgb(15, 23, 42)      # Slate 900
        HeaderBg        = [System.Drawing.Color]::FromArgb(15, 23, 42)
        CardBg          = [System.Drawing.Color]::FromArgb(30, 41, 59)      # Slate 800
        CardInnerBg     = [System.Drawing.Color]::FromArgb(20, 30, 48)
        CardBorder      = [System.Drawing.Color]::FromArgb(51, 65, 85)      # Slate 700
        Divider         = [System.Drawing.Color]::FromArgb(51, 65, 85)
        TextPrimary     = [System.Drawing.Color]::FromArgb(248, 250, 252)   # Slate 50
        TextSecondary   = [System.Drawing.Color]::FromArgb(148, 163, 184)   # Slate 400
        TextMuted       = [System.Drawing.Color]::FromArgb(100, 116, 139)   # Slate 500
        Accent          = [System.Drawing.Color]::FromArgb(59, 130, 246)    # Blue 500
        AccentEmerald   = [System.Drawing.Color]::FromArgb(16, 185, 129)    # Emerald 500
        AccentAmber     = [System.Drawing.Color]::FromArgb(245, 158, 11)    # Amber 500
        AccentPurple    = [System.Drawing.Color]::FromArgb(139, 92, 246)    # Violet 500
        PillOffBg       = [System.Drawing.Color]::FromArgb(15, 23, 42)
        PillOffHover    = [System.Drawing.Color]::FromArgb(38, 51, 71)
        PillOffBorder   = [System.Drawing.Color]::FromArgb(51, 65, 85)
        PillOffText     = [System.Drawing.Color]::FromArgb(203, 213, 225)
        PillOnBg        = [System.Drawing.Color]::FromArgb(23, 52, 92)
        PillOnBorder    = [System.Drawing.Color]::FromArgb(59, 130, 246)
        PillOnText      = [System.Drawing.Color]::FromArgb(248, 250, 252)
        PillPowOnBg     = [System.Drawing.Color]::FromArgb(19, 62, 53)
        PillPowOnBorder = [System.Drawing.Color]::FromArgb(16, 185, 129)
        BtnStartBg      = [System.Drawing.Color]::FromArgb(16, 185, 129)
        BtnStartHover   = [System.Drawing.Color]::FromArgb(5, 150, 105)
        BtnStartPress   = [System.Drawing.Color]::FromArgb(4, 120, 87)
        BtnStopBg       = [System.Drawing.Color]::FromArgb(239, 68, 68)
        BtnStopHover    = [System.Drawing.Color]::FromArgb(220, 38, 38)
        BtnStopPress    = [System.Drawing.Color]::FromArgb(185, 28, 28)
        BtnSecBg        = [System.Drawing.Color]::FromArgb(38, 51, 71)
        BtnSecHover     = [System.Drawing.Color]::FromArgb(51, 65, 85)
        BtnSecPress     = [System.Drawing.Color]::FromArgb(71, 85, 105)
        BtnSecBorder    = [System.Drawing.Color]::FromArgb(71, 85, 105)
        BtnDisabledBg   = [System.Drawing.Color]::FromArgb(39, 53, 73)
        BtnDisabledFg   = [System.Drawing.Color]::FromArgb(100, 116, 139)
        BarTrack        = [System.Drawing.Color]::FromArgb(38, 51, 71)
        GridBg          = [System.Drawing.Color]::FromArgb(20, 30, 48)
        GridLine        = [System.Drawing.Color]::FromArgb(43, 56, 76)
        GridHeaderBg    = [System.Drawing.Color]::FromArgb(15, 23, 42)
        GridHeaderFg    = [System.Drawing.Color]::FromArgb(203, 213, 225)
        GridCol0Bg      = [System.Drawing.Color]::FromArgb(25, 36, 54)
        GridCol0Fg      = [System.Drawing.Color]::FromArgb(226, 232, 240)
        CellOkBg        = [System.Drawing.Color]::FromArgb(6, 78, 59)
        CellOkFg        = [System.Drawing.Color]::FromArgb(110, 231, 183)
        CellNoBg        = [System.Drawing.Color]::FromArgb(69, 10, 10)
        CellNoFg        = [System.Drawing.Color]::FromArgb(252, 165, 165)
        CellRunBg       = [System.Drawing.Color]::FromArgb(69, 26, 3)
        CellRunFg       = [System.Drawing.Color]::FromArgb(252, 211, 77)
        CellIdleBg      = [System.Drawing.Color]::FromArgb(24, 34, 52)
        CellIdleFg      = [System.Drawing.Color]::FromArgb(100, 116, 139)
        StatusBg        = [System.Drawing.Color]::FromArgb(22, 32, 50)
    }
    Light = @{
        IsDark          = $false
        Canvas          = [System.Drawing.Color]::FromArgb(241, 245, 249)   # Slate 100
        HeaderBg        = [System.Drawing.Color]::FromArgb(241, 245, 249)
        CardBg          = [System.Drawing.Color]::FromArgb(255, 255, 255)   # White
        CardInnerBg     = [System.Drawing.Color]::FromArgb(248, 250, 252)   # Slate 50
        CardBorder      = [System.Drawing.Color]::FromArgb(226, 232, 240)   # Slate 200
        Divider         = [System.Drawing.Color]::FromArgb(226, 232, 240)
        TextPrimary     = [System.Drawing.Color]::FromArgb(15, 23, 42)      # Slate 900
        TextSecondary   = [System.Drawing.Color]::FromArgb(71, 85, 105)     # Slate 600
        TextMuted       = [System.Drawing.Color]::FromArgb(148, 163, 184)   # Slate 400
        Accent          = [System.Drawing.Color]::FromArgb(37, 99, 235)     # Blue 600
        AccentEmerald   = [System.Drawing.Color]::FromArgb(5, 150, 105)     # Emerald 600
        AccentAmber     = [System.Drawing.Color]::FromArgb(217, 119, 6)     # Amber 600
        AccentPurple    = [System.Drawing.Color]::FromArgb(124, 58, 237)    # Violet 600
        PillOffBg       = [System.Drawing.Color]::FromArgb(248, 250, 252)
        PillOffHover    = [System.Drawing.Color]::FromArgb(241, 245, 249)
        PillOffBorder   = [System.Drawing.Color]::FromArgb(203, 213, 225)
        PillOffText     = [System.Drawing.Color]::FromArgb(51, 65, 85)
        PillOnBg        = [System.Drawing.Color]::FromArgb(239, 246, 255)
        PillOnBorder    = [System.Drawing.Color]::FromArgb(37, 99, 235)
        PillOnText      = [System.Drawing.Color]::FromArgb(29, 78, 216)
        PillPowOnBg     = [System.Drawing.Color]::FromArgb(236, 253, 245)
        PillPowOnBorder = [System.Drawing.Color]::FromArgb(5, 150, 105)
        BtnStartBg      = [System.Drawing.Color]::FromArgb(16, 185, 129)
        BtnStartHover   = [System.Drawing.Color]::FromArgb(5, 150, 105)
        BtnStartPress   = [System.Drawing.Color]::FromArgb(4, 120, 87)
        BtnStopBg       = [System.Drawing.Color]::FromArgb(239, 68, 68)
        BtnStopHover    = [System.Drawing.Color]::FromArgb(220, 38, 38)
        BtnStopPress    = [System.Drawing.Color]::FromArgb(185, 28, 28)
        BtnSecBg        = [System.Drawing.Color]::FromArgb(248, 250, 252)
        BtnSecHover     = [System.Drawing.Color]::FromArgb(226, 232, 240)
        BtnSecPress     = [System.Drawing.Color]::FromArgb(203, 213, 225)
        BtnSecBorder    = [System.Drawing.Color]::FromArgb(203, 213, 225)
        BtnDisabledBg   = [System.Drawing.Color]::FromArgb(241, 245, 249)
        BtnDisabledFg   = [System.Drawing.Color]::FromArgb(148, 163, 184)
        BarTrack        = [System.Drawing.Color]::FromArgb(226, 232, 240)
        GridBg          = [System.Drawing.Color]::FromArgb(255, 255, 255)
        GridLine        = [System.Drawing.Color]::FromArgb(226, 232, 240)
        GridHeaderBg    = [System.Drawing.Color]::FromArgb(241, 245, 249)
        GridHeaderFg    = [System.Drawing.Color]::FromArgb(51, 65, 85)
        GridCol0Bg      = [System.Drawing.Color]::FromArgb(248, 250, 252)
        GridCol0Fg      = [System.Drawing.Color]::FromArgb(15, 23, 42)
        CellOkBg        = [System.Drawing.Color]::FromArgb(220, 252, 231)
        CellOkFg        = [System.Drawing.Color]::FromArgb(22, 101, 52)
        CellNoBg        = [System.Drawing.Color]::FromArgb(254, 226, 226)
        CellNoFg        = [System.Drawing.Color]::FromArgb(153, 27, 27)
        CellRunBg       = [System.Drawing.Color]::FromArgb(254, 243, 199)
        CellRunFg       = [System.Drawing.Color]::FromArgb(146, 64, 14)
        CellIdleBg      = [System.Drawing.Color]::FromArgb(255, 255, 255)
        CellIdleFg      = [System.Drawing.Color]::FromArgb(148, 163, 184)
        StatusBg        = [System.Drawing.Color]::FromArgb(255, 255, 255)
    }
}
$Script:IsDark = $true
function Get-Theme { return $(if ($Script:IsDark) { $Script:Themes.Dark } else { $Script:Themes.Light }) }

$Font        = New-Object System.Drawing.Font("Microsoft YaHei UI", 9)
$FontBold    = New-Object System.Drawing.Font("Microsoft YaHei UI", 9, [System.Drawing.FontStyle]::Bold)
$FontSmall   = New-Object System.Drawing.Font("Microsoft YaHei UI", 8.2)
$FontTitle   = New-Object System.Drawing.Font("Microsoft YaHei UI", 13, [System.Drawing.FontStyle]::Bold)
$FontSection = New-Object System.Drawing.Font("Microsoft YaHei UI", 9.5, [System.Drawing.FontStyle]::Bold)
$FontMetric  = New-Object System.Drawing.Font("Microsoft YaHei UI", 12, [System.Drawing.FontStyle]::Bold)

$Form = New-Object System.Windows.Forms.Form
$Form.Text = "GPU 视频编解码测试工具  ($($Script:GpuTitle))"
$Form.Size = New-Object System.Drawing.Size(920, 740)
$Form.MinimumSize = New-Object System.Drawing.Size(840, 620)
$Form.StartPosition = "CenterScreen"
$Form.Font = $Font
$Form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::Sizable
$Form.MaximizeBox = $true
[GpuCodecUi.UiNative]::EnableDoubleBuffer($Form)

function Lbl($text, $x, $y, $w=90, $h=20) {
    $l = New-Object System.Windows.Forms.Label
    $l.Text = $text
    $l.Location = New-Object System.Drawing.Point($x, $y)
    $l.Size = New-Object System.Drawing.Size($w, $h)
    $l.BackColor = [System.Drawing.Color]::Transparent
    return $l
}

# ---- 顶部标题栏 ----
$pnlHeader = New-Object System.Windows.Forms.Panel
$pnlHeader.Location = New-Object System.Drawing.Point(16, 12)
$pnlHeader.Size = New-Object System.Drawing.Size(880, 40)
[GpuCodecUi.UiNative]::EnableDoubleBuffer($pnlHeader)

$pnlAccentBar = New-Object System.Windows.Forms.Panel
$pnlAccentBar.Location = New-Object System.Drawing.Point(0, 6)
$pnlAccentBar.Size = New-Object System.Drawing.Size(4, 26)

$lblAppTitle = Lbl "GPU 视频编解码测试" 12 2 210 26
$lblAppTitle.Font = $FontTitle
$lblAppTitle.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft

$lblAppSub = Lbl "$($Script:GpuTitle) · FFmpeg 硬件能力与帧率基准" 226 8 480 20
$lblAppSub.Font = $FontSmall
$lblAppSub.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft

$btnTheme = New-Object GpuCodecUi.ModernButton
$btnTheme.Text = "☀ 浅色"
$btnTheme.Size = New-Object System.Drawing.Size(86, 30)
$btnTheme.Location = New-Object System.Drawing.Point(794, 5)
$btnTheme.Font = $FontSmall
$btnTheme.CornerRadius = 15

$pnlHeader.Controls.AddRange(@($pnlAccentBar, $lblAppTitle, $lblAppSub, $btnTheme))
$Form.Controls.Add($pnlHeader)

# ---- 1. 测试对象卡片 ----
$gbGpu = New-Object GpuCodecUi.ModernCard
$gbGpu.Location = New-Object System.Drawing.Point(16, 58)
$gbGpu.Size = New-Object System.Drawing.Size(880, 74)
$gbGpu.CornerRadius = 10

$lblGpuTitle = Lbl "测试对象" 14 10 80 20
$lblGpuTitle.Font = $FontSection
$lblGpuHint = Lbl "请勾选一张显卡进行全格式跑分，或直接点击下方结果格单独测试" 96 12 520 18
$lblGpuHint.Font = $FontSmall
$gbGpu.Controls.AddRange(@($lblGpuTitle, $lblGpuHint))

$Script:CkByKey = @{}
$ckChips = @()
foreach ($t in $Script:Targets) {
    $ck = New-Object GpuCodecUi.ModernPillCheck
    $ck.Text = [string]$t.Short
    $ck.Checked = $false
    $ck.Enabled = $true
    $ck.Tag = [string]$t.Key
    $ck.Font = $Font
    $Script:CkByKey[$t.Key] = $ck
    $ckChips += $ck
}
foreach ($t in $Script:Targets) {
    if ($t.Usable -or -not $t.Note) { continue }
    $Script:CkByKey[$t.Key].Text = "$($t.Short) (探测失败)"
    $Script:CkByKey[$t.Key].IsWarning = $true
}
$ckPow = New-Object GpuCodecUi.ModernPillCheck
$ckPow.Text = "采样功耗"
$ckPow.Checked = $true
$ckPow.Font = $Font
$ckChips += $ckPow

foreach ($ck in $ckChips) {
    $w = [int][System.Windows.Forms.TextRenderer]::MeasureText($ck.Text, $Font).Width + 34
    if ($w -lt 98)  { $w = 98 }
    if ($w -gt 280) { $w = 280 }
    $ck.Size = New-Object System.Drawing.Size($w, 28)
}
$Script:Shift = 0
$gbGpu.Controls.AddRange(@($ckChips))
$ckSw = $null; $ckNv = $null; $ckIn = $null
$Form.Controls.Add($gbGpu)

# ---- 2. 左侧卡片: 测试规格筛选 ----
$cardOptions = New-Object GpuCodecUi.ModernCard
$cardOptions.Location = New-Object System.Drawing.Point(16, 142)
$cardOptions.Size = New-Object System.Drawing.Size(336, 200)
$cardOptions.CornerRadius = 10

$lblOptTitle = Lbl "测试规格" 14 10 100 20
$lblOptTitle.Font = $FontSection
$cardOptions.Controls.Add($lblOptTitle)

$Script:FilterReady = $false
$Script:FilterUpdating = $false
$Script:TestOptionChecks = @{}
$Script:TestOptionGroups = @()
$Script:OptRowLabels = @()
$optionDefinitions = @(
    @{ Key='Resolution'; Title='分辨率'; Values=@('1080p','4K','8K'); RowY=36 },
    @{ Key='BitDepth';   Title='位深';   Values=@('8','10','12');     RowY=68 },
    @{ Key='Chroma';     Title='色度';   Values=@('420','422','444'); RowY=100 }
)
foreach ($definition in $optionDefinitions) {
    $rowPanel = New-Object System.Windows.Forms.Panel
    $rowPanel.Location = New-Object System.Drawing.Point(14, $definition.RowY)
    $rowPanel.Size = New-Object System.Drawing.Size(310, 28)
    $rowPanel.BackColor = [System.Drawing.Color]::Transparent

    $rl = Lbl $definition.Title 0 4 48 20
    $rl.Font = $FontSmall
    $rl.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft
    $rowPanel.Controls.Add($rl)
    $Script:OptRowLabels += $rl

    $checks = [ordered]@{}
    $x = 52
    foreach ($value in $definition.Values) {
        $check = New-Object GpuCodecUi.ModernPillCheck
        $check.Text = if ($definition.Key -eq 'BitDepth') { "$value-bit" } else { $value }
        $check.Checked = ($definition.Key -ne 'BitDepth' -or $value -ne '12')
        $check.Font = $FontSmall
        $width = [math]::Max(76, ([System.Windows.Forms.TextRenderer]::MeasureText($check.Text, $FontSmall).Width + 30))
        $check.Location = New-Object System.Drawing.Point($x, 1)
        $check.Size = New-Object System.Drawing.Size($width, 26)
        $check.Add_CheckedChanged({
            if ($Script:FilterReady -and -not $Script:FilterUpdating) { New-SoloGridSkeleton }
        })
        $checks[$value] = $check
        $rowPanel.Controls.Add($check)
        $x += $width + 6
    }
    $Script:TestOptionChecks[$definition.Key] = $checks
    $Script:TestOptionGroups += $rowPanel
    $cardOptions.Controls.Add($rowPanel)
}

# 测速档位行 (快速体检 / 2秒标准 / 5秒精准)
$rowSpeed = New-Object System.Windows.Forms.Panel
$rowSpeed.Location = New-Object System.Drawing.Point(14, 132)
$rowSpeed.Size = New-Object System.Drawing.Size(310, 28)
$rowSpeed.BackColor = [System.Drawing.Color]::Transparent
$lblSpeedRow = Lbl "档位" 0 4 48 20
$lblSpeedRow.Font = $FontSmall
$lblSpeedRow.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft
$rowSpeed.Controls.Add($lblSpeedRow)
$Script:OptRowLabels += $lblSpeedRow

$Script:SpeedPills = [ordered]@{}
$Script:SpeedUpdating = $false
$sx = 52
foreach ($sp in @(@{K='quick';T='快速体检'}, @{K='std';T='2秒标准'}, @{K='prec';T='5秒精准'})) {
    $ckSp = New-Object GpuCodecUi.ModernPillCheck
    $ckSp.Text = $sp.T
    $ckSp.Tag = $sp.K
    $ckSp.Checked = ($sp.K -eq $Script:BenchSpeed)
    $ckSp.Font = $FontSmall
    $sw = [math]::Max(76, ([System.Windows.Forms.TextRenderer]::MeasureText($ckSp.Text, $FontSmall).Width + 28))
    $ckSp.Location = New-Object System.Drawing.Point($sx, 1)
    $ckSp.Size = New-Object System.Drawing.Size($sw, 26)
    $ckSp.Add_Click({
        param($sender, $e)
        if ($Script:SpeedUpdating) { return }
        $Script:SpeedUpdating = $true
        try {
            $Script:BenchSpeed = [string]$sender.Tag
            foreach ($k in @($Script:SpeedPills.Keys)) { $Script:SpeedPills[$k].Checked = ($k -eq $Script:BenchSpeed) }
        } finally { $Script:SpeedUpdating = $false }
    })
    $Script:SpeedPills[$sp.K] = $ckSp
    $rowSpeed.Controls.Add($ckSp)
    $sx += $sw + 6
}
$Script:TestOptionGroups += $rowSpeed
$cardOptions.Controls.Add($rowSpeed)

$lblSelection = Lbl "已选组合统计..." 14 168 308 20
$lblSelection.Font = $FontSmall
$lblSelection.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft
$cardOptions.Controls.Add($lblSelection)
$Form.Controls.Add($cardOptions)

# ---- 3. 右侧卡片: 操作控制 + 跨平台基准配置 + 实时监控 ----
$cardControl = New-Object GpuCodecUi.ModernCard
$cardControl.Location = New-Object System.Drawing.Point(364, 142)
$cardControl.Size = New-Object System.Drawing.Size(532, 200)
$cardControl.CornerRadius = 10

$btnStart = New-Object GpuCodecUi.ModernButton
$btnStart.Text = "▶ 开始跑分"
$btnStart.Font = $FontBold
$btnStart.Location = New-Object System.Drawing.Point(14, 12)
$btnStart.Size = New-Object System.Drawing.Size(116, 34)

$btnStop = New-Object GpuCodecUi.ModernButton
$btnStop.Text = "■ 停止"
$btnStop.Font = $FontBold
$btnStop.Location = New-Object System.Drawing.Point(138, 12)
$btnStop.Size = New-Object System.Drawing.Size(74, 34)
$btnStop.Enabled = $false

$btnExport = New-Object GpuCodecUi.ModernButton
$btnExport.Text = "导出报告"
$btnExport.Font = $Font
$btnExport.Location = New-Object System.Drawing.Point(220, 12)
$btnExport.Size = New-Object System.Drawing.Size(90, 34)
$btnExport.Enabled = $false

$btnOpenSources = New-Object GpuCodecUi.ModernButton
$btnOpenSources.Text = "素材目录"
$btnOpenSources.Font = $Font
$btnOpenSources.Location = New-Object System.Drawing.Point(318, 12)
$btnOpenSources.Size = New-Object System.Drawing.Size(90, 34)

$btnClearSources = New-Object GpuCodecUi.ModernButton
$btnClearSources.Text = "清除素材"
$btnClearSources.Font = $Font
$btnClearSources.Location = New-Object System.Drawing.Point(416, 12)
$btnClearSources.Size = New-Object System.Drawing.Size(90, 34)

# 跨平台基准模式条 (纯显卡性能 vs 平台综合性能 + 同码率对齐)
$pnlBenchCfg = New-Object System.Windows.Forms.Panel
$pnlBenchCfg.Location = New-Object System.Drawing.Point(14, 54)
$pnlBenchCfg.Size = New-Object System.Drawing.Size(504, 28)
$pnlBenchCfg.BackColor = [System.Drawing.Color]::Transparent

$lblModeTitle = Lbl "测试模式" 0 4 62 20
$lblModeTitle.Font = $FontSmall
$lblModeTitle.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft
$pnlBenchCfg.Controls.Add($lblModeTitle)
$Script:OptRowLabels += $lblModeTitle

$Script:ModePills = [ordered]@{}
$Script:ModeUpdating = $false
$mx = 66
foreach ($md in @(@{K='gpu';T='纯显卡性能'}, @{K='platform';T='平台综合'})) {
    $ckMd = New-Object GpuCodecUi.ModernPillCheck
    $ckMd.Text = $md.T
    $ckMd.Tag = $md.K
    $ckMd.Checked = ($md.K -eq $Script:BenchMode)
    $ckMd.Font = $FontSmall
    $mw = [math]::Max(86, ([System.Windows.Forms.TextRenderer]::MeasureText($ckMd.Text, $FontSmall).Width + 30))
    $ckMd.Location = New-Object System.Drawing.Point($mx, 1)
    $ckMd.Size = New-Object System.Drawing.Size($mw, 26)
    $ckMd.Add_Click({
        param($sender, $e)
        if ($Script:ModeUpdating) { return }
        $Script:ModeUpdating = $true
        try {
            $Script:BenchMode = [string]$sender.Tag
            foreach ($k in @($Script:ModePills.Keys)) { $Script:ModePills[$k].Checked = ($k -eq $Script:BenchMode) }
        } finally { $Script:ModeUpdating = $false }
    })
    $Script:ModePills[$md.K] = $ckMd
    $pnlBenchCfg.Controls.Add($ckMd)
    $mx += $mw + 6
}

$ckUniformBr = New-Object GpuCodecUi.ModernPillCheck
$ckUniformBr.Text = "同码率对齐"
$ckUniformBr.Checked = $Script:UniformBitrate
$ckUniformBr.Font = $FontSmall
$ubw = [math]::Max(96, ([System.Windows.Forms.TextRenderer]::MeasureText($ckUniformBr.Text, $FontSmall).Width + 30))
$ckUniformBr.Location = New-Object System.Drawing.Point(($mx + 8), 1)
$ckUniformBr.Size = New-Object System.Drawing.Size($ubw, 26)
$ckUniformBr.Add_CheckedChanged({ $Script:UniformBitrate = [bool]$ckUniformBr.Checked })
$pnlBenchCfg.Controls.Add($ckUniformBr)
$Script:TestOptionGroups += $pnlBenchCfg

$pnlCtrlDivider = New-Object System.Windows.Forms.Panel
$pnlCtrlDivider.Location = New-Object System.Drawing.Point(14, 88)
$pnlCtrlDivider.Size = New-Object System.Drawing.Size(504, 1)

# 后台采样，界面定时器只读取快照。
$Script:LiveMonitor = $null
$Script:LiveTimer = $null
$Script:LiveTarget = $null

$gbLive = New-Object System.Windows.Forms.Panel
$gbLive.Location = New-Object System.Drawing.Point(14, 96)
$gbLive.Size = New-Object System.Drawing.Size(504, 96)
$gbLive.BackColor = [System.Drawing.Color]::Transparent

$Script:LiveTiles = @()
$Script:LiveTileTitles = @()
$Script:LiveBars = @()
$liveLabels = @()
$tileDefs = @(
    @{ Title = '实时功耗'; Init = '--'; Accent = 'Amber' },
    @{ Title = '硬件解码'; Init = '--'; Accent = 'Blue' },
    @{ Title = '硬件编码'; Init = '--'; Accent = 'Purple' }
)
foreach ($td in $tileDefs) {
    $tile = New-Object GpuCodecUi.ModernCard
    $tile.CornerRadius = 8
    $tile.Size = New-Object System.Drawing.Size(166, 62)

    $tTitle = Lbl $td.Title 10 6 140 16
    $tTitle.Font = $FontSmall

    $tVal = Lbl $td.Init 10 22 146 24
    $tVal.Font = $FontMetric
    $tVal.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft

    $tBar = New-Object GpuCodecUi.ModernBar
    $tBar.Location = New-Object System.Drawing.Point(10, 50)
    $tBar.Size = New-Object System.Drawing.Size(146, 5)
    $tBar.Value = 0

    $tile.Controls.AddRange(@($tTitle, $tVal, $tBar))
    $gbLive.Controls.Add($tile)
    $Script:LiveTiles += $tile
    $Script:LiveTileTitles += $tTitle
    $liveLabels += $tVal
    $Script:LiveBars += $tBar
}

$lblLiveNote = Lbl '正在等待采样...' 2 68 520 26
$lblLiveNote.Font = $FontSmall
$gbLive.Controls.Add($lblLiveNote)

$cardControl.Controls.AddRange(@($btnStart, $btnStop, $btnExport, $btnOpenSources, $btnClearSources, $pnlBenchCfg, $pnlCtrlDivider, $gbLive))
$Form.Controls.Add($cardControl)

$liveTip = New-Object System.Windows.Forms.ToolTip
$liveTip.AutoPopDelay = 15000
$liveTip.SetToolTip($btnOpenSources, "打开测试素材文件夹: $($Script:SrcDir)`n可将已生成的 src_v3_* 复制到其他电脑的 samples\ 目录实现 0 秒复用。")
$liveTip.SetToolTip($Script:ModePills['gpu'], "纯显卡性能：解码采用显存零拷回，编码采用轻 CPU 喂帧 + 无写盘，尽量排除 CPU/PCIe 差异，适合跨平台对比显卡本身。")
$liveTip.SetToolTip($Script:ModePills['platform'], "平台综合性能：解码回传系统内存、编码采用全分辨率原生 CPU 喂帧，反映当前整机 CPU+主板+显卡的综合吞吐。")
$liveTip.SetToolTip($ckUniformBr, "开启后跨 NVIDIA / Intel / AMD 统一目标编码码率 (1080p 15M / 4K 50M / 8K 120M)，避免不同厂商质量参数含义差异。")
$liveTip.SetToolTip($Script:SpeedPills['quick'], "快速体检：仅验证每格是否支持并校验输出格式，不跑满测速窗口，全表约 30~60 秒。")
$liveTip.SetToolTip($Script:SpeedPills['std'], "标准跑分：跳过预热后采集 2 秒稳态差值帧率，兼顾速度与精度。")
$liveTip.SetToolTip($Script:SpeedPills['prec'], "精准跑分：跳过预热后采集 5 秒稳态差值帧率，波动更小，适合重点规格严谨对比。")

function Update-LiveTarget {
    $selected = @($Script:Targets | Where-Object { $Script:CkByKey[$_.Key].Checked })
    $hardware = @($selected | Where-Object { $_.Kind -ne 'sw' })
    if ($selected.Count -eq 0 -and @($Script:GpuList).Count -eq 1) { $hardware = @($Script:GpuList) }
    $Script:LiveTarget = if ($hardware.Count -eq 1) { $hardware[0] } else { $null }
    if ($Script:LiveMonitor) {
        if ($Script:LiveTarget) {
            $t = $Script:LiveTarget; $pci = Get-TargetPciInfo $t.Key
            $Script:LiveMonitor.SetTarget($t.Vendor,$pci.Pnp,$pci.Bus,$pci.Slot,$pci.Function,$t.Key,$ckPow.Checked)
        } else { $Script:LiveMonitor.SetTarget('','',-1,-1,-1,'',$false) }
    }
}
function Update-LiveDisplay {
    if (-not $Script:LiveTarget) {
        $Script:LiveTileTitles[1].Text = '硬件解码'
        $Script:LiveTileTitles[2].Text = '硬件编码'
        for ($i = 0; $i -lt 3; $i++) {
            $liveLabels[$i].Text = '--'
            $Script:LiveBars[$i].Value = 0
        }
        $lblLiveNote.Text = '请选择一张显卡查看实时功耗和编解码占用。'
        return
    }
    if (-not $Script:LiveMonitor) { $lblLiveNote.Text = '实时监控模块未能加载'; return }
    $r = $Script:LiveMonitor.Snapshot()
    $fresh = ($r.TargetKey -eq $Script:LiveTarget.Key -and ([datetime]::UtcNow - $r.UpdatedUtc).TotalSeconds -le 5)
    $intelShared = ($fresh -and $Script:LiveTarget.Vendor -eq 'intel' -and $r.DecodeAvailable -and -not $r.EncodeAvailable -and $r.EncodeReason -notmatch '^采样')

    if (-not $ckPow.Checked) {
        $liveLabels[0].Text = '已关闭'; $Script:LiveBars[0].Value = 0
    } elseif ($fresh -and $r.PowerAvailable) {
        $liveLabels[0].Text = '{0:F1} W' -f $r.Watts
        $Script:LiveBars[0].Value = [math]::Min(100, [math]::Max(4, ($r.Watts / 2.5)))
    } elseif ($fresh -and $r.PowerReason -ne '采样中') {
        $liveLabels[0].Text = 'N/A'; $Script:LiveBars[0].Value = 0
    } else {
        $liveLabels[0].Text = '--'; $Script:LiveBars[0].Value = 0
    }

    if ($intelShared) {
        $Script:LiveTileTitles[1].Text = '媒体引擎 (编/解码共用)'
        $Script:LiveTileTitles[2].Text = '独立编码计数器'
    } else {
        $Script:LiveTileTitles[1].Text = '硬件解码'
        $Script:LiveTileTitles[2].Text = '硬件编码'
    }

    if ($fresh -and $r.DecodeAvailable) {
        $liveLabels[1].Text = '{0:F1}%' -f $r.DecodePercent
        $Script:LiveBars[1].Value = $r.DecodePercent
    } elseif ($fresh -and $r.DecodeReason -notmatch '^采样') {
        $liveLabels[1].Text = 'N/A'; $Script:LiveBars[1].Value = 0
    } else {
        $liveLabels[1].Text = '--'; $Script:LiveBars[1].Value = 0
    }

    if ($fresh -and $r.EncodeAvailable) {
        $liveLabels[2].Text = '{0:F1}%' -f $r.EncodePercent
        $Script:LiveBars[2].Value = $r.EncodePercent
    } elseif ($intelShared) {
        $liveLabels[2].Text = '合并显示'; $Script:LiveBars[2].Value = 0
    } elseif ($fresh -and $r.EncodeReason -notmatch '^采样') {
        $liveLabels[2].Text = 'N/A'; $Script:LiveBars[2].Value = 0
    } else {
        $liveLabels[2].Text = '--'; $Script:LiveBars[2].Value = 0
    }

    $source = if ($r.PowerSource -and $ckPow.Checked) { $r.PowerSource } elseif (-not $ckPow.Checked) { '功耗已关闭' } else { $r.PowerReason }
    $note = if ($intelShared) { 'Intel 驱动将编/解码合并上报至 VideoDecode 引擎' } else { '整卡占用 · 悬停查看详情' }
    if ($fresh -and $r.SharedAvailable) { $note = '共享编解码引擎：{0:F1}%（无法拆分编码/解码）' -f $r.SharedPercent }
    if (-not $fresh) { $source = '采样延迟，等待更新' }
    $lblLiveNote.Text = "$($Script:LiveTarget.Short) · $source · $note"
    $liveTip.SetToolTip($liveLabels[0], "$($r.PowerSource) $($r.PowerReason)")
    $decTip = if ($intelShared) { 'Intel 显卡硬件编解码共用 VDBOX 媒体引擎，Windows 驱动统一上报在 VideoDecode 计数器中（测试编码时占用也会显示在这里）。' } else { [string]$r.DecodeReason }
    $encTip = if ($intelShared) { 'Intel 驱动未拆分独立 VideoEncode 计数器，硬件编码占用已合并显示在左侧『媒体引擎』中。' } else { [string]$r.EncodeReason }
    $liveTip.SetToolTip($liveLabels[1], $decTip)
    $liveTip.SetToolTip($liveLabels[2], $encTip)
    $liveTip.SetToolTip($lblLiveNote, "$($Script:LiveTarget.Full)`n$($r.PowerSource) $($r.PowerReason)`n解码：$decTip`n编码：$encTip`n占用统计整卡所有进程，同类中最忙的引擎。约每秒采样一次。")
}
function Start-LiveMonitor {
    if ($LayoutCheck -or $SelfTestSolo -or $PowerProbe -or $Script:LiveMonitor) { return }
    try {
        $Script:LiveMonitor = New-Object GpuCodecCompare.Power.LiveMonitor
        Update-LiveTarget
        $Script:LiveTimer = New-Object System.Windows.Forms.Timer
        $Script:LiveTimer.Interval = 500
        $Script:LiveTimer.Add_Tick({ Update-LiveDisplay })
        $Script:LiveTimer.Start()
    } catch { $lblLiveNote.Text = '实时监控模块未能加载'; $liveTip.SetToolTip($lblLiveNote,$_.Exception.Message) }
}
function Stop-LiveMonitor {
    if ($Script:LiveTimer) { $Script:LiveTimer.Stop(); $Script:LiveTimer.Dispose(); $Script:LiveTimer = $null }
    if ($Script:LiveMonitor) { $Script:LiveMonitor.Dispose(); $Script:LiveMonitor = $null }
}
foreach ($check in @($Script:CkByKey.Values) + @($ckPow)) {
    $check.Add_CheckedChanged({ Update-LiveTarget; Update-LiveDisplay })
}
$Form.Add_Disposed({ Stop-LiveMonitor; $liveTip.Dispose() })

# ---- 4. 结果矩阵卡片 ----
$cardGrid = New-Object GpuCodecUi.ModernCard
$cardGrid.Location = New-Object System.Drawing.Point(16, 318)
$cardGrid.Size = New-Object System.Drawing.Size(880, 340)
$cardGrid.CornerRadius = 10

$lblGridTitle = Lbl "测试结果矩阵" 14 10 110 20
$lblGridTitle.Font = $FontSection
$lblGridHint = Lbl "点击未测格单独测试 · 点击支持格重跑10秒测功耗" 126 12 340 18
$lblGridHint.Font = $FontSmall
$lblLegOk = Lbl "● 支持(2秒帧数)" 590 12 118 18; $lblLegOk.Font = $FontSmall; $lblLegOk.TextAlign = [System.Drawing.ContentAlignment]::MiddleRight
$lblLegNo = Lbl "● 不支持" 712 12 72 18; $lblLegNo.Font = $FontSmall; $lblLegNo.TextAlign = [System.Drawing.ContentAlignment]::MiddleRight
$lblLegRun = Lbl "● 测试中" 788 12 72 18; $lblLegRun.Font = $FontSmall; $lblLegRun.TextAlign = [System.Drawing.ContentAlignment]::MiddleRight
$cardGrid.Controls.AddRange(@($lblGridTitle, $lblGridHint, $lblLegOk, $lblLegNo, $lblLegRun))

$grid = New-Object System.Windows.Forms.DataGridView
$grid.Location = New-Object System.Drawing.Point(10, 36)
$grid.Size = New-Object System.Drawing.Size(860, 294)
$grid.BorderStyle = [System.Windows.Forms.BorderStyle]::None
$grid.CellBorderStyle = [System.Windows.Forms.DataGridViewCellBorderStyle]::Single
$grid.AllowUserToAddRows = $false; $grid.ReadOnly = $true; $grid.RowHeadersVisible = $false
$grid.AllowUserToResizeColumns = $false; $grid.AllowUserToResizeRows = $false; $grid.AllowUserToOrderColumns = $false
$grid.ScrollBars = [System.Windows.Forms.ScrollBars]::Both
$grid.ColumnHeadersHeightSizeMode = [System.Windows.Forms.DataGridViewColumnHeadersHeightSizeMode]::DisableResizing
$grid.ColumnHeadersBorderStyle = [System.Windows.Forms.DataGridViewHeaderBorderStyle]::Single
$grid.AutoSizeColumnsMode = "None"
$grid.EnableHeadersVisualStyles = $false
$grid.ColumnHeadersHeight = 46
$grid.ColumnHeadersDefaultCellStyle.WrapMode = [System.Windows.Forms.DataGridViewTriState]::True
$grid.ColumnHeadersDefaultCellStyle.Font = $FontBold
$grid.DefaultCellStyle.Font = $FontBold
$grid.DefaultCellStyle.Alignment = [System.Windows.Forms.DataGridViewContentAlignment]::MiddleCenter
$grid.ColumnHeadersDefaultCellStyle.Alignment = [System.Windows.Forms.DataGridViewContentAlignment]::MiddleCenter
$grid.MultiSelect = $false
[GpuCodecUi.UiNative]::EnableDoubleBuffer($grid)

$grid.Add_CellMouseEnter({
    param($s, $e)
    if ($e.RowIndex -ge 0 -and $e.ColumnIndex -gt 0) { $grid.Cursor = [System.Windows.Forms.Cursors]::Hand }
    else { $grid.Cursor = [System.Windows.Forms.Cursors]::Default }
})
$grid.Add_CellMouseLeave({ $grid.Cursor = [System.Windows.Forms.Cursors]::Default })

$cardGrid.Controls.Add($grid)
$Form.Controls.Add($cardGrid)

# ---- 5. 底部状态栏 ----
$pnlStatus = New-Object GpuCodecUi.ModernCard
$pnlStatus.Location = New-Object System.Drawing.Point(16, 666)
$pnlStatus.Size = New-Object System.Drawing.Size(880, 34)
$pnlStatus.CornerRadius = 8

$pnlStatusDot = New-Object System.Windows.Forms.Panel
$pnlStatusDot.Location = New-Object System.Drawing.Point(12, 13)
$pnlStatusDot.Size = New-Object System.Drawing.Size(8, 8)
$pnlStatusDot.BackColor = [System.Drawing.Color]::Transparent
$Script:StatusDotColor = [System.Drawing.Color]::FromArgb(16, 185, 129)
$pnlStatusDot.Add_Paint({
    param($s, $e)
    $e.Graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $b = New-Object System.Drawing.SolidBrush($Script:StatusDotColor)
    try { $e.Graphics.FillEllipse($b, 0, 0, 7, 7) } finally { $b.Dispose() }
})

$lblStatus = Lbl "就绪" 28 7 640 20
$lblStatus.Font = $FontSmall
$lblStatus.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft

$barProgress = New-Object GpuCodecUi.ModernBar
$barProgress.Location = New-Object System.Drawing.Point(686, 14)
$barProgress.Size = New-Object System.Drawing.Size(180, 6)
$barProgress.Value = 0
$barProgress.Visible = $false

$pnlStatus.Controls.AddRange(@($pnlStatusDot, $lblStatus, $barProgress))
$Form.Controls.Add($pnlStatus)

$Script:StatusDotState = 'ready'
function Set-StatusState([string]$state, [double]$pct = -1) {
    $Script:StatusDotState = $state
    $th = Get-Theme
    $Script:StatusDotColor = switch ($state) {
        'running' { $th.AccentAmber }
        'stopped' { $th.BtnStopBg }
        default   { $th.AccentEmerald }
    }
    $pnlStatusDot.Invalidate()
    if ($pct -ge 0) {
        $barProgress.Visible = $true
        $barProgress.Value = $pct
    } else {
        $barProgress.Visible = $false
        $barProgress.Value = 0
    }
}

function Set-CellVisualState($cell, [string]$state) {
    if ($null -eq $cell) { return }
    $th = Get-Theme
    $cell.Tag = $state
    switch ($state) {
        'ok' {
            $cell.Style.BackColor = $th.CellOkBg; $cell.Style.ForeColor = $th.CellOkFg
            $cell.Style.SelectionBackColor = $th.CellOkBg; $cell.Style.SelectionForeColor = $th.CellOkFg
        }
        'no' {
            $cell.Style.BackColor = $th.CellNoBg; $cell.Style.ForeColor = $th.CellNoFg
            $cell.Style.SelectionBackColor = $th.CellNoBg; $cell.Style.SelectionForeColor = $th.CellNoFg
        }
        'run' {
            $cell.Style.BackColor = $th.CellRunBg; $cell.Style.ForeColor = $th.CellRunFg
            $cell.Style.SelectionBackColor = $th.CellRunBg; $cell.Style.SelectionForeColor = $th.CellRunFg
        }
        default {
            $cell.Style.BackColor = $th.CellIdleBg; $cell.Style.ForeColor = $th.CellIdleFg
            $cell.Style.SelectionBackColor = $th.CellIdleBg; $cell.Style.SelectionForeColor = $th.CellIdleFg
        }
    }
}

function Apply-ModernTheme {
    $th = Get-Theme
    $Form.BackColor = $th.Canvas
    $Form.ForeColor = $th.TextPrimary
    if ($Form.IsHandleCreated) { [GpuCodecUi.UiNative]::ApplyTitleBar($Form.Handle, $th.IsDark) }

    $pnlHeader.BackColor = $th.HeaderBg
    $pnlAccentBar.BackColor = $th.Accent
    $lblAppTitle.ForeColor = $th.TextPrimary
    $lblAppSub.ForeColor = $th.TextSecondary
    $btnTheme.Text = if ($th.IsDark) { "☀ 浅色" } else { "☾ 深色" }

    foreach ($c in @($gbGpu, $cardOptions, $cardControl, $cardGrid)) {
        $c.FillColor = $th.CardBg
        $c.BorderColor = $th.CardBorder
        $c.Invalidate()
    }
    $pnlStatus.FillColor = $th.StatusBg
    $pnlStatus.BorderColor = $th.CardBorder
    $pnlStatus.Invalidate()

    foreach ($l in @($lblGpuTitle, $lblOptTitle, $lblGridTitle)) { $l.ForeColor = $th.TextPrimary }
    foreach ($l in @($lblGpuHint, $lblSelection, $lblLiveNote, $lblGridHint, $lblStatus)) { $l.ForeColor = $th.TextSecondary }
    $lblLegOk.ForeColor = $th.CellOkFg
    $lblLegNo.ForeColor = $th.CellNoFg
    $lblLegRun.ForeColor = $th.CellRunFg
    foreach ($l in $Script:OptRowLabels) { $l.ForeColor = $th.TextSecondary }

    $pnlCtrlDivider.BackColor = $th.Divider

    foreach ($ck in @($ckChips)) {
        $ck.UncheckedBg = $th.PillOffBg
        $ck.UncheckedHoverBg = $th.PillOffHover
        $ck.UncheckedBorder = $th.PillOffBorder
        $ck.UncheckedText = $th.PillOffText
        if ($ck -eq $ckPow) {
            $ck.CheckedBg = $th.PillPowOnBg
            $ck.CheckedBorder = $th.PillPowOnBorder
            $ck.CheckedText = $th.TextPrimary
            $ck.DotColor = $th.AccentEmerald
        } else {
            $ck.CheckedBg = $th.PillOnBg
            $ck.CheckedBorder = $th.PillOnBorder
            $ck.CheckedText = $th.PillOnText
            $ck.DotColor = $th.Accent
        }
        $ck.Invalidate()
    }
    foreach ($key in @($Script:TestOptionChecks.Keys)) {
        foreach ($ck in @($Script:TestOptionChecks[$key].Values)) {
            $ck.UncheckedBg = $th.PillOffBg
            $ck.UncheckedHoverBg = $th.PillOffHover
            $ck.UncheckedBorder = $th.PillOffBorder
            $ck.UncheckedText = $th.PillOffText
            $ck.CheckedBg = $th.PillOnBg
            $ck.CheckedBorder = $th.PillOnBorder
            $ck.CheckedText = $th.PillOnText
            $ck.DotColor = $th.Accent
            $ck.Invalidate()
        }
    }

    $extraPills = @($Script:SpeedPills.Values) + @($Script:ModePills.Values) + @($ckUniformBr)
    foreach ($ck in $extraPills) {
        $ck.UncheckedBg = $th.PillOffBg
        $ck.UncheckedHoverBg = $th.PillOffHover
        $ck.UncheckedBorder = $th.PillOffBorder
        $ck.UncheckedText = $th.PillOffText
        if ($ck -eq $ckUniformBr) {
            $ck.CheckedBg = $th.PillPowOnBg
            $ck.CheckedBorder = $th.PillPowOnBorder
            $ck.CheckedText = $th.TextPrimary
            $ck.DotColor = $th.AccentEmerald
        } else {
            $ck.CheckedBg = $th.PillOnBg
            $ck.CheckedBorder = $th.PillOnBorder
            $ck.CheckedText = $th.PillOnText
            $ck.DotColor = $th.Accent
        }
        $ck.Invalidate()
    }

    $btnStart.NormalBg = $th.BtnStartBg; $btnStart.HoverBg = $th.BtnStartHover; $btnStart.PressBg = $th.BtnStartPress
    $btnStart.DisabledBg = $th.BtnDisabledBg; $btnStart.DisabledTextCol = $th.BtnDisabledFg; $btnStart.TextCol = [System.Drawing.Color]::White
    $btnStop.NormalBg = $th.BtnStopBg; $btnStop.HoverBg = $th.BtnStopHover; $btnStop.PressBg = $th.BtnStopPress
    $btnStop.DisabledBg = $th.BtnDisabledBg; $btnStop.DisabledTextCol = $th.BtnDisabledFg; $btnStop.TextCol = [System.Drawing.Color]::White
    foreach ($sb in @($btnExport, $btnOpenSources, $btnClearSources, $btnTheme)) {
        $sb.NormalBg = $th.BtnSecBg; $sb.HoverBg = $th.BtnSecHover; $sb.PressBg = $th.BtnSecPress
        $sb.BorderCol = $th.BtnSecBorder; $sb.TextCol = $th.TextPrimary
        $sb.DisabledBg = $th.BtnDisabledBg; $sb.DisabledTextCol = $th.BtnDisabledFg
        $sb.Invalidate()
    }
    $btnStart.Invalidate(); $btnStop.Invalidate()

    $barColors = @($th.AccentAmber, $th.Accent, $th.AccentPurple)
    for ($i = 0; $i -lt 3; $i++) {
        $Script:LiveTiles[$i].FillColor = $th.CardInnerBg
        $Script:LiveTiles[$i].BorderColor = $th.CardBorder
        $Script:LiveTiles[$i].Invalidate()
        $Script:LiveTileTitles[$i].ForeColor = $th.TextSecondary
        $liveLabels[$i].ForeColor = $th.TextPrimary
        $Script:LiveBars[$i].TrackColor = $th.BarTrack
        $Script:LiveBars[$i].FillColor = $barColors[$i]
        $Script:LiveBars[$i].Invalidate()
    }
    $barProgress.TrackColor = $th.BarTrack
    $barProgress.FillColor = $th.AccentEmerald
    $barProgress.Invalidate()

    $grid.BackgroundColor = $th.GridBg
    $grid.GridColor = $th.GridLine
    $grid.ColumnHeadersDefaultCellStyle.BackColor = $th.GridHeaderBg
    $grid.ColumnHeadersDefaultCellStyle.ForeColor = $th.GridHeaderFg
    $grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = $th.GridHeaderBg
    $grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = $th.GridHeaderFg
    $grid.DefaultCellStyle.BackColor = $th.CellIdleBg
    $grid.DefaultCellStyle.ForeColor = $th.CellIdleFg
    $grid.DefaultCellStyle.SelectionBackColor = $th.CellIdleBg
    $grid.DefaultCellStyle.SelectionForeColor = $th.CellIdleFg
    if ($grid.Columns.Count -gt 0) {
        $grid.Columns[0].DefaultCellStyle.BackColor = $th.GridCol0Bg
        $grid.Columns[0].DefaultCellStyle.ForeColor = $th.GridCol0Fg
        $grid.Columns[0].DefaultCellStyle.SelectionBackColor = $th.GridCol0Bg
        $grid.Columns[0].DefaultCellStyle.SelectionForeColor = $th.GridCol0Fg
    }
    for ($r = 0; $r -lt $grid.Rows.Count; $r++) {
        for ($c = 1; $c -lt $grid.Columns.Count; $c++) {
            $cell = $grid.Rows[$r].Cells[$c]
            $st = if ($cell.Tag) { [string]$cell.Tag } else { 'idle' }
            Set-CellVisualState $cell $st
        }
    }
    Set-StatusState $Script:StatusDotState $(if ($barProgress.Visible) { $barProgress.Value } else { -1 })
    $Form.Invalidate($true)
}

$btnTheme.Add_Click({
    $Script:IsDark = -not $Script:IsDark
    Apply-ModernTheme
})
$Form.Add_HandleCreated({
    [GpuCodecUi.UiNative]::ApplyTitleBar($Form.Handle, $Script:IsDark)
})
Apply-ModernTheme

$Script:PowerMeasuring = $false
$Script:CellTesting = $false
# 点格子: 未跑分 (骨架, run.Args 为空) = 单独测这一格; 已测过 (支持) = 重跑 10 秒采功耗
$grid.Add_CellClick({
    param($s, $e)
    try {
        if ($e.RowIndex -lt 0 -or $e.ColumnIndex -le 0) { return }
        if ($Script:PowerMeasuring) { [System.Windows.Forms.MessageBox]::Show("已有功耗测量在进行中, 请稍候再点"); return }
        if ($Script:CellTesting) { [System.Windows.Forms.MessageBox]::Show("已有单格测试在进行中, 请稍候再点"); return }
        if ($Script:Timer.Enabled) { [System.Windows.Forms.MessageBox]::Show("跑分正在进行中, 等它结束或点『停止』后再测"); return }
        if (-not $Script:Runs -or -not $Script:Runs.Count) { [System.Windows.Forms.MessageBox]::Show("请先跑一次分, 再点格子测功耗"); return }
        $run = $Script:Runs | Where-Object { $_.RowIndex -eq $e.RowIndex -and $_.ColIndex -eq $e.ColumnIndex } | Select-Object -First 1
        if ($null -eq $run) { return }
        if (-not $run.Args) { Test-SingleCell $run; return }
        if (-not $run.Supported) { [System.Windows.Forms.MessageBox]::Show("该格不支持, 没有可测量的编解码负载"); return }
        Measure-PowerCell $run
    } catch {
        Log "点格子出错 (行 $($e.RowIndex) 列 $($e.ColumnIndex)): $($_.Exception.Message)"
        [System.Windows.Forms.MessageBox]::Show("点击格子时出错: $($_.Exception.Message)`n(已写入日志)", "提示")
    }
})

# ---- 日志 (界面不显示日志区, 只写文件便于排查; 底部只留状态条) ----
$Script:LogFile = Join-Path $Script:RunDir "tool.log"
$Script:LogTail = New-Object System.Collections.Generic.List[string]
function Log($m) {
    $now = "[" + (Get-Date -Format "HH:mm:ss") + "] $m"
    try { Add-Content -LiteralPath $Script:LogFile -Value $now -Encoding UTF8 -ErrorAction Stop } catch { }
    $Script:LogTail.Add($now)
    if ($Script:LogTail.Count -gt 500) { $Script:LogTail.RemoveRange(0, $Script:LogTail.Count - 500) }
}

$Script:Timer = New-Object System.Windows.Forms.Timer
$Script:Timer.Interval = 400

$Script:Queue = @()          # 串行待跑队列 (单卡全格式)

function New-TestSelection {
    param([string[]]$Resolutions,[string[]]$BitDepths,[string[]]$Chromas)
    $resList = @(); $combos = @(); $errorText = ''
    $res = @($SoloResSet.Keys | Where-Object { $Resolutions -contains $_ })
    $bits = @('8','10','12' | Where-Object { $BitDepths -contains $_ })
    $chroma = @('420','422','444' | Where-Object { $Chromas -contains $_ })
    if (-not $res.Count) { $errorText = '请至少勾选一种分辨率。' }
    elseif (-not $bits.Count) { $errorText = '请至少勾选一种位深。' }
    elseif (-not $chroma.Count) { $errorText = '请至少勾选一种色度。' }
    foreach ($name in $res) { $resList += [pscustomobject]@{ Name=$name; W=$SoloResSet[$name][0]; H=$SoloResSet[$name][1] } }
    foreach ($c in $chroma) { foreach ($b in $bits) { $combos += "$c-$b" } }
    return [pscustomobject]@{ ResList=@($resList); Combos=@($combos); Error=$errorText }
}
function Get-GuiTestSelection {
    $selected = @{}
    foreach ($key in @('Resolution','BitDepth','Chroma')) {
        $checks = $Script:TestOptionChecks[$key]
        $selected[$key] = @($checks.Keys | Where-Object { $checks[$_].Checked })
    }
    return New-TestSelection -Resolutions $selected.Resolution -BitDepths $selected.BitDepth -Chromas $selected.Chroma
}
function Set-TestOptionsEnabled([bool]$Enabled) {
    foreach ($group in $Script:TestOptionGroups) { $group.Enabled = $Enabled }
    $selection = Get-GuiTestSelection
    $btnStart.Enabled = ($Enabled -and -not $selection.Error)
    $btnClearSources.Enabled = $Enabled
}
$Script:ResizingMatrix = $false
$Script:UserSizedWindow = $false
$Script:MatrixDataColumns = 0
$Script:MatrixDataRows = 0
function Fit-MatrixCells {
    $dataColumns = $grid.Columns.Count - 1
    if ($dataColumns -lt 1) { return }
    $scrollHeight = [System.Windows.Forms.SystemInformation]::HorizontalScrollBarHeight
    $scrollWidth = [System.Windows.Forms.SystemInformation]::VerticalScrollBarWidth
    $innerWidth = $grid.ClientSize.Width - 2
    $innerHeight = $grid.ClientSize.Height - $grid.ColumnHeadersHeight - 2
    $horizontal = (164 + $dataColumns * 76) -gt $innerWidth
    $vertical = ($grid.Rows.Count * 24) -gt ($innerHeight - $(if ($horizontal) { $scrollHeight } else { 0 }))
    $available = [math]::Max(0,($innerWidth - 164 - $(if ($vertical) { $scrollWidth } else { 0 })))
    $horizontal = ($dataColumns * 76) -gt $available
    $Script:GridScrollReserve = if ($horizontal) { $scrollHeight } else { 0 }
    $width = [int][math]::Max(76,[math]::Floor($available / $dataColumns))
    $remainder = [math]::Max(0,($available - $width * $dataColumns))
    $grid.Columns[0].Width = 164
    for ($i=1; $i -lt $grid.Columns.Count; $i++) { $grid.Columns[$i].Width = $width + $(if ($i -le $remainder) { 1 } else { 0 }) }
    if ($grid.Rows.Count) {
        $height = [int][math]::Max(26,[math]::Floor(($innerHeight - $Script:GridScrollReserve) / $grid.Rows.Count))
        foreach ($row in $grid.Rows) { $row.Height = $height }
    }
}
function Resize-TestMatrix([int]$DataColumns,[int]$DataRows) {
    if ($Script:ResizingMatrix -or $Form.WindowState -eq [System.Windows.Forms.FormWindowState]::Minimized) { return }
    $Script:MatrixDataColumns = $DataColumns; $Script:MatrixDataRows = $DataRows
    $Script:ResizingMatrix = $true
    try {
        $workArea = [System.Windows.Forms.Screen]::FromControl($Form).WorkingArea
        $frameWidth = $Form.Width - $Form.ClientSize.Width
        $frameHeight = $Form.Height - $Form.ClientSize.Height
        $minClientW = 900
        $autoSize = (-not $Script:UserSizedWindow -and $Form.WindowState -eq [System.Windows.Forms.FormWindowState]::Normal)
        $clientWidth = if ($autoSize) {
            [int][math]::Min([math]::Max($minClientW, (220 + $DataColumns * 92)), ($workArea.Width - $frameWidth - 20))
        } else { [math]::Max($minClientW, $Form.ClientSize.Width) }

        $pad = 16
        $contentW = $clientWidth - ($pad * 2)

        # Header
        $pnlHeader.Location = New-Object System.Drawing.Point($pad, 10)
        $pnlHeader.Size = New-Object System.Drawing.Size($contentW, 38)
        $btnTheme.Location = New-Object System.Drawing.Point(($contentW - $btnTheme.Width), 4)
        $lblAppSub.Width = [math]::Max(120, ($btnTheme.Left - $lblAppSub.Left - 10))

        # Card 1: GPU Targets
        $gbGpu.Location = New-Object System.Drawing.Point($pad, 54)
        $gbGpu.Width = $contentW
        $lblGpuHint.Width = [math]::Max(160, ($contentW - 110))
        $cx = 14; $cy = 34; $rows = 1
        foreach ($check in $ckChips) {
            if ($cx -gt 14 -and ($cx + $check.Width) -gt ($gbGpu.Width - 14)) { $cx = 14; $cy += 34; $rows++ }
            $check.Location = New-Object System.Drawing.Point($cx, $cy)
            $cx += $check.Width + 8
        }
        $Script:Shift = ($rows - 1) * 34
        $gbGpu.Height = 72 + $Script:Shift

        # Middle Deck (Left: Options, Right: Actions + Mode + Telemetry)
        $deckTop = $gbGpu.Bottom + 10
        $deckH = 200
        $leftW = 336
        $gap = 12
        $rightW = [math]::Max(520, ($contentW - $leftW - $gap))

        $cardOptions.Location = New-Object System.Drawing.Point($pad, $deckTop)
        $cardOptions.Size = New-Object System.Drawing.Size($leftW, $deckH)

        $cardControl.Location = New-Object System.Drawing.Point(($pad + $leftW + $gap), $deckTop)
        $cardControl.Size = New-Object System.Drawing.Size($rightW, $deckH)
        $pnlBenchCfg.Width = $rightW - 28
        $pnlCtrlDivider.Width = $rightW - 28

        # Action buttons spacing
        $btnStart.Location = New-Object System.Drawing.Point(14, 12)
        $btnStop.Location = New-Object System.Drawing.Point(($btnStart.Right + 8), 12)
        $btnExport.Location = New-Object System.Drawing.Point(($btnStop.Right + 8), 12)
        $btnOpenSources.Location = New-Object System.Drawing.Point(($btnExport.Right + 8), 12)
        $btnClearSources.Location = New-Object System.Drawing.Point(($btnOpenSources.Right + 8), 12)

        # Live Telemetry Tiles
        $gbLive.Width = $rightW - 28
        $tileGap = 10
        $tileW = [int](($gbLive.Width - ($tileGap * 2)) / 3)
        for ($i = 0; $i -lt 3; $i++) {
            $Script:LiveTiles[$i].Location = New-Object System.Drawing.Point(($i * ($tileW + $tileGap)), 2)
            $Script:LiveTiles[$i].Size = New-Object System.Drawing.Size($tileW, 62)
            $Script:LiveTileTitles[$i].Width = $tileW - 20
            $liveLabels[$i].Width = $tileW - 20
            $Script:LiveBars[$i].Width = $tileW - 20
        }
        $lblLiveNote.Width = $gbLive.Width - 4

        # Result Matrix Card
        $gridCardTop = $deckTop + $deckH + 10
        $statusH = 34
        $bottomPad = 12
        $Form.MinimumSize = New-Object System.Drawing.Size(($minClientW + $frameWidth), ($gridCardTop + 210 + $statusH + $bottomPad + $frameHeight))

        if ($autoSize) {
            $scroll = if ((164 + $DataColumns * 76 + 2) -gt ($contentW - 20)) { [System.Windows.Forms.SystemInformation]::HorizontalScrollBarHeight } else { 0 }
            $wantedGridH = if ($DataRows) { 46 + $DataRows * 38 + $scroll + 48 } else { 180 }
            $maxGridH = [math]::Max(180, ($workArea.Height - $frameHeight - $gridCardTop - $statusH - $bottomPad - 24))
            $clientHeight = $gridCardTop + [int][math]::Min($wantedGridH, $maxGridH) + $statusH + $bottomPad + 8
            $Form.ClientSize = New-Object System.Drawing.Size($clientWidth, $clientHeight)
            $Form.Location = New-Object System.Drawing.Point(($workArea.Left + [int](($workArea.Width - $Form.Width) / 2)), ($workArea.Top + [int](($workArea.Height - $Form.Height) / 2)))
        }

        $gridCardH = [math]::Max(160, ($Form.ClientSize.Height - $gridCardTop - $statusH - $bottomPad - 8))
        $cardGrid.Location = New-Object System.Drawing.Point($pad, $gridCardTop)
        $cardGrid.Size = New-Object System.Drawing.Size($contentW, $gridCardH)
        $lblLegRun.Location = New-Object System.Drawing.Point(($contentW - $lblLegRun.Width - 14), 12)
        $lblLegNo.Location = New-Object System.Drawing.Point(($lblLegRun.Left - $lblLegNo.Width - 6), 12)
        $lblLegOk.Location = New-Object System.Drawing.Point(($lblLegNo.Left - $lblLegOk.Width - 6), 12)
        $lblGridHint.Width = [math]::Max(120, ($lblLegOk.Left - $lblGridHint.Left - 8))
        $grid.Location = New-Object System.Drawing.Point(10, 36)
        $grid.Size = New-Object System.Drawing.Size(($contentW - 20), [math]::Max(110, ($gridCardH - 46)))

        # Status Bar
        $pnlStatus.Location = New-Object System.Drawing.Point($pad, ($Form.ClientSize.Height - $statusH - $bottomPad))
        $pnlStatus.Size = New-Object System.Drawing.Size($contentW, $statusH)
        $barProgress.Location = New-Object System.Drawing.Point(($contentW - $barProgress.Width - 14), 14)
        $lblStatus.Width = [math]::Max(200, ($barProgress.Left - $lblStatus.Left - 12))

        Fit-MatrixCells
    } finally { $Script:ResizingMatrix = $false }
}
$Form.Add_Resize({
    if ($Script:FilterReady -and -not $Script:ResizingMatrix -and $Form.WindowState -ne [System.Windows.Forms.FormWindowState]::Minimized) {
        $Script:UserSizedWindow = $true
        Resize-TestMatrix -DataColumns $Script:MatrixDataColumns -DataRows $Script:MatrixDataRows
    }
})




# 只清理预生成的解码素材；测试报告和运行文件不在清理范围内。
function Get-SourceCacheFiles {
    if (Test-Path -LiteralPath $Script:SrcDir -PathType Container) {
        Get-ChildItem -LiteralPath $Script:SrcDir -File -Force -ErrorAction Stop |
            Where-Object { $_.Name -match '^src_.+\.(mkv|webm|wmv)$' }
    }
}

function Remove-SourceCacheFiles {
    param([System.IO.FileInfo[]]$Files)
    $root = [System.IO.Path]::GetFullPath($Script:SrcDir).TrimEnd('\')
    foreach ($file in $Files) {
        $parent = [System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($file.FullName))
        if (-not [string]::Equals($parent, $root, [StringComparison]::OrdinalIgnoreCase) -or $file.Name -notmatch '^src_.+\.(mkv|webm|wmv)$') {
            throw '清理目标不属于素材缓存，已取消清理。'
        }
    }
    $removed = 0; $freed = [int64]0
    $failed = New-Object 'System.Collections.Generic.List[string]'
    foreach ($file in $Files) {
        try {
            $size = (Get-Item -LiteralPath $file.FullName -Force -ErrorAction Stop).Length
            Remove-Item -LiteralPath $file.FullName -Force -ErrorAction Stop
            $removed++; $freed += $size
        } catch { $failed.Add($file.Name) }
    }
    return [pscustomobject]@{ Removed = $removed; Bytes = $freed; Failed = @($failed) }
}

function Test-SourceCacheBusy {
    return ($Script:CellTesting -or $Script:PowerMeasuring -or $Script:Timer.Enabled -or $btnStop.Enabled -or
        @($Script:SrcProc | Where-Object { $_ -and -not $_.HasExited }).Count -gt 0)
}

function Clear-SourceCache {
    if (Test-SourceCacheBusy) {
        [System.Windows.Forms.MessageBox]::Show($Form, '测试、素材生成或功耗测量正在进行中，请结束后再清除素材。', '清除素材') | Out-Null
        return
    }
    try {
        $files = @(Get-SourceCacheFiles)
        if (-not $files.Count) {
            [System.Windows.Forms.MessageBox]::Show($Form, '当前没有可清除的素材缓存。', '清除素材') | Out-Null
            return
        }
        $mb = [math]::Round((($files | Measure-Object Length -Sum).Sum / 1MB), 1)
        $answer = [System.Windows.Forms.MessageBox]::Show($Form,
            "将清除 $($files.Count) 个素材缓存，约 $mb MB。`n`n测试报告和已有结果会保留。`n清除后，下次解码测试需要重新生成素材，可能耗时较长。`n`n是否继续？",
            '清除素材', [System.Windows.Forms.MessageBoxButtons]::YesNo,
            [System.Windows.Forms.MessageBoxIcon]::Warning, [System.Windows.Forms.MessageBoxDefaultButton]::Button2)
        if ($answer -ne [System.Windows.Forms.DialogResult]::Yes) { return }
        $btnClearSources.Enabled = $false
        $result = Remove-SourceCacheFiles -Files $files
        # 已测格子的解码命令引用旧素材；下次点击时须先重新生成素材。
        foreach ($run in $Script:Runs) { if ($run.Kind -eq '解码') { $run.Args = $null } }
        $freedMb = [math]::Round(($result.Bytes / 1MB), 1)
        $message = "已清除 $($result.Removed) 个素材，释放约 $freedMb MB。"
        if ($result.Failed.Count) { $message += "`n另有 $($result.Failed.Count) 个文件无法删除，可能仍被占用。" }
        $lblStatus.Text = $message.Replace("`n", ' ')
        Log $lblStatus.Text
        [System.Windows.Forms.MessageBox]::Show($Form, $message, '清除素材') | Out-Null
    } catch {
        Log "清除素材失败: $($_.Exception.Message)"
        [System.Windows.Forms.MessageBox]::Show($Form, "清除素材失败: $($_.Exception.Message)", '清除素材') | Out-Null
    } finally { $btnClearSources.Enabled = $true }
}

$btnOpenSources.Add_Click({
    try {
        if (-not (Test-Path -LiteralPath $Script:SrcDir -PathType Container)) {
            New-Item -ItemType Directory -Force -Path $Script:SrcDir | Out-Null
        }
        Start-Process -FilePath 'explorer.exe' -ArgumentList @($Script:SrcDir)
    } catch {
        Log "打开素材目录失败: $($_.Exception.Message)"
        [System.Windows.Forms.MessageBox]::Show($Form, "无法打开素材目录: $($_.Exception.Message)", '素材目录') | Out-Null
    }
})

$btnClearSources.Add_Click({ Clear-SourceCache })



$Script:SoloStamp = ''
$Script:SoloDir = ''
$Script:SoloBase = ''
$Script:SoloLabel = ''
$Script:SoloTarget = ''
$Script:SoloComboOverride = @($Script:SoloComboOverride | ForEach-Object { $_ -split ',' } | Where-Object { $_ -and $PixMap.Contains($_) })
$Script:SoloResOverride = @($Script:SoloResOverride | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
$Script:SoloCombosUsed = @()
$Script:SoloResUsed = @()

# =====================================================================
#  单卡全格式: 串行队列引擎
# =====================================================================
function Set-SoloUnsupported($run, [string]$why) {
    $run.Done = $true; $run.Supported = $false; $run.Frames = 0; $run.FPS = $null; $run.BitrateMbps = $null; $run.PsnrDb = $null; $run.Note = $why
    # 素材下载失败等环境原因与『不支持』区分开, 避免误读成该卡不行
    $verdict = if ($why -match '无法测试') { "无法测试" } else { "不支持" }
    Update-RunRow $run
    Log "  $($run.Label) ${verdict}: $why"
}

# 用 $run 里的结果刷新矩阵格 (正常结束 / 强制终止共用): 支持=绿(显示2秒折算帧数), 不支持=红
function Update-RunRow($run) {
    if ($run.RowIndex -lt 0 -or $run.RowIndex -ge $grid.Rows.Count) { return }
    if ($run.ColIndex -le 0 -or $run.ColIndex -ge $grid.Columns.Count) { return }
    $cell = $grid.Rows[$run.RowIndex].Cells[$run.ColIndex]
    if ($run.Supported) {
        $cell.Value = if ($run.Frames -gt 0) { $run.Frames.ToString() } else { "支持" }
        Set-CellVisualState $cell 'ok'
    } else {
        $cell.Value = if ($run.Note -match '无法测试') { "无法测试" } else { "不支持" }
        Set-CellVisualState $cell 'no'
    }
    $fpsTxt = if ($null -eq $run.FPS) { '-' } else { $run.FPS }
    $tip = "稳态 2 秒折算 $($run.Frames) 帧  FPS $fpsTxt"
    if ($run.PSObject.Properties['TimingNote'] -and $run.TimingNote) { $tip += " ($($run.TimingNote))" }
    if ($run.Power -and @($run.Power).Count) {
        $pAvgCell = [math]::Round((@($run.Power) | Measure-Object -Average).Average, 1)
        $pMaxCell = [math]::Round((@($run.Power) | Measure-Object -Maximum).Maximum, 1)
        $netTxt = ''
        if ($null -ne $Script:IdleWatts) {
            $dCell = [math]::Round($pAvgCell - $Script:IdleWatts, 1)
            $netTxt = if ($dCell -gt 0) { " (净增 +${dCell}W, 待机 $($Script:IdleWatts)W)" }
                      elseif ($dCell -eq 0) { " (净增 0W, 待机 $($Script:IdleWatts)W)" }
                      else { " (低于待机 ${dCell}W, 待机 $($Script:IdleWatts)W)" }
        }
        $tip += "`n功耗均值 ${pAvgCell}W / 峰值 ${pMaxCell}W$netTxt"
    }
    if ($run.Note) { $tip += "`n$($run.Note)" }
    $tip += "`n功耗: $(Get-PowerSource $run.Target)"
    $cell.ToolTipText = $tip
}

# 点击格子触发: 用该格同款 ffmpeg 命令重跑 10 秒满载编解码, 采集稳态平均功耗
function Measure-PowerCell($run) {
    $Script:PowerMeasuring = $true; $btnClearSources.Enabled = $false; Set-TestOptionsEnabled $false
    Set-LiveMonitorPaused $true
    $lblStatus.Text = "功耗测量中 (10 秒)..." ; Set-StatusState 'running' ; [System.Windows.Forms.Application]::DoEvents()
    try {
        $errf = Join-Path $RunDir "powercell.err"
        Remove-Item -LiteralPath $errf -ErrorAction SilentlyContinue
        $proc = Start-Process -FilePath $Script:FF -ArgumentList (ArgStr $run.Args) -NoNewWindow -PassThru `
            -RedirectStandardError $errf -RedirectStandardOutput ($errf + ".out")
        try { $null = $proc.Handle } catch { }
        $samples = @()
        $primed = $false
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ($sw.Elapsed.TotalSeconds -lt 10.0 -and -not $Script:StopGen) {
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 400
            if ($proc.HasExited) { break }
            # 跳过前 1.0 秒进程启动与种子帧上传预热期, 再重置计数器采集真实稳态满载功耗
            if (-not $primed) {
                if ($sw.Elapsed.TotalSeconds -ge 1.0) {
                    Reset-PowerSamples
                    [void](Get-TargetPower -Key $run.Target -NvIndex $run.SmiIndex)
                    $primed = $true
                }
                continue
            }
            $p = Get-TargetPower -Key $run.Target -NvIndex $run.SmiIndex
            if ($null -ne $p) { $samples += $p }
            elseif ($Script:PowerReasons[$run.Target] -like '*独立 SoC 模块*') { $samples = @() }
        }
        try { if (-not $proc.HasExited) { $proc.Kill() } } catch { }
        if ((Get-TargetVendor $run.Target) -eq 'intel') { Reset-PowerSamples }
    } finally {
        Set-LiveMonitorPaused $false
        $Script:PowerMeasuring = $false; Set-TestOptionsEnabled (-not $Script:CellTesting)
        $lblStatus.Text = "就绪" ; Set-StatusState 'ready'
    }
    $name = "$($Script:CodecTitle[$run.CodecKey]) $($run.ResName) $(Get-ComboName $run.Combo) · $($run.Kind)"
    if ($run.Label) { $name = "$($run.Label) · $name" }
    $fpsTxt = if ($null -eq $run.FPS) { "" } else { "`n2 秒折算: $($run.Frames) 帧, FPS $($run.FPS)" }
    if ($samples.Count -lt 2) {
        [System.Windows.Forms.MessageBox]::Show("$name$fpsTxt`n无法读取功耗 (N/A): $($Script:PowerReasons[$run.Target])", "功耗测量")
        return
    }
    $avg = [math]::Round((($samples | Measure-Object -Average).Average), 1)
    $mx  = [math]::Round((($samples | Measure-Object -Maximum).Maximum), 1)
    $netLine = ''
    if ($null -ne $Script:IdleWatts) {
        $dCell = [math]::Round($avg - $Script:IdleWatts, 1)
        $netLine = if ($dCell -gt 0) { "`n净增功耗: +${dCell} W (待机 $($Script:IdleWatts) W)" }
                   elseif ($dCell -eq 0) { "`n净增功耗: 0 W (待机 $($Script:IdleWatts) W)" }
                   else { "`n相对待机: ${dCell} W (待机 $($Script:IdleWatts) W)" }
    }
    [System.Windows.Forms.MessageBox]::Show("$name$fpsTxt`n10 秒平均功耗: $avg W$netLine`n采样峰值: $mx W`n来源: $(Get-PowerSource $run.Target)`n(采样 $($samples.Count) 次)", "功耗测量")
}

# 看门狗已并入 Start-FFRun 的稳态窗口: 首帧 60 秒等不到即强杀, 每格天然限时

# ---- 分辨率排序用 (仅报告里排『最高支持档』参考) ----
function Get-SoloResRank([string]$name) {
    switch ($name) { '1080p' { return 0 } '4K' { return 1 } '8K' { return 2 } default { return 0 } }
}

function Get-HwDecodeRamArgs([string]$Target, [string]$CodecKey, [switch]$LegacyNv, [switch]$ForceD3d) {
    $d = $DecMap[$CodecKey]
    if (-not $d) { return @() }
    $vend = Get-TargetVendor $Target
    $nvIdx = [math]::Max(0, (Get-TargetNvIndex $Target))
    switch ($vend) {
        'nv' {
            if ($LegacyNv -or $d.Nv -eq 'mjpeg_cuvid') {
                if (-not $d.NvLegacy) { return @() }
                return @('-gpu', "$nvIdx", '-c:v', [string]$d.NvLegacy)
            }
            return @('-init_hw_device', "cuda=cu:$nvIdx", '-hwaccel', 'cuda', '-hwaccel_device', 'cu', '-c:v', [string]$d.Nv)
        }
        'intel' {
            return (Get-D3d11DeviceInitArgs $Target 'intel') + @('-init_hw_device', 'qsv=hw@d3d', '-c:v', [string]$d.In)
        }
        'amd' {
            if ($d.Amf -and -not $ForceD3d) {
                return (Get-D3d11DeviceInitArgs $Target 'amd') + @('-init_hw_device', 'amf=hw@d3d', '-c:v', [string]$d.Amf)
            }
            return (Get-D3d11DeviceInitArgs $Target 'amd') + @('-hwaccel', 'd3d11va', '-hwaccel_device', 'd3d', '-c:v', [string]$d.D3d)
        }
        default {
            return (Get-D3d11DeviceInitArgs $Target $vend) + @('-hwaccel', 'd3d11va', '-hwaccel_device', 'd3d', '-c:v', [string]$d.D3d)
        }
    }
}

$Script:ZeroCopyLoopBroken = @{}
$Script:TinyProbePsnr      = @{}
$Script:DecodeProbeCache   = @{}

function Start-SoloRun($run) {
    $pixKey = $run.Combo
    if (-not $pixKey) { $pixKey = '420-8' }
    if ($run.Missing) { Set-SoloUnsupported $run "本机未检测到该厂商显卡"; return $false }
    $vend = Get-TargetVendor $run.Target
    if ($run.Kind -eq '解码') {
        $dec = Get-DecoderName $run.Target $run.CodecKey
        if (-not $dec -or $dec -eq '(无)') { Set-SoloUnsupported $run "该 GPU 无此解码器"; return $false }
        $srcFrames = Get-SourceFrames $run.ResW $run.ResH
        try {
            $src = New-Source -Codec $run.CodecKey -W $run.ResW -H $run.ResH -Fps $Script:SoloFps -Frames $srcFrames -PixKey $pixKey
        } catch {
            Set-SoloUnsupported $run $_.Exception.Message
            return $true
        }
        $srcInfo = Get-FileVideoInfo $src
        if ($srcInfo.Width -gt 0 -and $srcInfo.Height -gt 0 -and ($srcInfo.Width -ne $run.ResW -or $srcInfo.Height -ne $run.ResH)) {
            Set-SoloUnsupported $run "无法测试 (素材分辨率不匹配): 样本实际为 $($srcInfo.Width)x$($srcInfo.Height)，与测试列 $($run.ResW)x$($run.ResH) 不一致"
            return $true
        }
        $cacheKey = "$($run.Target)|$($run.CodecKey)|$pixKey"
        $probeInfo = if ($Script:DecodeProbeCache.ContainsKey($cacheKey)) { $Script:DecodeProbeCache[$cacheKey] } else { $null }
        $useLegacyNv = [bool]($probeInfo -and $probeInfo.LegacyNv)
        $useForceD3d = [bool]($probeInfo -and $probeInfo.ForceD3d)
        $isD3d = ($vend -notin @('nv','intel','sw') -and (-not ($vend -eq 'amd' -and $DecMap[$run.CodecKey].Amf) -or $useForceD3d))
        $usesGenericDec = ($isD3d -or ($vend -eq 'nv' -and -not $useLegacyNv -and $DecMap[$run.CodecKey].Nv -ne 'mjpeg_cuvid'))

        # 在『平台综合性能』(ZeroCopy=$false) 模式下若尚未经过硬件表面预筛, 对通用解码器 (NVDEC / D3D11VA) 先做一次零拷回硬解核验, 彻底拦截静默软解
        if ($vend -ne 'sw' -and $Script:BenchMode -ne 'gpu' -and $usesGenericDec -and $null -eq $probeInfo) {
            $probeInfo = Test-TinyDecodeProbe -Target $run.Target -CodecKey $run.CodecKey -PixKey $pixKey -SrcFile $src
            if (-not $probeInfo.Ok) {
                Set-SoloUnsupported $run $probeInfo.Reason
                return $true
            }
            $useLegacyNv = [bool]$probeInfo.LegacyNv
            $useForceD3d = [bool]$probeInfo.ForceD3d
        }
        $decPsnr = if ($Script:TinyProbePsnr.ContainsKey($cacheKey)) { $Script:TinyProbePsnr[$cacheKey] } else { $null }
        $run | Add-Member -NotePropertyName PsnrDb -NotePropertyValue $decPsnr -Force

        $zcBroken = (-not $usesGenericDec -and $Script:ZeroCopyLoopBroken.ContainsKey($run.Target))
        $useZeroCopy = ($vend -ne 'sw' -and (($Script:BenchMode -eq 'gpu' -and -not $zcBroken) -or ($isD3d -and $null -eq $probeInfo)))
        $pathLabel = if ($vend -eq 'sw') { 'CPU 软解' } elseif ($useZeroCopy) { '纯显卡·显存零拷回' } elseif ($zcBroken) { '硬件解码(避开循环重配)' } else { '平台综合·解码回传内存' }
        $run | Add-Member -NotePropertyName DecodePath -NotePropertyValue $pathLabel -Force
        $run | Add-Member -NotePropertyName ExpectHwSurface -NotePropertyValue ([bool]$useZeroCopy) -Force
        $nvIdx = Get-TargetNvIndex $run.Target
        $run.Args = Get-DecodeArgs $run.Target $run.CodecKey $src 80 0 -XErr -GpuIndex $nvIdx -ZeroCopy:$useZeroCopy -LegacyNv:$useLegacyNv -ForceD3d:$useForceD3d
        if (-not $run.Args) { Set-SoloUnsupported $run "该 GPU 无此解码器"; return $false }
        Start-FFRun -Run $run -NoUiUpdate

        $isInitOrLoopErr = ($run.Note -match '(?i)hwaccel|Device creation|No device available|Failed to set value|hw_frames_ctx|Impossible to convert|Reconfiguring filter graph|Error reinitializing filters|Cannot load|Unknown decoder|CreateComponent')
        if (-not $run.Supported -and -not $Script:StopGen -and ($run.EarlyCrash -or $isInitOrLoopErr)) {
            # 1) NVIDIA 现代 NVDEC 异常时回退硬件专用 *_cuvid (零软解风险)
            if ($vend -eq 'nv' -and -not $useLegacyNv -and $DecMap[$run.CodecKey].NvLegacy) {
                Log "  $($run.Label) $($run.CodecKey) $($run.ResName) $($run.Combo) NVDEC 通路受限 ($($run.Note)), 自动切换 CUVID 硬件通道重试"
                $run.Power = @(); $run.Frames = 0; $run.RTime = 0; $run.FPS = $null; $run.Supported = $false; $run.Note = ''; $run.TimingNote = ''
                $run.CodecName = [string]$DecMap[$run.CodecKey].NvLegacy
                $run.DecodePath = if ($useZeroCopy) { '纯显卡·CUVID零拷回' } else { '平台综合·CUVID解码' }
                $run.ExpectHwSurface = [bool]$useZeroCopy
                $run.Args = Get-DecodeArgs $run.Target $run.CodecKey $src 80 0 -XErr -GpuIndex $nvIdx -ZeroCopy:$useZeroCopy -LegacyNv
                Start-FFRun -Run $run -NoUiUpdate
            }
            # 2) AMD AMF 专用解码器初始化异常时回退强制零拷回 D3D11VA 硬解
            elseif ($vend -eq 'amd' -and -not $useForceD3d -and $DecMap[$run.CodecKey].Amf) {
                Log "  $($run.Label) $($run.CodecKey) $($run.ResName) $($run.Combo) AMF 解码初始化受限 ($($run.Note)), 自动切换 D3D11VA 硬解重试"
                $run.Power = @(); $run.Frames = 0; $run.RTime = 0; $run.FPS = $null; $run.Supported = $false; $run.Note = ''; $run.TimingNote = ''
                $run.CodecName = "$($DecMap[$run.CodecKey].D3d) (d3d11va)"
                $run.DecodePath = '纯显卡·D3D11VA零拷回'
                $run.ExpectHwSurface = $true
                $run.Args = Get-DecodeArgs $run.Target $run.CodecKey $src 80 0 -XErr -GpuIndex $nvIdx -ZeroCopy:$true -ForceD3d
                Start-FFRun -Run $run -NoUiUpdate
            }
            # 3) 硬件专用解码器 (QSV / AMF) 若在 concat 循环边界触发表面重配限制, 回退稳定硬解通道 (通用解码器禁止此回退以杜绝软解)
            elseif ($useZeroCopy -and -not $usesGenericDec) {
                if ($run.Note -match '(?i)Impossible to convert|Reconfiguring filter graph|Error reinitializing filters') {
                    $Script:ZeroCopyLoopBroken[$run.Target] = $true
                }
                Log "  $($run.Label) $($run.CodecKey) $($run.ResName) $($run.Combo) 显存零拷回循环异常 ($($run.Note)), 自动切换稳定硬件解码通道重试"
                $run.Power = @(); $run.Frames = 0; $run.RTime = 0; $run.FPS = $null; $run.Supported = $false; $run.Note = ''; $run.TimingNote = ''
                $run.DecodePath = '硬件解码(稳定通道)'
                $run.ExpectHwSurface = $false
                $run.Args = Get-DecodeArgs $run.Target $run.CodecKey $src 80 0 -XErr -GpuIndex $nvIdx -ZeroCopy:$false
                Start-FFRun -Run $run -NoUiUpdate
            }
        }
        # 若单格测试尚未测过硬解客观画质 PSNR, 补测一次 8 帧硬解 vs 软解 PSNR
        if ($run.Supported -and $vend -ne 'sw' -and $Script:BenchSpeed -ne 'quick' -and $null -eq $run.PsnrDb) {
            $hwRam = Get-HwDecodeRamArgs -Target $run.Target -CodecKey $run.CodecKey -LegacyNv:($run.CodecName -like '*_cuvid') -ForceD3d:($run.CodecName -like '*(d3d11va)*')
            $pDb = Measure-PairPsnr -CodedFile $src -RefLavfi '' -RefFile $src -HwDecArgs $hwRam -PixFmt (Get-PixFmt $pixKey) -MaxFrames 8
            if ($null -ne $pDb) {
                $run.PsnrDb = $pDb
                $Script:TinyProbePsnr[$cacheKey] = $pDb
                if ($pDb -lt 28.0) {
                    $run.Supported = $false; $run.Frames = 0; $run.FPS = $null
                    $run.Note = "硬解画面失真异常 (PSNR ${pDb}dB < 28dB)"
                } else {
                    $run.Note = "$($run.DecodePath) · 校验PSNR ${pDb}dB"
                }
            }
        }
        $run.Done = $true
        Update-RunRow $run
        return $true
    } else {
        $enc = Get-EncoderName $run.Target $run.CodecKey $pixKey
        if (-not $enc -or $enc -eq '(无)') { Set-SoloUnsupported $run "该 GPU 无此编码器"; return $false }
        $run.CodecName = $enc
        $nvIdx = Get-TargetNvIndex $run.Target
        $g = Get-EncodeArgs $run.Target $run.CodecKey $run.ResW $run.ResH $Script:SoloFps $Script:SoloFrames $Script:SoloPreset $Script:SoloQ $null 0 $pixKey $nvIdx -NoDisk:$true -BenchMode $Script:BenchMode -UniformBitrate:$Script:UniformBitrate
        $run.Args = $g.Args
        $run.OutFile = $g.Out
        $run | Add-Member -NotePropertyName ProbeArgs   -NotePropertyValue $g.ProbeArgs   -Force
        $run | Add-Member -NotePropertyName ProbeOut    -NotePropertyValue $g.ProbeOut    -Force
        $run | Add-Member -NotePropertyName ProbeFrames -NotePropertyValue $g.ProbeFrames -Force
        $run | Add-Member -NotePropertyName ProbeLavfi  -NotePropertyValue $g.ProbeLavfi  -Force
        $run | Add-Member -NotePropertyName SeedFrames  -NotePropertyValue $g.SeedFrames  -Force
        $run | Add-Member -NotePropertyName FeedLabel   -NotePropertyValue $g.FeedLabel   -Force
        $run | Add-Member -NotePropertyName VerifiedPix -NotePropertyValue ''             -Force
        $run | Add-Member -NotePropertyName PsnrDb      -NotePropertyValue $null          -Force
        if (-not $run.Args) { Set-SoloUnsupported $run "该 GPU 无此编码器"; return $false }
        # 先跑完整 GOP 探针实测成片 + ffprobe 核验像素格式 + 客观画质 PSNR 下限校验
        if ($run.RowIndex -ge 0 -and $run.ColIndex -gt 0 -and $run.RowIndex -lt $grid.Rows.Count -and $run.ColIndex -lt $grid.Columns.Count) {
            $gc = $grid.Rows[$run.RowIndex].Cells[$run.ColIndex]
            $gc.Value = if ($Script:BenchSpeed -eq 'quick') { "检测中..." } else { "校验中..." }
            Set-CellVisualState $gc 'run'
            [System.Windows.Forms.Application]::DoEvents()
        }
        $pr = Invoke-EncodePixProbe $run
        if (-not $pr.Ok) {
            Set-SoloUnsupported $run $pr.Reason
            if ($null -ne $pr.Psnr) { $run.PsnrDb = $pr.Psnr }
            return $true
        }
        $run.VerifiedPix = $pr.Pix
        $run.PsnrDb = $pr.Psnr
        $run | Add-Member -NotePropertyName ProbeMbps -NotePropertyValue $pr.ProbeMbps -Force
        if ($Script:BenchSpeed -eq 'quick') {
            $run.Supported = $true; $run.Frames = 0; $run.RTime = $pr.Sec; $run.FPS = $null
            $psnrQuick = if ($null -ne $pr.Psnr) { " · PSNR $($pr.Psnr)dB" } else { '' }
            $run.Note = "实测输出 $($pr.Pix)$psnrQuick"
            $run | Add-Member -NotePropertyName TimingNote -NotePropertyValue "快速体检 ($($g.ProbeFrames) 帧实测 + ffprobe 校验)" -Force
            $run.Done = $true
            Update-RunRow $run
            return $true
        }
        Start-FFRun -Run $run -NoUiUpdate
        # 若探针实测已确认硬件编码器支持该格式, 但『显存驻留零拷贝』(hwupload) 受特定表面纹理限制报错, 自动回退预渲染内存环喂帧重试
        if (-not $run.Supported -and -not $Script:StopGen -and $vend -ne 'sw' -and $Script:BenchMode -eq 'gpu' -and
            ($run.EarlyCrash -or $run.Note -match '(?i)Failed to upload frame|hwupload|hwmap|Impossible to convert|Error reinitializing filters|Invalid argument|Function not implemented')) {
            Log "  $($run.Label) $($run.CodecKey) $($run.ResName) $($run.Combo) 显存驻留上传受限 ($($run.Note)), 自动切换预渲染内存环喂帧重试"
            $g2 = Get-EncodeArgs $run.Target $run.CodecKey $run.ResW $run.ResH $Script:SoloFps $Script:SoloFrames $Script:SoloPreset $Script:SoloQ $null 0 $pixKey $nvIdx -NoDisk:$true -BenchMode $Script:BenchMode -UniformBitrate:$Script:UniformBitrate -FeedMode 'ramloop'
            $run.Power = @(); $run.Frames = 0; $run.RTime = 0; $run.FPS = $null; $run.Note = ''; $run.TimingNote = ''
            $run.Args = $g2.Args; $run.SeedFrames = $g2.SeedFrames; $run.FeedLabel = $g2.FeedLabel
            Start-FFRun -Run $run -NoUiUpdate
        }
        $run.Done = $true
        Update-RunRow $run
        return $true
    }
}

# =====================================================================
#  报告 (xlsx + csv)
# =====================================================================
function XEsc([string]$s) {
    if ($null -eq $s) { return "" }
    return ($s -replace '&','&amp;' -replace '<','&lt;' -replace '>','&gt;' -replace '"','&quot;')
}
function XCol([int]$n) {
    $s = ""; while ($n -gt 0) { $m = ($n - 1) % 26; $s = [char](65 + $m) + $s; $n = [int](($n - $m - 1) / 26) }
    return $s
}
function XCell($row, $col, $val, $style) {
    $ref = (XCol $col) + $row
    $s = if ($style -gt 0) { " s=`"$style`"" } else { "" }
    if ($val -is [int] -or $val -is [long] -or $val -is [double] -or $val -is [decimal]) {
        return "<c r=`"$ref`"$s><v>$val</v></c>"
    }
    return "<c r=`"$ref`"$s t=`"inlineStr`"><is><t xml:space=`"preserve`">$(XEsc ([string]$val))</t></is></c>"
}
function XSheet($rows, $widths, $drawing) {
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>')
    [void]$sb.Append('<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">')
    if ($widths) {
        [void]$sb.Append('<cols>'); $i = 1
        foreach ($w in $widths) { [void]$sb.Append("<col min=`"$i`" max=`"$i`" width=`"$w`" customWidth=`"1`"/>"); $i++ }
        [void]$sb.Append('</cols>')
    }
    [void]$sb.Append('<sheetData>')
    $r = 1
    foreach ($row in $rows) {
        [void]$sb.Append("<row r=`"$r`">"); $c = 1
        foreach ($cell in $row.Cells) { [void]$sb.Append((XCell $r $c $cell $row.Style)); $c++ }
        [void]$sb.Append('</row>'); $r++
    }
    [void]$sb.Append('</sheetData>')
    if ($drawing) { [void]$sb.Append("<drawing r:id=`"$drawing`"/>") }
    [void]$sb.Append('</worksheet>')
    return $sb.ToString()
}
function XZipEntry($zip, $name, $content) {
    $e = $zip.CreateEntry($name)
    $sw = New-Object System.IO.StreamWriter($e.Open(), (New-Object System.Text.UTF8Encoding($false)))
    $sw.Write($content); $sw.Dispose()
}
function XRow($cells, $style = 0) { return [pscustomobject]@{ Cells = @($cells); Style = $style } }
function Write-Xlsx($path, $sheetDefs, $extraParts = $null, $extraCt = $null) {
    Add-Type -AssemblyName System.IO.Compression | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem | Out-Null
    $tmp = Join-Path $env:TEMP ("xlsx_" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tmp | Out-Null
    $zipPath = Join-Path $tmp "book.xlsx"
    $zip = [System.IO.Compression.ZipFile]::Open($zipPath, 'Create')
    $ok = $false
    try {
        $ct = New-Object System.Text.StringBuilder
        [void]$ct.Append('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>')
        [void]$ct.Append('<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">')
        [void]$ct.Append('<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>')
        [void]$ct.Append('<Default Extension="xml" ContentType="application/xml"/>')
        [void]$ct.Append('<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>')
        for ($i = 1; $i -le $sheetDefs.Count; $i++) {
            [void]$ct.Append("<Override PartName=`"/xl/worksheets/sheet$i.xml`" ContentType=`"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml`"/>")
        }
        [void]$ct.Append('<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>')
        if ($extraCt) { foreach ($x in @($extraCt)) { [void]$ct.Append($x) } }
        [void]$ct.Append('</Types>')
        XZipEntry $zip "[Content_Types].xml" $ct.ToString()
        XZipEntry $zip "_rels/.rels" '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>'
        $wb = New-Object System.Text.StringBuilder
        [void]$wb.Append('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>')
        [void]$wb.Append('<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>')
        for ($i = 1; $i -le $sheetDefs.Count; $i++) {
            [void]$wb.Append("<sheet name=`"$(XEsc $sheetDefs[$i-1].Name)`" sheetId=`"$i`" r:id=`"rId$i`"/>")
        }
        [void]$wb.Append('</sheets></workbook>')
        XZipEntry $zip "xl/workbook.xml" $wb.ToString()
        $wbr = New-Object System.Text.StringBuilder
        [void]$wbr.Append('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>')
        [void]$wbr.Append('<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">')
        for ($i = 1; $i -le $sheetDefs.Count; $i++) {
            [void]$wbr.Append("<Relationship Id=`"rId$i`" Type=`"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet`" Target=`"worksheets/sheet$i.xml`"/>")
        }
        [void]$wbr.Append("<Relationship Id=`"rIdS`" Type=`"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles`" Target=`"styles.xml`"/>")
        [void]$wbr.Append('</Relationships>')
        XZipEntry $zip "xl/_rels/workbook.xml.rels" $wbr.ToString()
        XZipEntry $zip "xl/styles.xml" '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="3"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="14"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/><xf numFmtId="0" fontId="2" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs></styleSheet>'
        for ($i = 1; $i -le $sheetDefs.Count; $i++) {
            $xml = XSheet $sheetDefs[$i-1].Rows $sheetDefs[$i-1].Widths $sheetDefs[$i-1].Drawing
            [void][xml]$xml
            XZipEntry $zip "xl/worksheets/sheet$i.xml" $xml
            if ($sheetDefs[$i-1].Rels) {
                XZipEntry $zip "xl/worksheets/_rels/sheet$i.xml.rels" $sheetDefs[$i-1].Rels
            }
        }
        if ($extraParts) {
            foreach ($k in @($extraParts.Keys)) {
                [void][xml]$extraParts[$k]
                XZipEntry $zip $k $extraParts[$k]
            }
        }
        $ok = $true
    } finally {
        try { $zip.Dispose() } catch { }
        if ($ok) {
            $dir = Split-Path -Parent $path
            if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            Move-Item -LiteralPath $zipPath -Destination $path -Force
        }
        Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# =====================================================================
#  图表: 竖柱状图 (格式 x 位深/色度) — 原生 xlsx 图表 + PNG
# =====================================================================
function FmtInv($v) {
    if ($null -eq $v) { return '' }
    return [string]::Format([System.Globalization.CultureInfo]::InvariantCulture, '{0}', $v)
}
function Get-ChartMatrix($rows, [string]$kind, [string]$metric) {
    $h = @{}
    foreach ($r in ($rows | Where-Object { $_.Kind -eq $kind })) {
        $v = $r.$metric
        if ($null -ne $v) { $h["$($r.Codec)|$($r.Res)|$($r.Combo)"] = $v }
    }
    return $h
}
function New-BarChartXml {
    param([string]$Title, [int]$HeaderRow, [int]$FirstRow, [array]$Keys, [array]$Names, [array]$Combos, [hashtable]$Vals)
    $q = "'图表'"
    $n = $Keys.Count
    $cat = ''
    for ($i = 0; $i -lt $n; $i++) { $cat += "<c:pt idx=`"$i`"><c:v>$(XEsc $Names[$i])</c:v></c:pt>" }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>')
    [void]$sb.Append('<c:chartSpace xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><c:lang val="zh-CN"/><c:roundedCorners val="0"/><c:chart>')
    [void]$sb.Append("<c:title><c:tx><c:rich><a:bodyPr/><a:lstStyle/><a:p><a:pPr><a:defRPr sz=`"1400`" b=`"1`"/></a:pPr><a:r><a:rPr lang=`"zh-CN`" sz=`"1400`" b=`"1`"/><a:t>$(XEsc $Title)</a:t></a:r></a:p></c:rich></c:tx><c:overlay val=`"0`"/></c:title>")
    [void]$sb.Append('<c:plotArea><c:layout/><c:barChart><c:barDir val="col"/><c:grouping val="clustered"/><c:varyColors val="0"/>')
    for ($s = 0; $s -lt $Combos.Count; $s++) {
        $col = XCol (2 + $s)
        $pts = ''
        for ($i = 0; $i -lt $n; $i++) {
            $k = "$($Keys[$i])|$($Combos[$s])"
            if ($Vals.ContainsKey($k) -and $null -ne $Vals[$k]) { $pts += "<c:pt idx=`"$i`"><c:v>$(FmtInv $Vals[$k])</c:v></c:pt>" }
        }
        [void]$sb.Append("<c:ser><c:idx val=`"$s`"/><c:order val=`"$s`"/>")
        [void]$sb.Append("<c:tx><c:strRef><c:f>$q!`$$col`$$HeaderRow</c:f><c:strCache><c:ptCount val=`"1`"/><c:pt idx=`"0`"><c:v>$(XEsc (Get-ComboName $Combos[$s]))</c:v></c:pt></c:strCache></c:strRef></c:tx>")
        [void]$sb.Append("<c:cat><c:strRef><c:f>$q!`$A`$$FirstRow`:`$A`$$($FirstRow + $n - 1)</c:f><c:strCache><c:ptCount val=`"$n`"/>$cat</c:strCache></c:strRef></c:cat>")
        [void]$sb.Append("<c:val><c:numRef><c:f>$q!`$$col`$$FirstRow`:`$$col`$$($FirstRow + $n - 1)</c:f><c:numCache><c:formatCode>General</c:formatCode><c:ptCount val=`"$n`"/>$pts</c:numCache></c:numRef></c:val>")
        [void]$sb.Append('</c:ser>')
    }
    [void]$sb.Append('<c:gapWidth val="60"/><c:axId val="111111111"/><c:axId val="222222222"/></c:barChart>')
    [void]$sb.Append('<c:catAx><c:axId val="111111111"/><c:scaling><c:orientation val="minMax"/></c:scaling><c:delete val="0"/><c:axPos val="b"/><c:numFmt formatCode="General" sourceLinked="1"/><c:majorTickMark val="none"/><c:minorTickMark val="none"/><c:tickLblPos val="nextTo"/><c:txPr><a:bodyPr rot="-2700000"/><a:lstStyle/><a:p><a:pPr><a:defRPr sz="900"/></a:pPr><a:endParaRPr lang="zh-CN"/></a:p></c:txPr><c:crossAx val="222222222"/><c:crosses val="autoZero"/><c:auto val="1"/><c:lblAlgn val="ctr"/><c:lblOffset val="100"/></c:catAx>')
    [void]$sb.Append('<c:valAx><c:axId val="222222222"/><c:scaling><c:orientation val="minMax"/></c:scaling><c:delete val="0"/><c:axPos val="l"/><c:majorGridlines/><c:numFmt formatCode="General" sourceLinked="1"/><c:majorTickMark val="none"/><c:minorTickMark val="none"/><c:tickLblPos val="nextTo"/><c:crossAx val="111111111"/><c:crosses val="autoZero"/><c:crossBetween val="between"/></c:valAx>')
    [void]$sb.Append('</c:plotArea><c:legend><c:legendPos val="b"/><c:overlay val="0"/></c:legend><c:plotVisOnly val="1"/><c:dispBlanksAs val="gap"/></c:chart></c:chartSpace>')
    return $sb.ToString()
}
function New-ChartDrawingXml([array]$Anchors) {
    # $Anchors: 每项 @{ Id='rId1'; Col=6; Row=0; Cx=...; Cy=... }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>')
    [void]$sb.Append('<xdr:wsDr xmlns:xdr="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">')
    foreach ($an in $Anchors) {
        [void]$sb.Append('<xdr:oneCellAnchor>')
        [void]$sb.Append("<xdr:from><xdr:col>$($an.Col)</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>$($an.Row)</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from>")
        [void]$sb.Append("<xdr:ext cx=`"$($an.Cx)`" cy=`"$($an.Cy)`"/>")
        [void]$sb.Append('<xdr:graphicFrame macro=""><xdr:nvGraphicFramePr><xdr:cNvPr id="' + $an.Placeholder + '" name="图表 ' + $an.Placeholder + '"/><xdr:cNvGraphicFramePr/></xdr:nvGraphicFramePr>')
        [void]$sb.Append("<xdr:xfrm><a:off x=`"0`" y=`"0`"/><a:ext cx=`"0`" cy=`"0`"/></xdr:xfrm><a:graphic><a:graphicData uri=`"http://schemas.openxmlformats.org/drawingml/2006/chart`"><c:chart r:id=`"$($an.Id)`"/></a:graphicData></a:graphic></xdr:graphicFrame>")
        [void]$sb.Append('<xdr:clientData/></xdr:oneCellAnchor>')
    }
    [void]$sb.Append('</xdr:wsDr>')
    return $sb.ToString()
}
function Save-BarChartPng {
    param([string]$Path, [string]$Title, [array]$Keys, [array]$Names, [array]$Combos, [hashtable]$Vals, [string]$YUnit)
    Add-Type -AssemblyName System.Windows.Forms.DataVisualization | Out-Null
    $C = 'System.Windows.Forms.DataVisualization.Charting'
    $ch = New-Object "$C.Chart"
    $ch.Width = 1600; $ch.Height = 800
    $ch.BackColor = [System.Drawing.Color]::White
    $ch.AntiAliasing = [System.Windows.Forms.DataVisualization.Charting.AntiAliasingStyles]::All
    $tt = New-Object "$C.Title"
    $tt.Text = $Title
    $tt.Font = New-Object System.Drawing.Font("Microsoft YaHei UI", 15, [System.Drawing.FontStyle]::Bold)
    $tt.Docking = [System.Windows.Forms.DataVisualization.Charting.Docking]::Top
    [void]$ch.Titles.Add($tt)
    $ar = New-Object "$C.ChartArea"; $ar.Name = 'A'
    $ar.AxisX.Interval = 1
    $ar.AxisX.LabelStyle.Angle = -45
    $ar.AxisX.MajorGrid.Enabled = $false
    $ar.AxisX.LabelStyle.Font = New-Object System.Drawing.Font("Microsoft YaHei UI", 9)
    $ar.AxisY.LabelStyle.Font = New-Object System.Drawing.Font("Microsoft YaHei UI", 9)
    $ar.AxisY.Title = $YUnit
    $ar.AxisY.TitleFont = New-Object System.Drawing.Font("Microsoft YaHei UI", 10)
    $ch.ChartAreas.Add($ar)
    $lg = New-Object "$C.Legend"; $lg.Docking = [System.Windows.Forms.DataVisualization.Charting.Docking]::Bottom
    $lg.Font = New-Object System.Drawing.Font("Microsoft YaHei UI", 10)
    $ch.Legends.Add($lg)
    foreach ($combo in $Combos) {
        $s = New-Object "$C.Series"
        $s.Name = Get-ComboName $combo
        $s.ChartArea = 'A'
        $s.ChartType = [System.Windows.Forms.DataVisualization.Charting.SeriesChartType]::Column
        $s.Font = New-Object System.Drawing.Font("Microsoft YaHei UI", 9)
        for ($i = 0; $i -lt $Keys.Count; $i++) {
            $k = "$($Keys[$i])|$combo"
            $p = New-Object "$C.DataPoint"
            $p.AxisLabel = [string]$Names[$i]
            if ($Vals.ContainsKey($k) -and $null -ne $Vals[$k]) { $p.YValues = @([double]$Vals[$k]) } else { $p.IsEmpty = $true }
            [void]$s.Points.Add($p)
        }
        [void]$ch.Series.Add($s)
    }
    $ch.SaveImage($Path, [System.Windows.Forms.DataVisualization.Charting.ChartImageFormat]::Png)
    $ch.Dispose()
}

function Get-GeoMean([array]$Vals) {
    $pos = @($Vals | Where-Object { $null -ne $_ -and [double]$_ -gt 0 })
    if (-not $pos.Count) { return $null }
    $sumLn = 0.0
    foreach ($x in $pos) { $sumLn += [math]::Log([double]$x) }
    return [math]::Round([math]::Exp($sumLn / $pos.Count), 1)
}

# 单像素原始未压缩字节系数 (色度采样因子 × 位深/8):
#   4:2:0 8-bit=1.5, 4:2:0 10-bit=1.875, 4:2:2 8-bit=2.0, 4:2:2 10-bit=2.5, 4:4:4 8-bit=3.0, 4:4:4 10-bit=3.75
function Get-RawPixelBytes([string]$Combo) {
    $ca = ($Combo -split '-')
    $chromaFactor = switch ($ca[0]) {
        '444' { 3.0 }
        '422' { 2.0 }
        default { 1.5 }
    }
    $bits = 8
    if ($ca.Count -ge 2) { [void][int]::TryParse($ca[1], [ref]$bits) }
    if ($bits -lt 8) { $bits = 8 }
    return ($chromaFactor * ($bits / 8.0))
}

# 按方向 (解码/编码) 计算无幸存者偏差的分层汇总指标:
#   1) 基础必测集 GeoMean FPS: 锁定主流公共子集 (1080p/4K × 4:2:0 8/10-bit), 标明覆盖率并按覆盖率加权折算
#   2) 全矩阵有效带宽吞吐: 不支持项计 0 后按总项数均摊, 输出有效像素吞吐 (MPix/s) 与位深色度加权有效吞吐 (MB/s)
#   3) 分分辨率分档独立几何均值: 1080p / 4K / 8K 独立统计, 禁止跨不同支持子集直接混算单一未加权 FPS
function Get-SoloDirectionSummary([array]$DirRows) {
    $all = @($DirRows)
    $total = $all.Count
    $valid = @($all | Where-Object { $_.Sup -eq '支持' -and $null -ne $_.FPS -and $_.FPS -gt 0 })
    $supCount = @($all | Where-Object { $_.Sup -eq '支持' }).Count

    # 1) 基础必测集 (主流公共子集: 1080p/4K × 4:2:0 8/10-bit)
    $coreAll = @($all | Where-Object { $_.Res -in @('1080p','4K') -and $_.Combo -in @('420-8','420-10') })
    $coreValid = @($coreAll | Where-Object { $_.Sup -eq '支持' -and $null -ne $_.FPS -and $_.FPS -gt 0 })
    $coreSup = @($coreAll | Where-Object { $_.Sup -eq '支持' }).Count
    $coreTotal = $coreAll.Count
    $coreGeoFps = Get-GeoMean @($coreValid | ForEach-Object { $_.FPS })
    $coreAdjFps = if ($coreTotal -gt 0 -and $null -ne $coreGeoFps) {
        [math]::Round($coreGeoFps * ($coreValid.Count / [double]$coreTotal), 1)
    } else { $null }
    $coreTxt = if ($coreTotal -eq 0) {
        "未包含基础必测集 (1080p/4K 4:2:0 8/10-bit)"
    } elseif ($coreValid.Count -eq 0) {
        if ($coreSup -gt 0) { "已通过 $coreSup/$coreTotal (快速体检无FPS)" } else { "0 FPS (覆盖 0/$coreTotal)" }
    } elseif ($coreValid.Count -eq $coreTotal) {
        "$coreGeoFps FPS (覆盖 $($coreValid.Count)/$coreTotal)"
    } else {
        "$coreAdjFps FPS (覆盖 $($coreValid.Count)/$coreTotal · 支持项均值 $coreGeoFps FPS)"
    }

    # 2) 全矩阵有效带宽吞吐 (不支持项计 0 按全矩阵均摊, 高规格显卡多支持 8K/10-bit/4:2:2/4:4:4 只会加分、绝不倒扣)
    $sumMpix = 0.0; $sumBw = 0.0
    foreach ($r in $valid) {
        if ($null -ne $r.MPix) { $sumMpix += [double]$r.MPix }
        if ($null -ne $r.BW)   { $sumBw   += [double]$r.BW }
    }
    $effMpix = if ($total -gt 0 -and $valid.Count -gt 0) { [math]::Round($sumMpix / $total, 1) } else { $null }
    $effBw   = if ($total -gt 0 -and $valid.Count -gt 0) { [math]::Round($sumBw / $total, 1) } else { $null }
    $pkMpix  = if ($valid.Count) { [math]::Round((($valid | Measure-Object -Property MPix -Maximum).Maximum), 1) } else { $null }
    $pkBw    = if ($valid.Count) { [math]::Round((($valid | Measure-Object -Property BW -Maximum).Maximum), 1) } else { $null }
    $bwTxt = if ($null -ne $effBw) {
        "有效加权吞吐 $effBw MB/s (峰值 $pkBw MB/s) · 有效像素吞吐 $effMpix MPix/s (峰值 $pkMpix MPix/s) · 覆盖 $supCount/$total"
    } elseif ($total -gt 0) {
        "覆盖 $supCount/$total (无有效吞吐)"
    } else { '—' }

    # 3) 按分辨率分档 (1080p / 4K / 8K) 独立输出几何均值与有效吞吐
    $resNames = @($all | ForEach-Object { $_.Res } | Where-Object { $_ } | Select-Object -Unique | Sort-Object { Get-SoloResRank $_ })
    $tiers = @()
    $tierParts = @()
    foreach ($rn in $resNames) {
        $rAll   = @($all | Where-Object { $_.Res -eq $rn })
        $rValid = @($rAll | Where-Object { $_.Sup -eq '支持' -and $null -ne $_.FPS -and $_.FPS -gt 0 })
        $rSup   = @($rAll | Where-Object { $_.Sup -eq '支持' }).Count
        $rGeo   = Get-GeoMean @($rValid | ForEach-Object { $_.FPS })
        $rAdj   = if ($rAll.Count -gt 0 -and $null -ne $rGeo) { [math]::Round($rGeo * ($rValid.Count / [double]$rAll.Count), 1) } else { $null }
        $rSumM  = 0.0; $rSumB = 0.0
        foreach ($rv in $rValid) {
            if ($null -ne $rv.MPix) { $rSumM += [double]$rv.MPix }
            if ($null -ne $rv.BW)   { $rSumB += [double]$rv.BW }
        }
        $rEffM = if ($rAll.Count -gt 0 -and $rValid.Count -gt 0) { [math]::Round($rSumM / $rAll.Count, 1) } else { $null }
        $rEffB = if ($rAll.Count -gt 0 -and $rValid.Count -gt 0) { [math]::Round($rSumB / $rAll.Count, 1) } else { $null }
        $rPkB  = if ($rValid.Count) { [math]::Round((($rValid | Measure-Object -Property BW -Maximum).Maximum), 1) } else { $null }
        $tiers += [pscustomobject]@{
            Res = $rn; Sup = $rSup; Valid = $rValid.Count; Total = $rAll.Count
            GeoFps = $rGeo; AdjFps = $rAdj; EffMpix = $rEffM; EffBw = $rEffB; PeakBw = $rPkB
        }
        if ($null -ne $rGeo) {
            if ($rValid.Count -eq $rAll.Count) {
                $tierParts += "${rn}: $rGeo FPS ($($rValid.Count)/$($rAll.Count), $rEffB MB/s)"
            } else {
                $tierParts += "${rn}: 折算 $rAdj FPS / 支持项 $rGeo FPS ($($rValid.Count)/$($rAll.Count), $rEffB MB/s)"
            }
        } else {
            $tierParts += "${rn}: 0/$($rAll.Count)"
        }
    }
    $tierTxt = if ($tierParts.Count) { $tierParts -join ' | ' } else { '—' }

    $compact = if ($coreTotal -gt 0 -and $null -ne $effBw) {
        "基础必测集 $coreTxt · 全矩阵有效带宽 $effBw MB/s (峰值 $pkBw MB/s, 覆盖 $supCount/$total)"
    } elseif ($null -ne $effBw) {
        "全矩阵有效带宽 $effBw MB/s (峰值 $pkBw MB/s, 覆盖 $supCount/$total) · 分档 $tierTxt"
    } else {
        "覆盖 $supCount/$total"
    }

    return [pscustomobject]@{
        Total = $total; Sup = $supCount; Valid = $valid.Count
        CoreTotal = $coreTotal; CoreSup = $coreSup; CoreValid = $coreValid.Count
        CoreGeoFps = $coreGeoFps; CoreAdjFps = $coreAdjFps; CoreText = $coreTxt
        EffMpix = $effMpix; PeakMpix = $pkMpix; EffBw = $effBw; PeakBw = $pkBw; BwText = $bwTxt
        Tiers = $tiers; TierText = $tierTxt; CompactText = $compact
    }
}

# 报告数据: 每行一个测试项 (格式 x 位深/色度 x 解码/编码)
function Get-SoloReportRows {
    $o = @()
    foreach ($run in $Script:Runs) {
        $pavg = $null; $pmax = $null; $pidle = $null; $pnet = $null
        if ($run.Power.Count) {
            $pavg = [math]::Round((($run.Power | Measure-Object -Average).Average), 1)
            $pmax = [math]::Round((($run.Power | Measure-Object -Maximum).Maximum), 1)
            if ($null -ne $Script:IdleWatts) {
                $pidle = $Script:IdleWatts
                $pnet  = [math]::Round($pavg - $Script:IdleWatts, 1)
            }
        }
        $eff = if ($null -ne $run.FPS -and $null -ne $pavg -and $pavg -gt 0.1) { [math]::Round($run.FPS / $pavg, 2) } else { $null }
        $combo = if ($run.Combo) { $run.Combo } else { '420-8' }
        $mpix = if ($run.Supported -and $null -ne $run.FPS -and $run.ResW -gt 0 -and $run.ResH -gt 0) {
            [math]::Round(($run.FPS * [double]$run.ResW * [double]$run.ResH) / 1000000.0, 1)
        } else { $null }
        $bwMbs = if ($run.Supported -and $null -ne $run.FPS -and $run.ResW -gt 0 -and $run.ResH -gt 0) {
            [math]::Round(($run.FPS * [double]$run.ResW * [double]$run.ResH * (Get-RawPixelBytes $combo)) / 1000000.0, 1)
        } else { $null }
        $brVal = if ($run.PSObject.Properties['BitrateMbps']) { $run.BitrateMbps } else { $null }
        $psnrVal = if ($run.PSObject.Properties['PsnrDb']) { $run.PsnrDb } else { $null }
        $ca = $combo -split '-'
        $powExtra = if ($ckPow.Checked -and $run.Supported) {
            $netPart = if ($null -eq $pnet) { '' }
                       elseif ($pnet -gt 0) { " (净增 +${pnet}W, 待机 ${pidle}W)" }
                       elseif ($pnet -eq 0) { " (净增 0W, 待机 ${pidle}W)" }
                       else { " (低于待机 ${pnet}W, 待机 ${pidle}W)" }
            "功耗: $(Get-PowerSource $run.Target)$netPart"
        } else { '' }
        $o += [pscustomobject]@{
            Kind    = $run.Kind
            Codec   = $run.CodecKey
            Res     = if ($run.ResName) { $run.ResName } else { '' }
            Combo   = $combo
            Chroma  = $ChromaName[$ca[0]]
            Bit     = "$($ca[1])-bit"
            Name    = if ($Script:CodecTitle.Contains($run.CodecKey)) { $Script:CodecTitle[$run.CodecKey] } else { $run.CodecKey }
            Tool    = $run.CodecName
            Sup     = if ($run.Supported) { '支持' } else { '不支持' }
            InfBy   = $run.InferredBy
            Off     = Get-Official $run.Target $run.Kind $run.CodecKey $combo $run.ResW $run.ResH
            Frames  = $run.Frames; RTime = $run.RTime; FPS = $run.FPS
            MPix    = $mpix; BW = $bwMbs; Bitrate = $brVal; Psnr = $psnrVal
            Pavg    = $pavg; Pmax = $pmax; Pidle = $pidle; Pnet = $pnet; Eff = $eff
            Note    = ((@($run.Note, $powExtra) | Where-Object { $_ }) -join "; ")
        }
    }
    return $o
}

# 每种格式/方向的最高支持档 (实测通过的最高组合; 供 xlsx 与 HTML 共用)
function Get-SoloPeakRows($rows) {
    $out = @()
    foreach ($ky in @('解码','编码')) {
        $codes = @($rows | Where-Object { $_.Kind -eq $ky } | ForEach-Object { $_.Codec } | Select-Object -Unique)
        foreach ($cd in $codes) {
            $nm = if ($Script:CodecTitle.Contains($cd)) { $Script:CodecTitle[$cd] } else { $cd }
            $sup = @($rows | Where-Object { $_.Kind -eq $ky -and $_.Codec -eq $cd -and $_.Sup -ne '不支持' })
            if ($sup.Count) {
                $best = $sup | Sort-Object -Property @{Expression={ (Get-SoloResRank $_.Res) };Descending=$true}, @{Expression={ if ($_.Chroma -like '4:4:4*') {2} elseif ($_.Chroma -like '4:2:2*') {1} else {0} };Descending=$true}, @{Expression={ [int](($_.Bit -replace '\D','')) };Descending=$true} | Select-Object -First 1
                $out += [pscustomobject]@{ Name = "$ky $nm"; Value = "$($best.Res) $($best.Bit) $($best.Chroma)" }
            } else {
                $out += [pscustomobject]@{ Name = "$ky $nm"; Value = "无 (全部不支持)" }
            }
        }
    }
    return $out
}

function Write-SoloReport {
    try {
        $rows = Get-SoloReportRows
        $nDec = @($rows | Where-Object { $_.Kind -eq '解码' }).Count
        $nEnc = @($rows | Where-Object { $_.Kind -eq '编码' }).Count
        $dec = @($rows | Where-Object { $_.Kind -eq '解码' })
        $enc = @($rows | Where-Object { $_.Kind -eq '编码' })

        # 能力总览表 (解码/编码支持矩阵): 第一页最先给出
        $sAll = New-Object System.Collections.Generic.List[object]
        $sAll.Add((XRow @("$($Script:SoloLabel) — 解码 / 编码能力总览")))
        $sAll.Add((XRow @('格式','分辨率','位深','色度','解码支持','官方解码','解码FPS','编码支持','官方编码','编码FPS') 1))
        foreach ($d in $dec) {
            $e = $enc | Where-Object { $_.Codec -eq $d.Codec -and $_.Combo -eq $d.Combo -and $_.Res -eq $d.Res } | Select-Object -First 1
            $sAll.Add((XRow @($d.Name, $d.Res, $d.Bit, $d.Chroma, $d.Sup,
                $(if ($d.Off) { $d.Off } else { '—' }), $d.FPS,
                $(if ($e) { $e.Sup } else { '' }), $(if ($e -and $e.Off) { $e.Off } else { '—' }), $(if ($e) { $e.FPS } else { '' }))))
        }
        $decSum = Get-SoloDirectionSummary $dec
        $encSum = Get-SoloDirectionSummary $enc
        $decSumTxt = $decSum.CompactText
        $encSumTxt = $encSum.CompactText

        $t = New-Object System.Collections.Generic.List[object]
        $t.Add((XRow @("GPU 编解码全格式测试报告") 2))
        $t.Add((XRow @()))
        foreach ($r in $sAll) { $t.Add($r) }
        $t.Add((XRow @()))
        $tgInfo = if ($Script:TargetByKey.ContainsKey($Script:SoloTarget)) { $Script:TargetByKey[$Script:SoloTarget] } else { $null }
        $drvVer = if ($tgInfo -and $tgInfo.Driver) { [string]$tgInfo.Driver } else { '未知 / 详见系统信息' }
        $brModeTxt = if ($Script:UniformBitrate) { "同码率对齐 (1080p 15M / 4K 50M / 8K 120M)" } else { "默认质量档 ($($Script:SoloPreset) / CQ-CRF $($Script:SoloQ))" }
        $t.Add((XRow @("测试对象", $Script:SoloLabel)))
        $t.Add((XRow @("测试模式", (Get-BenchModeLabel))))
        $t.Add((XRow @("测速档位", (Get-BenchSpeedLabel))))
        $t.Add((XRow @("CPU 平台", $Script:CpuModel)))
        $t.Add((XRow @("显卡驱动", $drvVer)))
        $t.Add((XRow @("分辨率矩阵", $(@($Script:SoloResUsed | ForEach-Object { $_.Name }) -join ' / '))))
        $t.Add((XRow @("编码预设 / 码率", $brModeTxt)))
        $t.Add((XRow @("位深 / 色度组合", $(@($Script:SoloCombosUsed | ForEach-Object { Get-ComboName $_ }) -join ' , '))))
        $t.Add((XRow @("解码素材", "统一标准连续流样本 (src_v5: 60/60/45 帧长种子 + 闭环码率校准 ±15% + 真位深色度噪点, 600/360/180 帧单文件)")))
        $t.Add((XRow @("编码素材", $(if ($Script:BenchMode -eq 'gpu') { "纯显卡模式: 全分辨率动态噪点种子帧显存驻留零拷贝循环 + 内核空设备封装测速" } else { "平台综合模式: 全分辨率动态噪点实时 CPU 喂帧 + 内核空设备封装测速" }))))
        $t.Add((XRow @("FFmpeg", "$($Script:FF) (版本: $($Script:FfVersionText))")))
        $t.Add((XRow @("解码基础必测集 (1080p/4K 4:2:0 8/10-bit)", $decSum.CoreText)))
        $t.Add((XRow @("解码全矩阵有效吞吐", $decSum.BwText)))
        $t.Add((XRow @("解码分档几何均值", $decSum.TierText)))
        $t.Add((XRow @("编码基础必测集 (1080p/4K 4:2:0 8/10-bit)", $encSum.CoreText)))
        $t.Add((XRow @("编码全矩阵有效吞吐", $encSum.BwText)))
        $t.Add((XRow @("编码分档几何均值", $encSum.TierText)))
        if ($null -ne $Script:IdleWatts) { $t.Add((XRow @("显卡待机功耗基线", "$($Script:IdleWatts) W"))) }
        $t.Add((XRow @("功耗来源", $(Get-PowerSource -Key $Script:SoloTarget))))
        $t.Add((XRow @("官方对照", $(if ((Get-TargetVendor $Script:SoloTarget) -ne 'nv') { "无 (非 NVIDIA 显卡没有可比的官方矩阵, 该项显示 —)" } elseif ($Script:OfficialArch) { "NVIDIA 官方矩阵 — 内置副本按代际, 本机 $($Script:GpuNvFull) 取【$($Script:OfficialArch)】那一份 (含 4096 分辨率硬上限校核)" } else { "NVIDIA 官方矩阵 — 未能识别本机代际 ($($Script:GpuNvFull)), 『官方标称』列留空" }))))
        $t.Add((XRow @("官方来源", $OfficialSrc)))
        $t.Add((XRow @("官方抓取日期", $OfficialStamp)))
        $t.Add((XRow @()))
        $t.Add((XRow @('分分辨率分档性能汇总 (独立几何均值与有效带宽吞吐，消除跨支持子集幸存者偏差)') 1))
        $t.Add((XRow @('方向','分辨率','支持覆盖率','支持项几何均值(FPS)','覆盖率折算(FPS)','有效像素吞吐(MPix/s)','有效加权吞吐(MB/s)','峰值加权吞吐(MB/s)') 1))
        foreach ($pair in @(@{ Dir='解码'; Sum=$decSum }, @{ Dir='编码'; Sum=$encSum })) {
            foreach ($tr in @($pair.Sum.Tiers)) {
                $t.Add((XRow @(
                    $pair.Dir, $tr.Res, "$($tr.Sup)/$($tr.Total)",
                    $(if ($null -ne $tr.GeoFps) { $tr.GeoFps } else { '—' }),
                    $(if ($null -ne $tr.AdjFps) { $tr.AdjFps } else { '—' }),
                    $(if ($null -ne $tr.EffMpix) { $tr.EffMpix } else { '—' }),
                    $(if ($null -ne $tr.EffBw) { $tr.EffBw } else { '—' }),
                    $(if ($null -ne $tr.PeakBw) { $tr.PeakBw } else { '—' })
                )))
            }
        }
        $t.Add((XRow @()))
        $t.Add((XRow @("说明", "每项剔除进程冷启动、显存上传预热后，按稳态差值窗口计算真实吞吐 FPS、输出码率与像素/加权带宽吞吐。") ))
        $t.Add((XRow @("说明", "硬件解码启用双重防软解校验 (hwaccel 错误拦截 + 输出硬件表面核验) 与硬解 vs 参考软解 PSNR 客观画面比对；编码启用 24 帧完整 GOP 探针与 PSNR 下限拦截。") ))
        $t.Add((XRow @("说明", "防幸存者偏差口径: 禁止跨不同支持子集给出单一未加权平均 FPS，改为①基础必测集 (1080p/4K 4:2:0 8/10-bit) 覆盖率加权 GeoMean FPS、②全矩阵有效带宽吞吐 (不支持项计 0 均摊的 MPix/s 与位深色度加权 MB/s)、③1080p/4K/8K 分档独立几何均值，彻底消除旧卡因不支持 8K/10-bit 反而拉高均分的偏差与 1080p 线性总帧数淹没效应。") ))
        $t.Add((XRow @("说明", "『图表』sheet = 4 张竖柱状图 (解码/编码 × 帧率FPS/功耗均值): 横轴为『格式·分辨率』, 只统计实测支持的项; 同时另存 PNG 与自包含 HTML 报告。") ))
        $t.Add((XRow @()))
        $t.Add((XRow @('最高支持标准 (每种格式/方向实测通过的最高档)') 1))
        $peakRows = @(Get-SoloPeakRows $rows)
        foreach ($pk in $peakRows) { $t.Add((XRow @($pk.Name, $pk.Value))) }

        $hDec = XRow @('格式','分辨率','位深','色度','解码器','支持','官方标称','2秒折算帧数','实测窗口(s)','FPS','像素吞吐(MPix/s)','加权吞吐(MB/s)','校验PSNR(dB)','功耗均值(W)','功耗峰值(W)','能效(FPS/W)','备注') 1
        $sDec = New-Object System.Collections.Generic.List[object]
        $sDec.Add((XRow @("$($Script:SoloLabel) — 解码速度 (共 $nDec 项 · $decSumTxt)")))
        $sDec.Add($hDec)
        foreach ($r in $dec) { $sDec.Add((XRow @($r.Name, $r.Res, $r.Bit, $r.Chroma, $r.Tool, $r.Sup, $(if ($r.Off) { $r.Off } else { '—' }), $r.Frames, $r.RTime, $r.FPS, $r.MPix, $r.BW, $r.Psnr, $r.Pavg, $r.Pmax, $r.Eff, $r.Note))) }

        $hEnc = XRow @('格式','分辨率','位深','色度','编码器','支持','官方标称','2秒折算帧数','实测窗口(s)','FPS','像素吞吐(MPix/s)','加权吞吐(MB/s)','实测码率(Mbps)','客观画质PSNR(dB)','功耗均值(W)','功耗峰值(W)','能效(FPS/W)','备注') 1
        $sEnc = New-Object System.Collections.Generic.List[object]
        $sEnc.Add((XRow @("$($Script:SoloLabel) — 编码速度 (共 $nEnc 项 · $encSumTxt)")))
        $sEnc.Add($hEnc)
        foreach ($r in $enc) { $sEnc.Add((XRow @($r.Name, $r.Res, $r.Bit, $r.Chroma, $r.Tool, $r.Sup, $(if ($r.Off) { $r.Off } else { '—' }), $r.Frames, $r.RTime, $r.FPS, $r.MPix, $r.BW, $r.Bitrate, $r.Psnr, $r.Pavg, $r.Pmax, $r.Eff, $r.Note))) }

        # ---- 图表: 4 张竖柱图 (解码/编码 × 帧率FPS/功耗均值); 横轴=格式·分辨率, 多根柱=位深/色度组合 ----
        $fmtOrder = @()
        foreach ($r in $rows) { if ($fmtOrder -notcontains $r.Codec) { $fmtOrder += $r.Codec } }
        $resOrder = @()
        foreach ($r in $rows) { if ($resOrder -notcontains $r.Res) { $resOrder += $r.Res } }
        $groups = @(); $groupNames = @()
        foreach ($c in $fmtOrder) {
            $cn = if ($Script:CodecTitle.Contains($c)) { $Script:CodecTitle[$c] } else { $c }
            foreach ($rn in $resOrder) {
                $groups += "$c|$rn"
                $groupNames += if ($rn) { "$cn $rn" } else { $cn }
            }
        }
        $combos = @($Script:SoloCombosUsed)
        $okRows = @($rows | Where-Object { $_.Sup -eq '支持' })
        $defs = @(
            @{ Key = '解码-帧率'; Title = "$($Script:SoloLabel) 解码帧率 (FPS, 越高越快)";  Kind = '解码'; Metric = 'FPS';  Unit = '帧率 (FPS)' },
            @{ Key = '解码-功耗'; Title = "$($Script:SoloLabel) 解码功耗均值 (瓦)";        Kind = '解码'; Metric = 'Pavg'; Unit = '功耗 (W)' },
            @{ Key = '编码-帧率'; Title = "$($Script:SoloLabel) 解码/编码 — 编码帧率 (FPS, 越高越快)" -replace '^.+ — ', "$($Script:SoloLabel) "; Kind = '编码'; Metric = 'FPS'; Unit = '帧率 (FPS)' },
            @{ Key = '编码-功耗'; Title = "$($Script:SoloLabel) 编码功耗均值 (瓦)";        Kind = '编码'; Metric = 'Pavg'; Unit = '功耗 (W)' }
        )
        $defs[2].Title = "$($Script:SoloLabel) 编码帧率 (FPS, 越高越快)"
        $chartRows = New-Object System.Collections.Generic.List[object]
        $chartParts = @{}; $chartCt = @(); $anchors = @(); $pngs = @(); $pngObjs = @()
        $blk = [math]::Max(12, $groups.Count) + 4
        for ($k = 0; $k -lt $defs.Count; $k++) {
            $hr = 2 + $k * $blk
            $fr = $hr + 1
            $m = Get-ChartMatrix $okRows $defs[$k].Kind $defs[$k].Metric
            $chartRows.Add((XRow @($defs[$k].Title) 2))
            $chartRows.Add((XRow (@('格式·分辨率') + @($combos | ForEach-Object { Get-ComboName $_ })) 1))
            for ($i = 0; $i -lt $groups.Count; $i++) {
                $vals = @()
                foreach ($cb in $combos) { $vals += $(if ($m.ContainsKey("$($groups[$i])|$cb")) { $m["$($groups[$i])|$cb"] } else { '' }) }
                $chartRows.Add((XRow (@($groupNames[$i]) + $vals)))
            }
            for ($i = 0; $i -lt ($blk - 4 - $groups.Count); $i++) { $chartRows.Add((XRow @())) }
            $anchors += @{ Id = "rId$($k + 1)"; Col = 6; Row = $k * ($blk + 2); Cx = 6840000; Cy = 3168000; Placeholder = ($k + 1) }
            $chartParts["xl/charts/chart$($k + 1).xml"] = New-BarChartXml $defs[$k].Title $hr $fr $groups $groupNames $combos $m
            $chartCt += "<Override PartName=`"/xl/charts/chart$($k + 1).xml`" ContentType=`"application/vnd.openxmlformats-officedocument.drawingml.chart+xml`"/>"
            $png = Join-Path $Script:SoloDir "$($Script:SoloBase)-图表-$($defs[$k].Key).png"
            try {
                Save-BarChartPng -Path $png -Title $defs[$k].Title -Keys $groups -Names $groupNames -Combos $combos -Vals $m -YUnit $defs[$k].Unit
                $pngs += $png; $pngObjs += [pscustomobject]@{ Title = $defs[$k].Title; Path = $png }
            } catch {
                Log "图表 PNG 生成失败 ($($defs[$k].Key)): $_"
            }
        }
        $chartParts["xl/drawings/drawing1.xml"] = New-ChartDrawingXml $anchors
        $chartCt += '<Override PartName="/xl/drawings/drawing1.xml" ContentType="application/vnd.openxmlformats-officedocument.drawing+xml"/>'
        $drels = '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        for ($k = 0; $k -lt $defs.Count; $k++) {
            $drels += "<Relationship Id=`"rId$($k + 1)`" Type=`"http://schemas.openxmlformats.org/officeDocument/2006/relationships/chart`" Target=`"../charts/chart$($k + 1).xml`"/>"
        }
        $drels += '</Relationships>'
        $chartParts["xl/drawings/_rels/drawing1.xml.rels"] = $drels
        $chartSrels = '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing" Target="../drawings/drawing1.xml"/></Relationships>'

        $sheetDefs = @(
            @{ Name = "测试信息"; Rows = $t;    Widths = @(30,18,12,18,16,20,20,20,11,11) },
            @{ Name = "解码速度"; Rows = $sDec; Widths = @(14,10,9,8,18,9,10,12,12,11,15,15,13,13,13,13,44) },
            @{ Name = "编码速度"; Rows = $sEnc; Widths = @(14,10,9,8,18,9,10,12,12,11,15,15,14,15,13,13,13,46) },
            @{ Name = "图表";     Rows = $chartRows; Widths = @(18,14,14,14,14,14,14); Drawing = 'rId1'; Rels = $chartSrels }
        )
        $base = Join-Path $Script:SoloDir $Script:SoloBase
        Write-Xlsx "$base.xlsx" $sheetDefs $chartParts $chartCt

        $lines = New-Object System.Collections.Generic.List[string]
        $lines.Add('显卡,测试模式,测速档位,类型,格式,分辨率,位深,色度,编解码器,支持,官方标称,2秒折算帧数,实测窗口(s),FPS,像素吞吐(MPix/s),加权吞吐(MB/s),实测码率(Mbps),PSNR(dB),功耗均值(W),功耗峰值(W),待机基线(W),净增功耗(W),能效(FPS/W),备注')
        foreach ($r in $rows) {
            $note = ([string]$r.Note) -replace '"','""' -replace '[\r\n]+',' '
            $lines.Add(('"{0}","{1}","{2}","{3}","{4}","{5}","{6}","{7}","{8}","{9}","{10}",{11},{12},{13},{14},{15},{16},{17},{18},{19},{20},{21},{22},"{23}"' -f `
                $Script:SoloLabel, (Get-BenchModeLabel), (Get-BenchSpeedLabel), $r.Kind, $r.Name, $r.Res, $r.Bit, $r.Chroma, $r.Tool, $r.Sup, $(if ($r.Off) { $r.Off } else { '—' }), `
                $r.Frames, $r.RTime, $r.FPS, `
                $(if ($null -eq $r.MPix) { '' } else { $r.MPix }), `
                $(if ($null -eq $r.BW) { '' } else { $r.BW }), `
                $(if ($null -eq $r.Bitrate) { '' } else { $r.Bitrate }), `
                $(if ($null -eq $r.Psnr) { '' } else { $r.Psnr }), `
                $(if ($null -eq $r.Pavg) { '' } else { $r.Pavg }), `
                $(if ($null -eq $r.Pmax) { '' } else { $r.Pmax }), `
                $(if ($null -eq $r.Pidle) { '' } else { $r.Pidle }), `
                $(if ($null -eq $r.Pnet) { '' } else { $r.Pnet }), `
                $(if ($null -eq $r.Eff) { '' } else { $r.Eff }), $note))
        }
        [System.IO.File]::WriteAllLines("$base.csv", $lines, (New-Object System.Text.UTF8Encoding($true)))

        # ---- 自包含 HTML 可视化报告 (内嵌图表 PNG + 数据表, 浏览器直接打开, 无需 Excel) ----
        try {
            $css = @'
:root{--bg:#f5f6f8;--fg:#1f2328;--mut:#6b7280;--line:#e5e7eb;--card:#fff;--brand:#2563eb}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--fg);font-family:-apple-system,"Segoe UI","Microsoft YaHei",Arial,sans-serif}
header{background:#0f172a;color:#fff;padding:22px 28px}
header h1{margin:0;font-size:20px;font-weight:700}
header .sub{opacity:.86;font-size:13px;margin-top:6px}
.wrap{max-width:1480px;margin:0 auto;padding:20px 28px 64px}
h2{font-size:16px;margin:30px 0 12px;padding-left:10px;border-left:4px solid var(--brand)}
.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(220px,1fr));gap:12px;margin-top:16px}
.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:12px 16px}
.card .k{font-size:12px;color:var(--mut)}
.card .v{font-size:14px;margin-top:4px;word-break:break-all}
table{width:100%;border-collapse:collapse;background:var(--card);font-size:12.5px;border:1px solid var(--line);border-radius:10px;overflow:hidden}
th,td{padding:7px 9px;border-bottom:1px solid #eef0f3;text-align:left;white-space:nowrap}
th{background:#eef1f6;font-weight:600;position:sticky;top:0;z-index:2}
tbody tr:hover td{background:#f8fafc}
.ok{color:#15803d;font-weight:600}.no{color:#b91c1c;font-weight:600}.inf{color:#b45309;font-weight:600}.na{color:#9ca3af}
.charts{display:grid;grid-template-columns:repeat(auto-fit,minmax(560px,1fr));gap:18px}
figure{margin:0;background:var(--card);border:1px solid var(--line);border-radius:10px;padding:10px}
figure img{width:100%;height:auto;display:block;border-radius:6px}
.legend{font-size:12px;color:var(--mut);margin-top:14px;line-height:1.8}
.tblwrap{overflow:auto;border-radius:10px}
@media print{header{background:#0f172a !important;-webkit-print-color-adjust:exact}th{position:static}}
'@
            $sb = New-Object System.Text.StringBuilder
            [void]$sb.Append('<!doctype html><html lang="zh-CN"><head><meta charset="utf-8">')
            [void]$sb.Append('<meta name="viewport" content="width=device-width,initial-scale=1">')
            [void]$sb.Append("<title>$(XEsc $Script:SoloBase)</title><style>$css</style></head><body>")
            [void]$sb.Append("<header><h1>$(XEsc $Script:SoloBase)</h1><div class='sub'>GPU: $(XEsc $Script:SoloLabel) &middot; 解码: $(XEsc $decSumTxt) &middot; 编码: $(XEsc $encSumTxt)</div></header><div class='wrap'>")
            $infoPairs = @(
                @('测试对象', $Script:SoloLabel),
                @('测试模式', (Get-BenchModeLabel)),
                @('测速档位', (Get-BenchSpeedLabel)),
                @('解码基础必测集 (1080p/4K 4:2:0 8/10-bit)', $decSum.CoreText),
                @('解码全矩阵有效吞吐', $decSum.BwText),
                @('编码基础必测集 (1080p/4K 4:2:0 8/10-bit)', $encSum.CoreText),
                @('编码全矩阵有效吞吐', $encSum.BwText),
                @('CPU 平台', $Script:CpuModel),
                @('显卡驱动', $drvVer),
                @('编码预设 / 码率', $brModeTxt),
                @('分辨率矩阵', (@($Script:SoloResUsed | ForEach-Object { $_.Name }) -join ' / ')),
                @('功耗来源', $(Get-PowerSource -Key $Script:SoloTarget))
            )
            [void]$sb.Append('<div class="cards">')
            foreach ($pr in $infoPairs) { [void]$sb.Append("<div class='card'><div class='k'>$(XEsc $pr[0])</div><div class='v'>$(XEsc $pr[1])</div></div>") }
            [void]$sb.Append('</div>')

            [void]$sb.Append('<h2>分分辨率分档性能汇总</h2><div class="tblwrap"><table><thead><tr><th>方向</th><th>分辨率</th><th>支持覆盖率</th><th>支持项几何均值 (FPS)</th><th>覆盖率折算 (FPS)</th><th>有效像素吞吐 (MPix/s)</th><th>有效加权吞吐 (MB/s)</th><th>峰值加权吞吐 (MB/s)</th></tr></thead><tbody>')
            foreach ($pair in @(@{ Dir='解码'; Sum=$decSum }, @{ Dir='编码'; Sum=$encSum })) {
                foreach ($tr in @($pair.Sum.Tiers)) {
                    $gfps = if ($null -ne $tr.GeoFps) { $tr.GeoFps } else { '—' }
                    $afps = if ($null -ne $tr.AdjFps) { $tr.AdjFps } else { '—' }
                    $emp  = if ($null -ne $tr.EffMpix) { $tr.EffMpix } else { '—' }
                    $ebw  = if ($null -ne $tr.EffBw) { $tr.EffBw } else { '—' }
                    $pbw  = if ($null -ne $tr.PeakBw) { $tr.PeakBw } else { '—' }
                    [void]$sb.Append("<tr><td>$(XEsc $pair.Dir)</td><td>$(XEsc $tr.Res)</td><td>$($tr.Sup)/$($tr.Total)</td><td>$(XEsc $gfps)</td><td>$(XEsc $afps)</td><td>$(XEsc $emp)</td><td>$(XEsc $ebw)</td><td>$(XEsc $pbw)</td></tr>")
                }
            }
            [void]$sb.Append('</tbody></table></div>')

            $mkCls = {
                param($v)
                if ($v -eq '支持') { 'ok' } else { 'no' }
            }
            [void]$sb.Append('<h2>解码 / 编码能力总览</h2><div class="tblwrap"><table><thead><tr><th>格式</th><th>分辨率</th><th>位深</th><th>色度</th><th>解码支持</th><th>官方解码</th><th>解码FPS</th><th>编码支持</th><th>官方编码</th><th>编码FPS</th></tr></thead><tbody>')
            foreach ($d in $dec) {
                $e2 = $enc | Where-Object { $_.Codec -eq $d.Codec -and $_.Combo -eq $d.Combo -and $_.Res -eq $d.Res } | Select-Object -First 1
                $dcls = & $mkCls $d.Sup
                $ecls = if ($e2) { & $mkCls $e2.Sup } else { 'na' }
                $doff = if ($d.Off) { $d.Off } else { '—' }
                $eoff = if ($e2 -and $e2.Off) { $e2.Off } else { '—' }
                $esup = if ($e2) { $e2.Sup } else { '' }
                $efps = if ($e2) { $e2.FPS } else { '' }
                [void]$sb.Append("<tr><td>$(XEsc $d.Name)</td><td>$(XEsc $d.Res)</td><td>$(XEsc $d.Bit)</td><td>$(XEsc $d.Chroma)</td><td class='$dcls'>$(XEsc $d.Sup)</td><td>$(XEsc $doff)</td><td>$(XEsc $d.FPS)</td><td class='$ecls'>$(XEsc $esup)</td><td>$(XEsc $eoff)</td><td>$(XEsc $efps)</td></tr>")
            }
            [void]$sb.Append('</tbody></table></div>')

            [void]$sb.Append('<h2>最高支持标准</h2><div class="tblwrap"><table><thead><tr><th>方向 / 格式</th><th>最高支持规格 (分辨率 / 位深 / 色度)</th></tr></thead><tbody>')
            foreach ($pk2 in $peakRows) { [void]$sb.Append("<tr><td>$(XEsc $pk2.Name)</td><td>$(XEsc $pk2.Value)</td></tr>") }
            [void]$sb.Append('</tbody></table></div>')

            if ($pngObjs.Count) {
                [void]$sb.Append('<h2>性能与功耗图表</h2><div class="charts">')
                foreach ($pi in $pngObjs) {
                    try {
                        $b64 = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($pi.Path))
                        [void]$sb.Append("<figure><img alt='$(XEsc $pi.Title)' src='data:image/png;base64,$b64'></figure>")
                    } catch { }
                }
                [void]$sb.Append('</div>')
            }

            [void]$sb.Append("<h2>解码速度明细</h2><div class='tblwrap'><table><thead><tr><th>格式</th><th>分辨率</th><th>位深</th><th>色度</th><th>解码器</th><th>支持</th><th>官方标称</th><th>2秒折算帧数</th><th>实测窗口(s)</th><th>FPS</th><th>像素吞吐(MPix/s)</th><th>加权吞吐(MB/s)</th><th>校验PSNR(dB)</th><th>功耗均值(W)</th><th>功耗峰值(W)</th><th>能效(FPS/W)</th><th>备注</th></tr></thead><tbody>")
            foreach ($r in $dec) {
                $cls = & $mkCls $r.Sup
                $offv = if ($r.Off) { $r.Off } else { '—' }
                $mpixv = if ($null -eq $r.MPix) { '' } else { $r.MPix }
                $bwv   = if ($null -eq $r.BW) { '' } else { $r.BW }
                $psnrv = if ($null -eq $r.Psnr) { '' } else { $r.Psnr }
                $pavg = if ($null -eq $r.Pavg) { '' } else { $r.Pavg }
                $pmax = if ($null -eq $r.Pmax) { '' } else { $r.Pmax }
                $effv = if ($null -eq $r.Eff) { '' } else { $r.Eff }
                [void]$sb.Append("<tr><td>$(XEsc $r.Name)</td><td>$(XEsc $r.Res)</td><td>$(XEsc $r.Bit)</td><td>$(XEsc $r.Chroma)</td><td>$(XEsc $r.Tool)</td><td class='$cls'>$(XEsc $r.Sup)</td><td>$(XEsc $offv)</td><td>$(XEsc $r.Frames)</td><td>$(XEsc $r.RTime)</td><td>$(XEsc $r.FPS)</td><td>$(XEsc $mpixv)</td><td>$(XEsc $bwv)</td><td>$(XEsc $psnrv)</td><td>$(XEsc $pavg)</td><td>$(XEsc $pmax)</td><td>$(XEsc $effv)</td><td>$(XEsc $r.Note)</td></tr>")
            }
            [void]$sb.Append('</tbody></table></div>')

            [void]$sb.Append("<h2>编码速度明细</h2><div class='tblwrap'><table><thead><tr><th>格式</th><th>分辨率</th><th>位深</th><th>色度</th><th>编码器</th><th>支持</th><th>官方标称</th><th>2秒折算帧数</th><th>实测窗口(s)</th><th>FPS</th><th>像素吞吐(MPix/s)</th><th>加权吞吐(MB/s)</th><th>实测码率(Mbps)</th><th>客观画质PSNR(dB)</th><th>功耗均值(W)</th><th>功耗峰值(W)</th><th>能效(FPS/W)</th><th>备注</th></tr></thead><tbody>")
            foreach ($r in $enc) {
                $cls = & $mkCls $r.Sup
                $offv = if ($r.Off) { $r.Off } else { '—' }
                $mpixv = if ($null -eq $r.MPix) { '' } else { $r.MPix }
                $bwv   = if ($null -eq $r.BW) { '' } else { $r.BW }
                $brv   = if ($null -eq $r.Bitrate) { '' } else { $r.Bitrate }
                $psnrv = if ($null -eq $r.Psnr) { '' } else { $r.Psnr }
                $pavg = if ($null -eq $r.Pavg) { '' } else { $r.Pavg }
                $pmax = if ($null -eq $r.Pmax) { '' } else { $r.Pmax }
                $effv = if ($null -eq $r.Eff) { '' } else { $r.Eff }
                [void]$sb.Append("<tr><td>$(XEsc $r.Name)</td><td>$(XEsc $r.Res)</td><td>$(XEsc $r.Bit)</td><td>$(XEsc $r.Chroma)</td><td>$(XEsc $r.Tool)</td><td class='$cls'>$(XEsc $r.Sup)</td><td>$(XEsc $offv)</td><td>$(XEsc $r.Frames)</td><td>$(XEsc $r.RTime)</td><td>$(XEsc $r.FPS)</td><td>$(XEsc $mpixv)</td><td>$(XEsc $bwv)</td><td>$(XEsc $brv)</td><td>$(XEsc $psnrv)</td><td>$(XEsc $pavg)</td><td>$(XEsc $pmax)</td><td>$(XEsc $effv)</td><td>$(XEsc $r.Note)</td></tr>")
            }
            [void]$sb.Append('</tbody></table></div>')

            [void]$sb.Append('<div class="legend">说明: 『支持』= 实测通过且经像素格式/硬件表面/客观画质 PSNR 核验; 『不支持』= 无对应硬件编解码器、回退软解被拦截、画质异常或位深色度被驱动拒绝。为消除跨支持子集幸存者偏差，汇总拆分为：基础必测集 (1080p/4K 4:2:0 8/10-bit) 覆盖率加权 GeoMean FPS、全矩阵有效带宽吞吐 (不支持项计 0 均摊的 MPix/s 与位深色度加权 MB/s) 以及 1080p/4K/8K 分档独立几何均值。</div>')
            [void]$sb.Append('</div></body></html>')
            [System.IO.File]::WriteAllText("$base.html", $sb.ToString(), (New-Object System.Text.UTF8Encoding($true)))
            Log "可视化报告已生成: $base.html"
        } catch {
            Log "HTML 可视化报告生成失败: $_"
        }

        $btnExport.Enabled = $true
        Log "报告已生成: $base.xlsx"
        Log "       原始数据: $base.csv"
        $supMeasured = @($rows | Where-Object { $_.Sup -eq '支持' }).Count
        $supUnsup = @($rows | Where-Object { $_.Sup -eq '不支持' }).Count
        Log "结果: 支持 $supMeasured 项, 不支持 $supUnsup 项 (共 $($rows.Count))"
        Log "  解码汇总: $decSumTxt | 分档: $($decSum.TierText)"
        Log "  编码汇总: $encSumTxt | 分档: $($encSum.TierText)"
        $mis = @()
        foreach ($r in $rows) {
            $off = switch ($r.Off) { '支持' { $true } '不支持' { $false } default { $null } }
            $mine = ($r.Sup -eq '支持')
            if ($null -ne $off -and $off -ne $mine) {
                $mis += "$($r.Kind) $($r.Name) $($r.Res) $($r.Bit) $($r.Chroma): 实测 $($r.Sup) / 官方 $(if ($off) { '支持' } else { '不支持' })"
            }
        }
        if ($mis.Count) {
            Log "官方标称与实测不一致 $($mis.Count) 项:"
            foreach ($m in $mis) { Log "  $m" }
        } else {
            Log "官方标称与实测: 无不一致项 (其余为官方『未列出』或该卡无官方表)"
        }
    } catch {
        Log "报告生成失败: $_"
    }
}

# 建结果矩阵 (行=格式×解码/编码, 列=分辨率×位深/色度), 填 $Script:Runs/$Script:Queue。
# 跑分 (Start-SoloSuite) 与 启动骨架 (New-SoloGridSkeleton) 共用; -Skeleton 时 Target/Args 留空,
# 格子显示『未测』, 点击格子再单独测试。
function Build-SoloMatrix {
    param([string]$Target, [string]$Label, $resList, $combos, $decKeys, $encKeys, [switch]$Skeleton)
    $grid.Columns.Clear(); $grid.Rows.Clear()
    Resize-TestMatrix -DataColumns ($resList.Count * $combos.Count) -DataRows ($decKeys.Count + $encKeys.Count)
    $th = Get-Theme
    [void]$grid.Columns.Add('fmt', '格式 / 分辨率·位深色度')
    $grid.Columns[0].Width=164
    $grid.Columns[0].SortMode=[System.Windows.Forms.DataGridViewColumnSortMode]::NotSortable
    $grid.Columns[0].DefaultCellStyle.Alignment=[System.Windows.Forms.DataGridViewContentAlignment]::MiddleLeft
    $grid.Columns[0].DefaultCellStyle.BackColor=$th.GridCol0Bg
    $grid.Columns[0].DefaultCellStyle.ForeColor=$th.GridCol0Fg
    $grid.Columns[0].DefaultCellStyle.SelectionBackColor=$th.GridCol0Bg
    $grid.Columns[0].DefaultCellStyle.SelectionForeColor=$th.GridCol0Fg
    $grid.Columns[0].DefaultCellStyle.Font=$FontBold
    $grid.Columns[0].DefaultCellStyle.Padding = New-Object System.Windows.Forms.Padding(8, 0, 0, 0)
    $Script:GridColByKey = @{}
    foreach ($res in $resList) {
        foreach ($cb in $combos) {
            $ci = $grid.Columns.Add("$($res.Name)-$cb", "$($res.Name)`n$cb")
            $grid.Columns[$ci].Width = 78
            $grid.Columns[$ci].SortMode=[System.Windows.Forms.DataGridViewColumnSortMode]::NotSortable
            $Script:GridColByKey["$($res.Name)|$cb"] = $ci
        }
    }
    # 排队顺序: 从低档 (1080p 4:2:0 8bit) 到高档 (8K 4:4:4 10bit), 先出结果的是便宜的档
    $specItems = @()
    foreach ($res in $resList) {
        foreach ($combo in $combos) {
            $ca = $combo -split '-'
            $specItems += [pscustomobject]@{
                ResName = $res.Name; ResW = $res.W; ResH = $res.H; Combo = $combo
                ResRank = (Get-SoloResRank $res.Name)
                BitRank = [int]$ca[1]
                ChromaRank = $(if ($ca[0] -eq '444') { 2 } elseif ($ca[0] -eq '422') { 1 } else { 0 })
            }
        }
    }
    $specItems = @($specItems | Sort-Object -Property @{Expression={$_.ResRank};Descending=$false}, @{Expression={$_.ChromaRank};Descending=$false}, @{Expression={$_.BitRank};Descending=$false})
    foreach ($k in $decKeys) {
        $d = $DecMap[$k]
        $dn = if ($Skeleton) { '' } elseif ($Script:SoloMissing) { '(无)' } else { Get-DecoderName $Target $k }
        if (-not $dn) { $dn = '(无)' }
        $rowIdx = $grid.Rows.Add("$($d.Name) 解码")
        foreach ($it in $specItems) {
            $run = [pscustomobject]@{
                Target=$Target; Label=$Label; Kind='解码'; CodecKey=$k; CodecName=$dn; Combo=$it.Combo
                ResName=$it.ResName; ResW=$it.ResW; ResH=$it.ResH; InferredBy=$null
                Args=$null; ProbeArgs=$null; ProbeOut=$null; ProbeFrames=0; ProbeLavfi=''; DecodePath=''; TimingNote=''; FeedLabel=''
                SeedFrames=0; ExpectHwSurface=$false; BitrateMbps=$null; PsnrDb=$null; VerifiedPix=''
                ErrFile=(Join-Path $RunDir "solo_${k}_$($it.ResName)_$($it.Combo)_dec.err"); ProgFile=(Join-Path $RunDir "solo_${k}_$($it.ResName)_$($it.Combo)_dec.prog")
                Proc=$null; Sw=$null; OutFile=$null; Frames=0; RTime=0; FPS=$null; Supported=$false; Note=""; Done=$false
                RowIndex=$rowIdx; ColIndex=$Script:GridColByKey["$($it.ResName)|$($it.Combo)"]
                KindMode = Get-TargetKind $Target; Power=@(); Missing=$Script:SoloMissing; SmiIndex=(Get-TargetNvIndex $Target)
            }
            $Script:Runs += $run; $Script:Queue += $run
        }
    }
    foreach ($k in $encKeys) {
        $e = $EncMap[$k]
        $rowIdx = $grid.Rows.Add("$($e.Name) 编码")
        foreach ($it in $specItems) {
            $en = if ($Skeleton) { '' } elseif ($Script:SoloMissing) { '(无)' } else { Get-EncoderName $Target $k $it.Combo }
            if (-not $en) { $en = '(无)' }
            $run = [pscustomobject]@{
                Target=$Target; Label=$Label; Kind='编码'; CodecKey=$k; CodecName=$en; Combo=$it.Combo
                ResName=$it.ResName; ResW=$it.ResW; ResH=$it.ResH; InferredBy=$null
                Args=$null; ProbeArgs=$null; ProbeOut=$null; ProbeFrames=0; ProbeLavfi=''; DecodePath=''; TimingNote=''; FeedLabel=''
                SeedFrames=0; ExpectHwSurface=$false; BitrateMbps=$null; PsnrDb=$null; VerifiedPix=''
                ErrFile=(Join-Path $RunDir "solo_${k}_$($it.ResName)_$($it.Combo)_enc.err"); ProgFile=(Join-Path $RunDir "solo_${k}_$($it.ResName)_$($it.Combo)_enc.prog")
                Proc=$null; Sw=$null; OutFile=$null; Frames=0; RTime=0; FPS=$null; Supported=$false; Note=""; Done=$false
                RowIndex=$rowIdx; ColIndex=$Script:GridColByKey["$($it.ResName)|$($it.Combo)"]
                KindMode = Get-TargetKind $Target; Power=@(); Missing=$Script:SoloMissing; SmiIndex=(Get-TargetNvIndex $Target)
            }
            $Script:Runs += $run; $Script:Queue += $run
        }
    }
    Fit-MatrixCells
    if ($Skeleton) {
        for ($r = 0; $r -lt $grid.Rows.Count; $r++) {
            for ($c = 1; $c -lt $grid.Columns.Count; $c++) {
                $cell = $grid.Rows[$r].Cells[$c]
                $cell.Value = "未测"
                Set-CellVisualState $cell 'idle'
                $cell.ToolTipText = "未测 · 点击此格单独测试 (需先勾选『测试对象』里的一张显卡)"
            }
        }
    }
}

# 启动即显示表格骨架 (不跑分): 用默认参数 (4 格式 x 1080p/4K/8K x 6 档位深/色度) 建格, 全部『未测』
function New-SoloGridSkeleton {
    $selection = Get-GuiTestSelection
    $Script:Runs = @(); $Script:Queue = @()
    $btnExport.Enabled = $false
    if ($selection.Error) {
        $grid.Rows.Clear(); $grid.Columns.Clear()
        Resize-TestMatrix -DataColumns 0 -DataRows 0
        $lblSelection.Text = $selection.Error
        $lblStatus.Text = $selection.Error
        Set-TestOptionsEnabled $true
        return
    }
    $resList = @($selection.ResList); $combos = @($selection.Combos)
    $Script:SoloResUsed = $resList; $Script:SoloCombosUsed = $combos
    $decKeys = @($SoloCodecDefault | Where-Object { $DecMap.Contains($_) })
    $encKeys = @($SoloCodecDefault | Where-Object { $EncMap.Contains($_) })
    Build-SoloMatrix -resList $resList -combos $combos -decKeys $decKeys -encKeys $encKeys -Skeleton
    $count = $Script:Runs.Count
    $lblSelection.Text = "已选 $($resList.Count) 分辨率 · $($combos.Count) 位深/色度 · 共 $count 项"
    $lblStatus.Text = "就绪：已选 $count 项，可开始跑分或点击格子单独测试。"
    Set-StatusState 'ready'
    Set-TestOptionsEnabled $true
}


# 骨架模式点格子: 用当前勾选的那张卡单独测这一格 (稳态窗口判支持/帧数, 支持且勾选采功耗再跑 10 秒采功耗)
function Test-SingleCell($run) {
    # 防御: 兜住数组输入 (旧版查找用 @() 包裹时会传进 1 元素数组, 写属性会报错)
    if ($run -is [System.Array]) { $run = if ($run.Count) { $run[0] } else { $null } }
    if ($null -eq $run) { return }
    if (-not (Test-FFmpeg)) {
        $missMsg = if ($Script:FFmpegMissing) { $Script:FFmpegMissing } else { "未找到完整的 FFmpeg 8.0（程序目录或指定路径须同时包含可执行的 ffmpeg.exe 与 ffprobe.exe）。" }
        [System.Windows.Forms.MessageBox]::Show($missMsg, '硬件保护协会编解码测试', [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
        return
    }
    $subjects = @()
    foreach ($t in $Script:Targets) {
        $ck = $Script:CkByKey[$t.Key]
        if ($ck -and $ck.Checked) { $subjects += $t }
    }
    if ($subjects.Count -lt 1) { [System.Windows.Forms.MessageBox]::Show("请先勾选一张要测试的显卡 (『测试对象』区), 再点格子单独测试"); return }
    if ($subjects.Count -gt 1) { [System.Windows.Forms.MessageBox]::Show("单格测试请只勾选一张显卡 (当前勾选了 $(@($subjects | ForEach-Object { $_.Short }) -join ' / '))"); return }
    $sub = $subjects[0]
    # 骨架 run 还没有目标卡/参数: 用当前勾选的卡补齐
    $run.Target = $sub.Key; $run.Label = $Script:NameOf[$sub.Key]
    $run.SmiIndex = (Get-TargetNvIndex $sub.Key)
    $run.Missing = $false
    if (-not $Script:SoloFps -or $Script:SoloFps -lt 1 -or -not $Script:SoloPreset) { $Script:SoloFps = 30; $Script:SoloFrames = 60; $Script:SoloPreset = 'p4'; $Script:SoloQ = 23 }
    $run.Power = @(); $run.Frames = 0; $run.RTime = 0; $run.FPS = $null; $run.Supported = $false; $run.Note = ""; $run.Done = $false
    $run.BitrateMbps = $null; $run.PsnrDb = $null; $run.VerifiedPix = ''; $run.TimingNote = ''
    $run.Proc = $null; $run.Sw = $null; $run.OutFile = $null
    $Script:StopGen = $false
    $name = "$($Script:CodecTitle[$run.CodecKey]) $($run.ResName) $(Get-ComboName $run.Combo) $($run.Kind)"
    $cell = $grid.Rows[$run.RowIndex].Cells[$run.ColIndex]
    $cell.Value = "测试中..."
    Set-CellVisualState $cell 'run'
    $lblStatus.Text = "单格测试: $($run.Label) $name ..."
    Set-StatusState 'running'
    [System.Windows.Forms.Application]::DoEvents()
    $Script:CellTesting = $true; $btnClearSources.Enabled = $false; Set-TestOptionsEnabled $false
    Set-LiveMonitorPaused $true
    try {
        if (-not (Start-SoloRun $run)) { return }        # 无解码器/编码器等: 已判『不支持』并刷新格子
        if (-not $run.Supported) {                        # 跑了但失败 (色度/位深被拒等)
            Log "  $($run.Label) $name 不支持: $($run.Note)"
            return
        }
        Log "单格测试: $($run.Label) $name 支持, 2 秒折算 $($run.Frames) 帧 (FPS $($run.FPS))"
        $msg = "$($run.Label) $name`n稳态 2 秒折算: $($run.Frames) 帧  FPS $($run.FPS)`n$($run.Note)"
        if ($ckPow.Checked) { Measure-PowerCell $run } else { [System.Windows.Forms.MessageBox]::Show($msg, "单格测试") }
    } finally {
        Set-LiveMonitorPaused $false
        $Script:CellTesting = $false; Set-TestOptionsEnabled $true
        $lblStatus.Text = "就绪"
        Set-StatusState 'ready'
    }
}

# ---------------- 单卡全格式测试 (可被界面按钮 / -SelfTestSolo 复用) ----------------
function Start-SoloSuite {
    param([string]$Target,[string]$Label,[int]$W,[int]$H,[int]$Fps,[int]$Frames,
          [string]$Preset,[int]$Q)
    $Script:SoloTarget = $Target; $Script:SoloLabel = $Label
    $tgObj = $Script:TargetByKey[$Target]
    $Script:SoloMissing = [bool]($tgObj -and $tgObj.PSObject.Properties['Missing'] -and $tgObj.Missing)
    $Script:SoloFps = $Fps; $Script:SoloFrames = $Frames
    $Script:ZeroCopyLoopBroken = @{}
    $Script:TinyProbePsnr      = @{}
    $Script:DecodeProbeCache   = @{}
    $Script:PowerDisabled      = @{}
    $Script:IdleWatts          = $null
    # 分辨率矩阵: 显式 W/H (>0) 时只测这一档 (headless 快速验证); 否则按 1080p → 4K → 8K 依次增加
    $resList = @()
    if ($W -gt 0 -and $H -gt 0) {
        $resList += [pscustomobject]@{ Name = "${W}x${H}"; W = $W; H = $H }
    } else {
        $want = @($Script:SoloResOverride)
        $pick = if ($want.Count) { @($SoloResSet.Keys | Where-Object { $want -contains $_ }) } else { @($SoloResSet.Keys) }
        if (-not $pick.Count) { $pick = @($SoloResSet.Keys) }
        foreach ($rk in $pick) { $resList += [pscustomobject]@{ Name = $rk; W = $SoloResSet[$rk][0]; H = $SoloResSet[$rk][1] } }
    }
    $Script:SoloResUsed = $resList
    $Script:SoloW = if ($resList.Count -eq 1) { $resList[0].W } else { $W }
    $Script:SoloH = if ($resList.Count -eq 1) { $resList[0].H } else { $H }
    $Script:SoloPreset = $Preset; $Script:SoloQ = $Q
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $Script:SoloStamp = $stamp
    $Script:SoloBase  = "$Label-全格式测试-$stamp"
    $Script:SoloDir   = Join-Path $Script:Base "results\$Label-solo-$stamp"
    New-Item -ItemType Directory -Force -Path $Script:SoloDir | Out-Null

    $combos = @($SoloCombos)
    if ($Script:SoloComboOverride.Count) { $combos = @($Script:SoloComboOverride) }
    $Script:SoloCombosUsed = $combos
    $only = @()
    foreach ($c in @($Script:SoloCodecs)) { $only += ($c -split ',') }
    $only = @($only | Where-Object { $_ })
    if (-not $only.Count) { $only = @($SoloCodecDefault) }
    $decKeys = @($only | Where-Object { $DecMap.Contains($_) })
    $encKeys = @($only | Where-Object { $EncMap.Contains($_) })

    $resTxt = (@($resList | ForEach-Object { $_.Name }) -join ' / ')
    $codecTxt = (@($decKeys | ForEach-Object { $DecMap[$_].Name }) -join ', ')
    Log "单卡全格式测试: $Label  分辨率: $resTxt  ${Fps}fps 预设=$Preset 质量=$Q  模式=$(Get-BenchModeLabel)"
    Log "主流格式: $codecTxt"
    Log "位深/色度组合: $(@($combos | ForEach-Object { Get-ComboName $_ }) -join ', ')"
    Log "解码素材: 统一标准连续流样本 (src_v5, 60/60/45 帧长种子闭环控码 ±15%, 600/360/180 帧连续流); 编码素材: 全分辨率标准噪点源"
    Log "全部实测, 不推断跳过: 共 $($resList.Count) 分辨率 x $($combos.Count) 档位深/色度 x $(@($decKeys).Count + @($encKeys).Count) 个编解码器 = $($resList.Count * $combos.Count * (@($decKeys).Count + @($encKeys).Count)) 项 (串行防重入)"

    # ---- 结果矩阵 + 队列 (行=格式×解码/编码, 列=分辨率×位深/色度; 启动骨架也用它) ----
    Build-SoloMatrix -Target $Target -Label $Label -resList $resList -combos $combos -decKeys $decKeys -encKeys $encKeys
    $lblStatus.Text = "运行中 (0/$($Script:Runs.Count))..."
}

# ---- 跑分前的微型预筛 + 素材预生成 ----
# 1) 对硬件显卡: 先用 640x360 (8 帧) 微型样本快筛每个 (格式, 位深/色度) 并核对硬解 vs 软解客观 PSNR, 不支持的直接跳过大样本生成
# 2) 仅对预筛通过的组合并行生成标准长连续流样本 src_v4_* (或 0 秒直接复用 samples\ 共享素材包)
$Script:StopGen = $false
$Script:SrcProc = @()
function Test-TinyDecodeProbe([string]$Target, [string]$CodecKey, [string]$PixKey, [string]$SrcFile) {
    $cacheKey = "$Target|$CodecKey|$PixKey"
    if ($Script:DecodeProbeCache.ContainsKey($cacheKey)) { return $Script:DecodeProbeCache[$cacheKey] }
    $nvIdx = Get-TargetNvIndex $Target
    $vend = Get-TargetVendor $Target
    $d = $DecMap[$CodecKey]
    if (-not $d) { return @{ Ok=$false; Reason='未知解码格式'; Psnr=$null; LegacyNv=$false; ForceD3d=$false } }

    $attempts = @()
    if ($vend -eq 'nv') {
        $isGenericNv = ($d.Nv -ne 'mjpeg_cuvid')
        $attempts += @{ Zc = $true; LegacyNv = $false; ForceD3d = $false; GenericDec = $isGenericNv }
        if ($d.NvLegacy -and $isGenericNv) {
            $attempts += @{ Zc = $true; LegacyNv = $true; ForceD3d = $false; GenericDec = $false }
        }
    } elseif ($vend -eq 'intel') {
        $attempts += @{ Zc = $true;  LegacyNv = $false; ForceD3d = $false; GenericDec = $false }
        $attempts += @{ Zc = $false; LegacyNv = $false; ForceD3d = $false; GenericDec = $false }
    } elseif ($vend -eq 'amd' -and $d.Amf) {
        $attempts += @{ Zc = $true;  LegacyNv = $false; ForceD3d = $false; GenericDec = $false }
        $attempts += @{ Zc = $false; LegacyNv = $false; ForceD3d = $false; GenericDec = $false }
        $attempts += @{ Zc = $true;  LegacyNv = $false; ForceD3d = $true;  GenericDec = $true  }
    } else {
        $attempts += @{ Zc = $true;  LegacyNv = $false; ForceD3d = $true;  GenericDec = $true  }
    }

    $errf = Join-Path $Script:RunDir "tiny_${CodecKey}_${PixKey}.err"
    $lastReason = '解码器不支持该位深/色度'
    for ($ai = 0; $ai -lt $attempts.Count; $ai++) {
        $att = $attempts[$ai]
        Remove-Item -LiteralPath $errf, ($errf + '.out') -Force -ErrorAction SilentlyContinue
        $argsList = Get-DecodeArgs $Target $CodecKey $SrcFile 1 0 -XErr -GpuIndex $nvIdx -ZeroCopy:([bool]$att.Zc) -LegacyNv:([bool]$att.LegacyNv) -ForceD3d:([bool]$att.ForceD3d)
        if (-not $argsList) {
            $resNo = @{ Ok=$false; Reason='该 GPU 无此解码器'; Psnr=$null; LegacyNv=$false; ForceD3d=$false }
            $Script:DecodeProbeCache[$cacheKey] = $resNo
            return $resNo
        }
        $p = Start-Process -FilePath $Script:FF -ArgumentList (ArgStr $argsList) -NoNewWindow -PassThru `
            -RedirectStandardError $errf -RedirectStandardOutput ($errf + '.out')
        try { $null = $p.Handle } catch { }
        $swp = [Diagnostics.Stopwatch]::StartNew()
        while (-not $p.HasExited) {
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 20
            # 预留 15 秒以兼容独显从 PCIe D3cold 深度休眠冷唤醒
            if ($Script:StopGen -or $swp.Elapsed.TotalSeconds -gt 15) { try { $p.Kill() } catch { }; break }
        }
        try { $p.WaitForExit() } catch { }
        if ($Script:StopGen) { return @{ Ok=$false; Reason='测试已手动停止'; Psnr=$null; LegacyNv=$false; ForceD3d=$false } }
        $exitCode = -1
        try { $exitCode = [int]$p.ExitCode } catch { }
        $txt = Read-ErrText $errf 65536
        if (Test-DecodeSwFallback $txt ([bool]$att.Zc)) {
            $lastReason = '硬件解码不支持该规格 (拦截回退软解)'
            # 若是设备级加载失败 (如旧驱动缺少新版 CUDA/AMF 接口), 允许尝试下一备选硬件通路; 否则直接判不支持
            if ($ai + 1 -lt $attempts.Count -and $txt -match '(?i)Cannot load|Device creation failed|Unknown hwaccel|CreateComponent') {
                continue
            }
            $resSw = @{ Ok=$false; Reason=$lastReason; Psnr=$null; LegacyNv=$false; ForceD3d=$false }
            $Script:DecodeProbeCache[$cacheKey] = $resSw
            return $resSw
        }
        $reason = Get-ErrReason $txt
        $gotFrames = ($txt -match 'frame=\s*[1-9]\d*')
        if ($exitCode -eq 0 -and -not $reason -and $gotFrames) {
            $psnrDb = $null
            if ($Script:BenchSpeed -ne 'quick') {
                $hwRamArgs = Get-HwDecodeRamArgs -Target $Target -CodecKey $CodecKey -LegacyNv:([bool]$att.LegacyNv) -ForceD3d:([bool]$att.ForceD3d)
                $psnrDb = Measure-PairPsnr -CodedFile $SrcFile -RefLavfi '' -RefFile $SrcFile -HwDecArgs $hwRamArgs -PixFmt (Get-PixFmt $PixKey) -MaxFrames 8
                if ($null -ne $psnrDb) {
                    $Script:TinyProbePsnr[$cacheKey] = $psnrDb
                    if ($psnrDb -lt 28.0) {
                        $resBad = @{ Ok=$false; Reason="硬解画面失真异常 (PSNR ${psnrDb}dB < 28dB)"; Psnr=$psnrDb; LegacyNv=$att.LegacyNv; ForceD3d=$att.ForceD3d }
                        $Script:DecodeProbeCache[$cacheKey] = $resBad
                        return $resBad
                    }
                }
            }
            $resOk = @{ Ok=$true; Reason=''; Psnr=$psnrDb; LegacyNv=[bool]$att.LegacyNv; ForceD3d=[bool]$att.ForceD3d }
            $Script:DecodeProbeCache[$cacheKey] = $resOk
            return $resOk
        }
        if ($reason) { $lastReason = $reason }
        if ($ai + 1 -lt $attempts.Count -and $lastReason -match '(?i)hwaccel|Device creation|No device available|Failed to set value|hw_frames_ctx|Impossible to convert|Cannot load|Unknown decoder|CreateComponent') {
            continue
        }
        break
    }
    $resFail = @{ Ok=$false; Reason=$lastReason; Psnr=$null; LegacyNv=$false; ForceD3d=$false }
    $Script:DecodeProbeCache[$cacheKey] = $resFail
    return $resFail
}

function Pre-Generate-Sources {
    if (-not $Script:FF -or -not (Test-Path -LiteralPath $Script:FF)) { return }
    $Script:StopGen = $false
    $Script:SrcProc = @()

    # ---- 阶段 1: 640x360 (8 帧) 微型样本极速预筛 + 硬解画面 PSNR 校验 (仅硬件目标) ----
    $hwTarget = $Script:SoloTarget
    $hwVend = Get-TargetVendor $hwTarget
    if ($hwVend -ne 'sw' -and -not $Script:SoloMissing) {
        $probeMap = [ordered]@{}
        foreach ($run in $Script:Runs) {
            if ($run.Kind -ne '解码' -or $run.Done -or $run.Missing) { continue }
            $pix = if ($run.Combo) { $run.Combo } else { '420-8' }
            if ($run.CodecKey -eq 'h264' -and $pix -match '-12$') { continue }
            if ($SrcGen.ContainsKey($run.CodecKey) -and $SrcGen[$run.CodecKey].URL) { continue }
            $dec = Get-DecoderName $run.Target $run.CodecKey
            if (-not $dec -or $dec -eq '(无)') { continue }
            $pk = "$($run.CodecKey)|$pix"
            if (-not $probeMap.Contains($pk)) { $probeMap[$pk] = @($run.CodecKey, $pix) }
        }
        $probeKeys = @($probeMap.Keys)
        if ($probeKeys.Count -gt 0) {
            $pi = 0; $skippedCombos = 0
            Log "微型预筛 (640x360 · 8帧): 检查 $($probeKeys.Count) 组 格式×位深色度 并核验硬解画面准确性"
            foreach ($pk in $probeKeys) {
                [System.Windows.Forms.Application]::DoEvents()
                if ($Script:StopGen) { Log "微型预筛已取消"; return }
                $pi++
                $ck = $probeMap[$pk][0]; $px = $probeMap[$pk][1]
                $lblStatus.Text = "微型预筛 ($pi/$($probeKeys.Count)): $($Script:CodecTitle[$ck]) $(Get-ComboName $px)..."
                Set-StatusState 'running' ([math]::Round(100.0 * $pi / [math]::Max(1, $probeKeys.Count), 1))
                $ext = if ($SrcGen.ContainsKey($ck) -and $SrcGen[$ck].Ext) { [string]$SrcGen[$ck].Ext } else { 'mkv' }
                $probeFile = Join-Path $Script:SrcDir ("src_probe_v4_${ck}_640x360_${px}.$ext")
                try {
                    $tinySrc = New-Source -Codec $ck -W 640 -H 360 -Fps 30 -Frames 8 -PixKey $px -CustomFile $probeFile
                    $res = Test-TinyDecodeProbe -Target $hwTarget -CodecKey $ck -PixKey $px -SrcFile $tinySrc
                    if (-not $res.Ok -and -not $Script:StopGen) {
                        $skippedCombos++
                        foreach ($run in $Script:Runs) {
                            if ($run.Kind -eq '解码' -and -not $run.Done -and $run.CodecKey -eq $ck -and $run.Combo -eq $px) {
                                Set-SoloUnsupported $run "微型预筛(640x360)不支持: $($res.Reason)"
                            }
                        }
                    }
                } catch {
                    # 微型样本生成异常时不提前判死, 交由正式流程处理
                }
            }
            if ($skippedCombos -gt 0) {
                Log "微型预筛完成: 提前筛掉 $skippedCombos 组不支持的解码组合, 已跳过其 1080p/4K/8K 素材生成"
            }
        }
    }

    # ---- 阶段 2: 并行预生成剩余所需的标准连续流解码素材 (src_v5_*) ----
    $worker = Join-Path $Script:Base 'gensrc-worker.ps1'
    if (-not (Test-Path -LiteralPath $worker)) { Log "提示: 未找到 $worker, 跳过素材预生成 (按原逻辑逐格现场生成)"; return }
    $need = New-Object 'System.Collections.Generic.HashSet[string]'
    $reusedShared = 0
    foreach ($run in $Script:Runs) {
        if ($run.Kind -ne '解码' -or $run.Done) { continue }
        if ($run.CodecKey -eq 'h264' -and $run.Combo -match '-12$') { continue }
        if ($SrcGen.ContainsKey($run.CodecKey) -and $SrcGen[$run.CodecKey].URL) { continue }
        if ($run.Missing) { continue }
        $dec = Get-DecoderName $run.Target $run.CodecKey
        if (-not $dec -or $dec -eq '(无)') { continue }
        $pix = if ($run.Combo) { $run.Combo } else { '420-8' }
        $ext = if ($SrcGen.ContainsKey($run.CodecKey) -and $SrcGen[$run.CodecKey].Ext) { [string]$SrcGen[$run.CodecKey].Ext } else { 'mkv' }
        $sFrames = Get-SourceFrames $run.ResW $run.ResH
        $totFrames = Get-SourceTotalFrames $run.ResW $run.ResH $sFrames
        $fname = "src_v5_$($run.CodecKey)_$($run.ResW)x$($run.ResH)_$($Script:SoloFps)_${totFrames}_$($pix).$ext"
        $shared = Join-Path $Script:SamplesDir $fname
        if ((Test-Path -LiteralPath $shared) -and ((Get-Item -LiteralPath $shared).Length -gt 4096)) { $reusedShared++; continue }
        $file = Join-Path $Script:SrcDir $fname
        if (-not ((Test-Path -LiteralPath $file) -and ((Get-Item -LiteralPath $file).Length -gt 4096))) {
            [void]$need.Add("$($run.CodecKey)|$($run.ResW)x$($run.ResH)|$pix|$sFrames")
        }
    }
    if ($reusedShared -gt 0) { Log "复用共享标准素材包 (samples\): $reusedShared 项免生成" }
    $items = @($need)
    if (-not $items.Count) { return }
    $par = [math]::Max(1, [math]::Min(6, [int]$env:NUMBER_OF_PROCESSORS))
    $queue = @($items)
    Log "预生成标准解码素材 (src_v5): 共 $($items.Count) 个 (并行 $par 路; 可点『停止』取消)"
    while ($queue.Count -or $Script:SrcProc.Count) {
        [System.Windows.Forms.Application]::DoEvents()
        if ($Script:StopGen) {
            foreach ($p in $Script:SrcProc) { if ($p -and -not $p.HasExited) { try { $p.Kill() } catch {} } }
            Log "预生成已取消 (剩余 $($queue.Count) 个未生成, 将按原逻辑现场生成)"
            return
        }
        while ($Script:SrcProc.Count -lt $par -and $queue.Count) {
            $it = $queue[0]; $queue = @($queue | Select-Object -Skip 1)
            $parts = @($it -split '\|')
            $wh = @($parts[1] -split 'x')
            $sf = [int]$parts[3]
            $errf = Join-Path $Script:RunDir ("pregen_$($parts[0])_$($parts[1])_$($parts[2]).err")
            Remove-Item -LiteralPath $errf -ErrorAction SilentlyContinue
            $p = Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-WindowStyle','Hidden','-File',$worker,
                '-Codec',$parts[0],'-W',$wh[0],'-H',$wh[1],'-Fps',$Script:SoloFps,'-Frames',$sf,'-PixKey',$parts[2],
                '-FFmpeg',$Script:FF,'-SrcDir',$Script:SrcDir,'-LogFile',$errf) -PassThru -WindowStyle Hidden `
                -RedirectStandardOutput ($errf + '.out')
            $Script:SrcProc += $p
        }
        $Script:SrcProc = @($Script:SrcProc | Where-Object { -not $_.HasExited })
        $done = $items.Count - $queue.Count - $Script:SrcProc.Count
        if ($done -lt $items.Count) {
            $lblStatus.Text = "预生成素材 ($done/$($items.Count))... 可点『停止』取消"
            Set-StatusState 'running' ([math]::Round(100.0 * $done / [math]::Max(1, $items.Count), 1))
        }
        if ($Script:SrcProc.Count) { foreach ($p in $Script:SrcProc) { [void]$p.WaitForExit(150) } }
        Start-Sleep -Milliseconds 50
    }
    $lblStatus.Text = "素材预生成完成 ($($items.Count) 个), 开始跑分..."
    Set-StatusState 'running' 0
    Log "素材预生成完成: $($items.Count) 个样本已就绪"
}

# ---------------- 开始 / 停止 ----------------
$btnStart.Add_Click({
    if (-not (Test-FFmpeg)) {
        $missMsg = if ($Script:FFmpegMissing) { $Script:FFmpegMissing } else { "未找到完整的 FFmpeg 8.0（程序目录或指定路径须同时包含可执行的 ffmpeg.exe 与 ffprobe.exe）。" }
        [System.Windows.Forms.MessageBox]::Show($missMsg, '硬件保护协会编解码测试', [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
        return
    }
    $fps=30; $frames=60
    $preset='p4'; $q=23

    $selection = Get-GuiTestSelection
    if ($selection.Error) { [System.Windows.Forms.MessageBox]::Show($selection.Error); return }
    $Script:SoloResOverride = @($selection.ResList | ForEach-Object { $_.Name })
    $Script:SoloComboOverride = @($selection.Combos)

    $grid.Rows.Clear(); $Script:Runs=@(); $Script:Queue=@()
    $Script:StopGen = $false
    $btnStart.Enabled=$false; $btnStop.Enabled=$true; Set-TestOptionsEnabled $false
    Set-LiveMonitorPaused $true

    try {
        $subjects = @()
        foreach ($t in $Script:Targets) {
            $ck = $Script:CkByKey[$t.Key]
            if ($ck -and $ck.Checked) { $subjects += $t }
        }
        if ($subjects.Count -ne 1) { throw "全格式测试请只勾选一张卡 (当前检测到: $(@($Script:Targets | ForEach-Object { $_.Short }) -join ' / '))" }
        $sub = $subjects[0]
        if (-not $sub.Usable) {
            Log "注意: $($sub.Short) 的硬件通路探测失败 ($($sub.Note)), 仍按用户要求强行测试, 结果多半是『不支持』。"
        }
        Start-SoloSuite -Target $sub.Key -Label $Script:NameOf[$sub.Key] -W 0 -H 0 -Fps $fps -Frames $frames `
            -Preset $preset -Q $q
        # 必须在微型预筛与多路 CPU 预生成素材之前采集静置待机基线, 避免 CPU/GPU 余热污染待机功耗
        if ($ckPow.Checked -and (Get-TargetVendor $sub.Key) -ne 'sw' -and -not $Script:SoloMissing) {
            $lblStatus.Text = "采集显卡静置待机功耗基线 (2 秒)..."
            [System.Windows.Forms.Application]::DoEvents()
            $idleW = Measure-TargetIdlePower $sub.Key
            if ($null -ne $idleW) { Log "待机功耗基线 (静置中位数): ${idleW} W (跑分将同步计算净增功耗)" }
        }
        Pre-Generate-Sources
        if ($Script:StopGen) {
            Set-LiveMonitorPaused $false
            $btnStart.Enabled=$true; $btnStop.Enabled=$false; Set-TestOptionsEnabled $true; $lblStatus.Text="已停止"; Set-StatusState 'stopped'
            return
        }
        Set-StatusState 'running' 0
        $Script:Timer.Interval = 80
        $Script:Timer.Start()
    } catch {
        Set-LiveMonitorPaused $false
        Log "错误: $_"
        [System.Windows.Forms.MessageBox]::Show("$_")
        $btnStart.Enabled=$true; $btnStop.Enabled=$false; Set-TestOptionsEnabled $true; Set-StatusState 'ready'
    }
})

$btnStop.Add_Click({
    $Script:StopGen = $true
    foreach ($run in $Script:Runs) { if ($run.Proc -and -not $run.Proc.HasExited) { try { $run.Proc.Kill() } catch {} } }
    foreach ($p in $Script:SrcProc) { if ($p -and -not $p.HasExited) { try { $p.Kill() } catch {} } }
    $Script:Timer.Stop()
    Set-LiveMonitorPaused $false
    Reset-PowerSamples
    $btnStart.Enabled=$true; $btnStop.Enabled=$false; Set-TestOptionsEnabled $true; $lblStatus.Text="已停止"; Set-StatusState 'stopped'
    Log "已停止"
})

$btnExport.Add_Click({
    if (-not $Script:SoloDir) { [System.Windows.Forms.MessageBox]::Show("还没有可导出的报告, 请先跑一次分。"); return }
    $sfd = New-Object System.Windows.Forms.SaveFileDialog
    $sfd.Title = "导出测试报告"
    $sfd.InitialDirectory = [Environment]::GetFolderPath('Desktop')
    $sfd.Filter = "网页可视化报告 (*.html)|*.html|Excel 工作簿 (*.xlsx)|*.xlsx|CSV 文件 (*.csv)|*.csv"
    $sfd.FileName = $Script:SoloBase
    if ($sfd.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { return }
    $ext = if ($sfd.FileName -match '\.html$' -or $sfd.FilterIndex -eq 1) { 'html' } elseif ($sfd.FileName -match '\.csv$' -or $sfd.FilterIndex -eq 3) { 'csv' } else { 'xlsx' }
    $src = Join-Path $Script:SoloDir "$($Script:SoloBase).$ext"
    if (-not (Test-Path -LiteralPath $src)) { [System.Windows.Forms.MessageBox]::Show("找不到报告文件: $src"); return }
    try {
        Copy-Item -LiteralPath $src -Destination $sfd.FileName -Force
        Log "已导出: $($sfd.FileName)"
    } catch { [System.Windows.Forms.MessageBox]::Show("导出失败: $_") }
})

$Script:InTimerTick = $false
$Script:Timer.Add_Tick({
    # 严禁重入: Start-FFRun / Invoke-EncodePixProbe 内部调用 DoEvents() 保持界面响应时, 阻止嵌套 Tick 并发吞队列或提前结案!
    if ($Script:InTimerTick) { return }
    $Script:InTimerTick = $true
    try {
        if ($Script:StopGen) {
            $Script:Timer.Stop()
            Set-LiveMonitorPaused $false
            return
        }
        $ranReal = $false
        while ($Script:Queue.Count -gt 0 -and -not $ranReal -and -not $Script:StopGen) {
            $n = $Script:Queue[0]
            $Script:Queue = @($Script:Queue | Select-Object -Skip 1)
            if ($n.Done) { continue }
            try {
                if (Start-SoloRun $n) { $ranReal = $true }
            } catch {
                Log "跳过 $($n.CodecKey)/$($n.Kind)/$($n.Combo): $_"
                Set-SoloUnsupported $n ("内部错误: " + $_.Exception.Message)
            }
        }
        if ($Script:StopGen) {
            $Script:Timer.Stop()
            Set-LiveMonitorPaused $false
            return
        }
        $done = @($Script:Runs | Where-Object { $_.Done }).Count
        $total = [math]::Max(1, $Script:Runs.Count)
        if ($Script:Queue.Count -gt 0 -or $done -lt $Script:Runs.Count) {
            $lblStatus.Text = "运行中 ($done/$($Script:Runs.Count))..."
            Set-StatusState 'running' ([math]::Round(100.0 * $done / $total, 1))
        } else {
            $Script:Timer.Stop()
            Set-LiveMonitorPaused $false
            $btnStart.Enabled = $true; $btnStop.Enabled = $false; Set-TestOptionsEnabled $true
            $lblStatus.Text = "跑分完成"; Set-StatusState 'ready'
            Reset-PowerSamples
            Write-SoloReport
            Log "全部完成"
        }
    } finally {
        $Script:InTimerTick = $false
    }
})

$Form.Add_Shown({
    Start-LiveMonitor
    foreach ($t in $Script:Targets) {
        if ($t.Kind -eq 'sw') { continue }
        if ($t.Vendor -eq 'intel') {
            if ($t.Usable) { Log "自检: Intel  = $($t.Full)  (QSV 可用)" }
            else { Log "自检: Intel  = $($t.Full)  (检测到显卡, 但 QSV 初始化失败: 驱动/连接异常; 默认不勾选, 仍要测可手动勾选)" }
        } elseif ($t.Usable) {
            $cap = @()
            if ($t.D3d) { $cap += 'D3D11VA 解码' }
            if ($t.Amf) { $cap += 'AMF 编码' }
            if ($t.Vendor -eq 'nv') { $cap = @('NVENC/NVDEC') }
            Log "自检: $($t.VendorLabel) = $($t.Full)  ($($cap -join ' + '))"
        } else {
            Log "自检: $($t.VendorLabel) = $($t.Full)  (探测失败: $($t.Note); 默认不勾选, 仍要测可手动勾选)"
        }
    }
    foreach ($g in $Script:GhostNote) { Log "自检: 忽略残留设备 $g" }
    foreach ($s in $Script:SkipNote)  { Log "自检: 忽略 $s" }
    Log "自检: CPU 软件对照 = 始终可用 (默认不勾选)"
    if (@($Script:NvTargets).Count) {
        if ($Script:OfficialArch) {
            Log "自检: 官方标称列 = 使用【$($Script:OfficialArch)】官方矩阵 ($($Script:GpuNvFull) 属该代际; 内置副本, 抓取 $OfficialStamp)"
        } else {
            Log "提示: 未能从型号识别显卡代际 (本机为 $($Script:GpuNvFull)), 『官方标称』列留空 (显示 —), 该列不参与判定。"
        }
    }
    if (-not @($Script:GpuList).Count) { Log "提示: 未检测到硬件显卡, 只能用 CPU 软件对照 (-PowerProbe 可查看功耗源)。" }
    $fpState = if ($Script:FFprobeOk) { 'ffprobe 可用' } else { '缺少/不可用 ffprobe.exe!' }
    Log "FFmpeg: $FFmpeg  (版本: $($Script:FfVersionText), 来源: $(if ($Script:FfFrom) { $Script:FfFrom } else { '?' }), $fpState)"
    if ($Script:PowerAutoBuildNote) { Log "自检: $($Script:PowerAutoBuildNote)" }
    if ($Script:PowerLoadError) { Log "警告: $($Script:PowerLoadError)" }
    if ($Script:FFmpegVersionWarn) { Log "警告: $($Script:FFmpegVersionWarn)" }
    if ($Script:FFmpegMissing) { Log "警告: $($Script:FFmpegMissing)" }
    Log "工具就绪。请只勾选一张显卡: 点『开始跑分』一次跑完全部格子, 或直接点表格里任意一格单独测那一格。"
    Log "跑分参数: 30fps / 稳态差值测速；分辨率、位深、色度按上方勾选组合测试。"
    Log "运行结束会自动在 results 目录生成 xlsx + csv + 网页报告, 可用『导出报告』另存。"
    Log "功耗读取: 内置 NVIDIA NVML / Intel IGCL / AMD ADL 驱动接口；无需打开监控软件。功耗来源会标明整卡或芯片；驱动不支持时显示 N/A。"
    $startupAlerts = @()
    if ($Script:FFmpegMissing) { $startupAlerts += $Script:FFmpegMissing }
    if ($Script:FFmpegVersionWarn) { $startupAlerts += $Script:FFmpegVersionWarn }
    if ($startupAlerts.Count -gt 0 -and -not $LayoutCheck) {
        try { Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue } catch { }
        [System.Windows.Forms.MessageBox]::Show(($startupAlerts -join "`n`n"), '硬件保护协会编解码测试',
            [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
    }
    $Script:FilterReady = $true
    New-SoloGridSkeleton
    Log "表格已就绪: 未跑分也可直接点击任意格子单独测试该格 (先勾选一张显卡); 或点『开始跑分』一次跑完全部 $($Script:Runs.Count) 格。"
})
$Form.Add_FormClosing({
    $Script:StopGen = $true
    Stop-LiveMonitor
    foreach ($run in $Script:Runs) { if ($run.Proc -and -not $run.Proc.HasExited) { try { $run.Proc.Kill() } catch {} } }
    foreach ($p in $Script:SrcProc) { if ($p -and -not $p.HasExited) { try { $p.Kill() } catch {} } }
    Reset-PowerSamples
    try { $Script:Timer.Stop() } catch { }
    Close-PowerReader
})

# =====================================================================
#  单卡全格式自检 (-SelfTestSolo): 开界面但不显示, 直接跑队列并打印报告
# =====================================================================
if ($SelfTestSolo) {
    if (-not (Test-FFmpeg)) {
        $reason = if ($Script:FFmpegMissing) { $Script:FFmpegMissing } else { "未找到完整的 FFmpeg 8.0（需同时具备可执行的 ffmpeg.exe 与 ffprobe.exe）" }
        throw "FFmpeg 校验失败: $FFmpeg ($reason)"
    }
    $want = if ($SelfTestSoloTarget) { $SelfTestSoloTarget } else { 'in' }
    $tgt = Resolve-TargetKey $want
    if (-not $tgt) {
        # 目标厂商在本机没有显卡: 造一个占位目标, 让报告照常生成但全部判『不支持』
        "自检   : 未检测到厂商 '$want' 的显卡 (本机: $(@($Script:GpuList | ForEach-Object { $_.Short }) -join ' / ')); 报告将全部判『不支持』。"
        $tgt = "missing-$want"
        $mt = [pscustomobject]@{
            Key = $tgt; Vendor = $want; VendorLabel = $want; Full = "$want (未检测到)"; Short = "$want (未检测到)"
            Driver = ''; Kind = 'gpu'; Usable = $false; Note = '本机未检测到该厂商显卡'
            D3d = $false; Amf = $false; SmiIndex = -1; DxgiIndex = -1; PciBus = -1; PciSlot = -1; PciFn = 0; Pnp = ''; Src = ''; Missing = $true
        }
        $Script:Targets += $mt
        $Script:TargetByKey[$tgt] = $mt
        $Script:NameOf[$tgt] = (Get-SafeLabel $mt.Short)
    }
    $lbl = $Script:NameOf[$tgt]
    if (-not $lbl) { $lbl = 'GPU' }
    
    "== 单卡全格式自检: $lbl =="
    "FFmpeg : $Script:FF  (版本: $($Script:FfVersionText), 来源: $(if ($Script:FfFrom) { $Script:FfFrom } else { '?' }), ffprobe=可用)"
    if ($Script:FFmpegVersionWarn) { "警告   : $($Script:FFmpegVersionWarn)" }
    if ($Script:PowerAutoBuildNote) { "功耗模块: $($Script:PowerAutoBuildNote)" }
    if ($Script:PowerLoadError) { "警告   : $($Script:PowerLoadError)" }
    "自检   : " + ((@($Script:Targets | ForEach-Object {
        if ($_.Kind -eq 'sw') { "CPU 软件=可用" }
        elseif ($_.Vendor -eq 'intel' -and $_.Usable) { "$($_.Full) (QSV 可用, DXGI=$($_.DxgiIndex))" }
        elseif ($_.Vendor -eq 'intel') { "$($_.Full) (QSV 初始化失败)" }
        elseif ($_.Usable) { "$($_.Full) (硬件通路可用, DXGI=$($_.DxgiIndex))" }
        else { "$($_.Full) (探测失败: $($_.Note))" }
    })) -join '  ')
    "官方列 : $(if ((Get-TargetVendor $tgt) -ne 'nv') { "— (测试对象不是 NVIDIA, 官方标称列显示 —$(if (@($Script:NvTargets).Count) { "; 本机 NVIDIA 为 $($Script:GpuNvFull) → 【$(if ($Script:OfficialArch) { $Script:OfficialArch } else { '代际未识别' })】官方矩阵" } else { '' }))" } elseif ($Script:OfficialArch) { "$($Script:OfficialArch) 官方矩阵 (内置副本, 抓取 $OfficialStamp)" } else { '— (代际未识别, 官方标称列留空)' })"
    "代码项 : $(if ($Script:SoloCodecs) { @($Script:SoloCodecs) -join ',' } else { @($SoloCodecDefault) -join ',' })"
    "位深/色度: $(if ($Script:SoloComboOverride.Count) { @($Script:SoloComboOverride | ForEach-Object { Get-ComboName $_ }) -join ',' } else { @($SoloCombos | ForEach-Object { Get-ComboName $_ }) -join ',' })"
    $resTxt = if ($SoloW -gt 0 -and $SoloH -gt 0) { "${SoloW}x${SoloH}" } elseif ($Script:SoloResOverride.Count) { @($Script:SoloResOverride) -join ',' } else { @($SoloResSet.Keys) -join ' / ' }
    "参数   : 分辨率 $resTxt  ${SoloFps}fps 预设=$SoloPresetArg 质量=$SoloQuality  模式=$(Get-BenchModeLabel)  档位=$(Get-BenchSpeedLabel)"
    $grid.Rows.Clear(); $Script:Runs = @(); $Script:Queue = @()
    $Script:StopGen = $false
    Set-LiveMonitorPaused $true
    Start-SoloSuite -Target $tgt -Label $lbl -W $SoloW -H $SoloH -Fps $SoloFps -Frames $SoloFrames -Preset $SoloPresetArg -Q $SoloQuality
    if ($ckPow.Checked -and (Get-TargetVendor $tgt) -ne 'sw' -and -not $Script:SoloMissing) {
        $idleW = Measure-TargetIdlePower $tgt
        if ($null -ne $idleW) { "待机基线: ${idleW} W" }
    }
    Pre-Generate-Sources
    "队列   : $($Script:Queue.Count) 项"
    $Script:Timer.Interval = 50
    $Script:Timer.Start()
    while ($Script:Timer.Enabled) {
        [System.Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 50
    }
    "---- 结果 ----"
    foreach ($run in $Script:Runs) {
        $pv = if ($run.Power.Count) { " P=$([math]::Round((($run.Power | Measure-Object -Average).Average),1))W" } else { "" }
        "  {0,-4} {1,-6} {2,-6} {3,-7} {4,-12} {5}  {6}帧 {7}s {8}fps{9}  {10}" -f `
            $run.Kind, $run.CodecKey, $run.ResName, $run.Combo, $run.CodecName, ($(if ($run.Supported) { '支持  ' } else { '不支持' })), `
            $run.Frames, $run.RTime, $run.FPS, $pv, $run.Note
    }
    "ReportDir=$($Script:SoloDir)"
    if ($Script:SoloDir) { Get-ChildItem -LiteralPath $Script:SoloDir | ForEach-Object { "  -> $($_.Name) ($($_.Length) bytes)" } }
    "---- 日志 ----"
    @($Script:LogTail) | ForEach-Object { "  $_" }
    "OK"
    Close-PowerReader
    exit
}

# =====================================================================
#  布局自检 (-LayoutCheck): 把界面显示出来后检查有没有控件超出父容器 (会被裁掉)
# =====================================================================
if ($LayoutCheck) {
    $Form.Show()
    [System.Windows.Forms.Application]::DoEvents()
    Start-Sleep -Milliseconds 400
    [System.Windows.Forms.Application]::DoEvents()
    $Script:Clip = New-Object System.Collections.Generic.List[string]
    function Test-Clip([System.Windows.Forms.Control]$parent, [string]$path) {
        foreach ($c in @($parent.Controls)) {
            $nm = if ($c.Text) { $c.Text } else { $c.GetType().Name }
            if ($c.Right -gt $parent.ClientSize.Width -or $c.Bottom -gt $parent.ClientSize.Height) {
                $Script:Clip.Add(("{0} [{1}] {2}x{3} @ ({4},{5}) 超出容器 {6}x{7}  右溢出 {8}px  下溢出 {9}px" -f `
                    $path, $nm, $c.Width, $c.Height, $c.Left, $c.Top, `
                    $parent.ClientSize.Width, $parent.ClientSize.Height, `
                    ($c.Right - $parent.ClientSize.Width), ($c.Bottom - $parent.ClientSize.Height)))
            }
            if ($c.HasChildren) { Test-Clip $c ($path + '/' + $nm) }
        }
    }
    Test-Clip $Form 'Form'
    # 文字是否放得下 (标签/按钮/勾选框/combo 的文字被裁掉 = 用户看不到完整信息)
    $Script:TextCut = New-Object System.Collections.Generic.List[string]
    function Test-TextFit([System.Windows.Forms.Control]$parent, [string]$path) {
        foreach ($c in @($parent.Controls)) {
            $nm = if ($c.Text) { $c.Text } else { $c.GetType().Name }
            if ($c.Text -and $c -isnot [System.Windows.Forms.GroupBox] -and
                $c -isnot [System.Windows.Forms.TextBox] -and $c -isnot [System.Windows.Forms.DataGridView]) {
                $need = [System.Windows.Forms.TextRenderer]::MeasureText([string]$c.Text, $c.Font).Width
                $have = $c.ClientSize.Width
                if ($c -is [System.Windows.Forms.ComboBox]) { $have = $c.ClientSize.Width - 24 }   # 右侧下拉箭头
                elseif ($c -isnot [System.Windows.Forms.NumericUpDown]) { $have = $c.ClientSize.Width - 4 }
                if ($need -gt $have) {
                    # 自动换行的 Label: 按可用宽度估算换行行数, 竖着放得下就不算截断
                    if ($c -is [System.Windows.Forms.Label] -and -not $c.AutoSize -and
                        ([math]::Ceiling($need / $have) - 1) * [math]::Ceiling($c.Font.GetHeight()) -le ($c.ClientSize.Height - 2)) { }
                    else {
                        $Script:TextCut.Add(("{0} [{1}] 文字 {2}px > 可用 {3}px (差 {4}px)" -f $path, $nm, $need, $have, ($need - $have)))
                    }
                }
            }
            if ($c.HasChildren) { Test-TextFit $c ($path + '/' + $nm) }
        }
    }
    Test-TextFit $Form 'Form'
    "== 窗口: $($Form.Width)x$($Form.Height)  客户区 $($Form.ClientSize.Width)x$($Form.ClientSize.Height)  字体 $($Form.Font.Name) $($Form.Font.SizeInPoints)pt =="
    $sc = [System.Windows.Forms.Screen]::PrimaryScreen
    $lp = (Get-ItemProperty 'HKCU:\Control Panel\Desktop' -Name LogPixels -ErrorAction SilentlyContinue).LogPixels
    "== DeviceDpi $($Form.DeviceDpi)  AutoScaleMode $($Form.AutoScaleMode)  AutoScaleDimensions $($Form.AutoScaleDimensions)  LogPixels $lp  主屏 $($sc.Bounds.Width)x$($sc.Bounds.Height) @ $($sc.Bounds.X),$($sc.Bounds.Y)  工作区 $($sc.WorkingArea.Width)x$($sc.WorkingArea.Height) =="
    if ($Form.Bottom -gt $sc.WorkingArea.Height -or $Form.Right -gt $sc.WorkingArea.Width) {
        "  !! 窗口超出工作区 (屏幕放不下): 右 $($Form.Right - $sc.WorkingArea.Width)px / 下 $($Form.Bottom - $sc.WorkingArea.Height)px"
    }
    "== 布局溢出 $($Script:Clip.Count) 处 =="
    foreach ($l in $Script:Clip) { "  $l" }
    "== 文字被裁 $($Script:TextCut.Count) 处 =="
    foreach ($l in $Script:TextCut) { "  $l" }
    $Form.Close()
    exit
}

[void]$Form.ShowDialog()