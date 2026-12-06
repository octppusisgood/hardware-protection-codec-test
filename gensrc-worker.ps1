# 素材生成子进程 (由 GpuCodecCompare.ps1 的『预生成素材』阶段并行调用)
# 生成的文件名/编码参数与主脚本 New-Source 完全一致:
#   1) lavfi 内显式指定 format=$pix, 保证真实 10/12-bit 位深与 4:2:2/4:4:4 色度采样 (非 8-bit 4:2:0 零填充)
#   2) 跨格式统一受控目标码率 (1080p 15M / 4K 50M / 8K 120M) 与 Tile 并行分片, 消除跨格式/色度 4~10 倍码率失衡
#   3) 短种子编码后直接用 -stream_loop + -c copy 零重编码扩展为连续长流单文件 (src_v4_*), 消除测速时毫秒级高频重开文件损耗
param(
    [string]$Codec  = 'h264',
    [int]$W = 1920,
    [int]$H = 1080,
    [int]$Fps = 30,
    [int]$Frames = 30,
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
    if ($Width -gt 3840 -or $Height -gt 2160) { return @{ Br='120M'; Max='160M'; Buf='240M'; TargetFrames=180 } }
    if ($Width -gt 1920 -or $Height -gt 1080) { return @{ Br='50M';  Max='70M';  Buf='100M'; TargetFrames=360 } }
    if ($Width -le 640  -and $Height -le 384) { return @{ Br='6M';   Max='9M';   Buf='18M';  TargetFrames=0   } }
    return @{ Br='15M'; Max='22M'; Buf='30M'; TargetFrames=600 }
}

function Get-SourceEncSpec([string]$CodecKey, [string]$Pk, [hashtable]$BrSpec) {
    $br = $BrSpec.Br; $mx = $BrSpec.Max; $bf = $BrSpec.Buf
    switch ($CodecKey) {
        'h264' { return @{ Enc='libx264';    Extra=@('-preset','superfast','-b:v',$br,'-maxrate',$mx,'-bufsize',$bf); Alt='' } }
        'hevc' { return @{ Enc='libx265';    Extra=@('-preset','ultrafast','-b:v',$br,'-maxrate',$mx,'-bufsize',$bf); Alt='' } }
        'vp9'  { return @{ Enc='libvpx-vp9'; Extra=@('-deadline','realtime','-cpu-used','8','-row-mt','1','-tile-columns','2','-b:v',$br,'-maxrate',$mx,'-bufsize',$bf); Alt='' } }
        'av1'  {
            $svt = @('-preset','12','-rc','1','-b:v',$br,'-svtav1-params','tile-columns=1:tile-rows=1')
            $aom = @('-cpu-used','8','-row-mt','1','-tiles','2x2','-b:v',$br,'-maxrate',$mx,'-bufsize',$bf)
            if ($Pk -notin @('420-8','420-10')) {
                return @{ Enc='libaom-av1'; Extra=$aom; Alt='' }
            }
            return @{ Enc='libsvtav1'; Extra=$svt; Alt='libaom-av1'; AltExtra=$aom }
        }
    }
    return $null
}

function Get-FilePixFmt([string]$path) {
    if (-not $path -or -not (Test-Path -LiteralPath $path)) { return $null }
    $ffp = Join-Path (Split-Path $FFmpeg -Parent) 'ffprobe.exe'
    if (-not (Test-Path -LiteralPath $ffp)) { return $null }
    try {
        $o = & $ffp -v error -select_streams v:0 -show_entries stream=pix_fmt -of default=nw=1:nk=1 $path 2>$null
        return ([string]($o | Select-Object -First 1)).Trim()
    } catch { return $null }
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
$g = Get-SourceEncSpec $Codec $PixKey $brSpec
if (-not $g) { exit 1 }
$pix = $PixMap[$PixKey]
if (-not $pix) { $pix = 'yuv420p'; $PixKey = '420-8' }
$dur = [math]::Round($Frames / [math]::Max(1, $Fps), 3)
$ext = if ($Codec -eq 'vp9') { 'webm' } else { 'mkv' }
$mux = if ($Codec -eq 'vp9') { 'webm' } else { 'matroska' }
$totalFrames = if ($OutFile -or $brSpec.TargetFrames -le $Frames) { $Frames } else { [int]([math]::Ceiling($brSpec.TargetFrames / [double]$Frames) * $Frames) }
$loopCount = [int]([math]::Max(0, ($totalFrames / [math]::Max(1, $Frames)) - 1))
$file = if ($OutFile) { $OutFile } else { Join-Path $SrcDir ("src_v4_${Codec}_${W}x${H}_${Fps}_${totalFrames}_${PixKey}.$ext") }

if ((Test-Path -LiteralPath $file) -and ((Get-Item -LiteralPath $file).Length -gt 4096)) {
    $r = Get-FilePixFmt $file
    if ($r -and (Test-PixOk $PixKey $r)) { exit 0 }
    Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue
}

$seedFile = if ($loopCount -gt 0) { "$file.seed.$PID.$ext" } else { $file }
$enc = $g.Enc; $extra = @($g.Extra)
$errf = $LogFile
# 在 lavfi 内部显式锁定 format=$pix, 确保真实位深与色度分辨率进入噪点与编码器
$lavfi = "testsrc2=s=${W}x${H}:r=${Fps}:d=${dur},format=${pix},noise=alls=6:allf=t:all_seed=42"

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
