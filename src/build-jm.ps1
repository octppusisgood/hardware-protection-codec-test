[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$buildDir = Join-Path $PSScriptRoot 'jm-build'
$archive = Join-Path $buildDir 'jm19.0.zip'
$expectedHash = '5A87EC1B112423748897FB771F249AC6B7CC8A50C3B56350275857346EED9E1F'
$destination = Join-Path $PSScriptRoot 'GpuCodecCompare.Core\JM'

New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
if (-not (Test-Path -LiteralPath $archive) -or (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expectedHash) {
    Invoke-WebRequest -Uri 'https://iphome.hhi.de/suehring/tml/download/jm19.0.zip' -OutFile $archive -TimeoutSec 120
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expectedHash) {
    throw 'JM 19.0 source archive SHA-256 mismatch.'
}

Expand-Archive -LiteralPath $archive -DestinationPath $buildDir -Force
$sourceDir = Join-Path $buildDir 'JM'
$vswhere = Join-Path (${env:ProgramFiles(x86)}) 'Microsoft Visual Studio\Installer\vswhere.exe'
$vsPath = & $vswhere -latest -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1
if (-not $vsPath) { throw 'Visual Studio x64 C++ toolchain is required to build JM.' }
$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path -LiteralPath $vcvars)) { throw "Missing x64 toolchain activation script: $vcvars" }

Push-Location $sourceDir
try {
    $compile = 'call "{0}" && cl /nologo /MP4 /O2 /MT /DWIN32 /D_CRT_SECURE_NO_WARNINGS /I lencod\inc /I lcommon\inc lencod\src\*.c lcommon\src\*.c ws2_32.lib /Fe:lencod.exe' -f $vcvars
    & $env:ComSpec /d /c $compile
    if ($LASTEXITCODE -ne 0) { throw "JM compilation failed ($LASTEXITCODE)." }
}
finally {
    Pop-Location
}
$binary = Join-Path $sourceDir 'lencod.exe'
if (-not (Test-Path -LiteralPath $binary)) { throw 'Missing JM encoder after compilation.' }
New-Item -ItemType Directory -Force -Path $destination | Out-Null
Copy-Item -LiteralPath $binary -Destination (Join-Path $destination 'lencod.exe') -Force
Copy-Item -LiteralPath (Join-Path $sourceDir 'bin\encoder.cfg') -Destination $destination -Force
foreach ($name in @('COPYRIGHT_ISO_IEC.txt', 'COPYRIGHT_ITU.txt', 'disclaimer.txt')) {
    Copy-Item -LiteralPath (Join-Path $sourceDir $name) -Destination $destination -Force
}
Write-Host "JM 19.0 encoder ready: $destination"
