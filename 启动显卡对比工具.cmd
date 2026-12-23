@echo off
chcp 65001 >nul
set "EXE=%~dp0src\GpuCodecCompare.App\bin\Release\net10.0-windows\GpuCodecCompare.exe"
if not exist "%EXE%" (
    echo 请先在项目根目录运行 build.ps1 编译项目。
    pause
    exit /b 1
)
start "" "%EXE%"
