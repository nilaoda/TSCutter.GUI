# 源码结构

[English](README.md) | 简体中文

`TSCutter.GUI` 是桌面应用，`TSCutter.Core` 存放不依赖界面和 FFmpeg 的共用传输流算法，`TSCutter.FFmpeg` 存放桌面端与命令行共用的 FFmpeg 绑定、运行库加载、媒体信息报告、带 HDR 色调映射的画面转换和混流引擎，`TSCutter.CLI` 是使用 `TSCutter.Core`、`TSCutter.FFmpeg` 和 System.CommandLine 的命令行工具 `tscutter`（`probe`、`mediainfo`、`audio`、`check`、`snapshot`、`copy-range`、`merge`、`concat`、`extract`、`filter`、`remux`、`repair`、`timeline`、`cut`、`export`），`TSCutter.Mcp` 存放 MCP 工具以及执行每次工具调用的子进程协议，不依赖命令行和界面（目前由 `tscutter mcp` 承载），`TSCutter.GUI.Generators` 提供桌面语言字典和 CLI 资源的源码生成器，`TSCutter.GUI.Tests` 保存测试，`TSCutter.CLI.Tests` 覆盖 CLI 的语言选择、翻译完整性和在进程内运行的命令。

`tscutter` 的用法见[命令行工具说明](../docs/CLI_CN.md)。

## CLI 实现

`TSCutter.Core` 不含翻译，只以稳定标识和参数报告检测事件与包布局错误，由各应用自行呈现。CLI 文案在 `TSCutter.CLI/Resources`（英文及 zh-Hans、zh-Hant），键名为 `String.<领域>.<名称>`。`TSCutter.GUI.Generators` 中的源生成器把它们生成为 `CLIText` 的强类型成员，如 `text.String_Common_Cancelled`、`text.String_Check_Progress(percent)`，按实例语言取值，不经过线程文化，运行时也不读取资源。漏译或多出的条目、占位参数不一致、格式串无效和成员名冲突都会导致编译失败。桌面应用继续使用 Avalonia 语言字典。

多源修复引擎写入宿主提供的输出流：桌面端保留保存对话框、工作区规则和失败清理，`tscutter repair` 写到目标目录中的临时文件，复检通过后才成为目标。

## CLI 单文件发布

运行时加载 FFmpeg 的版本在指定 `--ffmpeg-root` 时只使用该目录（或其中的 `lib` 子目录）；未指定时依次查找程序所在目录、`TSCUTTER_FFMPEG_ROOT`、`FFMPEG_ROOT`，macOS 和 Linux 上再查常用库目录。需要完整的 FFmpegSharedLibraries 运行库：Windows 上为 `avutil-61.dll`、`swresample-7.dll`、`swscale-10.dll`、`avcodec-63.dll`、`avformat-63.dll`、`avfilter-12.dll`、`avdevice-63.dll`，macOS 上为 `libavcodec.63.dylib` 等，Linux 上为 `libavcodec.so.63` 等。缺少文件、文件适用于其他操作系统或 CPU 架构、FFmpeg 版本不符时，按所选语言给出诊断，退出码为 2。

CLI 发布配置生成单文件 NativeAOT 可执行文件，使用 invariant globalization，不需要 ICU。各 RID 使用同一条命令：

```
dotnet publish src/TSCutter.CLI/TSCutter.CLI.csproj -c Release -r win-x64 -p:PublishProfile=SingleFile
dotnet publish src/TSCutter.CLI/TSCutter.CLI.csproj -c Release -r win-x64 -p:PublishProfile=SingleFile -p:FFmpegLinkMode=Static
```

`linux-musl-*` 在同架构主机上用 `tools/musl-static/Dockerfile` 构建的 Alpine 镜像发布，musl 版静态 SDK 的准备方式同上，例如（SDK 在其他位置时设置 `-p:FFmpegStaticRoot` 和 `-p:FFmpegStaticSupportRoot`）：

```
dotnet publish src/TSCutter.CLI/TSCutter.CLI.csproj -c Release -r linux-musl-x64 -p:PublishProfile=SingleFile
```

| RID | 默认 `FFmpegLinkMode` | `remux` 所需的 FFmpeg |
| --- | --- | --- |
| `win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-arm64`、`osx-x64` | `Shared` | Shared：上面说明的运行库。`Static`：链入桌面端使用的 FFmpegSharedLibraries 静态 SDK（先用 `tools/ffmpeg-static/prepare.py` 准备到 `.build/static/<rid>`，或设置 `FFmpegStaticRoot` 和 `FFmpegStaticSupportRoot`），不需要额外文件。 |
| `linux-musl-x64`、`linux-musl-arm64` | `Static` | 链入 FFmpegSharedLibraries 的 musl 版静态 SDK。可执行文件为全静态（`StaticExecutable`、静态 OpenSSL、libc 走 `DirectPInvoke`），不能在运行时加载库，因此不适用 `Shared`；设为 `None` 时 `remux` 提示未包含 FFmpeg。 |

只需分发可执行文件。调试符号（`.pdb`、`.dbg` 或 `.dSYM`）写在它旁边，可选，`-p:DebugType=None` 不生成。静态链接的版本包含 GPL 版 FFmpeg（含 x264、x265 等库），因此按 GPL 分发。`python tools/ffmpeg-static/verify.py --executable <tscutter> --cli`（与桌面端一样配合 `--objdump`、`--readobj` 或 `--sdk`）检查静态可执行文件的原生依赖，并在没有 FFmpeg 的环境中把生成的 WAV 重封装一次。

`Build and Release` workflow（`.github/workflows/build-desktop.yml`）新增 `build_target` 输入：`both`（默认）同时构建桌面包和 CLI，`gui` 只构建八个桌面包，`cli` 只构建 CLI 矩阵。CLI job 在全部平台上静态链接 FFmpeg。Linux 每种架构只有一个构建：在与桌面 musl 包相同的 Alpine 镜像中按 `linux-musl-x64` 或 `linux-musl-arm64` 发布，可执行文件为全静态，可在任意发行版运行。job 上传名为 `TSCutter.CLI_<平台>` 的 artifact（Linux 为 `linux-x64` 和 `linux-arm64`），内含发布包 `TSCutter.CLI_<阶段>_<平台>_<版本>.zip`，包中是可执行文件和第三方声明，`both` 运行发布 Release 时，Release 同时收录六个命令行包，`SHA256SUMS.txt` 也列出它们；`update-manifest.json` 仍只列桌面包，因为命令行不做原地更新。`cli` 运行从不创建 Release 或标签。下载和运行 CLI 构件的方法见[命令行工具说明](../docs/CLI_CN.md#流水线构件)。

## 应用分层

| 目录 | 职责 |
| --- | --- |
| `Models` | 配置、工程、媒体状态及各工具的数据模型 |
| `Services` | 文件扫描、导出、修复等业务流程，以及配置与本地化服务 |
| `ViewModels` | 窗口状态、命令及交互协调 |
| `Views` | 窗口 XAML 及事件适配代码 |
| `Utils` | 文件、媒体、时间戳、报告等可复用辅助逻辑 |
| `FFmpeg` | 只供桌面端使用的 FFmpeg 辅助（视频帧转换、静态运行库自检）；绑定、封装对象和运行库加载在 `TSCutter.FFmpeg` |
| `Player` | 连续播放会话、时钟、音频解码与重采样、设备输出及视频调度 |
| `Rendering` | 视频帧呈现与图集合成 |
| `Controls`、`Converters` | 通用控件与绑定转换器 |
| `Themes`、`Lang`、`Assets` | 主题、翻译和静态资源 |

## 功能分组

`MainWindow` 直接放在 `Views` 根目录，`MainWindowViewModel` 及其分部文件直接放在 `ViewModels` 根目录，体现它们协调整个应用的职责。具体功能的窗口与流程仍放在对应功能目录。

较大的分层目录内部按功能分组：

| 分组 | 内容 |
| --- | --- |
| `Application` | 配置、语言、主题、关于与更新 |
| `Editing` | 片段、工程、导出队列、剪辑与合并 |
| `Preview` | 视频与字幕预览、关键帧总览、图集、截图和媒体信息 |
| `Media` | 媒体混流与轨道信息编辑 |
| `Player` | 播放性能测试窗口及其状态 |
| `Discs` | 光盘标题选择、DVD／蓝光元数据及 ISO／文件夹输入流程 |
| `FrameSearch` | 画面搜索、匹配及模板管理 |
| `TransportStream/Analysis` | TS 检查、节目表解析、包查看及报告 |
| `TransportStream/Processing` | TS 二进制合并、ES 提取、流过滤与编辑 |
| `TransportStream/Repair` | TS 时间轴修复、多源修复及修复结果检查（修复引擎在 `TSCutter.Core` 中） |

`Utils/Files` 集中文件路径、自然排序和拖放处理，`Utils/Media` 集中运行库加载与通用媒体读取，`Utils/TransportStream/Packets` 保存 TS 包和时间戳等底层辅助代码。跨功能使用的集合及基础工具保留在 `Utils` 根目录。

`Player` 负责连续播放：每个会话使用独立的输入上下文与解码器，时钟跟随音频设备实际播放位置，无可用音频时使用单调时钟。`Audio/` 负责 PCM 解码、重采样及设备输出，音频桥由 `native/audio` 编译；媒体处理继续使用已有 FFmpeg 运行库。暂停保留会话与有界队列；跳转先停止旧任务并清空队列、重置解码状态，再按新代次复用输入、解码器、音频设备和呈现器。`Diagnostics/` 复用播放链路进行性能测试，主窗口通过播放分部协调界面，导出与关键帧导航保留各自流程。

## 目录与命名空间

C# 命名空间与项目内的目录一致。例如：

```text
Services/Editing/CutterProjectService.cs
  → TSCutter.GUI.Services.Editing
ViewModels/TransportStream/Repair/TsTimelineRepairWindowViewModel.cs
  → TSCutter.GUI.ViewModels.TransportStream.Repair
Views/TransportStream/Repair/TsTimelineRepairWindow.axaml.cs
  → TSCutter.GUI.Views.TransportStream.Repair
```

同一窗口的 View 与 ViewModel 使用相同的功能目录。`ViewLocatorBase` 通过将命名空间中的 `.ViewModels.` 替换为 `.Views.` 定位窗口；XAML 的 `x:Class`、类型命名空间及绑定类型也与 C# 声明保持一致。

`LocalizationManager` 位于 `Utils/Application`，本地化生成器输出到 `TSCutter.GUI.Utils.Application`，与手写的 partial 类一致。原生接口仍集中在 `TSCutter.FFmpeg`，新增功能继续复用这一层。

## 测试

测试按对应功能归类；`FFmpeg` 保存原生互操作测试，`UI` 保存主题、控件布局与窗口定位测试。

```sh
dotnet test src/TSCutter.GUI.Tests -c Debug
```

默认可运行普通逻辑和无头 UI 测试。执行 `python tools/prepare-test-media.py` 可统一准备关键帧、封装导出和字幕的合成素材，无需设置素材环境变量；视频生成在已被 Git 忽略的目录，不入库。Windows、macOS、Linux 的完整步骤、运行库查找和可选真实素材说明见 [测试说明](TSCutter.GUI.Tests/README_CN.md)。缺少前提的集成测试会明确显示跳过原因。
