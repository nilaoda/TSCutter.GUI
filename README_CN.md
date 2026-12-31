<div align="center">
  <img src="design/icons/app/logo.svg" alt="TSCutter.GUI" width="112">
  <h1>TSCutter.GUI</h1>
  <p><a href="README.md">English</a> | <strong>中文版</strong></p>
  <p>
    <a href="https://discord.gg/qG7kk9GQ44"><img src="https://img.shields.io/badge/Discord-Community-5865F2?logo=discord&amp;logoColor=white" alt="加入 Discord 社区"></a>
    <a href="https://buymeacoffee.com/nilaoda"><img src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-FFDD00?logo=buymeacoffee&amp;logoColor=black" alt="请我喝杯咖啡，支持项目开发"></a>
  </p>
</div>

TSCutter.GUI 是一款跨平台视频剪辑工具，支持快速的关键帧剪切和精确到帧的智能剪辑，同时集成媒体混流、MPEG-TS 分析与修复功能。适用于 **Windows、macOS 和 Linux**。

**[下载最新 Beta 版](https://github.com/nilaoda/TSCutter.GUI/releases/latest)** · [使用指南](docs/USAGE_CN.md) · [反馈问题](https://github.com/nilaoda/TSCutter.GUI/issues)

在 Linux 上启动无头 WebUI，运行 `TSCutterGUI --web-ui <端口> <素材目录> <导出目录> [--lan [--ipv6]]`。端口填 `0` 时自动分配，也可指定 1024 至 65535 之间的端口。素材目录和导出目录分别用于打开素材和保存导出文件，请指定已有目录，两者可以相同。服务默认仅监听本机，添加 `--lan` 可通过 IPv4 从局域网访问，同时添加 `--ipv6` 可启用 IPv6。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="img/dark_cn.png">
  <img alt="Windows 11 主题下的智能剪辑：逐帧缩略图与多个选中片段" src="img/light_cn.png">
</picture>

## 视频剪辑

| 模式 | 处理方式 |
| --- | --- |
| **关键帧剪辑**（默认） | 在兼容的关键帧处剪切，不重新编码音视频。 |
| **智能剪辑** | 按帧选择起止点，只重新编码切点附近的视频，中间部分直接复制；音频和字幕不重新编码。 |

开启 **删除**，即可把广告、片头片尾等标记为要去掉的范围，再将其余内容合并导出。删除模式可与两种剪辑方式搭配使用；终点标记表示恢复播放的那一帧。

可以保存单个片段、合并多个片段，或将不同文件的片段加入导出队列。保存为 `.tscut` 工程后，下次可继续编辑，片段名称、备注和颜色也会一并保留。

<details>
  <summary>查看智能剪辑导出与删除模式</summary>

  <p>智能剪辑导出时，可查看重新编码与直接复制的分布及进度。</p>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="img/smart-cut_dark_cn.png">
    <img alt="智能剪辑导出窗口：重新编码与直接复制计划条及进度" src="img/smart-cut_light_cn.png" width="620">
  </picture>

  <p>删除范围以红色显示在时间轴、缩略图导航条和片段列表中。</p>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="img/remove_dark_cn.png">
    <img alt="删除模式：标记两个要去掉的范围" src="img/remove_light_cn.png">
  </picture>
</details>

关键帧模式导出 MP4/MKV 时会重写封装和时间戳。智能剪辑支持的编码格式有限，重新编码的画面与原片可能有细微差别；不支持时，界面会说明原因。详见[格式与限制](docs/USAGE_CN.md#智能剪辑)。

## 更多功能

- **预览与定位**：有声播放、全屏、关键帧或逐帧缩略图、可缩放时间轴、内嵌字幕和画面搜索；导出前可连续预览成片，逐个检查接缝。
- **HDR 预览**：支持 HDR10/PQ、HLG、杜比视界 Profile 5 到 SDR 的映射，播放时优先使用 GPU 处理画面，不支持时自动改用 CPU。
- **媒体混流**：选择轨道、调整顺序、修改语言与时间偏移，输出 MP4、MKV、TS 或 M2TS；文字字幕可按输出格式自动转换。
- **转码台**：把多个文件或剪好的片段依次转为 H.264、HEVC 或 AV1，可用 NVIDIA、Intel 显卡、Apple 芯片或软件编码，支持 2-pass 和 10 位输出，设置可存为预设。
- **音轨处理**：TS 导出时选择输出轨道、检测静音轨道、把杜比 E 转码为普通音轨，或把三条立体声合并为 5.1。
- **DVD 与蓝光**：打开 ISO 或光盘文件夹，选择标题与播放列表，预览 VOB/PGS 字幕，并导出片段；不支持光盘菜单和受保护蓝光。
- **导出摘要**：查看导出记录和 TS 检测结果，检测随导出进行，无需导出后重扫。
- **截图与诊断**：保存画面和缩略图图集、查看媒体信息，以及测试播放性能。
- **最近打开**：从“文件 → 最近打开”重新打开最近的视频、光盘和工程，光盘会预选上次的标题。

### TS 检查与修复

| 工具 | 用途 |
| --- | --- |
| **快速检查** | 检测连续计数器、TEI/PES、时钟与时间戳异常，并导出报告。 |
| **包查看器** | 对照解析字段与 Hex 数据，按 PID、包编号或偏移定位。 |
| **流过滤器／流编辑器** | 选择轨道或节目、调整 PID、编辑服务信息。 |
| **多源修复** | 对比同一信号源的多份录制，用完整的数据补回损坏或缺失的部分。 |
| **时间轴修复** | 分析时钟和时间戳跳变，修复可校正的异常。 |
| **ES 提取器／原始流截取** | 提取基本流，或截取原始字节与包范围。 |
| **二进制合并** | 按顺序合并分片，识别并去除重复的重叠部分。 |

支持 TS/M2TS 剪辑、MP4/MOV、MKV/WebM、AVI 和 FLV 的重封装导出，以及 FFmpeg 支持的通用视频预览。各 TS 工具支持的包长有所不同，详见[使用指南](docs/USAGE_CN.md#ts-工具与包结构)。

## 快速上手

1. 打开视频，或将文件拖入窗口。
2. 定位画面，标记片段起止点。需要按帧剪切时开启 **智能剪辑**；需要去掉片段时开启 **删除**。
3. 点击导出按钮，把勾选的片段合并或分别导出，或导出删除标记范围后的内容。
4. 保存 `.tscut` 工程，之后继续编辑。

官方发布包已内置所需的 [FFmpeg 运行库](https://github.com/nilaoda/FFmpegSharedLibraries)，无需另行安装。

Windows、macOS 和 Linux 都提供 x64 和 Arm64 版。macOS 版需要 macOS 14 或更高版本。Linux glibc 版需要 glibc 2.39 或更高版本，Ubuntu 24.04 已满足这一要求。

Windows、macOS 和 Linux 桌面版都支持 WebUI，从 **工具 → 远程剪辑** 启动服务。Linux 的 `linux-musl-x64` 和 `linux-musl-arm64` 是无头包，通过 `--web-ui` 启动；添加 `--accounts` 可启用多用户账号登录，使用 `--web-user` 管理账号。musl 包使用系统字体显示中文。详见 [远程剪辑指南](docs/USAGE_CN.md#远程剪辑)和 [musl 构建说明](tools/README_CN.md#linux-musl-发布包)。

x64 电脑的 CPU 需支持 SSE4.2 和 POPCNT（x86-64-v2）。不支持的有 Intel Core 2、2013 年以前的 Atom，以及 AMD Athlon 64、Phenom、Athlon II、A 系列 3000 和 E 系列（Bobcat）；在这些 CPU 上程序打开后会直接退出，请使用 0.7.1 或更早的版本。苹果芯片和 Arm64 设备不受影响。

macOS 若因隔离属性被拦截，可执行 `xattr -dr com.apple.quarantine TSCutter.GUI.app`。

## 外观与文档

提供 Windows Classic、XP、7、8、10、11 主题，可分别设置深浅配色；macOS 还提供带原生标题栏的主题。界面支持英文、简体中文和繁体中文。

- [使用指南](docs/USAGE_CN.md)：剪辑、播放、混流及格式限制。
- [命令行工具](docs/CLI_CN.md)：在脚本中用 `tscutter` 用 `probe` 查看轨道、`mediainfo` 输出完整报告、`snapshot` 截取画面，以及拼接 TS、提取 ES、剪辑、导出工程、修复、多来源逐轨设置的 `remux`，以及转码为 H.264、HEVC 或 AV1（`-o` 指定输出）。
- [主题图集](docs/THEMES_CN.md)。
- [文档目录](docs/README_CN.md)：设计文档、构建、测试与工具说明。

截图中的视频画面由 FFmpeg 生成。[截图说明](img/SOURCES.md)。

## 致谢与许可

灵感来自 [VidePub](https://sourceforge.net/projects/videpub/)。本项目采用 [GPL-3.0](LICENSE) 许可证。
