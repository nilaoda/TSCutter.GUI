# 命令行工具

`tscutter` 是独立的命令行程序，与桌面端共用媒体处理引擎。适合在终端、脚本和批处理中查看媒体信息、检查或修复 TS、剪辑、转码和混流，也能读取桌面端保存的 `.tscut` 工程和 `.tscutpoints` 剪辑点文件，还可以作为 MCP 服务供 AI 助手使用。

## 下载与运行

CLI 与桌面端分别打包。在 [GitHub Releases](https://github.com/nilaoda/TSCutter.GUI/releases/latest) 中选择以 `TSCutter.CLI_` 开头的 ZIP，按系统和处理器架构下载：

| 系统 | 平台标识 | 说明 |
| --- | --- | --- |
| Windows | `win-x64`、`win-arm64` | 运行 `tscutter.exe` |
| macOS | `osx-arm64`、`osx-x64` | 苹果芯片选 Arm64，Intel 选 x64；需要 macOS 14 或更高版本 |
| Linux | `linux-x64`、`linux-arm64` | 全静态程序，兼容 glibc 和 musl 系统，无需另选 musl 包 |

官方 CLI 包已内置 FFmpeg，无需另装 FFmpeg 或 .NET。x64 的处理器要求见 [快速开始](./getting-started)。升级时替换可执行文件即可。

::: info 发布页还没有 CLI 包？
CLI 由新增的构建流程提供，较早的 Release 可能只有桌面包。可以查看 [Build and Release](https://github.com/nilaoda/TSCutter.GUI/actions/workflows/build-desktop.yml) 中以 `build_target=cli` 或 `both` 运行的构建；构建完成后，从 Artifacts 下载 `TSCutter.CLI_<平台>` 构件。构件保留 7 天，下载需要登录 GitHub。

Actions 下载的 ZIP 内还有一个发布包 ZIP，需再解压一层。最终目录包含 `tscutter`（Windows 为 `tscutter.exe`）和 `THIRD_PARTY_NOTICES.txt`。
:::

在解压后的目录中运行：

::: code-group

```powershell [Windows PowerShell]
.\tscutter.exe --help
.\tscutter.exe --version
```

```sh [macOS / Linux]
./tscutter --help
./tscutter --version
```

:::

macOS 和 Linux 建议用 `unzip` 解压以保留执行权限。下文示例假定已将程序所在目录加入 `PATH`；未加入时，将 `tscutter` 换成上面对应系统的写法。带空格的文件路径需要加引号。

## 先查看，再处理

```sh
tscutter probe recording.ts --programs
tscutter mediainfo recording.mkv
tscutter audio recording.ts
tscutter check recording.ts
```

- `probe` 查看轨道摘要；`--programs` 列出 TS 的节目号和 PID。
- `mediainfo` 输出与桌面端媒体信息窗口共用的详细报告，包括 HDR、色彩，以及扫描方式、场序等隔行信息；加 `--format json` 时以结构化字段输出。
- `audio` 分析静音轨、Dolby E 和可合并的立体声音轨。
- `check` 检查传输流，列出全部错误和警告；PCR、PTS、DTS 跳变会写明跳了多少秒，结论和错误数在列表之后。发现错误时退出码为 `4`，可供脚本判断。

## 截取画面

```sh
tscutter snapshot recording.ts -o cover.png
tscutter snapshot recording.ts -o frame.jpg --at 00:12:30.500
tscutter snapshot recording.ts -o shots --count 12 --width 640
tscutter snapshot recording.ts -o shots --every 60 --keyframe
```

`snapshot` 把画面保存为 PNG 或 JPG，与桌面端截图相同：HDR 和杜比视界画面映射为 SDR，非方形像素校正为方形像素。时间与 `cut --range` 相同，`--at` 也可写成 `时:分:秒.毫秒`，可重复给出；不给时截取第一帧。`--count` 均匀截取若干张，`--every` 每隔若干秒截取一张，`--keyframe` 只取关键帧。截取多张时 `-o` 是文件夹，图片按“来源名_时.分.秒.毫秒”命名。

## 剪辑与导出

### 按时间剪辑

```sh
tscutter cut recording.ts -o highlights.ts --range 10:20 --range 35:40
tscutter cut recording.ts -o no-ads.ts --range 10:20 --range 35:40 --remove
tscutter cut recording.ts -o clip.mkv --range 10.5:20.5 --frame-accurate
```

`--range 起点:终点` 使用相对所选视频开头的秒数，支持小数；`35:` 表示到结尾。保留的范围包含终点显示的画面，与桌面端的出点相同，照桌面端显示的时间填写终点即选中那一帧。可重复给出多个范围，输出按源文件中的顺序排列。加 `--remove` 时去掉这些范围，保留其余内容；删除范围终点上的画面仍保留。

默认按关键帧对齐切点，不重新编码音视频，因此实际范围可能超出填写的时间。加 `--frame-accurate` 后按显示时间精确选择画面，只重新编码切口附近的视频。两种方式分别对应桌面端的 [关键帧剪辑](./editing) 和 [智能剪辑](./smart-cut)。

各种来源都可以设置[轨道语言](./editing#轨道语言)：音轨用 `--audio-language 轨道=代码`，字幕轨用 `--subtitle-language 轨道=代码`，多条轨道就重复给出：

```sh
tscutter cut recording.ts -o clip.ts --range 10:20 --audio-language 0x0101=yue --audio-language 0x0102=cmn
tscutter cut recording.ts -o clip.ts --range 10:20 --subtitle-language 0x0104=chi
```

TS、M2TS 来源的轨道写 PID，MP4、MKV 等来源写流序号，`tscutter probe` 都会列出。没有给出的轨道保持原来的语言。

TS 来源还可按节目筛选、排除音轨或调整音频延迟，例如：

```sh
tscutter cut recording.ts -o clip.ts --range 10:20 --program 1 --audio-delay-ms 120
```

节目号以 `probe --programs` 的结果为准。正的音频延迟表示声音推后；`--exclude-pid`、Dolby E 转码及三条立体声音轨合并等选项见完整参考。

### 使用桌面端工程和剪辑点

```sh
tscutter cut recording.ts -o clips.ts --points recording.tscutpoints
tscutter export editing.tscut -o clips.ts
tscutter export night.tscut --by-name --output-dir episodes
tscutter export night.tscut --by-name --clip all --output-dir episodes
tscutter export editing.tscut --queue --output-dir exports
```

`cut --points` 使用剪辑点文件，`export -o` 合并导出工程中勾选的片段，`export --separate` 把它们各写成一个文件，`export --by-name` 把其中同名的合并为一个以名称命名的文件，适合按集导出，`export --queue` 按顺序运行已保存的导出队列。剪辑点和工程直接采用文件保存的剪辑模式，队列中每项使用各自保存的模式。`--frame-accurate` 只用于手动指定的 `cut --range`，不能用于 `export`，也不能与 `--points` 同用。导出不会修改工程或剪辑点文件。

默认只导出工程中勾选的片段，与桌面端相同。要另行选择时，用 `--clip` 指定 `tscutter project` 列出的序号（`3`、`1,3` 或 `2-5`），用 `--clip all` 选择全部片段，或用 `--name` 按名称选择；没有勾选的片段也可以这样导出。

`cut` 和 `export -o` 的输出格式由扩展名决定：TS 来源可以写成原来的 TS／M2TS（188 字节的 TS 也可以用 `.tp` 或 `.trp`），或 `.mp4`、`.mkv`；MP4、MOV、MKV、WebM 等来源可以写成 `.mp4`、`.mov`、`.m4v`、`.mkv` 或 `.webm`，但所选格式须能放下来源的轨道；也可以写成 `.ts`，TS 放不下的轨道不输出，并在标准错误中列出，详见[输出格式](./editing#mp4、mkv-等换成-ts)。`export --by-name` 使用工程中保存的输出格式；没有保存时与来源格式相同，例如 MOV 来源写成 `.mov`，只有 MP4 或 MKV 放得下全部轨道时改用它们。

来源为 DVD 或蓝光的工程（ISO 镜像或光盘文件夹）同样可以用 `project` 查看、用 `export` 导出，`-o` 的扩展名须与工程保存的输出格式相同。其他命令不直接读取光盘，请先在桌面端打开标题并保存工程。

### 片段开头缺少节目表

写出 TS 或 M2TS 时，`cut` 和 `export` 与桌面端导出一样，检查片段开头附近有没有完整的节目表（PAT/PMT）。缺少时默认把切点附近的节目表补到开头；补不了就只导出当前节目并重建节目表，都不行时原样写出，并在标准错误中说明采用了哪种处理。节目表完整的片段照常原样写出，不做多余处理。也可以用 `--missing-tables` 指定：`keep` 原样写出，`supplement` 补充节目表，`current-program` 只导出当前节目，`stop` 不写出文件（退出码 `3`）。这些处理都不重新编码。TS 来源写成 MP4 或 MKV 时，能找到的节目表会自动用于识别轨道，不需要指定。

## 转码

`transcode` 把视频重新编码为 HEVC（默认）、H.264 或 AV1，输出 MP4、MKV 或 TS，与桌面端的[转码台](./transcoder)相同。

```sh
tscutter transcode recording.ts -o movie.mkv
tscutter transcode recording.ts -o movie.mp4 --codec h264 --bitrate 6000 --two-pass
tscutter transcode recording.ts -o clip.mkv --range 60:300 --height 1080
```

`--range`、`--remove` 和 `--points` 的写法与 `cut` 相同，起止始终精确到画面。默认依次尝试可用的显卡，都不行时用软件编码；用 `--encoder` 可以指定。Linux 命令行版只有软件编码，要用显卡请使用桌面版。画质、音频和轨道等选项见完整参考。

## 常用 TS 处理与混流

```sh
tscutter filter recording.ts -o program.ts --program 1
tscutter concat part1.ts part2.ts -o full.ts
tscutter remux -i recording.ts -o recording.mkv
tscutter timeline recording.ts --analyze-only
tscutter repair damaged.ts --donor backup.ts --analyze-only
```

| 命令 | 用途 |
| --- | --- |
| `filter` | 从整份录制中写出指定节目或 PID |
| `concat` | 按参数顺序拼接完整的 188 字节 TS 文件，可选重叠匹配与接续 CC |
| `remux` | 选择一个或多个来源的轨道，混流为新容器 |
| `timeline` | 分析或修复单份 188 字节 TS 的时间轴 |
| `repair` | 用同一节目的其他录制修复 188 字节 TS，可选合并覆盖范围 |
| `extract`、`edit` | 提取原始 ES，或编辑 TS 的节目、PID、语言等信息；`edit --detect-codecs` 检查编码声明，`--fix-codecs` 按检测结果修正 |
| `copy-range`、`merge` | 按字节复制区间，或合并同一 TS 文件内的多个区间 |

`remux` 的每个来源都用 `-i` 指定。多来源写出时，使用 `--track 来源:流` 选择轨道；流索引来自 `probe`。**流索引与 TS PID 不同**，`extract --pid`、`filter --keep-pid` 等选项使用 PID。各命令支持的包格式和参数见命令帮助。

`--analyze-only` 只分析，不生成媒体文件。确认方案后，`timeline` 或 `repair` 可改用 `-o fixed.ts` 写出结果。

录制中途换过服务器、时长显示不对的录像，可以用 `timeline` 修复。往前跳超过 10 秒又没有回来的地方可能是缺了内容，不作修正，在分析报告末尾单独列出（JSON 中为 `kept_gaps`）。处理规则与桌面端相同，见[修复时长异常的录像](./ts-tools#修复时长异常的录像)。

### 修复并合并录制范围

`repair` 默认只输出参考源范围。加上 `--extend`，可在修复丢包的同时补入辅助源中可用的片头和片尾：

```sh
tscutter repair live.ts --donor replay.ts --extend --analyze-only
tscutter repair live.ts --donor replay.ts --extend -o combined.ts
```

`live.ts` 是参考源，可以重复使用 `--donor` 指定更多录制。来源之间需要有可验证的相同媒体内容；输出保留参考源的轨道、PID 和音画偏移。报告会列出覆盖区间、新增时长、未采用的扩展及未覆盖区间。接缝无法安全确认时不会强行合并，未覆盖区间保留原始时间间隔。桌面端的对应入口见 [TS 工具](./ts-tools#多源修复与合并覆盖范围)。

## 脚本输出与退出码

```sh
tscutter probe recording.ts --format json > probe.json
tscutter check recording.ts --format json > check.json
tscutter --lang zh-CN cut --help
```

默认输出本地化文本；`--format json` 输出结构化结果，键名不随语言变化。支持 `en-US`、`zh-CN`、`zh-TW`；诊断和进度写到标准错误，便于单独保存标准输出。`--color never` 关闭彩色输出，标准错误重定向时不显示进度条。读取片段之前的字幕较慢时，剩余时间的位置会显示说明。

由其他程序调用时，`--progress plain` 或 `--progress json` 把进度写成逐行文字或 JSON，`--progress-output` 把进度写到文件或命名管道，`--progress never` 不输出进度；也可以用环境变量 `TSCUTTER_PROGRESS` 设置默认方式。

| 退出码 | 含义 |
| --- | --- |
| `0` | 成功 |
| `1` | 参数错误 |
| `2` | 文件错误 |
| `3` | 输入或范围无效，或修复无法改善 |
| `4` | TS 检查发现错误 |
| `5` | FFmpeg 运行库不可用 |
| `130` | 已取消 |

按 Ctrl+C、收到 SIGTERM 或 SIGHUP（终端关闭）时都会取消当前命令，清理后以 `130` 退出；再次发送则立即结束进程。

源媒体保持原样，结果写入新文件。默认拒绝覆盖已有目标；需要替换时显式加 `--overwrite`，失败时旧文件可能已被删除。失败或取消时，如果无法安全确认并删除本次输出，会保留文件并提示具体路径。

## 配合 AI 助手（MCP）

`tscutter mcp` 作为 MCP（Model Context Protocol）服务运行，让支持 MCP 的 AI 助手查看录像画面、找出节目与插播的边界，写出剪辑点文件或工程，也可以导出。服务由客户端作为子进程启动，例如在 Claude Code 中：

```sh
claude mcp add tscutter -- tscutter mcp
```

其他客户端在配置中把命令设为 `tscutter`（或它的完整路径）、参数设为 `mcp`。AI 助手不能自己启动程序时，可以经 HTTP 连接桌面端的 MCP 服务（见下文）；在另一台电脑上时，可以连接[远程剪辑](./remote)服务的 `/mcp`。

| 工具 | 作用 |
| --- | --- |
| `media_info` | 时长、视频格式、剪辑精度、各轨道能否解码；TS 录像另附频道名和 EPG 节目单 |
| `contact_sheet` | 在一段时间内取若干画面拼成网格图，标出时间和几乎全黑的画面 |
| `frames_around` | 某一时刻前后的连续画面或关键帧，用于确定切点 |
| `black_frames` | 逐帧列出一段时间内的黑场，作为候选边界 |
| `audio_waveform` | 一条音轨的电平波形图和安静片段 |
| `write_clip_points`、`write_project` | 把要保留的片段写成剪辑点文件或工程，并附上每个边界前后画面的核对图；没有把握的片段可以留在工程中而不勾选，工程还可以保存音频延迟 |
| `read_project` | 列出工程的来源、模式、音频延迟和片段，与 `project` 相同 |
| `export` | 按剪辑点文件或工程导出视频，与 `cut --points`、`export` 相同；工程默认导出勾选的片段，也可以指定片段或选择全部，每个片段或每个名称各导出一个文件；可以设置音频延迟 |
| `list_files` | 列出一个文件夹中的子文件夹和文件，帮助助手找到录像 |

AI 给出的边界只是建议，写出的片段都标为“起止尚未核对”。在桌面端打开工程，或用 **文件 → 导入剪辑点…** 导入剪辑点，逐段核对后再导出。不能智能剪辑的文件只在关键帧处剪。工具不覆盖已有文件，除非调用时要求覆盖；取消导出会删除写了一半的文件。

音画不同步时，告诉助手声音要推后或提前多少毫秒即可：它可以在导出时调整[音频延迟](./playback#音频延迟)，也可以把延迟存进工程，在桌面端打开后按它预览。助手不能判断音画是否同步；不确定数值时，让它先导出一小段试听。

### 桌面端的 MCP 服务

在 **MCP → 本机 MCP 服务…** 中点击 **启动服务** 后，会经 HTTP 提供同样的工具，默认地址为 `http://127.0.0.1:5361/mcp`，也可以改端口或 **允许局域网访问**。服务一直运行到手动停止或退出 TSCutter，下次打开时需要再次启动；端口和局域网设置在启动时生效，运行期间不能修改。客户端用访问令牌连接：第一次启动时自动生成令牌，只显示这一次，同时给出客户端配置示例；本机的所有客户端共用这一个令牌。例如在 Claude Code 中：

```sh
claude mcp add --transport http tscutter http://127.0.0.1:5361/mcp --header "Authorization: Bearer <令牌>"
```

- 和 `tscutter mcp` 一样，工具能读写当前账户可以访问的任何文件。浏览器中网页发出的请求会被拒绝，错误的令牌按来源地址限制尝试次数。
- **重新生成** 令牌后，使用旧令牌的客户端随即断开，正在执行和排队的调用也会停止，这样停止的导出不留半成品。关闭 TSCutter 同样会停止服务和正在执行的调用；服务运行时，退出前会先询问。
- 同时最多执行四个工具调用，其余排队；排队的调用会发送进度通知，客户端不会因为等候而放弃调用。
- 局域网访问时令牌经 HTTP 明文传输。AI 助手在同一台电脑上、能自己启动程序时，直接用 `tscutter mcp` 即可，不需要打开 TSCutter，也不需要令牌。

## 完整参考

- `tscutter --help`：按用途分组的命令列表。
- `tscutter help <命令>` 或 `tscutter <命令> --help`：该命令的参数和示例。
- [完整 CLI 中文参考](https://github.com/nilaoda/TSCutter.GUI/blob/main/docs/CLI_CN.md)：全部参数、JSON 字段、音频重建和各格式的限制。
