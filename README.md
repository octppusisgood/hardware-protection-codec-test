# GPU 视频编解码对比工具 · Windows 版 README

基于 **ffmpeg 8.0 实测** 的 GPU 视频编解码能力/性能对比工具。
每一个测试格都真实跑一次 ffmpeg,用 **2 秒编解码窗口内处理的帧数** 判断是否支持并测量 FPS,
不靠官方规格表推断(官方表仅作对照显示)。

> 面向开发者的说明文档(含移植到 macOS 的对照参考)。日常使用见同目录 `使用说明.txt`。

---

## 1. 技术栈与依赖

| 项 | 说明 |
|---|---|
| 运行环境 | Windows 10/11,PowerShell 5.1+(自带) |
| UI | PowerShell + WinForms(WinForms 程序集在 PS 5.1 直接可用) |
| 引擎 | ffmpeg 8.0(自带 `ffmpeg.exe` / `ffprobe.exe`,固定版本,勿替换) |
| 报告 | 手写 OpenXML xlsx(零依赖,`System.IO.Compression` 打包 zip) |
| 功耗采样 | 内置驱动接口：NVIDIA NVML / Intel IGCL / AMD ADL；无需另开监控软件 |

## 2. 目录结构

```
GPU视频编解码对比工具-便携版-20261104-1601\
├── 硬件保护协会编解码测试.exe            PS2EXE 打包(内嵌脚本副本, 改动后需重打包)
├── GpuCodecCompare.ps1            主程序 (GUI + CLI, 2417+ 行)
├── gensrc-worker.ps1              素材预生成子进程(并行生成解码样本)
├── GpuPowerReader.dll / .cs       内置三家驱动功耗读取模块及源码
├── ffmpeg.exe / ffprobe.exe       ffmpeg 8.0 固定版本
├── results\                       跑分结果输出目录
├── 启动显卡对比工具.cmd           直跑 .ps1 的入口(脚本改动后用这个测)
└── 使用说明.txt / README.md
```

> **重要**:`硬件保护协会编解码测试.exe` 内嵌脚本已与当前 `GpuCodecCompare.ps1` 同步。
> 修改 `.ps1` 后必须用 `启动显卡对比工具.cmd` 启动才生效;要更新 exe 需用 PS2EXE 重打包。

## 3. 架构总览

```
启动
 ├─ 定位 ffmpeg: 程序目录 ffmpeg.exe → 参数 -FFmpeg → PATH
 ├─ GPU 自检: NVIDIA=nvidia-smi; Intel=WMI/PnP 取型号 + ffmpeg -init_hw_device qsv 功能探测
 │            AMD=PNP 设备名; 代际识别(Get-NvArch)用于官方对照表
 └─ 构建 144 格骨架 (全部『未测』)
用户勾选目标 → 开始跑分
 ├─ 预生成解码素材 (gensrc-worker.ps1 并行, CPU 全速, 缓存 %TEMP%\gpu-codec-compare\src)
 ├─ 串行跑每一格: 构造 ffmpeg 参数 → 启动 → 2 秒窗口轮询 → 判支持/测 FPS
 └─ 写结果矩阵 (绿=支持+帧数, 红=不支持+悬停原因) → 导出 xlsx/csv + 图表 PNG
```

## 4. 核心机制(移植时重点)

### 4.1 2 秒编解码窗口(判支持 + 测速)

每格一次 ffmpeg 进程,判定循环(约 25ms 轮询一次):

- **自然退出** → 失败(该解码器/编码器不可用),立即结束不等窗口;
- **首帧出现** → 开始 2 秒计时,窗口内持续写 `-progress` 文件的 `frame=N` 累加;
- **2 秒到** → 强杀进程,判**支持**,`FPS ≈ 窗口内帧数 / 2`;
- **90 秒无首帧** → 强杀,判失败(初始化卡死);
- **首帧前 stderr 出现致命错误** → 强杀,判失败,错误文本作为悬停原因。

### 4.2 错误判定 `Get-ErrReason`

stderr 文本按行扫描,先过滤**良性警告**(含 `automatically disabled`、`Using hardware` 等,不判死),
再匹配致命模式(`error` / `failed` / `not found` / `does not support` / `cannot` 等)。
这个过滤很重要:例如 `h264_amf` 编码器初始化时会打印 "automatically disabled" 警告,
不过滤会误杀本可用的编码器。

2026-12-03 修复：`Incompatible pixel format … auto-selecting format …` 是 FFmpeg 自动转换像素存储格式的提示，不再作为致命错误提前终止测试。例如 yuv420p → nv12、yuv420p10le → p010le 不改变位深/色度；真正的位深或色度降级仍由编码输出的 ffprobe 校验判为不支持。同时修复首次点击单格编码时预设/质量未初始化、传入空 preset 导致编码失败的问题，单格默认使用 p4 / CQ23。便携版 EXE 已同步重新打包。

### 4.3 素材生成 `New-Source`(解码测试用)

- 按 **(codec, 分辨率, 位深色度)** 三个维度生成样本,文件名含全部维度;
- 样本 = `testsrc2` + 软件编码器(libx264/libx265/libsvtav1/libvpx-vp9…);
- 非 4:2:0 8-bit 优先用备用编码器(如 AV1 的 4:2:2/4:4:4 只有 libaom 能出);
- **缓存复用**:存在且 >4096 字节 → 用 ffprobe 校验 pix_fmt,通过才复用;
- 预生成阶段并行(最多 6 路),跑分阶段单格现场补缺。

### 4.4 编码测试输入

编码测试直接用 **lavfi 无限源** `testsrc2=s=WxH:r=fps`(不生成文件),
同样由 2 秒窗口控制时长,编码器跑满窗口。

## 5. 测试矩阵

### 5.1 GUI 可选测试矩阵

在“开始跑分”左侧按三组复选框选择测试规格：

| 维度 | 可多选项目 |
|---|---|
| 分辨率 | 1080p / 4K / 8K |
| 位深 | 8-bit / 10-bit / 12-bit |
| 色度 | 420 / 422 / 444，即4:2:0 / 4:2:2 / 4:4:4 |

程序只测试三组选项的所有勾选组合，四种格式（H.264、HEVC、VP9、AV1）的解码和编码分别计数。比如勾选1080p、8-bit、420和422，会显示两列规格，共测试16项，最多需要8个解码素材。

默认仍勾选三档分辨率、8/10-bit和三档色度，共144项；加入12-bit并全部勾选后为216项。每组至少勾选一项，缺选时不允许开始。切换选项会立即重建表格，窗口和列宽随数量调整，列较多时可横向滚动。测试、预生成和功耗测量期间选项会锁定。

预生成素材、测试队列、表格、报告和图表均使用同一组选项。12-bit素材会校验实际位深，不接受降为10-bit的结果。自带libx264无法生成12-bit H.264样本，对应解码格子会标为无法测试并说明素材生成器限制；各显卡是否支持12-bit仍由有效素材的实际测试决定。

### 5.2 扩展格式

`DecMap` / `EncMap` 里还有 MPEG-1/2/4、VC-1、VP8、MJPEG、VVC(H.266)的条目,
CLI 可用 `-SoloCodecs` 指定。

## 6. 各厂商硬件路径

| 厂商 | 解码器 | 编码器 | 多卡/钉卡 |
|---|---|---|---|
| NVIDIA | `h264_cuvid` `hevc_cuvid` `av1_cuvid` `vp9_cuvid`… | `h264_nvenc` `hevc_nvenc` `av1_nvenc` | `nvidia-smi` 索引 → `-gpu N` |
| Intel | `h264_qsv` `hevc_qsv` `av1_qsv` `vp9_qsv`… | `h264_qsv` `hevc_qsv` `av1_qsv` `vp9_qsv` | 无(单设备) |
| AMD | 优先 **AMF**:`h264_amf` `hevc_amf` `av1_amf` `vp9_amf`(直连 AMD 设备);无 AMF 的格式(MPEG2/MJPEG/VC1/VP8/VVC)与"其他厂商"走 **D3D11VA** | `h264_amf` `hevc_amf` `av1_amf` | D3D11VA 按 PCI 厂商 ID 过滤(`d3d11va=d3d:vendor=0x1002`…)或 `-D3dAdapter N` 钉 DXGI 序号 |
| 软件 | ffmpeg 内置解码器 | `libx264` `libx265` `libsvtav1` `libvpx-vp9`… | — |

关键设计:
- **AMF 路径**解决多显卡机 D3D11 默认绑定当前显示适配器的问题(会把别家卡的解码能力测成目标卡的);
- 编码质量:NVENC `-rc vbr -cq Q -b:v 0`;AMF `-rc cqp -qp_i/Q/P Q -quality <预设>`;
  Intel QSV `-global_quality Q`;软件 `-crf Q` / VP9 `-deadline realtime -cpu-used 8`。

## 7. 官方能力对照表(仅显示,不参与判定)

内置 NVIDIA Video Encode/Decode Support Matrix(按代际 Blackwell/Ada/Ampere/Turing/Volta/Pascal…),
启动时按检测到的显卡代际选表,悬停格子显示官方标称。识别不出代际时该列留空(`—`),
不再硬套别的代际的表。型号级例外(MX150/GT 1030 等无 NVENC/NVDEC)有单独覆盖。

## 8. CLI 参数(顶部 param 块)

```
-FFmpeg <path>             指定 ffmpeg 路径(缺省自动定位: 程序目录 → PATH)
-PowerProbe                读取各显卡功耗5次并输出来源/失败原因，不跑编解码
-SelfTestSolo              单卡全格式 CLI 跑分(不弹 GUI)
-SelfTestSoloTarget <key>  目标: nv / intel / amd / meta / other / sw / <具体key>
-SoloCodecs <列表>         格式列表(默认 h264,hevc,vp9,av1)
-SoloComboList <列表>      位深/色度组合覆盖(如 420-8,420-10)
-SoloResList <列表>        分辨率覆盖(1080p/4K/8K)
-SoloW / -SoloH            显式分辨率(>0 时只测这一档, headless 快速验证)
-SoloFps / -SoloFrames    样本帧率/帧数(默认 30/60 = 2 秒内容)
-SoloQuality <Q>           质量(默认 23; 0-51 语义)
-SoloPresetArg <p>         预设档位 p1/p4/p5/p7(默认 p4)
-BaseDir <path>            exe 所在目录(打包启动器传入)
-LayoutCheck               界面布局自检(溢出/文字截断)
-D3dAdapter <N>            D3D11VA 钉 DXGI 适配器序号(默认按厂商 ID 自动)
```

例:

```
powershell -NoProfile -ExecutionPolicy Bypass -File .\GpuCodecCompare.ps1 -SelfTestSolo -SelfTestSoloTarget nv -SoloW 1920 -SoloH 1080 -SoloFrames 300 -SoloPresetArg p4 -SoloQuality 23
```

## 9. 结果输出

- 写 `results\<显卡>-solo-<时间戳>\`:`*.xlsx` / `*.csv` + 4 张图表 PNG;
- 报告首页 = 解码/编码能力总览表(格式 × 分辨率 × 位深色度 的支持对照),
  表下为测试信息与解码/编码总帧数;
- 矩阵单元格:绿 = 支持(显示 2 秒窗口帧数),红 = 不支持,灰 = 未测。

## 10. 功耗采样

新版功耗采样直接调用已安装显卡驱动提供的只读接口，不启动 nvidia-smi、xpu-smi，也不要求打开 HWiNFO 或 GPU-Z。显卡型号探测仍沿用原有方式。

| 厂商 | 内置读取接口 | 功耗口径 |
|---|---|---|
| NVIDIA | NVML `nvmlDeviceGetPowerUsage` | GPU及相关电路，由驱动报告；毫瓦换算成瓦 |
| Intel | IGCL `ctlPowerTelemetryGet` | 优先整卡能量计数器，否则GPU芯片；相邻两次能量差/时间差得到瓦 |
| AMD | ADL2 PMLog，回退 Overdrive6 | 优先整卡，再GPU芯片；Overdrive6按其固定点单位换算 |

- 将 `GpuPowerReader.dll` 与程序放在同一目录，拷贝便携版时请一并携带。源码在 `GpuPowerReader.cs`；无需安装新的运行环境。
- 默认勾选“采样功耗”。点击支持的格子可采样约10秒，显示平均值、采样峰值和读取来源。
- 测试表格悬停提示及导出报告会记录功耗来源，避免将芯片功耗当作整卡功耗。
- 多卡优先按PCI总线/设备/功能号匹配；缺少位置信息且型号重复时不猜测目标卡。
- Intel首次读取需要建立能量计数器基线；驱动未公开功耗传感器、接口缺失或权限不足时显示N/A及原因。
- NVIDIA部分型号报告的是约1秒平均功率，因此“采样峰值”不代表电气瞬时尖峰。
- 命令行诊断：`powershell -NoProfile -ExecutionPolicy Bypass -File .\GpuCodecCompare.ps1 -PowerProbe`，连续读取各显卡5次，不运行编解码测试。
- 接口及许可信息见 `POWER-THIRD-PARTY-NOTICES.txt`。

## 10.1 清除素材缓存

点击工具栏中“导出报告”右侧的“清除素材”，可查看当前素材数量和占用空间，确认后清理预生成的解码视频缓存。

测试、素材生成或功耗测量期间不能清理。清理会保留已有测试结果与导出报告；被占用而无法删除的文件会单独计数提示。清理后，下次解码测试将重新生成所需素材，耗时较长的8K AV1素材也需要重做。

## 11. 已知注意点

- `.ps1` 必须带 **UTF-8 BOM**,否则 PowerShell 5.1 下中文注释/字符串乱码;
- `硬件保护协会编解码测试.exe` 修改源码后，可先用 `启动显卡对比工具.cmd`;
- 远程会话(GameViewer 等):AMD 核显可能不在 D3D11/DXGI 枚举里,vendor 过滤无效 →
  此时走 AMF 路径不受影响,这正是解码优先用 AMF 的原因;
- 不要放 Program Files 等只读目录(结果要写回本目录);
- ffmpeg 8.0 固定版本,勿替换(9.x 需要驱动 ≥ 610,老卡直接失败)。

## 12. 移植到 macOS 的对照参考

| Windows 版 | macOS 版对应 |
|---|---|
| WinForms + PowerShell | tkinter + Python 3(macOS 自带 Python3,零依赖) |
| ffmpeg.exe 8.0 自带 | Homebrew `brew install ffmpeg`(含 videotoolbox / libx264 / libx265 / libsvtav1 / libvpx) |
| NVIDIA cuvid / Intel QSV / AMD AMF / D3D11VA | **VideoToolbox**:`h264_videotoolbox` `hevc_videotoolbox` `vp9_videotoolbox` `av1_videotoolbox` |
| nvidia-smi / WMI / PnP 显卡自检 | `system_profiler SPDisplaysDataType -json` + `sysctl machdep.cpu.brand_string`(区分 M1~M4 / Intel) |
| 2 秒窗口判定 / 素材生成缓存 / Get-ErrReason 错误过滤 | 逻辑可**原样移植**(纯 ffmpeg 行为) |
| 编码质量: NVENC -cq / AMF -qp / QSV -global_quality | VideoToolbox `-q:v`(0-100; 0-51 等比映射),无预设档位 |
| 功耗 HWiNFO / nvidia-smi / xpu-smi | **无**(macOS 无通用非 root 功耗 API,省略) |
| xlsx 手写 OpenXML | 同样可手写(zipfile + XML),或直接导 csv |

Apple 平台硬件事实(影响矩阵结果,不是故障):
- M1/M2:无 AV1 硬件解码,无 AV1/VP9 硬件编码;
- M3/M4:有 AV1 硬件解码,仍无 AV1/VP9 硬件编码;
- 全系:H.264/HEVC 硬解硬编、ProRes 硬编(videotoolbox)。

> 本套工具已有一版 macOS 实现(`GPU视频编解码对比工具-mac版-20261105-1635\GpuCodecCompare-mac.py`),
> 可作移植起点。

## 窗口缩放与最大化

支持最大化、还原和拖动边框调整窗口大小。启动时按所选项目自动确定窗口尺寸；用户手动调整后，后续切换选项将保留窗口尺寸。表格、列宽、行高和状态栏随窗口同步布局，缩放不会重建或清除当前测试结果。


实时监控
  * 界面实时显示所选显卡的功耗（W）、解码引擎占用和编码引擎占用（%），后台约每秒采样一次，首次读取需要数秒预热。
  * 勾选一张显卡时显示该卡；只有一张显卡且尚未勾选时自动显示该卡。仅勾 CPU 或选择多张显卡时提示选择一张显卡。
  * 功耗使用内置 NVIDIA NVML / Intel IGCL / AMD ADL 驱动接口，标明整卡或芯片；取消“采样功耗”后关闭功耗读数，占用继续显示。
  * 占用读取 Windows GPU Engine 计数器，按显卡 PCI 地址和 LUID 匹配；合计同一引擎上所有进程的占用，显示同类中最忙的引擎。
  * 缺少独立编码或解码计数器时显示 N/A，鼠标悬停查看原因；只提供共享编解码计数器时单独标明共享占用。未提供数据不会显示为 0%。
  * 本机 Intel 实际负载验证通过；AMD / NVIDIA 接口和计数器逻辑已接入，仍需相应硬件验证。是否能读到数据取决于驱动和硬件支持。
  * 实时显示与跑分功耗记录分别采样，互不重置采样基线；关闭窗口时结束后台采样。
