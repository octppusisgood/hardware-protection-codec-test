# GPU 视频编解码对比工具（硬件保护协会编解码测试）

基于 **FFmpeg 8.0 实测** 的 Windows GPU 硬件视频编解码能力与吞吐性能测试工具。每个测试格均真实启动 FFmpeg 进程完成硬件通路核验、像素格式校验、客观画质（PSNR）比对及稳态差值测速，并自动生成 `.xlsx`、`.csv`、自包含 `.html` 报告与帧率/功耗柱状图 PNG。

> 日常使用简明手册见 [使用说明.txt](使用说明.txt)，变更摘要见 [版本说明.txt](版本说明.txt)，驱动功耗接口第三方声明见 [POWER-THIRD-PARTY-NOTICES.txt](POWER-THIRD-PARTY-NOTICES.txt)。

---

## 1. 环境要求与技术栈

| 项目 | 说明 |
|---|---|
| 操作系统 | Windows 10 / 11（64 位） |
| 运行时 | 系统自带 Windows PowerShell 5.1+ 与 WinForms |
| 功耗模块编译 | 系统自带 .NET Framework 4.x `csc.exe`（无需额外安装 SDK） |
| 编解码引擎 | **FFmpeg 8.0**（`ffmpeg.exe` + `ffprobe.exe`；请勿替换为不兼容的 9.x git 版本） |
| 功耗与显卡接口 | 内置只读驱动接口：NVIDIA NVML / Intel IGCL / AMD ADL2 / DXGI + D3DKMT |
| 报告生成 | 零外部依赖，内置 OpenXML `.xlsx`、`.csv`、`.html` 及 WinForms Charting PNG |

---

## 2. 快速开始（从干净仓库构建与运行）

### 2.1 克隆仓库并构建 `GpuPowerReader.dll`

`GpuPowerReader.dll` 为可复现编译产物，不包含在 Git 源码仓库中。克隆后在项目根目录执行：

```powershell
git clone https://github.com/octppusisgood/hardware-protection-codec-test.git
cd hardware-protection-codec-test
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

`build.ps1` 会自动完成：
1. 校验全部 `.ps1` 脚本的 **UTF-8 BOM** 与 PowerShell 语法树（AST）；
2. 调用系统内置 `.NET Framework 4.x` `csc.exe` 将 `GpuPowerReader.cs` 编译为 `GpuPowerReader.dll` 并验证类型加载。

### 2.2 获取 FFmpeg 8.0

由于 `ffmpeg.exe` / `ffprobe.exe` 单个体积超过 GitHub 100 MB 文件上限，未纳入 Git 源码库。获取方式（任选其一）：

1. **手动放置（推荐）**：从 [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) 或 [BtbN FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds/releases) 下载 Windows 64-bit **FFmpeg 8.0** 发行包，将 `ffmpeg.exe` 与 `ffprobe.exe` 放入本仓库根目录（或 `ffmpeg\bin\` 目录）。
2. **首次运行自动下载**：缺少 `ffmpeg.exe` 或配套的 `ffprobe.exe` 时，图形界面会在程序主窗口显示“准备运行组件”页面并自动下载。页面显示组件用途、下载文件、来源、已下载/总大小与百分比；服务器不提供总大小时显示已下载大小和动态进度条。下载后自动校验、解压并在同一窗口进入测试界面；失败可点“重新下载”，也可取消并退出。固定获取 FFmpeg 8.0 完整版（约 210 MB），保存到 `ffmpeg\bin\`，后续启动直接复用。可通过环境变量 `AUTO_FFMPEG_URL`（分号分隔多个镜像 URL）指定同一个 ZIP 的镜像，文件仍须通过固定 SHA256 校验。
3. **命令行指定路径**：运行时传入 `-FFmpeg "C:\path\to\ffmpeg.exe"`。

### 2.3 启动程序

- **图形界面**：双击 `启动显卡对比工具.cmd` 或 `硬件保护协会编解码测试.exe`（均为薄启动器，直接调用同目录 `GpuCodecCompare.ps1`）。
- **命令行自检 / 自动化跑分**：

```powershell
# 诊断各显卡驱动功耗与接口可用性
powershell -NoProfile -ExecutionPolicy Bypass -File .\GpuCodecCompare.ps1 -PowerProbe

# 界面布局溢出/截断自检
powershell -NoProfile -ExecutionPolicy Bypass -STA -File .\GpuCodecCompare.ps1 -LayoutCheck

# 单卡命令行跑分示例（Intel / NVIDIA / AMD / CPU 软件对照）
powershell -NoProfile -ExecutionPolicy Bypass -STA -File .\GpuCodecCompare.ps1 `
  -SelfTestSolo -SelfTestSoloTarget nv -SoloResList 1080p,4K -SoloComboList 420-8,420-10
```

---

## 3. 目录结构

```text
hardware-protection-codec-test/
├── .github/workflows/ci.yml        Windows CI：编译 GpuPowerReader.dll 与脚本语法检查
├── build.ps1                       本地一键构建 GpuPowerReader.dll 与脚本校验
├── GpuCodecCompare.ps1             主程序（WinForms GUI + CLI 跑分引擎 + 报告/图表生成）
├── Download-FFmpeg.ps1             主窗口内的组件下载准备页、真实进度与安装校验
├── gensrc-worker.ps1               多进程并行解码素材生成脚本（src_v4 标准连续流）
├── GpuPowerReader.cs               三家驱动只读功耗 + DXGI/D3DKMT 显卡枚举模块源码
├── 硬件保护协会编解码测试.exe       6 KB .NET 薄启动器（无源码，直接拉起同目录 .ps1）
├── 启动显卡对比工具.cmd             批处理启动入口
├── POWER-THIRD-PARTY-NOTICES.txt   NVML / IGCL / ADL 第三方接口声明
├── README.md / 使用说明.txt / 版本说明.txt
└── (本地忽略，不入库)
    ├── GpuPowerReader.dll          由 build.ps1 编译生成
    ├── ffmpeg.exe / ffprobe.exe    FFmpeg 8.0 外部依赖
    └── results/                    本地跑分结果输出目录
```

---

## 4. 测试逻辑与核心机制

### 4.1 稳态差值测速与串行防重入队列
- 支持三档测速：**快速体检**（仅测支持性）、**标准跑分**（稳态 2 秒/格）、**精准跑分**（稳态 5 秒/格）。
- 剔除进程冷启动、D3D11/CUDA 初始化及种子帧上传预热期，按稳态窗口差值计算真实 **FPS**、**2 秒折算帧数** 与 **像素吞吐率（MPix/s）**，并在报表汇总行业标准 **几何平均帧率（GeoMean FPS）**。
- 队列调度带重入互斥锁，跑分期间自动暂停后台性能计数器轮询并抑制系统自动休眠。

### 4.2 硬件解码核验与标准素材（`src_v4`）
- **标准连续流素材**：`gensrc-worker.ps1` / `New-Source` 在 `lavfi` 内显式注入真实目标位深与色度采样（`testsrc2 + format=<pix> + 固定种子动态噪点`），统一目标码率（1080p `15M` / 4K `50M` / 8K `120M`）并零重编码扩展为 600/360/180 帧单文件缓存于 `%TEMP%\gpu-codec-compare\src`（支持 `samples\` 共享复用）。
- **防静默软解与画质核验**：先以 640×360（8 帧）微型样本预筛硬件能力，结合 `Output #0` 硬件表面格式核验与硬解 vs 参考软解 **PSNR 比对**（`< 28 dB` 拦截花屏/绿屏假支持），杜绝不支持规格静默回退 CPU 软解。

### 4.3 编码喂帧与实测码率/画质
- **纯显卡性能模式**：原生全分辨率动态噪点种子帧上传并驻留显存循环（`hwupload,loop` 零拷贝，受限表面自动回退内存环 `ramloop`），消除 CPU 喂帧瓶颈。
- **平台综合性能模式**：全分辨率动态噪点实时 CPU 喂帧 + 解码回传内存。
- **双阶段核验**：编码前先产出 8 帧实测码流，经 `ffprobe` 校验真实输出 `pix_fmt`（拒绝静默降位深/降色度）并计算客观 **PSNR (dB)**；正式测速输出至内核空设备容器封装（`NUL`），零写盘同时统计 **实测码率 (Mbps)**。

### 4.4 各厂商硬件路径与多卡绑定

| 厂商 | 解码路径 | 编码路径 | 多卡精确绑定 |
|---|---|---|---|
| NVIDIA | 现代 NVDEC（`-hwaccel cuda`，异常自动回退 `*_cuvid`） | `h264_nvenc` `hevc_nvenc` `av1_nvenc` | 按 PCI 总线匹配 `nvidia-smi` 索引（`-init_hw_device cuda=cu:N` / `-gpu N`） |
| Intel | `h264_qsv` `hevc_qsv` `vp9_qsv` `av1_qsv` | `h264_qsv` `hevc_qsv` `vp9_qsv` `av1_qsv` | 按 PCI 位置匹配 DXGI 序号派生 `d3d11va=d3d:N` → `qsv=hw@d3d` |
| AMD | 优先 AMF（`h264/hevc/vp9/av1_amf`），回退 D3D11VA | `h264_amf` `hevc_amf` `av1_amf` | 按 DXGI 序号绑定（或 `-D3dAdapter N` 覆盖） |
| CPU 软件 | FFmpeg 内置软件解码器（AV1 走 `libdav1d`） | `libx264` `libx265` `libvpx-vp9` `libsvtav1`（4:2:2/4:4:4 自动切换 `libaom-av1`） | — |

- 显卡枚举除 WMI / PnP 外内置 **DXGI + D3DKMT** 底层兜底，自动过滤虚拟/串流间接显示适配器（IDD），兼容精简版无 WMI 系统。

---

## 5. 测试矩阵与 CLI 参数

- **默认矩阵**：`H.264 / HEVC / VP9 / AV1` × `1080p / 4K / 8K` × `4:2:0 / 4:2:2 / 4:4:4` × `8-bit / 10-bit`（可选 `12-bit`），解码 + 编码默认 144 项（含 12-bit 为 216 项）。
- **官方对照表**：内置 NVIDIA 多代际官方矩阵（Blackwell / Ada / Ampere / Turing / Pascal / Maxwell 等，含 H.264 4096 分辨率硬上限校核），仅作对照展示、不参与判定。

常用 CLI 参数：

```text
-FFmpeg <path>             指定 ffmpeg.exe 路径（默认：程序目录 → PATH → 自动下载）
-PowerProbe                连续读取各显卡功耗 5 次并输出来源/原因，不跑编解码
-SelfTestSolo              单卡全格式 CLI 跑分（不显示 GUI 窗口）
-SelfTestSoloTarget <key>  目标对象：nv / intel / amd / meta / other / sw / <具体 key>
-SoloCodecs <list>         格式列表（默认 h264,hevc,vp9,av1；支持 mpeg2/vp8/mjpeg/vc1/vvc）
-SoloComboList <list>      位深/色度覆盖（如 420-8,420-10,422-8,444-10）
-SoloResList <list>        分辨率覆盖（1080p,4K,8K）
-SoloW / -SoloH            指定单档分辨率（>0 时仅测该分辨率）
-SoloFps / -SoloFrames     帧率 / 种子帧参数（默认 30 / 60）
-SoloQuality <Q>           编码质量参数（默认 23，与 GUI 对齐）
-SoloPresetArg <p>         编码预设档位 p1 / p4 / p5 / p7（默认 p4）
-LayoutCheck               界面布局溢出与文字截断自检
-D3dAdapter <N>            显式指定 D3D11VA DXGI 适配器序号
```

---

## 6. 功耗采样说明

- **读取接口**：NVIDIA NVML `nvmlDeviceGetPowerUsage`、Intel IGCL `ctlPowerTelemetryGet`、AMD ADL2 PMLog / Overdrive6（纯只读接口，无需 HWiNFO / GPU-Z）。
- **静置待机基线与稳态对齐**：在预筛与多路 CPU 素材预生成前静置采集 5 次取中位数作为待机基线；每格测试在锁定稳态窗口（跳过种子帧上传期）后采集功耗，如实计算带符号净增功耗。
- **平台差异标注**：Intel 独显标注 `Intel IGCL · 整卡`，核显标注 `Intel IGCL · 核显芯片/共享封装域`；对酷睿 Ultra 等独立 SoC 媒体引擎平台自动检测并提示 `N/A: 核显媒体引擎位于独立 SoC 模块，IGCL 芯片计数器不含编解码功耗`，避免输出休眠 3D 核心的虚假微瓦数。

---

## 7. 开发与维护注意事项

1. **脚本编码**：所有 `.ps1` 文件必须保留 **UTF-8 BOM**（`0xEF,0xBB,0xBF`）与 CRLF 换行，否则 Windows PowerShell 5.1 会错误解析中文字符串（已通过 `.editorconfig`、`.gitattributes` 和 `build.ps1` / CI 强制保障）。
2. **目录权限**：请勿放置于 `Program Files` 等只读目录（报告输出到同目录 `results\`）。
3. **FFmpeg 版本**：推荐使用 FFmpeg 8.0 发行版；不要随意替换为 9.x git master。

---

## 8. 移植到 macOS 的对照参考

| Windows 版 | macOS 对应方案 |
|---|---|
| WinForms + PowerShell | tkinter + Python 3 |
| FFmpeg 8.0 (`ffmpeg.exe`) | Homebrew `brew install ffmpeg` |
| NVDEC/NVENC / Intel QSV / AMD AMF / D3D11VA | VideoToolbox（`h264/hevc/vp9/av1_videotoolbox`） |
| WMI / DXGI / nvidia-smi | `system_profiler SPDisplaysDataType -json` + `sysctl machdep.cpu.brand_string` |
| 驱动只读功耗接口 | macOS 无通用非 root 功耗 API，可省略 |
| 手写 OpenXML `.xlsx` | 同理可用 Python `zipfile` + XML 或直接导出 CSV / HTML |
