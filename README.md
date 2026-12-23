# GPU 视频编解码全格式评测工具（.NET 10 · 原生 + FFmpeg 双引擎）

## v2.8.3 测试模式

默认选择「基准测试」和「编解码器测试」。测试方式包括基准测试、多路测试和满载测试。每个项目自行确定视频流数量。

| 模式 | 测量内容 |
| --- | --- |
| 基准测试（默认） | 每个格式分别验证编码和解码支持性，各用一条视频不限速测一轮，只记录格式支持状态和单路稳态 FPS |
| 多路测试 | 每路按 30、60 或 120 FPS 实时输入，查找所有视频均达标的最大并发路数，并记录复测轮的平均功耗 |
| 满载测试 | 可分别勾选编码、解码、同时。自动增加不限速并发，测量稳定吞吐与同一时间段的功耗。同时测试分别显示两个方向的 FPS 和相对单项的保持率 |

基准测试按实际出帧速度调整每批帧数。预热后，标准档至少采样 1.6 秒，精细档至少采样 3 秒，动态分批需连续三次通过稳定性检查。起始帧率持续变化时可重新计时一次。FFmpeg 解码若出现重复的集中出帧，会按完整周期复核。FPS 用有效窗口的总输出帧数除以实际秒数计算。

标准档通常采样至多 10 秒。遇到周期性出帧且预计能测完第二轮片源时，最多延至 16 秒。精细档上限为 20 秒。预算含重新计时前的采样，在进度回报时判定，片源准备、校验、启动和预热另计。标有 † 的 FPS 尚未确认稳定，仅供参考。该格式仍统计为支持，FPS 不参与稳态几何平均。CSV 单列结束原因、排除时长、采样合计和波动，便于复测对照。

测试对象可选「编解码器测试」或「平台整体性能」。后者计入系统内存和平台传输开销。

多路测试根据实时内存、提交余量、专用显存及会话开销调整并发预算。FFmpeg 最高保护上限为解码 128 路、编码 64 路，原生引擎为解码 32 路、编码 16 路。逐路实测并复核最高达标档位。相同编码配置的输出格式及画质预检结果可在同一轮内复用。各测试方式均记录格式降级与格式不符。

单方向测试按实际测试进程识别媒体引擎节点，并在报告中记录占用率来源和确认状态。跨设备对比时请统一测试引擎、测试对象、片源、测速档位及每路帧率，并核对报告中的显卡驱动和功耗来源。“≥”表示路数下限。“*”表示未确认全部同类引擎接近满载。引擎占用可能包含其他进程。详见 [使用说明](使用说明.txt)。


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

## 解码片源与缓存

启动后先针对每块显卡使用常用规格短片验证 FFmpeg 硬件编解码通路，并查询 D3D11/MF 原生能力；随后枚举驱动可见的编解码节点，完成后开放测试选项。节点数量无法确认时显示未知，完整能力仍以实际测项为准。

H.266、VP8、MPEG-2 与现有格式共用测试矩阵。VP8 测试 4:2:0 8-bit，MPEG-2 测试不超过 1080p 的 4:2:0/4:2:2 8-bit，H.266 当前测试 4:2:0 8/10-bit；不适用的规格保留并跳过。H.266 硬件通路使用 FFmpeg/QSV，原生 D3D11/MF 暂未接入。

MJPEG 与其他格式使用相同的测试矩阵和计时流程。当前 MJPEG 测试路径验证 8-bit 4:2:0、4:2:2、4:4:4，10/12-bit 规格保留并标记为已跳过。Intel QSV MJPEG 编码采用固定 JPEG 质量，报告保留实测码率。

H.264 的 12-bit 4:2:0、4:2:2 和 4:4:4 测试片源由随附的 JM 19.0 生成。程序先生成原始 12-bit 视频，再由 JM 编码为 H.264，最后用 FFmpeg 封装并验证。JM 使用 High 4:4:4 Predictive 档次，实际色度采样由 YUVFormat 决定。采用固定 QP 24、I/P 帧结构，实际码率随画面变化。它只用于准备解码片源，不参与硬件编码测速。其他规格沿用原有软编码器。JM 生成耗时和原始 YUV 的临时磁盘占用随分辨率增加，8K 4:4:4 的 45 帧原始文件约 8.96 GB。

本地新生成的正式素材只缓存一个短片段。720p、1080p、4K 保留 60 帧，8K 保留 45 帧。测试前通过流复制展开为 2400、1800、960、360 帧，计时结束后释放临时展开文件。缓存命中时仍需展开。旧版长片源与 samples 目录仍可使用。可在没有其他测试运行时通过“清除”按钮清理旧缓存。不同设备比较时应匹配片源、帧率及测试配置。

正式测试和单格测试开始前，将根据已选测项检查 FFmpeg、ffprobe 的可执行性、版本、编解码组件、画质校验功能及工作目录权限，必要时检查 JM 的 12-bit 素材生成能力。缺少 FFmpeg 组件时可在预检阶段下载安装适配版本。其他依赖检查失败时会暂停测试并提示处理方法，已有数据保留。

未判定测项的交叉验证会核对参考码流、真实软解帧、备用硬件输出及驱动能力记录。Intel 设备可选用系统驱动附带的 oneVPL 动态库，按照目标 DXGI LUID 读取硬件能力，旧驱动或其他厂商设备继续使用原生 D3D11/MF 及 FFmpeg 的实测复核。已确认能力与主测试通路的测速成绩分别记录，复测不会使用其他接口的 FPS 填补原成绩。第三方 oneVPL 2.16.0 构建头文件来自 Intel 的 [libvpl](https://github.com/intel/libvpl/tree/v2.16.0/api/vpl)，随 MIT 许可证保存在 Native 工程内，运行时无需安装额外 SDK。

### 重建 JM（可选）

Release 工作流通过 `src/build-jm.ps1` 校验并构建 JM 19.0，将 JM 可执行文件、配置及版权文本随便携版打包。源码构建时可运行该脚本补齐组件。

随附的 x64 JM 来自 [官方 JM 19.0 源码](https://iphome.hhi.de/suehring/tml/download/jm19.0.zip)，归档 SHA-256 为 5A87EC1B112423748897FB771F249AC6B7CC8A50C3B56350275857346EED9E1F。使用 Visual Studio x64 Native Tools 命令提示符，在解压得到的 JM 根目录执行以下命令。

```bat
cl /nologo /MP4 /O2 /MT /DWIN32 /D_CRT_SECURE_NO_WARNINGS /I lencod\inc /I lcommon\inc lencod\src\*.c lcommon\src\*.c ws2_32.lib /Fe:lencod.exe
```

将 lencod.exe、bin/encoder.cfg 及原始版权和免责声明文本放到 src/GpuCodecCompare.Core/JM。生成与复用测试可用 dotnet run --project src/GpuCodecCompare.Tests -c Release -- --jm 执行，要求 FFmpeg 与 ffprobe 可用。
