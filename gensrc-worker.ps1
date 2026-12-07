# 素材生成子进程 (由 GpuCodecCompare.ps1 的『预生成素材』阶段并行调用)
# 生成的文件名/编码参数与主脚本 New-Source 完全一致:
#   1) lavfi 内显式指定 format=$pix, 保证真实 10/12-bit 位深与 4:2:2/4:4:4 色度采样 (非 8-bit 4:2:0 零填充)
#   2) 跨格式统一受控目标码率 (1080p 15M / 4K 50M / 8K 120M) + 60/60/45 帧长种子 + 闭环码率校正 (±15%), 消除跨格式/色度码率失衡
#   3) 种子编码后直接用 -stream_loop + -c copy 零重编码扩展为连续长流单文件 (src_v5_*), 消除测速时毫秒级高频重开文件损耗
param(
    [string]$Codec  = 'h264',
    [int]$W = 1920,
    [int]$H = 1080,
    [int]$Fps = 30,
    [int]$Frames = 60,
    [string]$PixKey = '420-8',
    [string]$FFmpeg = '',
    [string]$SrcDir = '',
    [string]$LogFile = '',
    [string]$OutFile = ''
)
$ErrorActionPreference = 'Stop'
function Q([string]$s) { return '"' + ($s -replace '"', '\"') + '"' }
function ArgStr($arr) { return (($arr | ForEach-Object { Q $_ }) -join ' ') }

$PixMap = @{
    '420-8'='yuv420p'; '420-10'='yuv420p10le'; '420-12'='yuv420p12le'
    '422-8'='yuv422p'; '422-10'='yuv422p10le'; '422-12'='yuv422p12le'
    '444-8'='yuv444p'; '444-10'='yuv444p10le'; '444-12'='yuv444p12le'
}

function Get-SourceBitrateSpec([int]$Width, [int]$Height) {
    if ($Width -gt 3840 -or $Height -gt 2160) { return @{ TargetMbps=120.0; Br='120M'; Max='160M'; Buf='240M'; TargetFrames=360  } }
    if ($Width -gt 1920 -or $Height -gt 1080) { return @{ TargetMbps=50.0;  Br='50M';  Max='68M';  Buf='100M'; TargetFrames=960  } }
    if ($Width -le 640  -and $Height -le 384) { return @{ TargetMbps=6.0;   Br='6M';   Max='9M';   Buf='18M';  TargetFrames=0    } }
    return @{ TargetMbps=15.0; Br='15M'; Max='22M'; Buf='30M'; TargetFrames=1800 }
}

function Get-SourceEncSpec([string]$CodecKey, [string]$Pk, [double]$ReqMbps) {
    $brK = [int][math]::Max(500, [math]::Round($ReqMbps * 1000.0))
    $mxK = [int][math]::Round($brK * 1.35)
    $bfK = [int][math]::Round($brK * 2.0)
    $aomMxK = [int][math]::Round($brK * 1.20)
    switch ($CodecKey) {
        'h264'       { return @{ Enc='libx264';    Extra=@('-preset','superfast','-b:v',"${brK}k",'-maxrate',"${mxK}k",'-bufsize',"${bfK}k"); Alt=''; AltExtra=@() } }
        'hevc'       { return @{ Enc='libx265';    Extra=@('-preset','ultrafast','-b:v',"${brK}k",'-maxrate',"${mxK}k",'-bufsize',"${bfK}k"); Alt=''; AltExtra=@() } }
        'vp9'        { return @{ Enc='libvpx-vp9'; Extra=@('-deadline','realtime','-cpu-used','8','-row-mt','1','-tile-columns','2','-b:v',"${brK}k",'-maxrate',"${mxK}k",'-bufsize',"${bfK}k"); Alt=''; AltExtra=@() } }
        'vp8'        { return @{ Enc='libvpx';     Extra=@('-deadline','realtime','-cpu-used','8','-crf','20','-b:v','0'); Alt=''; AltExtra=@() } }
        'mpeg2video' { return @{ Enc='mpeg2video'; Extra=@('-q:v','2'); Alt=''; AltExtra=@() } }
        'mpeg4'      { return @{ Enc='mpeg4';      Extra=@('-q:v','2'); Alt=''; AltExtra=@() } }
        'mpeg1video' { return @{ Enc='mpeg1video'; Extra=@('-q:v','2'); Alt=''; AltExtra=@() } }
        'mjpeg'      { return @{ Enc='mjpeg';      Extra=@('-q:v','3','-strict','-1'); Alt=''; AltExtra=@() } }
        'vvc'        { return @{ Enc='libvvenc';   Extra=@('-preset','0','-b:v','2M'); Alt=''; AltExtra=@() } }
        'av1'        {
            $svt = @('-preset','12','-rc','1','-b:v',"${brK}k",'-svtav1-params','tile-columns=1:tile-rows=1')
            $aom = @('-usage','realtime','-cpu-used','8','-row-mt','1','-tiles','2x2','-b:v',"${brK}k",'-maxrate',"${aomMxK}k",'-bufsize',"${brK}k")
            if ($Pk -notin @('420-8','420-10')) {
                return @{ Enc='libaom-av1'; Extra=$aom; Alt=''; AltExtra=@() }
            }
            return @{ Enc='libsvtav1'; Extra=$svt; Alt='libaom-av1'; AltExtra=$aom }
        }
    }
    return $null
}

function Get-FileVideoInfo([string]$path) {
    $res = @{ PixFmt = $null; Width = 0; Height = 0 }
    if (-not $path -or -not (Test-Path -LiteralPath $path)) { return $res }
    $ffp = Join-Path (Split-Path $FFmpeg -Parent) 'ffprobe.exe'
    if (-not (Test-Path -LiteralPath $ffp)) { return $res }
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

function Test-PixOk([string]$pk, [string]$real) {
    if (-not $real) { return $false }
    switch ($pk) {
        '420-8'  { return @('yuv420p','nv12','yuvj420p') -contains $real }
        '420-10' { return @('yuv420p10le','p010le') -contains $real }
        '422-8'  { return @('yuv422p','yuvj422p','nv16','yuyv422') -contains $real }
        '422-10' { return @('yuv422p10le','p210le','y210le') -contains $real }
        '444-8'  { return @('yuv444p','yuvj444p','vuyx','ayuv') -contains $real }
        '444-10' { return @('yuv444p10le','xv30le','y410','yuv444p10msble') -contains $real }
        '420-12' { return @('yuv420p12le','p012le') -contains $real }
        '422-12' { return @('yuv422p12le','p212le','y212le') -contains $real }
        '444-12' { return @('yuv444p12le','xv36le') -contains $real }
    }
    return $false
}

if ($Codec -eq 'h264' -and $PixKey -match '-12$') { exit 1 }
$brSpec = Get-SourceBitrateSpec $W $H
$reqMbps = [double]$brSpec.TargetMbps
$g = Get-SourceEncSpec $Codec $PixKey $reqMbps
if (-not $g) { exit 1 }
$pix = $PixMap[$PixKey]
if (-not $pix) { $pix = 'yuv420p'; $PixKey = '420-8' }
$ext = if ($Codec -in @('vp8','vp9')) { 'webm' } else { 'mkv' }
$mux = if ($Codec -in @('vp8','vp9')) { 'webm' } else { 'matroska' }
$totalFrames = if ($OutFile -or $brSpec.TargetFrames -le $Frames) { $Frames } else { [int]([math]::Ceiling($brSpec.TargetFrames / [double]$Frames) * $Frames) }
$loopCount = [int]([math]::Max(0, ($totalFrames / [math]::Max(1, $Frames)) - 1))
$file = if ($OutFile) { $OutFile } else { Join-Path $SrcDir ("src_v5_${Codec}_${W}x${H}_${Fps}_${totalFrames}_${PixKey}.$ext") }

if ((Test-Path -LiteralPath $file) -and ((Get-Item -LiteralPath $file).Length -gt 4096)) {
    $vi = Get-FileVideoInfo $file
    if ($vi.PixFmt -and (Test-PixOk $PixKey $vi.PixFmt) -and $vi.Width -eq $W -and $vi.Height -eq $H) { exit 0 }
    Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue
}

$seedFile = if ($loopCount -gt 0) { "$file.seed.$PID.$ext" } else { $file }
$enc = $g.Enc; $extra = @($g.Extra)
$errf = $LogFile
# 在 lavfi 内部显式锁定 format=$pix 并用 trim=end_frame 精确限定帧数, 确保真实位深与色度分辨率进入编码器
$lavfi = "testsrc2=s=${W}x${H}:r=${Fps},format=${pix},noise=alls=6:allf=t:all_seed=42,trim=end_frame=${Frames}"
$doCalib = (-not $OutFile -and $Frames -ge 30 -and $Codec -in @('h264','hevc','vp9','av1') -and $brSpec.TargetMbps -gt 0)
$seedDurSec = $Frames / [double][math]::Max(1, $Fps)

for ($try = 0; $try -lt 2; $try++) {
    Remove-Item -LiteralPath $seedFile, $file, $errf -ErrorAction SilentlyContinue
    $a = @('-hide_banner','-y','-nostdin','-nostats','-f','lavfi',
           '-i',$lavfi,'-frames:v',"$Frames",
           '-pix_fmt',$pix,'-g',"$Frames",'-c:v',$enc) + $extra + @('-f',$mux,$seedFile)
    $pr = Start-Process -FilePath $FFmpeg -ArgumentList (ArgStr $a) -NoNewWindow -Wait -PassThru `
        -RedirectStandardError $errf -RedirectStandardOutput ($errf + '.out')
    $ok = (Test-Path -LiteralPath $seedFile) -and ((Get-Item -LiteralPath $seedFile).Length -gt 2048)
    $real = if ($ok) { Get-FilePixFmt $seedFile } else { $null }
    if ($ok -and (Test-PixOk $PixKey $real)) {
        # 闭环码率校正: 实测码率偏离目标 > ±15% 时按比例校正目标码率重编一遍, 将跨格式偏差收敛至 ±15% 以内
        if ($doCalib) {
            $actualMbps = (((Get-Item -LiteralPath $seedFile).Length) * 8.0) / $seedDurSec / 1000000.0
            if ([math]::Abs($actualMbps - $brSpec.TargetMbps) / $brSpec.TargetMbps -gt 0.15) {
                $calMbps = [math]::Max($brSpec.TargetMbps * 0.35, [math]::Min($brSpec.TargetMbps * 2.2, $reqMbps * ($brSpec.TargetMbps / [math]::Max(0.5, $actualMbps))))
                $calSpec = Get-SourceEncSpec $Codec $PixKey $calMbps
                $calExtra = if ($enc -eq $calSpec.Alt -and $calSpec.AltExtra.Count) { @($calSpec.AltExtra) } else { @($calSpec.Extra) }
                $calSeed = "$seedFile.cal.$ext"
                Remove-Item -LiteralPath $calSeed -ErrorAction SilentlyContinue
                $aCal = @('-hide_banner','-y','-nostdin','-nostats','-f','lavfi',
                          '-i',$lavfi,'-frames:v',"$Frames",
                          '-pix_fmt',$pix,'-g',"$Frames",'-c:v',$enc) + $calExtra + @('-f',$mux,$calSeed)
                $null = Start-Process -FilePath $FFmpeg -ArgumentList (ArgStr $aCal) -NoNewWindow -Wait -PassThru `
                    -RedirectStandardError ($errf + '.cal') -RedirectStandardOutput ($errf + '.out')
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
            $tmpOut = "$file.tmp.$PID.$ext"
            Remove-Item -LiteralPath $tmpOut -ErrorAction SilentlyContinue
            $copyArgs = @('-hide_banner','-y','-nostdin','-nostats','-stream_loop',"$loopCount",'-i',$seedFile,'-c','copy','-f',$mux,$tmpOut)
            $pc = Start-Process -FilePath $FFmpeg -ArgumentList (ArgStr $copyArgs) -NoNewWindow -Wait -PassThru `
                -RedirectStandardError ($errf + '.copy') -RedirectStandardOutput ($errf + '.out')
            Remove-Item -LiteralPath $seedFile, ($errf + '.copy') -ErrorAction SilentlyContinue
            if ((Test-Path -LiteralPath $tmpOut) -and ((Get-Item -LiteralPath $tmpOut).Length -gt 4096)) {
                Move-Item -LiteralPath $tmpOut -Destination $file -Force
                exit 0
            }
            Remove-Item -LiteralPath $tmpOut -ErrorAction SilentlyContinue
            exit 1
        }
        exit 0
    }
    Remove-Item -LiteralPath $seedFile -ErrorAction SilentlyContinue
    if ($try -eq 0 -and $g.Alt -and $enc -ne $g.Alt) {
        $enc = $g.Alt; $extra = @($g.AltExtra)
        continue
    }
    exit 1
}
exit 1
