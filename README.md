# MixLoom

Windows 用户态音频路由与混音工具。不安装内核音频驱动，用 WASAPI（含进程级回环）采集声音，按一份固定的拓扑混音后送到多个播放端点；被改道的应用输出会先写入恢复记录，进程崩溃或异常退出后仍能还原。

一句话：**一个受约束、可预测的软件调音台，而不是自由节点图编辑器。**

配套硬件固件在独立仓库：[MixLoom-Bridge-ESP32](https://github.com/HDA-hydk/MixLoom-Bridge-ESP32)（ESP32-S3 USB 音频桥）。

## 状态

当前是 Next 架构的实现，**开发中**：接口、配置格式与界面仍可能变动。

| 组成 | 说明 |
|---|---|
| `MixLoom.Engine` | 音频引擎：端点/会话枚举、进程回环采集、应用改道与恢复、拓扑图、有界缓冲、处理链。依赖 `NAudio.Wasapi` |
| `MixLoom.Host` | 宿主：自建 HWND + 消息循环 + WebView2 承载 HTML 界面，关闭窗口只隐藏到托盘、音频继续运行；`AssemblyName` 为 `MixLoom` |
| `MixLoom.Cli` | 命令行：端点列表、真实设备环回自检、接管自检、测试音 |

界面由 `src/MixLoom.Host/web/` 下的 HTML/CSS/JS 提供，与后端通过一行一条 JSON 的消息协议通信，协议见 [`docs/05-接口协议.md`](docs/05-接口协议.md)。

## 目录

| 路径 | 内容 |
|---|---|
| [`src/MixLoom.Engine`](src/MixLoom.Engine) | 引擎：`AudioGraph`（运行时与环形缓冲）、`AppRouting`（改道与恢复）、`AudioCapture`（进程回环）、`Processing`（EQ / 延迟 / 响度 / 平衡）、`Plugins`、`Config`、`Diagnostics` |
| [`src/MixLoom.Host`](src/MixLoom.Host) | 宿主：`Hosting/`（窗口、WebView2、托盘、单实例、消息循环）、`Contracts/`（消息协议类型）、`web/`（前端资源） |
| [`src/MixLoom.Cli`](src/MixLoom.Cli) | 命令行自检工具 |
| [`docs`](docs) | 设计文档、技术文档、UI 信息架构、接口协议；`06-Bridge设备协议.md` 为已废弃的 CDC 直注方案，仅作存档 |

## 核心概念

| 概念 | 含义 |
|---|---|
| 输入 Input | 一个采集源：麦克风设备，或被接管的某个应用（进程回环） |
| 输出 Output | 一个播放端点 |
| 连接 Connection | 一条「输入 → 输出」的路径，**每条连接拥有一份独立的有界环形缓冲**，各输出线程各读各的，互不竞争游标 |
| 处理链 ProcessorChain | 有序的处理模块列表，只允许插入在输入行、连接、输出列三个固定位置 |
| 接管 Takeover | 把某个应用的输出改到中转设备，同时写入恢复记录与看门狗 |

身份规则：应用输入以**可执行文件完整路径**为身份，不以 PID 为准（应用重启后 PID 变化仍能匹配同一份配置）；麦克风以设备 ID 为身份。

## 音频管线

链路顺序固定，不可调换：

```
采集
  → 归一为 float32 / 48000 Hz / 2 声道
  → 输入处理链 → 行增益 / 行静音
  → 扇出到该输入的每条连接缓冲
  → 连接处理链 → 连接增益 / 连接静音
  → 求和 → 输出处理链 → 列增益 / 列静音
  → 钳位到 [-1, 1] 并统计削波
  → 输出格式适配 → 播放端点
```

缓冲一律有界：连接缓冲上限 250 ms，溢出丢弃最旧帧并计数；新建连接预填 40 ms 静音以吸收采集侧抖动；欠载补静音并计数，绝不阻塞输出线程。

## 下载即用

[Releases](https://github.com/HDA-hydk/MixLoom/releases) 提供 Windows x64 自包含构建（无需安装 .NET 运行时）：下载 zip 解压后直接运行 `MixLoom.exe`。

运行环境：Windows 10 版本 2004（内部版本 19041）或更高，或 Windows 11；Windows 10 需要 WebView2 Runtime（Windows 11 自带）。

## 从源码构建与运行

需要 .NET SDK 8.0：

```powershell
dotnet build MixLoom.sln
dotnet run --project src\MixLoom.Host

# 命令行
dotnet run --project src\MixLoom.Cli -- list-devices render

# 真实设备环回自检（临时配置目录，不碰用户 graph.json）
dotnet run --project src\MixLoom.Cli -- audio-check 6

# 接管自检：只改自检自己拉起的子进程，结束即恢复
dotnet run --project src\MixLoom.Cli -- takeover-check 5
```

自行打包自包含版本：

```powershell
dotnet publish src\MixLoom.Host\MixLoom.Host.csproj -c Release -r win-x64 --self-contained true -o publish
```

## 命令行

| 命令 | 作用 |
|---|---|
| `list-devices [render\|capture]` | 列出音频端点及设备 ID |
| `audio-check [秒]` | 真实设备环回自检，不改应用路由 |
| `takeover-check [秒]` | 应用接管改道与恢复自检，仅针对自检进程 |
| `tone [秒]` | 向默认播放设备播放 1 kHz 测试音 |
| `version` | 显示版本 |

## 数据与配置位置

| 路径 | 内容 |
|---|---|
| `%LOCALAPPDATA%\MixLoom.Next\graph.json` | 拓扑配置（输入、输出、连接、处理链） |
| `%LOCALAPPDATA%\MixLoom.Next\recovery.json` | 应用改道的恢复记录，必须先于改道写入 |
| `%LOCALAPPDATA%\MixLoom.Next\logs\*.jsonl` | 引擎与宿主日志，按天分文件 |
| `%LOCALAPPDATA%\MixLoom.Next\webview\` | WebView2 用户数据目录 |

## 与 ESP32 桥的配合

[MixLoom-Bridge-ESP32](https://github.com/HDA-hydk/MixLoom-Bridge-ESP32) 把「虚拟扬声器 → 虚拟麦克风」做进一个 USB 设备，不装驱动。

桥只有一种调用方式：**软件独占这个音频设备**。

- 桥在 Windows 里就是普通的「扬声器 / 麦克风 (MixLoom Bridge N)」。把它设成某个输出后，在该输出上勾选「独占」，引擎就以 WASAPI 独占模式渲染（48 kHz / 16 bit / 立体声，缓冲 10 ms）；独占失败（被别的软件占用、驱动不支持该格式）时自动回退共享模式，并在日志里记录回退原因。
- 时延参考：共享模式约 40~45 ms，独占模式约 17 ms（Windows 侧渲染引擎是主要来源，设备内回环只有 1~3 ms）。
- **不再支持通过 CDC 串口调用桥**。原先的 CDC 控制口与 PCM 直注方案（HELLO / STATUS 状态上报、回环 / 直注 / 叠加模式切换）因 ESP32-S3 资源不足已整体废弃，软件侧相关代码已删除；[`docs/06-Bridge设备协议.md`](docs/06-Bridge设备协议.md) 仅作历史记录保留，不再实现。

## 已知限制

- 不自研、不签名内核音频驱动；不修改 Windows 全局默认设备来实现应用路由；不打包或捆绑 VB-CABLE 等第三方虚拟声卡。
- 应用级改道依赖 Windows 未公开的应用音频策略接口，系统大版本更新后可能失效。
- 端到端延迟由整条链路决定，缓冲区大小不等于实际延迟；外部设备与第三方驱动的延迟不由本项目控制。
- 本仓库暂无自动化测试工程；验证以命令行自检为主。
- 不提供桥的 CDC 控制通道：桥的状态（缓冲水位、欠载计数、固件信息）在软件侧不可见，桥只作为普通音频端点使用。
- 关闭主窗口只是隐藏到托盘，退出请走托盘菜单。

## 许可证

本项目采用 [CC BY-NC 4.0](LICENSE)（Creative Commons 署名—非商业性使用 4.0 国际）：

- **可以使用、修改、分发**本项目，包括修改后自行使用；
- **必须署名**：保留原作者与仓库来源，并注明所遵循的协议；
- **不得用于商业用途**。

署名示例：

```
本项目基于 MixLoom（https://github.com/HDA-hydk/MixLoom），作者 HDA-hydk，
遵循 CC BY-NC 4.0（https://creativecommons.org/licenses/by-nc/4.0/）。
```

第三方依赖（NAudio、Microsoft.Web.WebView2、System.IO.Ports）遵循各自的许可。
