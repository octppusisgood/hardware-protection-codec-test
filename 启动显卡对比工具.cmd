@echo off
chcp 65001 >nul
set "EXE=%~dp0src\GpuCodecCompare.App\bin\Release\net10.0-windows\GpuCodecCompare.exe"
if not exist "%EXE%" (
    echo 未找到已编译的 GpuCodecCompare.exe，请先在根目录运行 build.ps1 编译项目。
    pause
    exit /b 1
)
start "" "%EXE%"
