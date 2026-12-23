[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')]
    [string]$Configuration = 'Release',
    [switch]$RunTests
)

$ErrorActionPreference = 'Stop'
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path

# Locate MSBuild for C++20 Native DLL
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = $null
if (Test-Path $vswhere) {
    $msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\amd64\MSBuild.exe" | Select-Object -First 1
}
if (-not $msbuild) {
    $msbuild = Get-ChildItem "C:\Program Files\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\amd64\MSBuild.exe" -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $msbuild) {
    throw "未找到 Visual Studio MSBuild，无法编译 GpuCodecCompare.Native.vcxproj"
}

$jmDir = Join-Path $srcDir 'GpuCodecCompare.Core\JM'
if (-not (Test-Path -LiteralPath (Join-Path $jmDir 'lencod.exe')) -or
    -not (Test-Path -LiteralPath (Join-Path $jmDir 'encoder.cfg'))) {
    & (Join-Path $srcDir 'build-jm.ps1')
    if (-not (Test-Path -LiteralPath (Join-Path $jmDir 'lencod.exe')) -or
        -not (Test-Path -LiteralPath (Join-Path $jmDir 'encoder.cfg'))) {
        throw 'JM 19.0 组件构建不完整。'
    }
}

Write-Host "[1/3] Building C++20 Native Engine (GpuCodecNative.dll)..." -ForegroundColor Cyan
& $msbuild (Join-Path $srcDir "GpuCodecCompare.Native\GpuCodecCompare.Native.vcxproj") /p:Configuration=$Configuration /p:Platform=x64 /p:TrackFileAccess=false /p:BuildStlModules=false /m /nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[2/3] Building .NET 10 Core, WPF App & Tests..." -ForegroundColor Cyan
$appAssets = Join-Path $srcDir "GpuCodecCompare.App\obj\project.assets.json"
$testAssets = Join-Path $srcDir "GpuCodecCompare.Tests\obj\project.assets.json"
if ((Test-Path $appAssets) -and (Test-Path $testAssets)) {
    dotnet build (Join-Path $srcDir "GpuCodecCompare.App\GpuCodecCompare.App.csproj") -c $Configuration --no-restore -nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    dotnet build (Join-Path $srcDir "GpuCodecCompare.Tests\GpuCodecCompare.Tests.csproj") -c $Configuration --no-restore -nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} else {
    dotnet build (Join-Path $srcDir "GpuCodecCompare.App\GpuCodecCompare.App.csproj") -c $Configuration -nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    dotnet build (Join-Path $srcDir "GpuCodecCompare.Tests\GpuCodecCompare.Tests.csproj") -c $Configuration -nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if ($RunTests) {
    Write-Host "[3/3] Running Automated Verification Suite..." -ForegroundColor Cyan
    $testExe = Join-Path $srcDir "GpuCodecCompare.Tests\bin\$Configuration\net10.0-windows\GpuCodecCompare.Tests.exe"
    & $testExe
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$appExe = Join-Path $srcDir "GpuCodecCompare.App\bin\$Configuration\net10.0-windows\GpuCodecCompare.exe"
Write-Host "Build succeeded: $appExe" -ForegroundColor Green
