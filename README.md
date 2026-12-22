# GPU 视频编解码全格式评测工具（.NET 10 · 原生 + FFmpeg 双引擎）

## v2.8.0 测试模式

| 模式 | 测量内容 |
| --- | --- |
| 最优性能 | 逐路验证 30/60 FPS 达标路数，独立测量稳定总吞吐和同期功耗 |
| 极限压力 | 提高并发负载，持续测量至少 30 秒并等待稳定 |
| 单流硬件性能 | 优先使用显存零拷贝，减少视频帧传输开销 |
| 单流平台性能 | 包含编码时从内存供帧或解码后回传内存的开销 |

“≥”表示路数下限。“*”表示未确认全部同类引擎接近满载。引擎占用可能包含其他进程。详见 [使用说明](使用说明.txt)。


基于 **.NET 10 WPF + C++20 Windows 原生编解码引擎（D3D11 Video + Media Foundation 硬件 MFT）+ FFmpeg 引擎** 的 Windows GPU 视频编解码能力与吞吐性能评测工具。

支持一键切换 **Windows 原生驱动引擎**（贴近 Premiere Pro / DaVinci Resolve / 剪映底层硬件接口调用）与 **FFmpeg 引擎**（支持 NVIDIA / Intel / AMD 全规格与 CPU 软件参考对比），覆盖 `720p / 1080p / 4K / 8K` 分辨率、`4:2:0 / 4:2:2 / 4:4:4` 色度与 `8-bit / 10-bit / 12-bit` 位深，全格自动完成硬件通路校验、像素格式校验、客观画质（PSNR）核验及稳态差值测速，并导出 **1 份 `.csv` 原始数据** 与 **1 份内嵌合并总览大图（矩阵 + 吞吐 + 功耗）的 `.html` 网页报告**。

> 简明使用说明见 [使用说明.txt](使用说明.txt)，版本变更见 [版本说明.txt](版本说明.txt)，驱动功耗接口声明见 [POWER-THIRD-PARTY-NOTICES.txt](POWER-THIRD-PARTY-NOTICES.txt)。

---

## 1. 核心特性

- **双引擎一键切换**：
  - **Windows 原生引擎 (`GpuCodecNative.dll`)**：纯 C++20 直接对接 `ID3D11VideoDevice`、`IMFDXGIDeviceManager`、`IMFSourceReader` 与同步/异步 Media Foundation 硬件编码器 MFT（显存 `ID3D11Texture2D` 零拷贝喂帧与硬解零拷回，按 DXGI Adapter LUID 精确锁卡，Fail-Closed 拦截静默软解回退）。
  - **FFmpeg 引擎**：支持 NVIDIA NVDEC/NVENC、Intel QSV（显式绑定目标 DXGI 设备）、AMD D3D11VA 解码 + AMF 编码（含 `av1_amf` CQP 10-bit 修复与 `nv12/p010le` 原生输入）及 CPU 软件对照。
- **毫秒级原生驱动能力探针**：无需跑分即可直接读取当前 GPU 的 D3D11 Video 解码 Profile（含 `HEVC_VLD_MAIN10_422` / `HEVC_VLD_MAIN10_444` / `AV1_VLD_PROFILE0..2`）与 Media Foundation 硬件编码 MFT 支持列表。
- **全格式二维矩阵交互**：启动即展示完整二维矩阵（格式 × 分辨率 × 色度 × 位深），支持深浅色主题切换、**点击任意单格单独测试/重测**、实时功耗与编解码引擎占用监控。
- **严谨画质与吞吐统计**：
  - 解码与编码均支持客观 **PSNR (dB)** 校验（`99.9 dB` 表示与参考无损一致）；
  - 无幸存者偏差的分层汇总（基础必测集 GeoMean FPS + 全矩阵有效加权带宽 MB/s + 分分辨率分档统计）；
  - 零外部 NuGet 依赖，内置只读功耗接口（NVIDIA NVML / Intel IGCL / AMD ADL2）。

---

## 2. 环境要求与快速构建

### 环境要求
- **操作系统**：Windows 10 / 11（64 位）
- **开发/编译环境**：.NET 10 SDK + Visual Studio 2022/2026（含 C++ 桌面开发工具与 Windows 10/11 SDK）
- **可选依赖**：FFmpeg 8.0+（`ffmpeg.exe` + `ffprobe.exe`，放置于程序目录、仓库目录或系统 `PATH` 中，用于 FFmpeg 引擎跑分、测试源生成及客观 PSNR 校验）

### 一键编译与自检

```powershell
git clone https://github.com/octppusisgood/hardware-protection-codec-test.git
cd hardware-protection-codec-test
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release -RunTests
```

或者直接用 Visual Studio 打开 [src/GpuCodecCompare.sln](src/GpuCodecCompare.sln) 按 **F5** 运行。

### 启动程序
- 双击 `启动显卡对比工具.cmd`，或直接运行：
  `src\GpuCodecCompare.App\bin\Release\net10.0-windows\GpuCodecCompare.exe`
- 命令行全量跑分（示例）：

```powershell
# 运行 Windows 原生引擎 144 格全量测试并导出报告
.\src\GpuCodecCompare.Tests\bin\Release\net10.0-windows\GpuCodecCompare.Tests.exe --run native .\results

# 运行 FFmpeg 引擎 144 格全量测试并导出报告
.\src\GpuCodecCompare.Tests\bin\Release\net10.0-windows\GpuCodecCompare.Tests.exe --run ffmpeg .\results
```

---

## 3. 目录结构

```text
hardware-protection-codec-test/
├── .github/workflows/ci.yml              Windows CI（.NET 10 + MSVC x64 自动编译与测试）
├── build.ps1                             一键构建入口
├── 启动显卡对比工具.cmd                   快速启动已编译的 WPF 主程序
├── POWER-THIRD-PARTY-NOTICES.txt         NVML / IGCL / ADL 第三方接口声明
├── README.md / 使用说明.txt / 版本说明.txt
└── src/
    ├── GpuCodecCompare.sln               Visual Studio 解决方案
    ├── build-dotnet.ps1                  C++20 Native + .NET 10 构建脚本
    ├── GpuCodecCompare.Native/           C++20 Windows 原生 D3D11 Video + MF 硬件 MFT DLL
    ├── GpuCodecCompare.Core/             .NET 10 核心库（双引擎、GPU发现、功耗遥测、报告导出）
    ├── GpuCodecCompare.App/              .NET 10 WPF 桌面界面（深浅主题、二维矩阵、单格重测）
    └── GpuCodecCompare.Tests/            自动化校验与 CLI 全量跑分入口
```

---

## 4. 功耗采样说明

- **只读驱动接口**：NVIDIA NVML、Intel IGCL、AMD ADL2（无需 HWiNFO / GPU-Z）。
- **SoC 核显媒体引擎识别**：对 Intel Core Ultra 等媒体引擎位于独立 SoC 模块的平台自动屏蔽无效的 3D 核心功耗读数，报告中自动隐藏空白功耗列与空白功耗图。
