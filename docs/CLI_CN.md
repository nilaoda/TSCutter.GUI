# 命令行工具

[English](CLI.md) | **简体中文** · [返回首页](../README_CN.md)

`tscutter` 用于在脚本和批处理中使用 TSCutter 的 TS 工具：`probe` 列出媒体轨道，`mediainfo` 输出桌面版详细报告，`audio` 检测静音轨、杜比 E 与拆分的 5.1，`check` 检查 TS，`snapshot` 把视频画面保存为 PNG 或 JPG 图片，`copy-range` 复制一段字节区间，`merge` 合并同一源内的多个区间，`concat` 拼接多个完整 TS 文件，`extract` 提取原始 ES 轨道，`filter` 从整份录制中写出一个节目或选定的 PID，`edit` 编辑 TS 的节目与轨道，`repair` 用同一节目的其他录制修复受损的录制，`timeline` 修复单份录制的时间轴，`cut` 和 `export` 按时间剪辑或导出桌面端工程，`remux` 把一个或多个来源的轨道混流成新文件，`transcode` 把视频或其中的片段转码为 H.264、HEVC 或 AV1。`tscutter --help` 按用途分组列出简明命令索引，`tscutter help <命令>` 显示某个命令的参数和示例。

## 命令语法简表

| 命令 | 输入 | 只给输入时显示 | 写出 |
|---|---|---|---|
| `probe` | 一个文件，位置参数 | 轨道摘要；`--programs` 列出 TS 节目 | 只输出报告 |
| `mediainfo` | 一个文件，位置参数 | 完整的分节报告 | 只输出报告 |
| `audio` | 一个文件，位置参数 | 静音轨、杜比 E 与拆分 5.1 的分析 | 只输出报告 |
| `check` | 一个 TS，位置参数 | 完整的 TS 检查 | 只输出报告 |
| `snapshot` | 一个视频文件，位置参数 | 参数错误：`-o` 必填 | `-o`；用 `--at`、`--count` 或 `--every` 选择画面，都不给时取第一帧 |
| `copy-range` | 一个文件，位置参数 | 文件大小和可复制的字节范围 | `--start-byte`、`--end-byte`、`-o` |
| `merge` | 一个 TS，位置参数 | 包结构和节目 | `--segment`，`-o` |
| `concat` | 全部位置参数，按顺序 | 按顺序列出各输入及其大小和包长 | `-o` |
| `extract` | 一个 TS，位置参数 | 包结构和节目，含每个节目的全部流 PID | 每条轨道一个 `--pid PID=路径` |
| `filter` | 一个 TS 或 M2TS，位置参数（按 PID 筛选须用 188 字节 TS） | 包结构和节目，含每个节目的全部流 PID | `--program` 或 `--keep-pid`，`-o` |
| `edit` | 一个 188 字节 TS，位置参数 | 节目号、服务名、提供商、PMT 和 PCR PID，以及轨道的 PID、类型和语言 | 编辑或输出策略参数，另加 `-o` |
| `repair` | 参考源用位置参数，每个辅助源用 `--donor` | 按顺序列出参考源及已给出的辅助源 | `--analyze-only` 分析或 `-o` 写出，两者都至少需要一个辅助源 |
| `timeline` | 一个 TS，位置参数 | 包结构和节目 | `--analyze-only` 分析或 `-o` 写出 |
| `cut` | 一个 TS、M2TS 或可转封装的其他媒体文件（例如 MP4 或 MKV），位置参数 | TS 的节目，或其他文件的轨道 | `--range` 或 `--points`，`-o` |
| `export` | `.tscut` 工程，位置参数 | 工程文件中的来源、模式、片段与队列，并列出时间线上的每个片段 | `-o`；`--separate` 或 `--by-name` 加 `--output-dir`；或 `--queue` |
| `project` | `.tscut` 工程，位置参数 | 与只给工程的 `export` 相同 | 只输出报告 |
| `remux` | 每个来源都用 `-i` | 来源与轨道；给了 `--track` 或逐轨设置时另列映射 | `-o` |
| `transcode` | 一个视频文件，位置参数 | 轨道摘要 | `-o`；`--range` 或 `--points` 只转码其中的片段 |
| `mcp` | 无 | 不适用：作为 MCP 服务运行，等待客户端请求 | 由客户端调用工具写出剪辑点文件、工程或导出视频 |

## 流水线构件

Release 同时收录命令行包和桌面包：workflow 默认的 `build_target` 为 `both`，会构建它们（以 `gui` 运行发布的 Release 不含命令行包）。从 Release 下载 `TSCutter.CLI_<阶段>_<平台>_<版本>.zip`，按下文的方法解压即可。升级时用新包中的可执行文件替换旧的；`tscutter --version` 显示已安装的版本。

CLI 构件由 GitHub Actions 的 `Build and Release` workflow 生成。试用时，打开以 `build_target` 为 `cli` 或 `both` 手动运行的那次 workflow，在运行页面的 Artifacts 区域下载对应平台的构件。构件名为 `TSCutter.CLI_<平台>`，平台为 `win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-arm64` 或 `osx-x64`，保留 7 天。Linux 版是不依赖任何系统库的全静态可执行文件，可在任意 Linux 发行版运行，无论基于 glibc 还是 musl。GitHub 会把每个构件打成以构件名命名的 ZIP，因此下载 `TSCutter.CLI_linux-x64` 得到 `TSCutter.CLI_linux-x64.zip`，里面只有一个文件：发布包本身，与桌面包同样命名为 `TSCutter.CLI_<阶段>_<平台>_<版本>.zip`，例如 `TSCutter.CLI_Beta_linux-x64_0.11.1.zip`。解压这个内层 ZIP，顶层直接是 `tscutter`（Windows 上为 `tscutter.exe`）和 `THIRD_PARTY_NOTICES.txt`，没有其他目录。Linux 和 macOS 上请用能恢复 Unix 权限的工具解压内层 ZIP，例如 `unzip TSCutter.CLI_Beta_linux-x64_0.11.1.zip -d tscutter-cli`，再在该目录运行 `./tscutter --help`；发布包记录了可执行权限，有些解压工具会丢掉它。Windows 上用文件资源管理器或 `Expand-Archive` 解压内层 ZIP，运行 `tscutter.exe --help`。

## 语言与输出

`tscutter --lang zh-TW check recording.ts` 可以指定本次运行的语言。支持英文、简体中文、繁体中文（`en-US`、`zh-CN`、`zh-TW`）。未指定 `--lang` 时，Windows 读取用户首选界面语言，Linux 和 macOS 依次读取 `LC_ALL`、`LC_MESSAGES`、`LANG` 中第一个非空值（macOS 未设置时读取系统首选语言）。显式脚本优先于地区：`Hant`、`TW`、`HK`、`MO` 为繁体中文，其他中文标签为简体中文，`C`、`POSIX` 和其他语言回退到英文。帮助、参数错误、进度和诊断使用选定语言。CLI 运行在 .NET 全球化固定模式下，不需要 ICU。

终端和重定向输出均默认使用本地化文本。使用 `--format json` 获取 JSON，也可用 `--format text` 显式选择文本。各语言使用相同的命令名、选项和退出码。诊断和进度写入标准错误。参数错误时输出诊断和应运行的帮助命令（例如 `tscutter cut --help`），选项或命令名拼错时附上最接近的名称。帮助在终端中按窗口宽度折行，重定向时每段写成一行。`tscutter --version` 输出版本号。

在终端中运行较长的操作时，标准错误上会显示进度条，包含当前阶段、百分比、已用时间和预计剩余时间。片段开始前读取更早的字幕超过约半秒时，进度会暂停，并在剩余时间的位置说明原因。同一行原地刷新，每秒最多约十次，并按窗口宽度截断。标准错误被重定向时不显示进度条。错误、警告、结果标题和检测结论会着色。`--color auto`（默认）只在输出到终端时着色，设置了 `NO_COLOR` 或 `TERM` 为 `dumb` 时不着色；`--color always` 在重定向时也保留颜色，`--color never` 关闭颜色。JSON 输出始终不着色。

`--progress` 选择进度的输出方式，便于调用 CLI 的程序跟踪进度：

- `auto`（默认）：上述进度条，仅在标准错误接到终端时显示。
- `plain`：每次更新写一行文字，内容与进度条相同但不画进度条；同一阶段每秒最多一行，阶段结束时补写最后的进度。
- `json`：每次更新写一行 JSON 对象，同一阶段每秒最多四行，阶段结束时写一行 `"state": "end"`。见[进度行](#进度行)。
- `never`：不输出进度。

环境变量 `TSCUTTER_PROGRESS` 用同样的取值设置默认方式；`--progress` 优先于它，无法识别的取值不予理会。`--progress-output <文件>` 把进度写到该文件或命名管道而不是标准错误，已有文件先清空，因此不能是本命令读取或写入的文件。未指定 `--progress plain`（或 `TSCUTTER_PROGRESS=plain`）时使用 `json`；`TSCUTTER_PROGRESS` 为 `never` 时不影响它，但不能与 `--progress never` 同时使用。使用 `--progress json` 且未指定 `--progress-output` 时，本程序在标准错误上的错误、警告和说明（包括参数错误）也写成 JSON 行；部分解码器等外部库自行输出的内容仍可能出现，读取时应跳过。

| 退出码 | 含义 |
| --- | --- |
| 0 | 成功 |
| 1 | 参数错误 |
| 2 | 文件错误 |
| 3 | 输入或范围无效，或修复无法改善 |
| 4 | 检测到错误 |
| 5 | FFmpeg 运行库不可用 |
| 130 | 已取消 |

按 Ctrl+C、收到 SIGTERM（要求结束进程，例如来自服务管理器）或 SIGHUP（终端关闭）时都同样取消正在执行的命令，由命令清理后以 130 退出。再次发送则立即结束进程。

## FFmpeg 运行库

`probe` 的轨道详情、`mediainfo`、`audio`、`remux`、`transcode` 和 `snapshot` 需要 FFmpeg 9；`cut` 与 `export` 在帧精确剪辑、输出 MKV 或 MP4、读取 TS 以外的来源或重建音轨（`--dolby-e`、`--merge-stereo`）时也需要。流水线构件静态链接了 FFmpeg，不需要其他文件，帮助中也不列出 `--ffmpeg-root`。未内置 FFmpeg 的开发构建按以下顺序查找运行库：

1. `--ffmpeg-root <目录>`：只使用这个目录，运行库可以在目录本身或其 `lib` 子目录中。
2. `tscutter` 可执行文件所在的目录。
3. 环境变量 `TSCUTTER_FFMPEG_ROOT`，然后是 `FFMPEG_ROOT`。
4. macOS 和 Linux 上的系统库目录。

找不到运行库时，命令以退出码 5 停止，并列出缺少的库。TS 的检查（对 TS 运行 `probe`、节目列表和 `check`）没有 FFmpeg 也能完成；给了 `--ffmpeg-root` 时，还会说明该目录为何不可用。

## 输入与输出

每个命令只有一种指定输入的写法。只有一个主输入的命令用位置参数；`concat` 的全部位置参数都是输入，按顺序拼接；`repair` 的位置参数是要修复的录制，每个辅助源用 `--donor` 给出；`remux` 的每个来源都用 `-i`/`--input` 给出，按给出的顺序从 0 编号，不接受裸路径。单文件输出一律用 `-o`/`--output`，没有位置输出。`extract` 用 `--pid PID=路径` 为每条轨道指定输出，`export --queue` 写到队列保存的目标，或写进 `--output-dir`。

只给输入时，命令显示有助于补全参数的信息（见上表），不写任何文件。这些查看复用命令本身的读取逻辑，只读文件开头：TS 的节目不需要 FFmpeg，只有其他媒体的轨道需要。给了 `cut --range`、`merge --segment`、`copy-range --start-byte`、`filter --keep-pid`、`concat --overlap` 等作业参数却没有 `-o` 时，命令在读取任何文件之前以参数错误（退出码 1）停止。`-o` 所在的目录不存在时，同样在读取之前按文件错误（退出码 2）报告。`snapshot` 总要写出图片，`-o` 必填。`remux` 不给 `-o` 是预览，`extract --pid PID=路径` 和 `export --queue` 按给定的目标写出，`repair` 和 `timeline` 可用 `--analyze-only` 查看深入分析报告。

目标已存在时默认拒绝（退出码 2），提示可加 `--overwrite`。所有写文件的命令都接受 `--overwrite`，替换方式与桌面端确认替换后相同：检查通过后，在开始写出时删除旧文件（删除目录项后新建，其他硬链接的数据不受影响），或在完成的临时文件发布时直接替换。之后命令失败时旧文件不会恢复。输出与任一输入是同一文件，或目标是文件夹时，仍然拒绝。`--overwrite` 作用于命令写出的全部文件，包括 `extract` 的各条轨道、`export --queue` 的目标和单独的 FLAC 文件；没有给出输出（`-o`、`--pid` 或 `--queue`）时按参数错误报告。

```
tscutter cut recording.ts
tscutter cut recording.ts --range 10:20 -o clip.ts
tscutter merge recording.ts -o joined.ts --segment 0:3760000:0:10 --segment 7520000:11280000:20:30
tscutter concat part1.ts part2.ts part3.ts -o full.ts
tscutter repair damaged.ts --donor backup1.ts --donor backup2.ts --analyze-only
tscutter export editing.tscut
```

`cut --range 起点:终点` 使用播放秒数，`merge --segment` 使用字节偏移和秒数，`filter --keep-pid` 和 `extract --pid` 使用 TS PID，`remux --track` 使用 来源:流，流是 remux 列表或 `probe` 显示的 FFmpeg 流索引。完整语法和示例见 `tscutter help <命令>` 或 `tscutter <命令> --help`。

## 轨道摘要与完整媒体报告

```
tscutter probe recording.mkv
tscutter probe recording.ts --programs
tscutter mediainfo recording.mkv
tscutter mediainfo recording.ts > report.txt
```

默认 `probe` 列出原始 FFmpeg 流索引、类型、编码，以及存在时的语言、标题和默认标记。可可靠获取时另列 TS PID：**remux --track 使用 FFmpeg 流索引（写成 来源:流）；extract --pid 使用 TS PID**。不可选择的数据流仍可见，可选轨道不会因此重新编号。TS/M2TS 保留包布局和加扰字段；`--programs` 继续展开 TS 节目和 PID。缺少 FFmpeg 时，TS/M2TS 探测仍成功，并在标准错误提示无法提供轨道详情；MKV/MP4 等需要 FFmpeg 的容器则明确失败（退出码 5）。格式分流使用有界内容证据，不由文件名决定：TS/M2TS 改名为 `.mp4` 或无后缀仍保留传输流字段，MKV/MP4 改名为 `.ts` 仍需要 FFmpeg 并显示真实容器。偶然的短同步序列不能确认 TS；真正的 204 字节 TS 仍不受支持（退出码 3）。文件级加扰标记描述有界探测窗口，不代表每个 PID 都加扰。部分加扰 TS 在 FFmpeg 可用时，仅列出窗口内确认有明文 PES 载荷且未观察到加扰载荷的 PID 所对应轨道，保留原始 FFmpeg 流索引；隐藏音频不会令明文视频重新编号。仅有 PMT 声明不足以证明轨道可选。全加扰或仅有节目表时，可以只返回 TS 信息而不列流索引，并在标准错误说明限制；这不扩展 remux 导出加扰轨道的能力。

probe 仅生成简明的解复用摘要，不生成完整报告或进行 HDR 数据包抽样。

`mediainfo` 与桌面媒体信息窗口共享普通本地文件报告：分节、字段和顺序相同，包含节目、HDR/Dolby Vision、AV3A 和加扰 TS 处理。正文沿用桌面格式及英文字段；`--lang` 控制 CLI 帮助和诊断。不需要外部 mediainfo 或 ffprobe 程序。

**mediainfo 即使重定向标准输出，也始终默认输出 UTF-8 分节文本**。使用 `--format json` 获取结构化媒体信息。mediainfo 需要 FFmpeg，参见 [FFmpeg 运行库](#ffmpeg-运行库)。

## 音轨探测

`tscutter audio` 探测音轨，不写任何文件。用 `cut` 转码杜比 E 或合并拆分的 5.1 之前，先用它确认：

```
tscutter audio recording.ts
tscutter audio recording.ts --merge 0x0101,0x0102,0x0103
tscutter audio recording.ts --format json
```

每条音轨列出：
- TS PID、所属节目、编码、声道数和语言；
- 是否静音。与桌面端静音检测相同，在全片均匀抽取若干小段判断；只在这些小段以外有声音的音轨可能被报为静音；
- SMPTE 302M 轨是否承载杜比 E：配置（例如 `5.1 + 2.0`）、各声道组的峰值，以及 `cut --dolby-e` 会为它写出的默认输出（保持该声道组布局的 AC-3）；
- 可以合并的立体声音轨（同一节目中采样率相同的 MPEG 音频、AAC、AC-3 或 E-AC-3）：哪个声道只有低频（LFE），以及是否单声道、测试音或与其他音轨内容相同。

有三条以上合并候选的节目给出合并分析，与桌面端多轨合并窗口相同。恰好三条候选时直接检查这三条；多于三条时逐个组合检查，只有一种组合能推出映射才给出建议。`--merge` 改为检查给定的三条音轨。结论为：
- `suggested`：可以推出映射；
- `ambiguous`：有多种组合符合；
- `none`：没有组合符合；
- `not-surround`：有静音、单声道或内容重复的音轨；
- `tone-only`：全是测试音；
- `undetermined`：没有只有低频的声道，例如抽样处的 LFE 是静音；
- `too-many`：候选太多，没有逐个组合检查。

建议的映射按 `--merge-stereo` 的写法给出：依次为前置（L/R）、中置与低音（C/LFE）、环绕（Ls/Rs），左右需要互换的 PID 后加 `s`。分析只供判断；与桌面端一样，是否合并由用户决定。

`audio` 需要 FFmpeg。`--format json` 的键名和取值不随 `--lang` 变化。

## 截取画面

`tscutter snapshot` 把视频画面保存为 PNG 或 JPG 图片，与桌面端截图相同：HDR 与杜比视界画面按预览所用的映射转为 SDR，非方形像素校正为方形像素（采样宽高比 64:45 的 720×576 画面输出 1024×576），不做去隔行。

```
tscutter snapshot recording.ts -o cover.png
tscutter snapshot recording.ts -o frame.jpg --at 00:12:30.500 --quality 85
tscutter snapshot recording.ts -o shots --at 10 --at 95.5 --at 01:02:03
tscutter snapshot recording.ts -o shots --count 12 --width 640
tscutter snapshot recording.ts -o shots --every 60 --keyframe --image-format jpg
```

- 时间与 `cut --range` 相同，是相对所选视频播放起点的秒数；`--at` 也可写成 `HH:MM:SS.mmm`（或 `MM:SS`）。每个时间截取在该时刻或之后显示的第一帧，即帧精确剪辑从该时刻开始时的第一帧；`--keyframe` 改为截取不晚于该时刻的最后一个关键帧。不给 `--at`、`--count` 和 `--every` 时截取第一帧。
- `--count N` 把视频等分为 N 份，取每份的中点，与桌面端缩略图相同。`--every S` 在视频结尾之前的 0、S、2S…… 秒各截一张。落在同一画面上的时间只输出一张，图片按显示顺序列出。晚于视频结尾的时间按错误处理（退出码 3），不写任何文件。
- 只截一张时，`-o` 是图片文件（`.png`、`.jpg` 或 `.jpeg`）或已有的文件夹。使用 `--count`、`--every` 或多个 `--at` 时，`-o` 是文件夹，不存在时自动创建。文件夹中的图片按画面时间命名为 `<来源>_<HH.MM.SS.mmm>.<png|jpg>`，与桌面端的默认文件名相同。
- 格式取 `--image-format`，其次取 `-o` 的扩展名，都没有时为 PNG。JPG 质量为 1–100（`--quality`，默认 90，与桌面端相同）。`--width` 或 `--height` 缩放图片并保持显示宽高比，两者只能给一个。
- `--program` 和 `--video-pid` 与 `cut` 相同地选择视频。已有图片只在给了 `--overwrite` 时替换。图片先写入临时文件，全部画面截取成功后才发布。

`snapshot` 需要 FFmpeg。与桌面端相同，不会完整读取文件：只读视频开头确定时间轴起点，之后只在每个截图时刻附近读取并解码。`cut` 和 `export` 也按同样的方式定位剪辑点。

## 节目与合并

先列出多节目 TS 或 M2TS 的节目，再从多个区间导出其中一个节目：

```
tscutter probe recording.ts --programs
tscutter merge recording.ts -o news.ts --program 1024 --segment 0:3760000:0:10 --segment 7520000:11280000:20:30 --audio-delay-ms 120
```

`probe --programs` 列出各节目号、SDT 中的名称、PMT 与 PCR PID 以及视频和音频 PID（PID 以 `0x` 十六进制表示；DVB 用描述符标记的私有流如 AC-3 也计为音频）。`merge --segment` 每个区间写成 `<起始字节>:<结束字节>:<起始秒>:<结束秒>`。桌面端剪辑点可用 `cut --points` 导出。`--program` 只写出该节目，PAT、PMT 和 SDT 按该节目重写，默认使用该节目的第一个视频流，也可用 `--video-pid` 指定该节目的其他视频流。`--audio-delay-ms`（-5000 到 5000，正数表示声音推后）只改写所选节目的音频 PES 时间戳；多节目输入须用 `--program` 指定延迟节目。切点附近的节目表没有列出该节目时，按文件开头的节目表确定它的音轨；仍无法确定时命令报错，不写出文件。结果中的 `audio_delay_pids` 列出实际延迟的音轨。只有指定 `--overwrite` 时才替换已有文件；失败或取消时只删除本次产生的半成品。`merge` 按字节区间合并片段。手动按时间剪辑时，`cut --range` 默认按关键帧剪辑，加 `--frame-accurate` 改为帧精确剪辑。`cut --points` 与 `export` 按文件保存的剪辑模式执行；队列中每项使用各自保存的模式。

## 拼接完整 TS 文件

`concat` 按参数给定的顺序拼接两个或更多完整 TS 文件；`merge` 继续处理单个源文件内的多个字节区间。两者输出 TS 都无需 FFmpeg。

```
tscutter concat part1.ts part2.ts part3.ts -o full.ts
tscutter concat live-cut.ts replay-cut.ts -o out.ts --join-cc
tscutter concat part1.ts part2.ts -o full.ts --overlap exact
tscutter concat part1.ts part2.ts -o full.ts --overlap content
tscutter concat part1.ts part2.ts part3.ts -o full.ts --overlap exact --append-unmatched
```

`-o` / `--output` 必填。输入不排序、不自动去重，重复指定的文件会重复处理。不指定 `--overlap` 或 `--join-cc` 时，默认走快速流式复制，输出各输入依次连接的全部字节，不执行重叠分析或逐包 CC 处理。本工具只支持对齐的 188 字节 TS，每个文件至少五包；M2TS 等其他包布局会被明确拒绝。

`--overlap exact` 使用桌面拼接工具的严格尾部/头部字节匹配，始终比较原始包。默认只裁经过验证的重叠；同时指定 `--join-cc` 时，在确定裁剪位置后接续 CC，不改变匹配条件。`--overlap content` 使用其内容匹配，允许连续计数器（CC）差异与录制前缀，并在已匹配的接缝改写 CC。两种模式沿用桌面端默认 1024 MiB 搜索窗口和有界、复用缓冲。先分析全部接缝，再直接使用这份分析写出，不重复搜索；逐个打开、关闭分片，支持大量小分片。

存在无法可靠匹配的接缝时，默认以退出码 3 失败，指出实际参考文件与当前文件，不发布输出。`--append-unmatched` 只在显式启用 `--overlap` 时有效：未匹配的分片从字节零追加，未指定 `--join-cc` 时保留这些分片的全部字节与原始 CC；同时指定时接续 CC，已匹配接缝仍跳过重叠。内容模式也会从原样追加的分片记录 CC 状态，以便衔接后续已匹配的接缝。某个输入被完全包含时，下一处接缝使用引擎保留的参考文件，未必是参数中紧邻的前一个文件。

`--join-cc` 独立控制按 PID 接续接缝处的 CC，本身不触发重叠分析，也不授权追加未匹配文件。直播和重播已人工选好切点时，可运行 `tscutter concat live-cut.ts replay-cut.ts -o out.ts --join-cc`，两份文件全部保留。以每个 PID 实际已写出的最后一个包为基准，对后段施加固定模 16 偏移：例如最后一个带负载包为 7，后段 12、13、15 会变成 8、9、11，段内跳号保留。沿用仅适配字段包的计数规则，空包 PID 不改写，首次出现的 PID 保留原始起点，完全被裁掉的文件不提供计数基准。接续 CC 本身只改 CC 位，不改变字节数，保留负载、包顺序和 PCR/PTS/DTS；这不修复缺包或时间戳跳变，也不保证无缝播放。

| 模式/接缝 | CLI 默认 CC | 桌面默认 CC | 用户可覆盖项 |
| --- | --- | --- | --- |
| 直接拼接 | 保留 | 保留 | `--join-cc` / CC 复选框 |
| 严格匹配的已匹配接缝 | 保留 | 保留 | 确定裁剪后由 `--join-cc` / CC 复选框接续 |
| 内容匹配的已匹配接缝 | 自动接续 | 自动接续 | 已匹配接缝始终接续 |
| 允许追加的未匹配接缝 | 保留 | 内容模式接续，严格模式保留 | CLI 加 `--join-cc`；桌面复选框可选择接续或保留 |

重叠模式下仍须 `--append-unmatched`（桌面须勾选允许追加）才能写出未匹配文件，单独接续 CC 不会绕过拒绝。桌面 CC 控件的标签和提示说明当前作用范围；各模式下的手动选择在当前窗口生命周期内保留，不因分析、刷新或切换语言而重置，不新增全局配置。

重叠模式摘要逐个列出实际参考路径、当前路径和实际跳过的字节数。跳过量是写出的追加偏移，包括内容模式下跳过的录制前缀。直接拼接的 JSON 结果中，`joins` 为空数组。

输出不能与任一输入相同；未指定 `--overwrite` 时也不能是已有文件。分析及写入时按快照检查输入大小和修改时间。先在目标目录中创建独占临时文件，再发布（只有指定 `--overwrite` 时才替换目标）；失败、取消、输入变化或其他进程抢占目标时，仅清理本次临时输出，保留输入，未指定 `--overwrite` 时也保留已有目标。这沿用现有单输出发布策略，不使用 `extract` 的多轨回滚和 Windows 文件身份逻辑。

## 原始 ES 提取

先用 `probe --programs` 查询 PID，再一次读取并分别导出多条轨道，无需 FFmpeg：

```
tscutter probe recording.ts --programs
tscutter extract recording.ts --pid 0x0101=audio.aac
tscutter extract recording.m2ts --pid 0x0100=video.h264 --pid 257=audio.aac
tscutter extract recording.ts --pid "0x0101=D:\Exports\audio=main track.aac" --format json
```

`--pid PID=路径` 至少给出一次，每条轨道重复一次。PID 支持十进制和 `0x` 十六进制，范围为 0–8190。每项只在第一个 `=` 处分割，后面的空格、Windows 盘符及文件名中的 `=` 均完整保留；含空格时请为整项加引号。输出是移除 TS 包头和 PES 头后的原始负载，不转码、不转换容器，扩展名不改变输出字节。桌面端和 CLI 共用提取引擎，支持 188 字节 TS、192 字节 M2TS、非零同步偏移、跨包 PES 头、重复包处理，以及传输错误、连续计数错误和失步恢复。显式指定的 PID 按整份录制处理，即使中途改变节目归属也继续提取。

写入前检查整批参数和路径，拒绝重复 PID（十进制和十六进制的同一 PID 也算重复）、指向同一文件的输出、输入与输出相同，以及（未指定 `--overwrite` 时）已有目标。每条轨道先写入目标目录中的独占临时文件，所有请求 PID 都写出负载后才发布；任一轨道为 0 字节时整批以退出码 3 失败，指出对应 PID，不生成其他轨道的最终文件。失败或取消时清理本次临时文件，回滚本次已发布且仍拥有的输出，保留用户原文件和其他进程创建的目标。文件已被替换，或无法安全确认文件身份并删除时，保留文件并向 stderr 提示具体路径。`extract` 目前仅在 Windows 启用按文件句柄安全删除；其他平台会保留临时文件和需要回滚的已发布轨道，并逐一提示保留路径。`cut` 和 `export` 的最终输出（包括 FLAC）也采用同样的保守回滚。中间 TS 使用独占工作目录，参见 [cut](#cut)。按节目筛选时，临时文件同样按此规则清理。可恢复异常按引擎规则处理和计数，不单独导致失败。

成功摘要包含每个 PID、输出路径、实际写出字节数，以及各轨的传输、连续计数、重复包、无效包、无效 PES 头和加扰包计数。JSON 顶层的 `bytes_written` 是各轨写出量的总和。

## 节目与 PID 筛选

`tscutter filter` 把整份录制中的一个节目或选定的 PID 写成新文件，不需要剪辑区间。

```
tscutter probe recording.ts --programs
tscutter filter recording.ts -o news.ts --program 1024
tscutter probe news.ts --programs
tscutter filter recording.ts -o selected.ts --keep-pid 0x0100 --keep-pid 0x0101
tscutter filter recording.ts -o selected.ts --keep-pid 0x0100 --no-service-info
```

`--program` 和 `--keep-pid` 必须且只能指定一个：
- `--program` 与桌面端节目筛选相同。PAT、PMT 和 SDT 按该节目重写，EIT 只保留该节目的节目单，保留该节目的各条流和 PCR，其他节目的内容都不写出。TS 和 M2TS 来源保持原有包格式（188 或 192 字节）。
- `--keep-pid` 与桌面端 PID 过滤相同。可重复使用，接受十进制或 `0x` 开头的十六进制，同一 PID 给出多次只算一次。保留选定的 PID，并按它们重写 PAT 和相关节目的 PMT。节目的 PCR 位于未选的 PID 上时（例如只选音轨、时钟在视频 PID 上），只从该 PID 保留 PCR，不带出它的负载，PMT 仍以它为 PCR PID。服务信息 PID（DVB 的 0x0010–0x0014 和 ATSC 的 0x1FFB）原样保留，`--no-service-info` 时不保留。PID 过滤只支持 188 字节 TS。
- 两种方式都跟随源中节目表的变化。PMT 更新增加、删除或移动轨道，或节目在录制中途开始、结束时，输出的节目表和保留的包都按当时生效的 PAT 与 PMT；CRC 错误的表不生效。选择单独的 PCR PID（只承载时钟、不在节目流列表中）也会选中它所属的节目，PAT 与该节目的 PMT 随之写出。PCR PID 为 0x1FFF 表示节目没有 PCR，PMT 中保留该值。`--keep-pid` 时，录制后段才出现的服务信息 PID 也会保留，`--no-service-info` 时不保留；显式选择的 PID 始终保留。

结果按实际写出的内容列出。`--program` 列出节目、结束时生效的 PMT 与 PCR PID（节目无 PCR 时 JSON 的 `pcr_pid` 为 null，节目已撤销且尚未恢复时 `pmt_pid` 和 `pcr_pid` 都为 null）、写出的各条流 PID（`stream_pids`）、输出中的全部 PID（`output_pids`）和包长。`--keep-pid` 列出请求的 PID（`requested_pids`）、输出中的 PID（`output_pids`）、只写出了 PCR 的 PID（`pcr_only_pids`）、自动加入的服务信息 PID（`service_info_pids`）以及输出 PAT 列出过的节目（`programs`）。文件开头找不到所选节目或 PID 时会继续读取，直到它出现或读到文件结尾。节目不存在，或 PID 在输入中没有数据包（只在 PMT 中声明不算）时，退出码为 3，不创建文件。结果先写到目标目录中的临时文件，完成后才成为目标，输入不会被改动，已有目标只在指定 `--overwrite` 时替换。

## TS 流编辑

用 `edit` 修改一份 188 字节 TS 的节目表和轨道标识。查看结构无需 FFmpeg，报告中的原节目号和 PID 可直接用于下一条命令。用 `filter` 提取节目或指定 PID，用 `remux` 更换容器或混合多个来源的轨道。

```
tscutter edit recording.ts
tscutter edit recording.ts --detect-codecs --format json
tscutter edit recording.ts --fix-codecs -o fixed.ts
tscutter edit recording.ts --codec 0x01F6=ac3 --codec 0x01F7=av3a -o corrected.ts
tscutter edit recording.ts --map-pid 0x0101=0x0201 --language 0x0101=eng -o edited.ts
tscutter edit edited.ts
tscutter check edited.ts
```

所有选择器引用输入中的原节目号或 PID。选项排列顺序不影响结果，PID 可用十进制或 `0x` 十六进制。同一选项可重复指定不同目标。

| 选项 | 作用 |
|---|---|
| `--map-pid PID=PID` | 修改基本流 PID。对它的 PCR 引用自动跟随。 |
| `--pmt-pid N=PID` | 按原节目号 `N` 修改 PMT PID。 |
| `--map-program N=N` | 修改原节目号。 |
| `--service-name N=名称`、`--provider-name N=名称` | 按原节目号设置服务信息。名称含空格时用引号包住整个值，只按第一个等号分割。 |
| `--language PID=代码` | 设置三字母语言代码。 |
| `--detect-codecs` | 比较节目表声明和实际编码。单独使用时只输出检测报告。 |
| `--codec PID=名称` | 修改指定原始 PID 的编码声明，可重复使用。 |
| `--fix-codecs` | 自动修正保留轨道中确认的声明错误。同一 PID 优先采用 `--codec` 指定的编码。 |
| `--transfer PID=名称` | 改写 HEVC 已有色彩描述中的传输特性：`bt709`、`bt601`、`srgb`、`pq` 或 `hlg`。改写后参数集长度须保持不变。 |
| `--drop-program N`、`--drop-pid PID` | 删除节目或基本流。如果删除的轨道承载保留节目的 PCR，仍保留所需时钟。 |

编码名称可选 `mpeg1video`、`mpeg2video`、`mpeg4video`、`h264`、`hevc`、`cavs`、`avs2`、`avs3`、`mpeg1audio`、`mpeg2audio`、`aac` (ADTS)、`aac_latm`、`ac3`、`eac3`、`dts`、`av3a`、`dvb_subtitle`、`dvb_teletext`。

检测使用 FFmpeg 9，从开头最多采样 20 MiB，结果只代表采样范围。修改编码声明直接复制压缩数据。手动指定编码通常无需 FFmpeg，缺少字幕或图文电视页号时会探测对应轨道。自动修正跳过无法确认、编码冲突或缺少页号的轨道。加扰轨道可查看检测状态，写出前须用 `--drop-pid` 排除。

例如，同时指定 `--map-program 101=201` 和 `--service-name "101=News HD"` 时，改号和改名都作用于原节目 101。等号后留空可清除名称或语言。DVB 字幕和图文电视的必填语言字段清除后写为 `und`。编辑共用的基本流 PID 时，改动应用于所有引用它的保留节目。保留的节目须各自使用不同的原 PMT PID。

默认紧凑输出并保留 EPG，节目号变更时同步修改 EIT 引用。`--preserve-packet-count` 用空包填补未使用的位置以保持包数。此模式下改号或删除节目时须加 `--drop-epg`。`--drop-epg` 同时清除 SDT 中所有输出服务的 EIT 标志。编辑计划依据文件开头读到的节目表；若保留的节目之后在 PAT 中的条目、PCR PID、PMT 中的基本流、节目描述符或保留轨道的描述符（按 `--language` 修改后比较）发生变化，或出现新节目，命令按无效输入停止，指出节目与变化，不留下输出。节目表在探测范围内就已变化、文件开头与计划不同时同样停止，提示会单独说明。只改版本号的 PMT 不影响编辑；只涉及已删除节目的变化、已删除轨道的消失也不影响。已删除轨道改用新 PID 时按新增基本流处理。写出需要 `-o` 和至少一项编辑或输出策略。结果列出输出模式、包数及标识变更。

## 多源修复

`tscutter repair` 用同一节目的其他录制修复受损的录制。它与桌面端多源修复窗口使用同一套修复引擎：

```
tscutter repair damaged.ts --donor backup1.ts --donor backup2.ts
tscutter repair damaged.ts --donor backup1.ts --donor backup2.ts --analyze-only
tscutter repair damaged.ts --donor backup.ts -o fixed.ts
tscutter repair damaged.ts --donor backup1.ts --donor backup2.ts -o fixed.ts --match-large-gaps
```

位置参数中的文件是参考源，即要修复的录制：保留它的轨道、节目信息和时间轴，受损或缺失的包从 `--donor` 给出的辅助源中获取。省略 `--analyze-only` 和 `-o` 时，`repair` 列出参考源及已给出的辅助源，仅给参考源即可查看。深入分析和修复都至少需要一个 `--donor`。同一文件只能指定一次。多个辅助源都能覆盖同一处时，优先使用错误较少的，其次是排在前面的。只支持 188 字节 TS；M2TS 及其他包长会被拒绝，退出码为 3。默认设置与修复窗口加入文件后相同：参考源全部轨道，保留节目信息，分析时归一化时间轴，输出时修复时间轴。大段缺口（缺失 1 秒到 10 分钟）只在指定 `--match-large-gaps` 时匹配，这会再次读取辅助源；匹配后能补全全部或部分轨道的缺口会被补齐，与窗口的默认勾选相同。

`--analyze-only` 与 `-o`/`--output` 互斥。`--analyze-only` 报告各来源的错误数、参考源中有异常区域的轨道及其中有辅助源候选的数量、大段缺口及其匹配结果，以及写出时会补齐的内容（`planned_gaps`、`planned_regions`、`planned_long_gaps`）。它不创建任何文件，没有可修复的内容也是成功的结果。指定 `-o` 时边写出边复检，报告给出修复前后的错误数（`errors_before`、`errors_after`）和实际补齐的内容。部分修复视为成功，没有辅助源能覆盖的问题会留在输出中。未指定 `--extend` 时，没有辅助源能覆盖任何问题，或复检没有改善时，命令以退出码 3 失败，不写出文件。

默认只输出参考源的范围。加 `--extend` 可在修复缺包的同时，将输出扩展至已对齐来源的合并覆盖范围；例如：

```
tscutter repair live.ts --donor replay.ts --extend --analyze-only
tscutter repair live.ts --donor replay.ts --extend -o combined.ts
```

扩展按唯一的 PES 内容和固定时间偏移确定接缝，支持首尾交错及经多个来源继续延伸，重叠区优先保留参考源。输出仍使用参考源的轨道和 PID，保留其音画偏移。分析报告中的 `coverage` 给出预计时长、新增片头／片尾、各区间使用的来源、未采用的扩展及尚未覆盖的区间。不能可靠对齐全部轨道、时钟存在变化或扩展区间含损坏时会明确报告，不会直接拼入。达到每轨 1,000,000 个 PES 锚点的索引上限时也会报告并跳过扩展。缺少的内容保留原时间间隙。即使参考源没有错误，只要覆盖范围增加且复检未新增错误，也能输出；没有修复或扩展收益时仍返回退出码 3。覆盖索引只在指定 `--extend` 时建立，并复用修复主扫描及 PES 指纹，写出不生成中间媒体文件。

目标不能与参考源或任何辅助源相同，未指定 `--overwrite` 时也不能已存在；读取任何内容前检查一次，写出前再检查一次。结果先写到目标目录中的临时文件，复检通过后才移动为目标，只有指定 `--overwrite` 时才替换已有文件。取消、失败、没有改善或目标在此期间被创建时，输入和已有文件保持不变，只删除该临时文件。

## 时间轴修复

`tscutter timeline` 修复单份录制的时钟问题；`repair` 则用同一节目的其他录制补齐受损或缺失的媒体内容。

```
tscutter check recording.ts
tscutter timeline recording.ts
tscutter timeline recording.ts --analyze-only
tscutter timeline recording.ts -o fixed.ts
tscutter check fixed.ts
```

省略 `--analyze-only` 和 `-o`/`--output` 时，`timeline` 显示 TS 包结构和节目。`--analyze-only` 用于深入分析，`-o` 用于修复并写出，两者互斥。分析报告会列出每个时钟问题（临时 PCR 偏移、PCR 渐进漂移或持续时钟跳变）的相关信息。

- 所在的 PCR PID；
- 时间与包序号区间（持续到文件结尾的问题以 `eof` 结束）；
- 修正量；
- 能否修复；
- 是否影响流时间戳（`timestamps=yes`）。

时间是修正后时间线上的位置。录制中途换到另一台服务器时，时钟可能来回跳变多次；只要后来回到原来的时间线，中间各段都会接回去。超过 10 秒的向前跳变如果没有再回来，可能是录像缺了内容，不作修正，在报告末尾另外列出。

`--analyze-only` 不创建文件，没有问题的文件同样算成功。

加 `-o` 时修复 PCR，并与桌面端时间轴修复一样，在问题影响流时间戳时同步修正相应的 PTS/DTS。`--pcr-only` 只修复 PCR，不改 PTS/DTS。例如 PCR 和 PTS/DTS 在某处一起倒退 5 秒并一直保持时，默认输出把该处之后的 PCR 和 PTS/DTS 都后移 5 秒，之前的内容不变；加 `--pcr-only` 时只移动 PCR，`check` 仍会报告 PTS/DTS 倒退。

结果列出已修复的问题、改写的 PCR 与 PTS/DTS 数量，以及剩余的 PCR 错误和警告。没有可修复的问题时，命令失败，退出码为 3，不写出文件。只支持 188 字节 TS；M2TS 等其他包长在创建任何文件之前就以退出码 3 拒绝。结果先写到目标目录中的临时文件，完成后才成为目标，输入不会被改动，已有目标只在指定 `--overwrite` 时替换。

## 剪辑与工程导出

`tscutter cut` 按时间保留或删除一个视频中的若干范围，结果写成新文件；`tscutter export` 导出桌面端保存的工程（`.tscut`）。两者都使用桌面端的导出与保留/删除规划，都不会修改工程或剪辑点文件。

```
tscutter cut recording.ts -o highlights.ts --range 10:20 --range 35:40
tscutter cut recording.ts -o no-ads.ts --range 10:20 --range 35:40 --remove
tscutter cut recording.ts -o no-ads.ts --range 35: --remove
tscutter cut recording.ts -o no-ads.mkv --range 10:20 --range 35:40 --remove --frame-accurate
```

每个 `--range 起点:终点` 以秒为单位，可带小数（小数点用 `.`），从所选视频的开头算起。保留的范围包含终点显示的画面，与桌面端的出点相同。时间按桌面端显示的毫秒比较，照某一帧显示的时间填写终点即选中这一帧；删除的范围是 `[起点, 终点)`，终点画面同样保留。`起点:`（如 `35:`）表示到文件结尾。同一成品内的范围不论给出顺序，都与桌面端合并导出一样按素材中的位置排列；实际切口重叠或相接的范围只写一次，仍有间隔的范围各自成段。以 A = `2.5:4.5`、B = `7.2:9.3` 为例，`--range B --range A` 先播放 A 再播放 B，`--range A --range A` 只写一次 A。加 `--remove` 时删除这些范围，其余部分按原顺序拼接，也可以从 0 开始删或一直删到结尾。全部删光时退出码为 3，不写文件。负数、终点不大于起点、起点为空都是参数错误。结果中 `requested` 原样列出请求（B、A 仍是 B、A；A、A 仍是两项），`kept` 按播放顺序列出成品中的片段，`segments` 是实际写出的段数：A、A 得到两个 requested、一个 kept、一个 segment。

默认与桌面端一样按关键帧剪辑，不重新编码：
- 起点退到不晚于它的关键帧；
- 保留范围以不晚于终点的关键帧画面结束，并包含这一画面；
- 删除范围之后，从不晚于删除终点的关键帧恢复输出，这一关键帧保留；
- 某个 `--range` 的起点和终点退到同一个关键帧时，终点改为下一个关键帧（之后没有关键帧时到文件结尾），保留和删除都是如此。例如关键帧在 2 秒和 3 秒时，`--range 2.2:2.4 --remove` 删除 2–3 秒，从 3 秒的关键帧恢复输出；`--range 2.2:2.4` 则保留 2 秒到 3 秒的关键帧画面（含该画面）。

加 `--frame-accurate` 时改按显示时间取舍：恰在保留起点和终点显示的帧都保留；恰在删除起点显示的帧被删除，恰在删除终点显示的帧保留。只重新编码切口附近的帧。例如 29.97 帧/秒、每 30 帧一个关键帧的视频，使用 `--range 2.5:4.5 --remove`：

| 方式 | 删除的帧 |
| --- | --- |
| 默认（关键帧） | 第 60–119 帧 |
| `--frame-accurate` | 第 75–134 帧 |

TS 来源可写成包长相同的 TS（188 字节包为 `.ts`，也可用 `.tp` 或 `.trp`；192 字节包为 `.m2ts`），也可写成 `.mkv` 或 `.mp4`。MP4、MOV、MKV、WebM、AVI、FLV 等其他来源写成 `.mp4`、`.mov`、`.m4v`、`.mkv` 或 `.webm`，目标容器须能放下来源的轨道；也可以写成 `.ts`（188 字节包），此时 TS 放不下的轨道（文字字幕、PGS 字幕、封面、附件、FLAC 和 PCM 音轨等）不输出，并在标准错误列出，视频为 AV1、VP9、VC-1 或 ProRes 时报错。这些来源不能写成 `.m2ts`。关键帧剪辑和帧精确剪辑都将剪出的 TS 直接送入 MKV 或 MP4 封装器，包括多段合并、删除后保留的区间、`--program` 和 `--exclude-pid`。排除的轨道在建立输出轨道时按 TS PID 去掉。除关键帧剪辑的多段合并外，结果与先剪成 TS 再封装该文件相同；多段合并时后面各段会提前接上，接缝处的画面不留空档。音轨重建（`--dolby-e`、`--merge-stereo`）在剪出的 TS 送往封装器的途中完成，生成的轨道和 PID 与写成 TS 时相同，FLAC 音轨直接放在 MKV 或 MP4 中。输出 MP4 时，封装器从实际剪出数据的有界包前缀恢复保留音轨中缺失的 AV3A 配置，再按原顺序写出这些包。如果配置尚未恢复、前缀已达到包数或字节数上限，命令会在内存中另外生成一遍同样的片段来查找配置，找到后立即停止，原来的片段继续封装。整个过程都不写中间 TS。帧精确剪辑需要修正视频 DTS 时，无法同时重建音轨，命令会在写出前报错。TS 工程的时间线导出沿用同样的规则。MP4、MKV 等来源的工程按上面这些来源的规则写出，包括 `.ts`。

与桌面端导出设置一样，可以去掉轨道、设置音轨和字幕的语言或移动音频：

```
tscutter probe recording.ts
tscutter cut recording.ts -o clip.ts --range 10:20 --exclude-pid 0x0102 --exclude-pid 0x0103
tscutter cut recording.ts -o clip.ts --range 10:20 --audio-language 0x0101=yue
tscutter cut recording.ts -o clip.ts --range 10:20 --subtitle-language 0x0104=chi
tscutter cut recording.ts -o clip.mkv --range 10:20 --audio-delay-ms 120
```

- `--exclude-pid PID`（仅 TS 和 M2TS 来源，可重复，十进制或 `0x` 十六进制）不输出该轨道（默认的 `tscutter probe` 列出每条轨道的 TS PID）：去掉它的包和 PMT 中的条目；它承载节目的 PCR 时，PCR 保留在不带负载的包中。PID 须是输入开头节目表中列出的轨道，指定 `--program` 时须属于该节目；所剪的视频始终输出。同一 PID 给出多次（包括十进制和十六进制两种写法）只算一次。MP4、MKV 来源请用 `tscutter remux --track` 选择轨道。
- `--audio-language 轨道=代码`（可重复）为该音轨写入三字母语言代码，例如 `0x0101=yue`，与桌面端导出设置中的轨道语言相同。TS 和 M2TS 来源的轨道写 PID（十进制或 `0x` 十六进制），MP4、MKV 等其他来源写流序号，`tscutter probe` 都会列出。只改变语言标记，声音原样复制，没有列出的音轨保持原来的语言。该轨道须是输入中的音轨，不能同时出现在 `--exclude-pid` 中；`--dolby-e`、`--merge-stereo` 生成的新音轨在它们自己的输出中写语言。
- `--subtitle-language 轨道=代码`（可重复）为该字幕轨写入语言，写法和规则与 `--audio-language` 相同，字幕数据原样复制。一条 DVB 字幕或图文电视轨道可以按页包含多种语言，这样的轨道不能改成一种，指定时报错。
- `--audio-delay-ms N`（-5000 到 5000，正数表示声音推后）移动音频时间戳，视频不变。TS 来源移动所剪视频所属节目的音频（指定 `--program` 时为该节目）；多节目输入无法确定是哪个节目时，要求用 `--program` 指定。

这些选项都适用于关键帧和帧精确剪辑、`--points` 以及各种输出格式。结果中另列 `excluded-pids`、`audio-languages`、`subtitle-languages`、`audio-delay-ms`，TS 来源还列出 `audio-delay-program`。

与桌面端导出一样，剪辑时可以转码杜比 E，或把三条立体声音轨合并为 5.1（仅 TS 和 M2TS 来源）：

```
tscutter audio recording.ts
tscutter cut recording.ts -o clip.ts --range 10:20 --dolby-e 0x0100
tscutter cut recording.ts -o clip.ts --range 10:20 --merge-stereo auto
tscutter cut recording.ts -o clip.ts --range 10:20 --merge-stereo 0x0101,0x0102s,0x0103 --merge-unverified
tscutter cut recording.ts -o clip.ts --range 10:20 --dolby-e-output 0x0100:1=eac3,eng --dolby-e-keep 0x0100
tscutter cut recording.ts -o clip.ts --range 10:20 --merge-stereo auto --merge-output aac,stereo,192 --merge-keep
```

默认情况下两者都使用桌面端的默认输出：每个杜比 E 声道组转成一条保持原布局的 AC-3；合并的三条音轨变成一条 5.1 的 AC-3，放在前置音轨的 PID 上。除非保留来源（见下文），新音轨替换各自的来源。写出之前，两者都先运行与 `tscutter audio` 相同的探测：
- `--dolby-e PID`（可重复）：该轨中没有读到杜比 E 帧时拒绝，报错中列出输入里的杜比 E 轨。
- `--merge-stereo auto`：只在分析为所剪视频所属的节目（或 `--program` 指定的节目）推出唯一的映射时合并，否则拒绝。
- 给定的 `--merge-stereo 前置,中置,环绕`：只在与分析推出的映射一致时合并；否则停止，给出分析结论和建议的映射，不写出任何文件。
- `--merge-unverified`：分析不能确认时也按给定的映射合并，例如抽样处的 LFE 是静音。此时分析结论写入标准错误，结果中 `merge-verified` 为 `no`。

输出可以像桌面端的输出设置一样指定：

| 选项 | 作用 |
|---|---|
| `--dolby-e-output PID[:声道组]=输出` | 这条杜比 E 轨只写出列出的输出（可重复；隐含对该 PID 使用 `--dolby-e`）。不写声道组时每个声道组各生成这一路；不存在的声道组会被拒绝并列出现有声道组。 |
| `--dolby-e-keep PID` | 在输出之外保留原来的杜比 E 轨。该轨须被转码。 |
| `--merge-output 输出` | 合并后的 5.1 音轨只写出列出的输出（可重复；需要 `--merge-stereo`）。 |
| `--merge-keep` | 在合并结果之外保留三条立体声音轨（需要 `--merge-stereo`）。 |

输出写作 `编码[,布局][,码率][,语言]`：编码为 `ac3`、`eac3`、`aac`、`flac` 或 `pcm`，其余各项顺序不限。布局为 `original`、`stereo`（来源多于两个声道时）或 `mono`（`pcm` 不可用）。有损编码最多 5.1，7.1 声道组会下混。码率须是桌面端为该编码与输出声道数提供的选项，例如立体声 AC-3 为 128 到 320 kbps；FLAC 与 PCM 不接受码率。省略的项保持原声道布局、默认码率与来源音轨的语言。不适用于来源的输出会被拒绝，并列出可选的布局或码率。与保留的来源并存的新音轨使用新的 PID。

输出 MKV 或 MP4 时，FLAC 作为音轨直接放在文件中。TS 放不下 FLAC，输出 TS 时按最终目标的基本文件名另存到同一目录，例如 `clip.ts` 对应 `clip.51.flac`，按需使用声道组、PID 和序号区分各路。文本摘要逐个列出 FLAC 文件路径，JSON 在 `output_flac` 数组中列出。仅选择 FLAC 且不保留来源音轨时，TS 中可能只有视频。PCM 以 SMPTE 302M 写入 TS 或 M2TS。输出 MKV 或 MP4 时，请选择目标容器支持的编码，例如 AC-3 或 AAC。

这些音轨不能同时出现在 `--exclude-pid` 中，指定 `--program` 时须属于该节目。结果中另列 `dolby-e-pids`、`merge-stereo` 和 `merge-verified`，并按同样的写法逐路列出实际写出的 `dolby-e-output`（`PID:声道组=输出`）或 `merge-output`，以及保留的杜比 E 轨 `dolby-e-keep` 和 `merge-keep`。导出的范围或节目中没有这些音轨时，照常写出文件，并在标准错误中说明没有转码或合并。

写出 TS 或 M2TS 时可附加三项处理，与桌面端设置中的同名选项相同：
- `--zero-start-time` 把 PCR、PTS、DTS 整体前移，让输出从 0 开始。不重新编码，时钟不同的多个节目各自从 0 开始。
- `--remove-null-packets` 删去 PID 0x1FFF 的空包。
- `--remove-stuffing-packets` 删去整包只有填充字节的包，只用于 188 字节包的 TS。

后两项可能改变码率，依赖恒定码率的设备或流程可能不兼容。输出 MKV 或 MP4 时给出其中任一项，或输出 M2TS 时给出 `--remove-stuffing-packets`，都是参数错误。`export -o` 用法相同；`export --queue` 只对写出 TS 或 M2TS 的项目应用。结果中的 `output_processing` 列出实际采用的处理。

写出 TS 或 M2TS 之前，`cut` 和 `export` 与桌面端导出相同，检查片段起点附近有没有完整的节目表（PAT/PMT）。缺少时会在切点附近查找节目表，再按 `--missing-tables` 处理。关键帧单段导出的开头约 2.5 MB 内有完整节目表时，不论这个选项怎样设置都逐字节复制；超过时，如果关键帧前面紧挨着一组完整的节目表，就从那组节目表开始复制，同样逐字节无损，不算缺少。
- `auto`（默认）自动选择：这份素材能补充时按 `supplement` 处理，否则按 `current-program` 处理，都不行时原样导出；在标准错误上说明采用了哪种方式。
- `keep` 原样导出，缺少时在标准错误上说明，并给出这份素材可用的处理方式。
- `supplement` 把切点附近找到的 PAT/PMT 补充到输出开头，需要切点附近列出的每个节目都有完整的节目表。
- `current-program` 只写出所剪视频所在的节目并重建其节目表，其他节目不保留，需要该节目有完整的映射信息。
- `stop` 不写出，退出码 3。

智能剪辑、多段合并、调整音频延迟等本来就要改写数据的导出，节目表离开头超过约 1 MB 时也会在开头补上一份，不另外提示；指定 `keep` 时不补。

以上都不重新编码。所选方式在这份素材上不可用时，报告原因且不写出（退出码 3）。`export --queue` 对所有缺少节目表的项目采用指定的同一种方式，其中任何一项不能这样处理时一项都不写；`auto` 时每项各自采用可用的方式。与桌面端批量导出相同，检查时读取出错的项目跳过检查并给出提示，其错误在导出时报告。只导出一个节目的剪辑（如 `cut --program`）本就写出该节目的节目表，不做检查。TS 来源输出 MKV 或 MP4 时，缺少的节目表能在切点附近找到就自动补上，使封装时能识别全部轨道；输出文件不含节目表，因此不提示，此时给出 `auto`、`keep` 以外的 `--missing-tables` 是参数错误。

删除广告有三种方式：

1. 用 `--range` 加 `--remove`，如上所示。
2. 用桌面端以删除模式保存的剪辑点文件：
   ```
   tscutter cut recording.ts -o no-ads.ts --points remove-ads.tscutpoints
   ```
   采用文件中保存的模式、切点和轨道，包括每段删除之后从哪里恢复输出。`--remove` 和 `--frame-accurate` 只用于手动指定的 `--range`，不能与 `--points` 同用。关键帧或帧精确剪辑直接采用文件保存的设置，无需额外开关。旧版本保存的删除终点没有恢复位置，需要在桌面端重新标记。`--program` 和 `--video-pid` 可选择其他节目或视频轨。
3. 用以删除模式保存的工程：
   ```
   tscutter export remove-ads.tscut -o no-ads.ts
   ```

```
tscutter export highlights.tscut -o highlights.ts
tscutter export remove-ads-exact.tscut -o no-ads-exact.mkv
tscutter project night.tscut
tscutter export night.tscut -o 第3集.ts --name 第3集
tscutter export night.tscut --by-name --output-dir episodes
tscutter export night.tscut --by-name --clip all --output-dir episodes
tscutter export editing.tscut --separate --clip 1-4 --output-dir clips
tscutter export editing.tscut --queue
tscutter export editing.tscut --queue --output-dir exports
```

`-o` 把时间线上勾选的片段写成一个文件，与桌面端合并导出相同：按素材中的位置排列，重叠或相接的片段只写一次。它采用工程的保留或删除模式、剪辑方式，以及保存的设置：节目、预览轨、只输出该节目、重封装设置、音频延迟（仅在启用时）和排除的 PID。工程中保存的杜比 E 解码和声道合并使用同一套共用代码。工程无法生成的输出扩展名是参数错误。TS 工程在桌面端把导出格式换成 MP4 或 MKV 时，按该格式导出会自动排除它无法保留的轨道并列出，与桌面端相同；用 `-o` 改为另一种格式时仍要求保留全部轨道，放不下时报错。

`tscutter project` 只查看工程、不导出，与只给工程的 `export` 相同：显示来源、模式、剪辑精度、保存的音频延迟、拼接条目和队列，以及时间线上每个片段的序号、名称、起止时间、备注、是否勾选和边界是否待核对。

`-o`、`--separate` 和 `--by-name` 默认都使用工程中勾选的片段，与桌面端相同。`--clip` 按 `project` 列出的序号选择片段（`3`、`1,3` 或 `2-5`），`--clip all` 选择全部片段，`--name` 选择所有同名的片段；两者都可重复指定，符合任意一个条件的片段都会导出。它们取代工程保存的选择，所以工程中没勾选的片段也可以导出。旧版本保存的工程中选中的片段不超过一个时，全部视为勾选，与桌面端打开时相同。删除模式下它们选择哪些删除区间生效。

以下两个选项把多个文件写到 `--output-dir` 指定的文件夹，只用于保留片段的工程：
- `--separate` 每个片段写一个文件，文件名与桌面端每个片段导出一个文件时相同：来源文件名加片段的起止时间。
- `--by-name` 把同名的片段合并为一个以名称命名的文件。录像中每一集的片段起相同的名称（如“第3集”）时，就是每集导出一个文件。没有名称的片段各写一个文件，命名与 `--separate` 相同。各文件按每组第一个片段在素材中的位置依次写出。

格式随工程：TS 或 M2TS 来源使用桌面端导出设置中选择的格式，没有更改时与来源相同，`.tp`、`.trp` 来源写成同样扩展名的文件；重封装工程用保存的容器；没有保存容器的其他工程保持来源的格式，例如 MOV 来源写成 `.mov`，来源的轨道只有 MP4 或 MKV 放得下时改用 MP4 或 MKV。在桌面端导出设置中为音轨和字幕轨选择的语言同样写入输出，导出队列的各项也一样。同一次导出中重名的文件加 `_2`、`_3` 等后缀。与 `--queue` 相同，写出任何文件前检查全部目标，已存在的文件须加 `--overwrite`，某个文件失败时已写出的文件保留。摘要列出每个文件，JSON 报告还给出每个文件中的片段。

`--queue` 按保存的顺序执行导出队列，每一项写成一个文件，各项之间不排序也不合并。一项可以是单个片段，也可以是同一来源的几段合并，成品与桌面端相同；删除模式加入的项包含删除范围之外的各段。只有队列的工程也可以导出。每一项使用保存时的快照（来源、切点、节目、设置和目标），所以删除模式工程的队列不会被再取反一次。默认写到各项保存的路径；`--output-dir` 把每一项写进该文件夹，保留各自的文件名。

写出任何文件之前，队列会检查：
- 每个来源及其指纹；
- 各项保存的剪辑模式及帧精确剪辑支持；
- 目标是否重复、是否与来源或工程是同一文件，以及（未指定 `--overwrite` 时）是否已存在；
- 指定的每项 TS 输出处理是否至少适用于一个项目。

之后逐项写出。某一项失败或取消时，已写好的项目保留，只删除该项未完成的输出。结果中列出已完成、失败和未执行的项目。

与工程一起移动的来源按文件名在工程所在文件夹中查找，且必须与保存的指纹一致。

来源为 DVD 或蓝光的工程（镜像或光盘文件夹）同样可以查看和导出，`-o` 的扩展名须与工程保存的输出格式相同。其他命令不直接读取光盘，请先在桌面端打开标题并保存工程。

远程工作区和需要交互确认的步骤仍只在桌面端提供。命令行不询问而按以下方式处理：
- 帧精确来源需要时间戳规范化时，自动规范化并在标准错误中说明。
- 标记为需复核边界的片段照常导出，并在标准错误中报告数量。
- 切口附近缺少节目表时给出警告。

## 重封装

`tscutter remux` 使用桌面端的混流引擎，把一个或多个来源的轨道写成新文件，不重新编码。每个来源都用 `-i`/`--input` 给出（长短写法可以混用），按给出的顺序从 0 编号，同一文件不能给两次。整个过程分三步，参数逐步追加：

```
tscutter remux -i main.mkv -i commentary.m4a -i captions.srt
tscutter remux -i main.mkv -i commentary.m4a -i captions.srt --track 0:0 --track 1:0 --track 2:0 --track-language 1:0=eng --track-delay-ms 1:0=120
tscutter remux -i main.mkv -i commentary.m4a -i captions.srt --track 0:0 --track 1:0 --track 2:0 --track-language 1:0=eng --track-delay-ms 1:0=120 --convert-subtitles -o final.mp4
```

1. 只给 `-i` 时，列出每个来源（编号、路径、容器）及其全部轨道。每条轨道显示可直接用于 `--track` 的标识（如 `1:0`）、FFmpeg 流索引，TS 来源另列 PID，以及类型、编码、语言、标题、默认与强制标记和能否选择。
2. 给了 `--track` 或逐轨设置但没有 `-o` 时，另列按输出顺序的映射及生效的设置。不写任何文件，也还不判断与容器的兼容性。
3. 加上 `-o` 即按同一份映射写出。输出扩展名决定容器（`mkv`、`mp4`、`ts` 或 `m2ts`）。

`--track 来源:流` 选择一条轨道：流是该来源的原始 FFmpeg 流索引，与对该文件运行 `probe` 显示的相同，输出顺序与 `--track` 的顺序一致。只有一个来源时，`--track 2` 表示 `0:2`，不给 `--track` 时沿用默认选择：全部轨道，每种类型只保留第一条默认轨道的默认标记。多个来源写出时须用 `--track` 指定；不指定时只列出轨道。不同来源各自的流 0 都可以选择。

逐轨设置写成 `轨道=值`，绑定到该输入轨道，与选项写在命令行的哪个位置无关：
- `--track-language`：`eng` 这类三字母代码，留空表示不写语言；
- `--track-title`：任意文字，只按第一个 `=` 分割；
- `--track-delay-ms`：毫秒数，最多三位小数，正负各不超过一天；正数表示推后。附件和封面不能调整时间；
- `--track-default`、`--track-forced`：`yes` 或 `no`。与桌面端混流窗口一样，把某条轨道设为默认时，同类型的其他轨道不再默认；同类型只能有一条轨道明确设为默认。

来源自带的语言标签写成三字母代码：两字母代码按不依赖 ICU 的固定 ISO 639 对照表换算（例如 `ja` 写成 `jpn`），已有的三字母代码（如 `fra`）原样保留，无法换算的代码省略。

读取任何来源之前，remux 对以下情况报告参数错误（退出码 1）：来源编号没有给出、多个来源时只写了流索引、同一轨道选择两次、设置的轨道不在映射中、同一轨道的同一设置给出两次。读取来源后，还会拒绝不存在或不可选择的轨道。每次运行每个来源只读取一次，列表、映射和写出都使用这次读取的结果。

默认要求选中的每条轨道都能原样复制到目标容器。加上 `--convert-subtitles` 后，目标容器要求转换时可以转换引擎支持的文字字幕：SRT（SubRip）写入 MKV 时保留 SubRip，写入 MP4 时转换成 `mov_text`。若选中目标容器无法写入的轨道，例如输出 MP4 或 TS 时选中了 PGS 图形字幕，命令会在创建输出前返回退出码 3。只检查选中的轨道，因此排除不兼容的字幕即可输出仅含音视频的 MP4。

输出不能与任何输入相同（包括没有选中轨道的来源）；已有文件只在指定 `--overwrite` 时替换。结果先写入目标旁的临时文件，完成后再发布；失败或取消时只删除本次的临时文件。其他命令使用 TS PID，例如 `extract recording.ts --pid 0x0101=audio.aac`。

## 转码

`tscutter transcode` 使用与桌面端转码台相同的引擎，把一个视频文件重新编码为 H.264、HEVC 或 AV1。封装格式由输出的扩展名决定：`.mp4`、`.mkv` 或 `.ts`，其中 `.ts` 不能存放 AV1。不给 `-o` 时列出轨道，不写文件。

```sh
tscutter transcode recording.ts
tscutter transcode recording.ts -o movie.mkv
tscutter transcode recording.ts -o movie.mp4 --codec h264 --bitrate 6000 --two-pass
tscutter transcode recording.ts -o clip.mkv --range 60:300 --height 1080 --audio aac,stereo,192
tscutter transcode recording.ts -o no-ads.mkv --range 600:780 --remove
```

**片段**：不给区间时转码整个文件。`--range 起点:终点` 与 `cut` 的写法相同，单位为相对所转码视频播放起点的秒数，可以重复指定，`--remove` 改为删除这些区间；也可以用 `--points` 指定桌面端保存的剪辑点文件。多个区间拼接为一个文件。起止始终精确到画面，与剪辑点文件保存时的剪辑精度无关。

**视频选项**

| 选项 | 取值 | 说明 |
| --- | --- | --- |
| `--codec` | `h264`、`hevc`、`av1` | 默认 `hevc` |
| `--encoder` | `auto`、`software`、`nvidia`、`intel`、`amd`、`apple` | 默认 `auto`：依次尝试本机的硬件编码器，都不可用时用软件编码；中途失败时改用软件编码从头再来。明确指定的硬件编码器不可用或失败时，命令报错停止 |
| `--quality` | `highest`、`higher`、`balanced`、`smaller`、`smallest` 或数字 | 默认 `balanced`。数字直接指定编码器的画质数值（CRF 一类），越小画质越高，`apple` 相反；各编码器的数值不能直接比较。`auto` 时填写数字不会使用 Apple 芯片 |
| `--bitrate` | 100–200000 kbps | 按平均码率编码，不能与 `--quality` 同时使用 |
| `--max-bitrate` | 100–200000 kbps | 码率上限 |
| `--two-pass` | | 先分析一遍再编码，需要同时指定 `--bitrate` |
| `--speed` | `slowest`、`slow`、`balanced`、`fast`、`fastest` | 默认 `balanced`，越慢压缩越好 |
| `--bit-depth` | `8`、`10` | 默认与来源相同，H.264 为 8 位；HDR 固定为 10 位 |
| `--tune` | `film`、`animation`、`grain` | 按内容优化，仅用于软件编码 |
| `--height` | `2160`、`1440`、`1080`、`720`、`576`、`480` | 最大高度，不放大，宽高比不变 |
| `--frame-rate` | `23.976`、`24`、`25`、`29.97`、`30`、`50`、`59.94`、`60` | 默认与来源相同，输出为恒定帧率 |
| `--keyframe-interval` | `1`、`2`、`4`、`5`、`10` 秒 | 关键帧间隔 |
| `--keep-interlaced` | | 保留隔行画面；默认转为逐行，帧率加倍，例如 25 变为 50 |

不能与所选编码或编码器一起使用的选项，在读取文件之前按参数错误报告。`amd` 以及 `intel` 的 AV1 是实验性的，`auto` 不会使用它们。Linux 命令行版是全静态的，不能加载显卡驱动，只有软件编码；要用 NVIDIA 或 AMD 显卡，请使用 Linux 桌面版的转码台。

HDR 视频仍输出为 HDR，不能输出为 H.264。输出 HEVC 时可以保留杜比视界 5 和 8，其他情况只输出基础画面，并在标准错误中说明；杜比视界 5 只能输出为 HEVC。

**声音与轨道**：默认输出第一条视频轨和同一节目的其他轨道，音轨直接复制。`--audio 编码[,布局][,码率]` 转换音轨，编码为 `aac`、`ac3`、`eac3` 或 `flac`，布局为 `original`、`stereo` 或 `mono`，例如 `--audio aac,stereo,192`。输出格式放不下的音轨转为 AAC，文字字幕转换为能存放的格式，其余放不下的轨道不输出，这些都会在标准错误中说明。`--track` 用 FFmpeg 流索引选择要输出的轨道，可重复，须包含要转码的视频；有多条视频时，时间和区间以选中的第一条视频为准，使用区间时只能选一条视频。`--track-language 流索引=代码` 设置语言，`--audio-delay-ms` 移动全部音轨（−5000 到 5000 毫秒）。

结果先写到输出目录中的临时文件，完成后再发布，因此失败或取消不会留下文件；已有文件只在指定 `--overwrite` 时替换。结果中会列出实际使用的编码器。

## MCP 服务

`tscutter mcp` 通过标准输入输出运行 MCP（Model Context Protocol）服务，供支持 MCP 的 AI 助手查看画面、写出剪辑点文件或工程并导出。命令由客户端作为子进程启动，一直运行到客户端关闭输入。客户端关闭输入或退出时，仍在执行的工具调用随即取消（导出不留下半成品），服务随之退出；标准输出只传送协议消息。例如在 Claude Code 中添加：

```
claude mcp add tscutter -- tscutter mcp
```

其他客户端在配置中把命令设为 `tscutter`、参数设为 `mcp`；开发构建需要 FFmpeg 运行库时另加 `--ffmpeg-root`。

服务提供十个工具。工具不保存状态，每次调用按给出的绝对路径打开文件，用完即关闭；定位画面与 `cut`、`snapshot` 相同，按需读取，不扫描整个文件。服务本身不加载 FFmpeg，每次调用在单独的 `tscutter` 子进程中执行：解码器等原生库写出的日志不会进入协议，只在调用失败时附在错误说明中；解码崩溃也只结束这一次调用。

| 工具 | 作用 |
|---|---|
| `media_info` | 时长、视频格式、剪辑精度（逐帧或关键帧，及原因）、平均关键帧间隔、音轨列表，并注明视频和每条音轨能否解码；TS 录像另附频道名和文件中的 EPG 节目单 |
| `contact_sheet` | 在一段时间内按张数或按秒数间隔取画面，拼成一张 JPEG 网格图。每格左上角标出序号和时间，文字中列出每一格的时间和 PTS，并标出几乎全黑的画面（节目与插播通常在黑场处交界）；这些格子会提亮显示，便于区分黑场与暗画面。图片不超过 1568×1568 像素、约 120 万像素，即视觉模型不再缩小的尺寸；画面越多格子越小，画面少时格子最宽 960 像素，用于看清小字 |
| `frames_around` | 某一时刻前后的连续画面（或关键帧），前后各最多 24 张，用于确定切点 |
| `black_frames` | 逐帧解码一段时间（最长 30 分钟），列出连续的黑场，注明其中有多少帧隐约看得到画面，以及每段之前最后一帧和之后第一帧有内容的画面，作为候选边界；不返回图片 |
| `audio_waveform` | 一条音轨在一段时间内（最长 10 分钟）的电平，画成按分贝刻度的 JPEG 波形图，文字中列出安静片段和没有音频数据的片段 |
| `write_clip_points` | 把要保留的片段写成剪辑点文件（`.tscutpoints`） |
| `write_project` | 把要保留的片段写成工程（`.tscut`），导出设置取默认值；`audio_delay_ms` 和 `audio_delay_enabled` 把音频延迟的数值和是否启用存入工程；`selected` 为 `false` 的片段留在工程中但不参与导出 |
| `read_project` | 列出工程的来源、模式、剪辑精度、音频延迟、队列和时间线片段，与 `project` 相同 |
| `export` | 按剪辑点文件或工程导出，与 `cut --points`、`export` 相同：导出一个视频文件，工程也可以每个片段或每个名称各导出一个文件 |
| `list_files` | 列出一个文件夹中的子文件夹和文件，以及大小和修改时间 |

运行库没有解码器的视频，桌面端同样打不开：`media_info` 会注明，看画面的工具和写出片段都报告没有解码器。没有解码器的音轨（例如菁彩声 AV3A）画不出波形。

剪辑精度与桌面端载入视频时的判断相同：不能智能剪辑的文件只能在关键帧处剪，`frames_around` 默认只列关键帧，写出时默认按关键帧剪辑。时间是相对所选视频播放起点的秒数，也可写成 `HH:MM:SS.mmm`。工具为每一帧列出秒数和 PTS（视频流时间基下的显示时间戳；`media_info` 给出时间基和首帧的 PTS）。要精确选中列出的某一帧，就把它的 PTS 传回：`frames_around` 用 `pts`，片段用 `start_pts` 和 `end_pts`。按 PTS 查找画面与按时间查找一样，只读取该处附近的一段文件。片段的起点和终点画面都保留，与桌面端的入点、出点相同：起点时间取该时刻或之后的第一帧，终点时间取不晚于该时刻的最后一帧（按截断到毫秒的显示时间比较，照网格图标签或桌面端显示的时间填写即选中那一帧）；关键帧精度时两端都退到不晚于它的关键帧。EPG 与桌面端一样只探测文件中的几处，不读取整个文件；它的时间是电视台的排期，可能与实际节目边界相差几分钟乃至几十分钟，只能说明大致在播什么，所以字段命名为 `epg_start_seconds` 和 `epg_end_seconds`。解码不了的画面（例如录像末尾不完整的一帧）在网格图中画成打叉的格子并在文字中注明，其余格子照常返回；片段的起点或终点落在这样的画面上时，片段照常写出，只是不附该处的缩略图。服务说明要求大模型最后用 `frames_around` 确定每个边界，并传回所选画面的 PTS。`write_clip_points` 和 `write_project` 返回写入的每个片段的名称、实际边界、保留的时长和备注，并附上边界核对图：每个边界一行，片段外两帧、片段内两帧，保留的画面画绿框、剪掉的画红框，每张图最多八行；按关键帧剪辑 TS 时，按画面是否落在剪下的字节内标注。服务说明请大模型逐行查看，边界不对就改正后重新写出。片段里有工具不认识的字段（例如拼错的 `note`）时直接报错并列出片段的全部字段，不会悄悄忽略，以免备注或边界丢失。

`black_frames` 判断黑场的标准与网格图中的黑场标记相同：黑场上叠着的小台标不影响判断，淡入淡出中还看得出内容的画面不算黑场。节目与插播之间的黑场常常只有几帧，按间隔取样会漏掉，所以从范围之前的关键帧起逐帧解码。电影和老剧可能频繁闪黑、每次一两帧，可用 `min_frames` 只列较长的黑场；默认为 1，因为插播交界处的黑场也可能只有几帧。几乎全黑的画面（例如夜景）同样判为黑场，结果中逐段注明是纯黑（plain black），还是有多少帧隐约看得到画面（faint picture）：只有几帧长的一段，或不到一半的帧如此，通常是淡入淡出；较长的一段中大多数或全部都是，则一般是属于节目本身的暗画面，边界可能在它的任一端。只有一盏小灯、其余全黑的画面与带台标的黑场分不开，仍可能注明为纯黑。还看得出较多内容的暗场不算黑场，不会列出。`contact_sheet` 的黑场标记按同一标准判断缩小后的格子，临界附近的画面可能标得不同。并非每段黑场都是边界，也并非每个边界都有黑场；服务说明请大模型先用它扫描录像，再用 `frames_around` 逐个确认候选位置。

`audio_waveform` 只读取一条音轨在所请求时间段的数据，读法与桌面端导航条下方的波形相同：音轨按 `media_info` 列出的顺序编号（视频所属节目中的音轨），承载杜比 E 的音轨按杜比 E 解码，取所有声道组。波形与桌面端一样按分贝刻度画，底部为 -60 dBFS，顶部为 0 dBFS；没有音频数据的列画成灰底。文字中列出最响处、低于 -50 dBFS（可用 `quiet_db` 调整）持续至少 0.2 秒的安静片段，以及没有音频数据的片段，起止时间都在视频时间轴上。剪辑点以画面为准，工具描述中写明波形只作辅助。服务说明中暂不提到它，大模型自行选用时可用。

写出的剪辑点与在桌面端同一画面上标记、导出的相同，写出的工程与在桌面端把这些片段保存成工程相同，所有片段都标为“起止尚未核对”。在桌面端通过 **文件 → 导入剪辑点…** 导入剪辑点或直接打开工程，逐一核对后再导出。大模型给出的边界只是建议，导出前应人工确认。

`tscutter mcp` 与其他命令一样，能读写当前用户可以访问的任何文件，所以 `list_files` 要给出要列出的文件夹。AI 助手在另一台电脑上时，远程剪辑服务在 `/mcp` 上经 HTTP 提供同样的工具，每个账号使用自己的令牌，只能访问该账号的目录，见使用说明的“AI 助手（MCP）”。桌面端运行期间也可以经 HTTP 提供这些工具，供只能连接服务、不能自己启动程序的客户端使用，见使用说明的“本机 AI 助手（MCP 服务）”。

`read_project` 返回与 `tscutter project` 相同的内容，并给出每个片段起止画面的 PTS，可以直接传给 `frames_around` 或 `write_project`；大模型导出前可以先查看已有工程中有哪些片段。录像中有多集时，服务说明请大模型在 `write_project` 中给同一集的所有片段起相同的名称。

`export` 工具的参数是剪辑点文件或工程，以及输出路径（扩展名决定格式）。工程还可以用 `clips` 和 `names` 选择片段，与 `--clip`、`--name` 相同（`clips` 为 `all` 时选择全部片段）；都不指定时导出勾选的片段，并在结果中说明漏下了几个。`mode` 为 `separate` 或 `by_name` 时每个片段或每个名称各写一个文件到输出路径指定的文件夹，与 `--separate`、`--by-name` 相同。一次调用帧精确导出很多文件时，耗时可能超过一些客户端等待工具调用的时间，可以用 `clips` 或 `names` 分成几次调用。`missing_tables` 决定输出 TS 或 M2TS 而片段起点附近缺少完整节目表时怎么处理，取值和默认值与 `--missing-tables` 相同；结果中说明采用了哪种处理。`audio_delay_ms`（-5000 到 5000，正数表示声音推后）移动所剪视频所在节目的音频，与 `cut --audio-delay-ms` 相同。`audio_delay_enabled` 决定是否应用延迟，与桌面端的 **延迟** 勾选框相同：`false` 表示不延迟，`true` 而没有给出 `audio_delay_ms` 时使用工程中保存的数值。只给出 `audio_delay_ms` 即应用它；两者都不给时按工程保存的设置。两者只影响这次导出，工程中启用的延迟没有采用时会在结果中说明。除此之外没有其他选项：剪辑点文件按 `cut --points` 的默认设置导出，工程按其中保存的设置导出，因此轨道等导出设置可以在桌面端设好后随工程保存。片段尚未核对等告警随结果返回，后面附一段简短的 JSON 摘要：输出文件及其字节数、模式、精度、保留的区间和应用的音频延迟；写出多个文件时列出每个文件、字节数和对应的片段序号。客户端请求进度时，`contact_sheet`、`frames_around`、`black_frames` 以及 `write_clip_points`、`write_project` 的边界核对图报告画面解码的百分比，`export` 报告每个文件的写出百分比。取消调用会停止导出并删除写了一半的文件。不覆盖已有文件，除非调用时要求覆盖。

## JSON 输出

结果是单个对象，以 `schema_version`（整数 1）与 `command`（命令名）开头，使用两空格缩进、UTF-8 无 BOM，末尾带换行。字段名使用 snake_case。节目名和标题保留原始值，结构化字段不使用本地化文案。

结果写入标准输出。诊断信息和进度写入标准错误，指定 `--progress-output` 时进度写到该文件。命令在产生结果之前失败时，标准输出为空。`check` 检出错误时仍输出报告并返回 4。队列中途失败时，结果列出已完成、失败及未执行的项目。修复分析完成后，也可在没有发布目标文件时返回分析报告。

### 进度行

使用 `--progress json` 时，每次进度更新是一行紧凑的 JSON 对象，不像结果那样缩进：

```json
{"type":"progress","stage":"export","label":"[1/2] part1.ts","state":"running","percent":42.5,"elapsed_seconds":3.1,"remaining_seconds":4.2}
```

| 字段 | 类型 | 含义 |
|---|---|---|
| `type` | str | `progress` |
| `stage` | str | 与语言无关的阶段标识，例如 `export`、`audio_analysis`、`remux`、`transcode`、`copy`、`write` |
| `label` | str | 进度条上显示的本地化文字 |
| `state` | str | `running`；阶段完成、失败或进入下一阶段时为 `end` |
| `percent` | num | 0–100 |
| `elapsed_seconds` | num | 本阶段已用时间 |
| `remaining_seconds` | num? | 预计剩余时间；阶段刚开始、到达 100% 和结束时为 null |

一条命令可以依次经过多个阶段，同一阶段标识也可能重复出现，例如每个输出文件一次，`label` 不同。进度写到标准错误时，诊断写成 `{"type":"error"|"warning"|"notice","message":"…"}` 行。读取方应跳过不认识的行和字段。

各表列出命令在所有结果模式下的字段。`int` 表示整数，`num` 表示数值，`str` 表示字符串，`bool` 表示布尔值，`obj` 表示对象。`[]` 表示数组，`?` 表示值可为 null。与当前模式无关的字段可以省略。

### probe

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS 包长、包内同步字节位置、首包字节偏移 |
| `support` | `str` | 包布局支持状态（supported、unsupported 或 no-sync） |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | 探测窗口是否存在加扰包和加扰节目负载 |
| `programs` | `obj[]` | 按节目号排序的节目 |
| `programs[].program`, `.pmt_pid` | `int` | 节目号和 PMT PID |
| `programs[].name` | `str?` | SDT 节目名称 |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | 当前 PMT 的视频和音频 PID |
| `input_format` | `str` | 媒体读取器识别的容器 |
| `tracks` | `obj[]` | 按原始流顺序排列的轨道 |
| `tracks[].stream_index` | `int` | 原始 FFmpeg 流索引 |
| `tracks[].pid` | `int?` | TS PID |
| `tracks[].type`, `.codec` | `str` | 流类型和编码名 |
| `tracks[].language`, `.title` | `str?` | 原始语言和标题元数据 |
| `tracks[].default`, `.selectable` | `bool` | 默认轨标记、remux 能否选择该轨 |

```json
{
  "schema_version": 1,
  "command": "probe",
  "packet_size": 188,
  "sync_offset": 0,
  "packet_offset": 0,
  "support": "supported",
  "scrambled_packets": false,
  "scrambled_program_streams": false,
  "programs": [
    {
      "program": 1,
      "name": "News",
      "pmt_pid": 4096,
      "pcr_pid": 256,
      "video_pids": [
        256
      ],
      "audio_pids": [
        257
      ]
    }
  ]
}
```

### mediainfo

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `general` | `obj` | 文件和容器信息 |
| `general.complete_name`, `.format` | `str`, `str?` | 绝对路径和解复用器格式标识 |
| `general.file_size`, `.overall_bit_rate`, `.transport_stream_id` | `int`, `int?`, `int?` | 字节数、比特率（bit/s）、传输流 ID |
| `general.duration`, `.frame_rate` | `num?` | 秒数和每秒帧数 |
| `general.network_names` | `str[]` | TS 网络表中的名称 |
| `general.encrypted` | `bool` | 传输流负载是否加扰 |
| `streams` | `obj[]` | 媒体流，加扰源使用 TS 节目表 |
| `streams[].stream_index`, `.pid` | `int?` | FFmpeg 流索引、TS PID |
| `streams[].type`, `.codec` | `str`, `str?` | 流类型、编码名 |
| `streams[].language`, `.title` | `str?` | 原始语言，以及轨道标题：取标题元数据或 MP4 轨道名，MP4 还可取 `SoundHandler` 等封装工具默认值以外的处理器名称 |
| `streams[].duration`, `.frame_rate` | `num?` | 秒数和每秒帧数 |
| `streams[].bit_rate`, `.width`, `.height`, `.sample_rate`, `.channels` | `int?` | bit/s、视频像素宽高、采样率（Hz）、音频声道数 |
| `streams[].channel_layout`, `.objects` | `str?`, `int?` | 音频声道布局，以及菁彩声（AV3A）的对象数 |
| `streams[].programs` | `int[]` | 包含该轨道的节目号 |
| `streams[].stream_types`, `.languages` | `int[]`, `str[]` | PMT 里的 TS 流类型和 ISO 639 语言代码 |
| `streams[].format_info`, `.commercial_name`, `.codec_id` | `str?` | 编码全称、商业名称（如 Dolby Digital）、容器里的编码 ID 或 TS 流类型 |
| `streams[].profiles` | `str[]` | 格式档次；H.264 带级别，如 `High@L4.1` |
| `streams[].hdr_format` | `str?` | HDR 格式说明，如 HDR10 或杜比视界的配置 |
| `streams[].display_aspect_ratio` | `str?` | 显示宽高比，如 `16:9` |
| `streams[].color_space`, `.chroma_subsampling`, `.bit_depth` | `str?`, `str?`, `int?` | 像素的色彩模型（`yuv`、`rgb`、`gray`）、色度抽样（如 `4:2:0`）和位深 |
| `streams[].scan_type`, `.scan_store_method`, `.scan_order`, `.picture_structure` | `str?` | 视频扫描方式（`progressive`、`interlaced`、`mbaff`）、场的存储方式（`interleaved_fields`、`separated_fields`）、场序（`tff`、`bff`、`pulldown_2_3`）、画面结构（`frame`、`field`） |
| `streams[].color_range` | `str?` | `limited` 或 `full` |
| `streams[].color_primaries`, `.transfer_characteristics`, `.matrix_coefficients` | `str?` | 小写的 FFmpeg 色彩标识，如 `bt2020`、`smpte2084`、`bt2020_ncl` |
| `streams[].delay_relative_to_video` | `num?` | 音频比第一条视频晚开始的秒数 |
| `streams[].stream_size` | `int?` | 按码率和时长估算的字节数 |
| `streams[].metadata` | `obj` | 容器里的其他元数据，值为字符串 |
| `streams[].encrypted` | `bool` | 该 TS PID 是否承载加扰负载 |
| `programs` | `obj[]` | 节目表或服务表 |
| `programs[].program`, `.pmt_pid`, `.duration` | `int`, `int?`, `num?` | 节目号、PMT PID、时长（秒） |
| `programs[].service_names`, `.service_providers` | `str[]` | 原始节目名、提供者 |
| `programs[].service_types`, `.stream_indices` | `int[]` | DVB 服务类型、FFmpeg 流索引 |

```json
{
  "schema_version": 1,
  "command": "mediainfo",
  "general": {
    "complete_name": "C:/media/tone.wav",
    "format": "wav",
    "file_size": 19244,
    "transport_stream_id": null,
    "network_names": [],
    "duration": 0.2,
    "overall_bit_rate": 768000,
    "frame_rate": null,
    "encrypted": false
  },
  "streams": [
    {
      "stream_index": 0,
      "pid": null,
      "type": "audio",
      "codec": "PCM_S16LE",
      "language": null,
      "title": null,
      "duration": 0.2,
      "bit_rate": 768000,
      "width": null,
      "height": null,
      "frame_rate": null,
      "sample_rate": 48000,
      "channels": 1,
      "channel_layout": "1 channels",
      "objects": null,
      "programs": [],
      "stream_types": [],
      "languages": [],
      "format_info": "PCM_S16LE",
      "commercial_name": null,
      "profiles": [],
      "codec_id": "65536",
      "hdr_format": null,
      "display_aspect_ratio": null,
      "color_space": null,
      "chroma_subsampling": null,
      "bit_depth": null,
      "scan_type": null,
      "scan_store_method": null,
      "scan_order": null,
      "picture_structure": null,
      "color_range": null,
      "color_primaries": null,
      "transfer_characteristics": null,
      "matrix_coefficients": null,
      "delay_relative_to_video": null,
      "stream_size": 19200,
      "metadata": {},
      "encrypted": false
    }
  ],
  "programs": []
}
```

### audio

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `input_format` | `str` | FFmpeg 解复用器格式标识 |
| `tracks`, `merge_programs` | `obj[]` | 音轨、按节目分组的立体声合并分析 |
| `tracks[].stream_index`, `.channels` | `int` | FFmpeg 索引和声道数 |
| `tracks[].pid`, `.duplicate_of` | `int?` | TS PID、重复音轨的 PID |
| `tracks[].programs` | `int[]` | 包含该音轨的节目号 |
| `tracks[].codec`, `.level` | `str` | 编码名和音量标识（unknown、silent 或 sound） |
| `tracks[].language`, `.dolby_e_config`, `.low_only` | `str?` | 语言、杜比 E 配置、仅低频的声道 |
| `tracks[].peak_db` | `num?` | 峰值（dBFS），未知或振幅为零时为 null |
| `tracks[].dolby_e`, `.merge_candidate` | `bool` | 是否为杜比 E、是否为立体声合并候选 |
| `tracks[].mono`, `.tone` | `bool?` | 合并候选的单声道、测试音标记 |
| `tracks[].dolby_e_groups` | `obj[]` | 杜比 E 声道组 |
| `dolby_e_groups[].dolby_e_group`, `.layout`, `.peak_db` | `int`, `str`, `num?` | 组编号、声道布局和峰值 dBFS |
| `dolby_e_groups[].output_codec`, `.output_kbps`, `.output_language` | `str`, `int?`, `str?` | 默认编码、码率（kbps）及语言 |
| `merge_programs[].merge_program`, `.candidates`, `.checked` | `int`, `int[]`, `int[]?` | 节目号、候选 PID、按检查顺序列出的 PID |
| `merge_programs[].verdict`, `.suggestion` | `str`, `obj[][]` | 分析结论与建议的映射 |
| `suggestion[][].pid`, `.swap` | `int`, `bool` | PID 和声道互换标记，顺序为前置、中置/低频、环绕 |

```json
{
  "schema_version": 1,
  "command": "audio",
  "input_format": "wav",
  "tracks": [
    {
      "stream_index": 0,
      "pid": null,
      "programs": [],
      "codec": "PCM_S16LE",
      "channels": 1,
      "language": null,
      "level": "silent",
      "peak_db": null,
      "dolby_e": false,
      "dolby_e_config": null,
      "dolby_e_groups": [],
      "merge_candidate": false,
      "low_only": null,
      "mono": null,
      "tone": null,
      "duplicate_of": null
    }
  ],
  "merge_programs": []
}
```

### check

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `verdict` | `str` | 结论（pass、warning、error 或 incomplete） |
| `packet_size`, `sync_offset`, `packets`, `errors`, `warnings` | `int` | 包布局、检查包数、错误和警告数 |
| `events` | `obj[]` | 按检出顺序列出的错误和警告 |
| `events[].severity`, `.type` | `str` | 级别、小写事件标识 |
| `events[].seconds` | `num?` | PCR、PTS 或 DTS 倒退、跳变或缺口的时长（秒），多次发生时是第一次的；其他事件为 null |
| `events[].pid` | `int?` | 所属 PID |
| `events[].packet`, `.offset`, `.occurrences` | `int` | 起始包序号、字节偏移、发生次数 |
| `events[].time` | `num?` | 距文件开头的秒数 |
| `events[].source_time` | `num?` | 源时钟上的秒数 |
| `events[].time_estimated` | `bool` | 时间取自附近时钟，而非事件自身的时间戳 |
| `omitted_events` | `int` | 超过 20,000 条后没有列出的条数，通常为 0 |

文本输出以 `时间=hh:mm:ss.mmm` 显示同一个距文件开头的时间，估算时后跟 `*`，无法确定时为 `-`。倒退、跳变或缺口的时长写在事件名称后面。结论和错误数写在列表之后；条目很多时可以重定向到文件查看。

```json
{
  "schema_version": 1,
  "command": "check",
  "verdict": "error",
  "packet_size": 188,
  "sync_offset": 0,
  "packets": 8,
  "errors": 1,
  "warnings": 0,
  "events": [
    {
      "severity": "error",
      "type": "invalidpacketheader",
      "seconds": null,
      "pid": 256,
      "packet": 0,
      "offset": 0,
      "time": null,
      "source_time": null,
      "time_estimated": true,
      "occurrences": 1
    }
  ],
  "omitted_events": 0
}
```

### snapshot

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `format` | `str` | `png` 或 `jpg` |
| `images` | `obj[]` | 写出的图片，按显示顺序 |
| `images[].time` | `num` | 画面时间，相对所选视频播放起点的秒数 |
| `images[].pts` | `int` | 画面的显示时间戳，单位为视频流的时间基 |
| `images[].keyframe` | `bool` | 是否关键帧 |
| `images[].width`, `.height` | `int` | 图片尺寸（像素） |
| `images[].output` | `str` | 图片的完整路径 |

```json
{
  "schema_version": 1,
  "command": "snapshot",
  "format": "png",
  "images": [
    {
      "time": 1.5015,
      "pts": 135135,
      "keyframe": false,
      "width": 1920,
      "height": 1080,
      "output": "D:\Shots\recording_00.00.01.501.png"
    }
  ]
}
```

### cut

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `file` | `str` | 输入绝对路径 |
| `size_bytes` | `int` | 输入字节数 |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS 包长、包内同步字节位置、首包字节偏移 |
| `support` | `str` | 包布局支持状态（supported、unsupported 或 no-sync） |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | 探测窗口是否存在加扰包和加扰节目负载 |
| `programs` | `obj[]` | 按节目号排序的节目 |
| `programs[].program`, `.pmt_pid` | `int` | 节目号和 PMT PID |
| `programs[].name` | `str?` | SDT 节目名称 |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | 当前 PMT 的视频和音频 PID |
| `input_format` | `str` | 媒体读取器识别的容器 |
| `tracks` | `obj[]` | 按原始流顺序排列的轨道 |
| `tracks[].stream_index` | `int` | 原始 FFmpeg 流索引 |
| `tracks[].pid` | `int?` | TS PID |
| `tracks[].type`, `.codec` | `str` | 流类型和编码名 |
| `tracks[].language`, `.title` | `str?` | 原始语言和标题元数据 |
| `tracks[].default`, `.selectable` | `bool` | 默认轨标记、remux 能否选择该轨 |
| `mode`, `precision` | `str` | keep 或 remove，以及 keyframe 或 frame-accurate |
| `excluded_pids`, `dolby_e_pids`, `dolby_e_keep` | `int[]` | 排除、转码杜比 E、保留杜比 E 原轨的 PID |
| `audio_languages[].track`, `.language` | `int`, `str` | 指定了语言的音轨：TS 来源的 PID 或其他来源的流序号，以及语言代码 |
| `subtitle_languages[].track`, `.language` | `int`, `str` | 指定了语言的字幕轨，写法同上 |
| `dolby_e_output`, `merge_output` | `obj[]` | 启用的杜比 E 和立体声合并输出配置 |
| `dolby_e_output[].pid`, `.program` | `int` | 输入 PID、杜比 E 声道组编号 |
| `dolby_e_output[] / merge_output[].codec`, `.layout`, `.bitrate_kbps`, `.language` | `str`, `str`, `int?`, `str?` | 编码、声道布局、码率（kbps）、语言 |
| `merge_output[].program` | `int` | 被合并音轨所在的 TS 节目号 |
| `merge_stereo` | `obj[]?` | 采用的映射，按前置、中置/低频、环绕排列，含整数 program（TS 节目号）、pid 和布尔 swap；每个合并的节目三项 |
| `merge_verified`, `merge_keep` | `bool?`, `bool[]` | 映射是否经分析确认（按工程导出时不分析映射，为 null）、各组是否保留原轨 |
| `audio_delay_seconds`, `audio_delay_program` | `num?`, `int?` | 延迟秒数和应用该延迟的节目号 |
| `output_processing` | `str[]` | 采用的 TS 输出处理：zero_start_time、remove_null_packets、remove_stuffing_packets |
| `requested`, `removed`, `kept` | `obj[]` | 请求、删除和保留的区间 |
| `requested[] / removed[] / kept[].start`, `.end` | `num`, `num?` | 秒区间，延续到文件末尾时终点为 null；`kept` 的终点是成品中的最后一帧 |
| `requested[] / removed[] / kept[].start_pts`, `.end_pts` | `int?` | 计划可用时的原始 PTS 计数 |
| `segments` | `int` | 写出的片段数 |
| `output_flac` | `str[]` | 发布的 FLAC 附属文件绝对路径；输出 MKV、MP4 时 FLAC 在文件中，此项为空 |
| `output` | `str` | 发布文件的绝对路径 |
| `output_bytes` | `int` | 发布文件的字节数 |

```json
{
  "schema_version": 1,
  "command": "cut",
  "mode": "keep",
  "precision": "keyframe",
  "excluded_pids": [],
  "audio_languages": [],
  "subtitle_languages": [],
  "dolby_e_pids": [],
  "dolby_e_output": [],
  "dolby_e_keep": [],
  "merge_stereo": null,
  "merge_verified": null,
  "merge_output": [],
  "merge_keep": [],
  "audio_delay_seconds": null,
  "audio_delay_program": null,
  "output_processing": [],
  "requested": [
    {
      "start": 2,
      "end": 5,
      "start_pts": null,
      "end_pts": null
    }
  ],
  "removed": [],
  "kept": [
    {
      "start": 2,
      "end": 5,
      "start_pts": null,
      "end_pts": null
    }
  ],
  "segments": 1,
  "output_bytes": 752000,
  "output": "C:/exports/clip.ts",
  "output_flac": []
}
```

### export

用 `-o` 导出单项时，还返回 `cut` 写出摘要的字段，列出这次导出从工程中采用的轨道、语言、音轨重建和延迟设置。`project` 返回的字段与只给工程的 `export` 相同。

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `project` | `str` | 工程绝对路径，见工程查看和成功导出结果 |
| `source`, `source_available` | `str?`, `bool?` | 工程保存的时间轴来源及其可用性 |
| `saved_audio_delay_seconds`, `saved_audio_delay_enabled` | `num?`, `bool?` | 保存的音频延迟（秒），以及导出时间轴时是否应用 |
| `disc` | `obj?` | 来源为光盘时的标题：`type`（`dvd` 或 `bluray`）与 `title`（DVD 标题号或蓝光播放列表编号）；`queue[]` 中也有此字段 |
| `mode`, `precision`, `clips`, `selected_clips` | `str?`, `str?`, `int?`, `int?` | 工程保存的列表模式、剪辑精度、总片段数和勾选的片段数 |
| `timeline_clips` | `obj[]?` | 查看工程时的时间线片段；没有时间线时为 null |
| `timeline_clips[].clip`, `.name`, `.notes`, `.start`, `.end` | `int`, `str`, `str`, `num`, `num?` | 从 1 起的序号、名称、备注，以及以秒计的起止时间；片段到文件结尾时终点为 null |
| `timeline_clips[].start_pts`, `.end_pts` | `int`, `int?` | 保留的第一帧和最后一帧在视频流时间基下的 PTS；片段到文件结尾时终点为 null |
| `timeline_clips[].selected`, `.needs_review` | `bool`, `bool` | 是否在工程中勾选，以及边界是否尚未在桌面端核对 |
| `queue` | `obj[]` | 查看工程时的保存队列 |
| `queue[].queue_item`, `.output`, `.source`, `.source_available`, `.frame_accurate` | `int`, `str`, `str`, `bool`, `bool` | 从 1 起的序号、输出、来源、来源是否可用和帧精确标记 |
| `queue[].ranges[].start`, `.end` | `num`, `num?` | 该项包含的各段起止时间（秒）；单个片段只有一段，结束为 null 表示到文件结尾 |
| `items` | `obj[]` | `--queue`、`--separate` 或 `--by-name` 的执行结果，含某个文件失败时的结果 |
| `items[].index`, `.state`, `.output` | `int`, `str`, `str` | 从 1 起的序号、done/failed/skipped 状态和目标绝对路径 |
| `items[].output_processing` | `str[]` | 该项采用的 TS 输出处理，名称与 `cut` 相同 |
| `items[].clips` | `int[]` | 使用 `--separate` 或 `--by-name` 时，该文件中片段的序号；全部文件都写出时给出 |

```json
{
  "schema_version": 1,
  "command": "export",
  "project": "C:/media/cuts.tscut",
  "items": [
    {
      "index": 1,
      "state": "done",
      "output": "C:/exports/clip.ts",
      "output_processing": []
    }
  ]
}
```

### concat

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `inputs` | `obj[]` | 按参数顺序排列的输入 |
| `inputs[].input`, `.size_bytes` | `int` | 从零起的输入序号、输入字节数 |
| `inputs[].role`, `.path` | `str` | 角色（part、reference 或 donor）和绝对路径 |
| `inputs[].packet_size` | `int?` | 检测到的 TS 包长 |
| `mode` | `str` | direct、exact 或 content |
| `sources`, `removed_overlap_bytes`, `unmatched_joins` | `int` | 来源数、跳过的字节数和未匹配接缝数 |
| `joins` | `obj[]` | 按写出顺序排列的接缝 |
| `joins[].join`, `.skipped_bytes` | `int` | 从 1 起的接缝序号、追加的起始字节偏移 |
| `joins[].reference`, `.current` | `str` | 实际用于该接缝的路径 |
| `output` | `str` | 发布文件的绝对路径 |
| `output_bytes` | `int` | 发布文件的字节数 |

```json
{
  "schema_version": 1,
  "command": "concat",
  "mode": "exact",
  "sources": 2,
  "joins": [
    {
      "join": 1,
      "reference": "C:/media/part1.ts",
      "current": "C:/media/part2.ts",
      "skipped_bytes": 1880
    }
  ],
  "removed_overlap_bytes": 1880,
  "unmatched_joins": 0,
  "output_bytes": 3760000,
  "output": "C:/exports/full.ts"
}
```

### remux

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `sources` | `obj[]` | 预览中按参数顺序排列的来源 |
| `sources[].source`, `.path`, `.input_format`, `.tracks` | `int`, `str`, `str`, `obj[]` | 从零起的来源编号、绝对路径、格式和轨道表 |
| `sources[].tracks[]` | `obj` | 轨道字段与 probe 相同，另含引用和强制标记 |
| `sources[].tracks[].track / mapping[].track` | `obj` | 引用，含整数 source 和 stream_index |
| `sources[].tracks[].forced` | `bool` | 强制标记 |
| `mapping` | `obj[]` | 预览选择时的实际输出轨道顺序 |
| `mapping[].output_track`, `.delay_seconds` | `int`, `num` | 从零起的输出轨道编号、延迟秒数 |
| `mapping[].type`, `.codec`, `.language`, `.title` | `str`, `str`, `str?`, `str?` | 类型、编码、生效的语言和标题 |
| `mapping[].default`, `.forced` | `bool` | 生效的默认和强制标记 |
| `source_count`, `tracks` | `int` | 写出摘要中的来源数和写出轨道数 |
| `input_format` | `str[]` | 写出摘要中按来源顺序排列的格式 |
| `container` | `str` | 输出容器标识 |
| `av3a_configuration_recovered` | `bool` | 是否恢复 AV3A 配置 |
| `output` | `str` | 发布文件的绝对路径 |
| `output_bytes` | `int` | 发布文件的字节数 |

```json
{
  "schema_version": 1,
  "command": "remux",
  "source_count": 1,
  "input_format": [
    "WAV"
  ],
  "container": "mkv",
  "tracks": 1,
  "output_bytes": 19722,
  "av3a_configuration_recovered": false,
  "output": "C:/exports/tone.mkv"
}
```

### transcode

不给 `-o` 时，字段与 [probe](#probe) 相同。

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `container` | `str` | 输出容器标识 |
| `video_codec` | `str` | 视频编码，写法与 `--codec` 相同 |
| `encoder` | `str` | 实际使用的编码器，写法与 `--encoder` 相同，不会是 auto |
| `gpu_failure` | `str?` | 自动选择的硬件编码器中途失败、改用软件编码时的原因 |
| `kept` | `obj[]` | 转码的各段，字段与 [cut](#cut) 的 kept 相同；转码整个文件时为空 |
| `tracks[].track`, `.type` | `int`, `str` | 来源轨道的 FFmpeg 流索引与类型 |
| `tracks[].source_codec`, `.codec` | `str`, `str` | 来源与输出的编码 |
| `tracks[].reencoded` | `bool` | 视频或音轨是否重新编码 |
| `tracks[].bitrate_kbps` | `int?` | 重新编码的音轨指定的码率，没有指定时为 null |
| `tracks[].language` | `str?` | 写出的语言 |
| `encoded_seconds` | `num` | 输出视频的时长 |
| `output` | `str` | 发布文件的绝对路径 |
| `output_bytes` | `int` | 发布文件的字节数 |

```json
{
  "schema_version": 1,
  "command": "transcode",
  "container": "mkv",
  "video_codec": "hevc",
  "encoder": "software",
  "gpu_failure": null,
  "kept": [
    { "start": 60, "end": 300, "start_pts": 5400000, "end_pts": 27000000 }
  ],
  "tracks": [
    { "track": 0, "type": "video", "source_codec": "H264", "codec": "HEVC", "reencoded": true, "bitrate_kbps": null, "language": null },
    { "track": 1, "type": "audio", "source_codec": "MP2", "codec": "AAC", "reencoded": true, "bitrate_kbps": 192, "language": "eng" }
  ],
  "encoded_seconds": 240.04,
  "output_bytes": 61573120,
  "output": "C:/exports/clip.mkv"
}
```

### filter

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `file` | `str` | 输入绝对路径 |
| `size_bytes` | `int` | 输入字节数 |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS 包长、包内同步字节位置、首包字节偏移 |
| `support` | `str` | 包布局支持状态（supported、unsupported 或 no-sync） |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | 探测窗口是否存在加扰包和加扰节目负载 |
| `programs` | `obj[]` | 按节目号排序的节目 |
| `programs[].program`, `.pmt_pid` | `int` | 节目号和 PMT PID |
| `programs[].name` | `str?` | SDT 节目名称 |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | 当前 PMT 的视频和音频 PID |
| `programs[].stream_pids` | `int[]` | 当前 PMT 的所有流 PID |
| `mode` | `str` | program 或 pids |
| `program`, `name`, `pmt_pid`, `pcr_pid`, `packet_size` | `int`, `str?`, `int?`, `int?`, `int` | 按节目筛选时的节目号、SDT 名称、结束时的 PMT/PCR PID、输出包长 |
| `stream_pids`, `output_pids` | `int[]` | 写出的流 PID 和所有写出的 PID |
| `requested_pids`, `pcr_only_pids`, `service_info_pids`, `programs` | `int[]` | 按 PID 筛选时请求的 PID、只写 PCR 的 PID、自动加入的服务信息 PID、写出 PAT 的节目号 |
| `service_info` | `bool` | 按 PID 筛选是否包括服务信息 |
| `packets_written` | `int` | 写出的包数 |
| `output` | `str` | 发布文件的绝对路径 |
| `output_bytes` | `int` | 发布文件的字节数 |

```json
{
  "schema_version": 1,
  "command": "filter",
  "mode": "program",
  "program": 1,
  "name": "News",
  "pmt_pid": 4096,
  "pcr_pid": 256,
  "stream_pids": [
    256,
    257
  ],
  "output_pids": [
    0,
    256,
    257,
    4096
  ],
  "packet_size": 188,
  "packets_written": 2000,
  "output_bytes": 376000,
  "output": "C:/exports/news.ts"
}
```

### extract

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `file` | `str` | 输入绝对路径 |
| `size_bytes` | `int` | 输入字节数 |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS 包长、包内同步字节位置、首包字节偏移 |
| `support` | `str` | 包布局支持状态（supported、unsupported 或 no-sync） |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | 探测窗口是否存在加扰包和加扰节目负载 |
| `programs` | `obj[]` | 按节目号排序的节目 |
| `programs[].program`, `.pmt_pid` | `int` | 节目号和 PMT PID |
| `programs[].name` | `str?` | SDT 节目名称 |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | 当前 PMT 的视频和音频 PID |
| `programs[].stream_pids` | `int[]` | 当前 PMT 的所有流 PID |
| `tracks` | `obj[]` | 按请求顺序排列的已写出轨道 |
| `tracks[].track`, `.output`, `.bytes_written` | `int`, `str`, `int` | PID、目标绝对路径和写出字节数 |
| `tracks[].transport_errors`, `.continuity_errors`, `.duplicate_packets`, `.invalid_packets`, `.malformed_pes_headers`, `.scrambled_packets` | `int` | 逐轨的传输、连续计数、重复包、无效包、PES 头和加扰计数 |
| `bytes_written`, `sync_loss_bytes`, `anomalies` | `int` | 总写出字节、失同步字节和异常数 |

```json
{
  "schema_version": 1,
  "command": "extract",
  "tracks": [
    {
      "track": 257,
      "output": "C:/exports/audio.aac",
      "bytes_written": 32768,
      "transport_errors": 0,
      "continuity_errors": 0,
      "duplicate_packets": 0,
      "invalid_packets": 0,
      "malformed_pes_headers": 0,
      "scrambled_packets": 0
    }
  ],
  "bytes_written": 32768,
  "sync_loss_bytes": 0,
  "anomalies": 0
}
```

### copy-range

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `file` | `str` | 输入绝对路径 |
| `size_bytes` | `int` | 输入字节数 |
| `first_byte`, `end_byte` | `int` | 查看时的可用范围与排他终点，或实际复制的排他终点 |
| `packet_size`, `packet_offset` | `int?` | 检测到的包长、首包偏移 |
| `copied`, `start_byte` | `int` | 已复制字节数和实际复制起点 |
| `output` | `str` | 目标绝对路径 |

```json
{
  "schema_version": 1,
  "command": "copy-range",
  "copied": 376000,
  "start_byte": 0,
  "end_byte": 376000,
  "output": "C:/exports/part.ts"
}
```

### merge

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `file` | `str` | 输入绝对路径 |
| `size_bytes` | `int` | 输入字节数 |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS 包长、包内同步字节位置、首包字节偏移 |
| `support` | `str` | 包布局支持状态（supported、unsupported 或 no-sync） |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | 探测窗口是否存在加扰包和加扰节目负载 |
| `programs` | `obj[]` | 按节目号排序的节目 |
| `programs[].program`, `.pmt_pid` | `int` | 节目号和 PMT PID |
| `programs[].name` | `str?` | SDT 节目名称 |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | 当前 PMT 的视频和音频 PID |
| `segments`, `rewritten_continuity` | `int` | 已写出片段数和改写的连续计数 |
| `rewritten_video_headers` | `int` | 为接续画面编号而改写的视频切片头数；没有接缝需要改写时为 0 |
| `video_pid`, `program` | `int?` | 合并基准视频 PID、所选节目 |
| `audio_delay_seconds`, `audio_delay_program` | `num?`, `int?` | 延迟秒数和延迟所选节目 |
| `audio_delay_all_programs`, `audio_delay_pids` | `bool`, `int[]` | 延迟是否应用于全部节目、受影响音轨的 PID |
| `rewritten_pcr`, `rewritten_timestamps` | `int` | 改写的 PCR 和 PTS/DTS 数量 |
| `output` | `str` | 发布文件的绝对路径 |
| `output_bytes` | `int` | 发布文件的字节数 |

```json
{
  "schema_version": 1,
  "command": "merge",
  "segments": 2,
  "output_bytes": 376000,
  "rewritten_pcr": 50,
  "rewritten_timestamps": 120,
  "rewritten_continuity": 70,
  "rewritten_video_headers": 0,
  "video_pid": 256,
  "program": 1,
  "audio_delay_seconds": 0.12,
  "audio_delay_program": 1,
  "audio_delay_all_programs": false,
  "audio_delay_pids": [
    257
  ],
  "output": "C:/exports/joined.ts"
}
```

### edit

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `programs` | `obj[]` | 查看时的节目表 |
| `programs[].program`, `.name`, `.provider`, `.pmt_pid`, `.pcr_pid` | `int`, `str?`, `str?`, `int`, `int?` | 节目号、原始名称、提供者和表 PID |
| `programs[].streams` | `obj[]` | 当前 PMT 的各条流 |
| `streams[].pid`, `.type`, `.stream_type`, `.language` | `int`, `str`, `int`, `str?` | PID、流分类、PMT 流类型和语言 |
| `output_mode` | `str` | compact 或 preserve-packet-count |
| `packets_written` | `int` | 已写出包数 |
| `program_map`, `pid_map` | `obj[]` | 变更的节目号和 PID，含整数 source 和 target |
| `codecs` | `obj[]` | 检测或修改的轨道，含原始 `program`、`pid`、原声明 `declared`、检测编码 `detected`、MPEG 音频层级 `layer` 和指定的输出声明 `output_codec`。未修改时 `output_codec` 为 null。 |
| `codecs[].status` | `str` | `match`、`mismatch`、`unknown`、`no_payload`、`conflict`、`scrambled`、`missing_page` 或 `not_checked`，表示修改前的检测状态 |
| `transfer` | `obj[]` | 变更的传输特性，含整数 pid 和字符串 transfer |
| `output` | `str` | 目标绝对路径 |

```json
{
  "schema_version": 1,
  "command": "edit",
  "output_mode": "compact",
  "packets_written": 2000,
  "program_map": [],
  "pid_map": [
    {
      "source": 256,
      "target": 513
    }
  ],
  "transfer": [],
  "output": "C:/exports/edited.ts"
}
```

### repair

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `inputs` | `obj[]` | 按参数顺序排列的输入 |
| `inputs[].input`, `.size_bytes` | `int` | 从零起的输入序号、输入字节数 |
| `inputs[].role`, `.path` | `str` | 角色（part、reference 或 donor）和绝对路径 |
| `inputs[].packet_size` | `int?` | 检测到的 TS 包长 |
| `reference` | `str` | 参考源路径 |
| `sources`, `tracks`, `long_gaps` | `obj[]` | 分析来源、有异常的轨道及大段缺口 |
| `sources[].source`, `.path`, `.role`, `.programs_found` | `int`, `str`, `str`, `bool` | 从 1 起的来源序号、路径、角色、是否找到节目 |
| `sources[].continuity_errors`, `.transport_errors`, `.pes_size_errors` | `int` | 按类型统计的来源错误 |
| `track_count`, `issues`, `repairable_issues` | `int` | 全部已分析轨道数、缺口数和可修复缺口数 |
| `tracks[].pid`, `.issues`, `.repairable` | `int` | 轨道 PID、缺口数、可修复缺口数 |
| `long_gaps_matched` | `bool` | 是否扫描辅助源以匹配大段缺口 |
| `long_gaps[].start`, `.end`, `.duration` | `num` | 时间轴起止位置、大段缺口时长（秒） |
| `long_gaps[].tracks`, `.result` | `int`, `str` | 受影响轨道数及 pending/full/partial/none 状态 |
| `timeline_issues`, `planned_gaps`, `planned_regions`, `planned_long_gaps` | `int` | 可修复时间轴问题及各类计划补齐数 |
| `errors_before`, `errors_after`, `repaired_gaps`, `repaired_regions`, `repaired_packets`, `repaired_long_gaps` | `int` | 修复前后的错误总数和各类实际修复数 |
| `repaired_long_gap_seconds` | `num` | 已补齐大段缺口的时长（秒） |
| `timeline_repaired`, `rewritten_pcr`, `remaining_timeline_errors` | `int` | 已修时间轴问题、PCR 改写数、剩余时间轴错误数 |
| `output` | `str` | 发布文件的绝对路径 |
| `output_bytes` | `int` | 发布文件的字节数 |

```json
{
  "schema_version": 1,
  "command": "repair",
  "inputs": [
    {
      "input": 0,
      "role": "reference",
      "path": "C:/media/damaged.ts",
      "size_bytes": 376000,
      "packet_size": 188
    },
    {
      "input": 1,
      "role": "donor",
      "path": "C:/media/donor.ts",
      "size_bytes": 376000,
      "packet_size": 188
    }
  ]
}
```

### timeline

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `file` | `str` | 输入绝对路径 |
| `size_bytes` | `int` | 输入字节数 |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS 包长、包内同步字节位置、首包字节偏移 |
| `support` | `str` | 包布局支持状态（supported、unsupported 或 no-sync） |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | 探测窗口是否存在加扰包和加扰节目负载 |
| `programs` | `obj[]` | 按节目号排序的节目 |
| `programs[].program`, `.pmt_pid` | `int` | 节目号和 PMT PID |
| `programs[].name` | `str?` | SDT 节目名称 |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | 当前 PMT 的视频和音频 PID |
| `issues`, `repairable_issues` | `int` | 检测到及可修复的时间轴问题数 |
| `timestamp_corrections` | `bool` | 分析是否涉及 PTS/DTS 校正 |
| `events` | `obj[]` | 按包序号排列的时间轴问题 |
| `events[].kind`, `.pcr_pid` | `str`, `int` | 问题标识、PCR PID |
| `events[].start`, `.end`, `.correction` | `num` | 区间与校正量（秒） |
| `events[].start_packet`, `.end_packet` | `int`, `int?` | 包区间，延续到文件末尾时终点为 null |
| `events[].repairable`, `.timestamps` | `bool` | 是否可修复、是否影响 PTS/DTS |
| `kept_gaps` | `obj[]` | 没有修正的向前跳变（超过 10 秒，可能缺少内容） |
| `kept_gaps[].pcr_pid`, `.packet` | `int` | PCR PID 和跳变后的包序号 |
| `kept_gaps[].time`, `.gap` | `num` | 跳变后的时间位置与向前跳过的时长（秒） |
| `mode` | `str` | pcr-only 或 pcr-and-timestamps |
| `repaired_issues`, `remaining_pcr_errors`, `remaining_pcr_warnings` | `int` | 已修问题数和剩余 PCR 错误、警告数 |
| `rewritten_pcr`, `rewritten_timestamps` | `int` | 改写的 PCR 和 PTS/DTS 数量 |
| `output` | `str` | 发布文件的绝对路径 |
| `output_bytes` | `int` | 发布文件的字节数 |

```json
{
  "schema_version": 1,
  "command": "timeline",
  "issues": 1,
  "repairable_issues": 1,
  "timestamp_corrections": true,
  "events": [
    {
      "kind": "temporary-pcr-offset",
      "pcr_pid": 256,
      "start": 3,
      "end": 16,
      "start_packet": 418,
      "end_packet": 834,
      "correction": 5,
      "repairable": true,
      "timestamps": true
    }
  ],
  "kept_gaps": []
}
```
