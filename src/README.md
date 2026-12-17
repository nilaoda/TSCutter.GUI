# Source layout

English | [简体中文](README_CN.md)

`TSCutter.GUI` is the desktop application, `TSCutter.Core` holds shared transport stream algorithms with no UI or FFmpeg dependency, `TSCutter.FFmpeg` holds the FFmpeg bindings, runtime loading, media reports, frame conversion with HDR tone mapping and mux engine shared by the desktop app and the CLI, `TSCutter.CLI` is the `tscutter` command-line tool (`probe`, `mediainfo`, `audio`, `check`, `snapshot`, `copy-range`, `merge`, `concat`, `extract`, `filter`, `remux`, `repair`, `timeline`, `cut`, `export`) using `TSCutter.Core`, `TSCutter.FFmpeg` and System.CommandLine, `TSCutter.Mcp` holds the MCP tools and the protocol of the process that runs each tool call, with no command-line or UI dependency (`tscutter mcp` is its host), `TSCutter.GUI.Generators` contains the source generators for the desktop language dictionaries and the CLI resources, `TSCutter.GUI.Tests` contains the tests, and `TSCutter.CLI.Tests` covers CLI language selection, translations and commands run in process.

How to use `tscutter` is described in the [command-line guide](../docs/CLI.md).

## CLI implementation

`TSCutter.Core` holds no translations: it reports check events and packet layout errors as stable identifiers with their parameters, and each application presents them. CLI strings live in `TSCutter.CLI/Resources` (English plus zh-Hans and zh-Hant) under keys named `String.<Area>.<Name>`. A source generator in `TSCutter.GUI.Generators` turns them into typed `CLIText` members such as `text.String_Common_Cancelled` or `text.String_Check_Progress(percent)`, picked by the instance's language without the thread culture or runtime resource lookups. Missing or extra translations, mismatched placeholders, invalid format strings and clashing member names fail the build. The desktop application continues to use the Avalonia language dictionaries.

The multi-source repair engine writes to an output stream that the host provides: the desktop app keeps its save dialog, workspace rules and cleanup, and `tscutter repair` writes to a temporary file in the target directory that becomes the target only after verification.

## CLI single-file publishing

A build that loads FFmpeg at run time uses only `--ffmpeg-root` when it is given (the directory or its `lib` folder); otherwise it looks in the executable's directory, `TSCUTTER_FFMPEG_ROOT`, `FFMPEG_ROOT` and, on macOS and Linux, the usual library directories. It needs the complete FFmpegSharedLibraries runtime: `avutil-61.dll`, `swresample-7.dll`, `swscale-10.dll`, `avcodec-63.dll`, `avformat-63.dll`, `avfilter-12.dll` and `avdevice-63.dll` on Windows, `libavcodec.63.dylib` and so on on macOS, `libavcodec.so.63` and so on on Linux. Missing files, files for another operating system or CPU architecture, and other FFmpeg versions are reported in the selected language with exit code 2.

The CLI publish profile produces a single-file NativeAOT executable in invariant globalization mode (no ICU). Every RID uses the same command:

```
dotnet publish src/TSCutter.CLI/TSCutter.CLI.csproj -c Release -r win-x64 -p:PublishProfile=SingleFile
dotnet publish src/TSCutter.CLI/TSCutter.CLI.csproj -c Release -r win-x64 -p:PublishProfile=SingleFile -p:FFmpegLinkMode=Static
```

A `linux-musl-*` build runs in the Alpine image of `tools/musl-static/Dockerfile` on a host of the same architecture, with the musl static SDK prepared as above, for example (`-p:FFmpegStaticRoot` and `-p:FFmpegStaticSupportRoot` point elsewhere):

```
dotnet publish src/TSCutter.CLI/TSCutter.CLI.csproj -c Release -r linux-musl-x64 -p:PublishProfile=SingleFile
```

| RID | Default `FFmpegLinkMode` | FFmpeg for `remux` |
| --- | --- | --- |
| `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64` | `Shared` | Shared: the runtime described above. `Static`: the FFmpegSharedLibraries static SDK that the desktop app uses, prepared with `tools/ffmpeg-static/prepare.py` into `.build/static/<rid>` (or set `FFmpegStaticRoot` and `FFmpegStaticSupportRoot`), is linked in and no extra files are needed. |
| `linux-musl-x64`, `linux-musl-arm64` | `Static` | The musl static SDK of FFmpegSharedLibraries is linked in. The executable is fully static (`StaticExecutable`, static OpenSSL, `DirectPInvoke` for libc) and cannot load libraries at run time, so `Shared` does not apply; with `None`, `remux` reports that FFmpeg is not included. |

The executable is the only file to ship. Symbols (`.pdb`, `.dbg` or `.dSYM`) are written beside it and are optional; `-p:DebugType=None` skips them. A static build contains the GPL FFmpeg build (with x264, x265 and other libraries) and is therefore distributed under the GPL. `python tools/ffmpeg-static/verify.py --executable <tscutter> --cli` (with `--objdump`, `--readobj` or `--sdk` as for the desktop app) checks a static executable's native dependencies and remuxes a generated WAV file in an environment without FFmpeg.

The `Build and Release` workflow (`.github/workflows/build-desktop.yml`) has a `build_target` input: `both` (default) builds the desktop packages and the CLI, `gui` builds only the eight desktop packages, and `cli` builds only the CLI matrix. CLI jobs link FFmpeg statically on every platform. Linux has a single build per architecture: it is published for `linux-musl-x64` or `linux-musl-arm64` in the same Alpine image as the desktop musl packages, so the executable is fully static and runs on any distribution. The jobs upload artifacts named `TSCutter.CLI_<platform>` (`linux-x64` and `linux-arm64` for Linux); each holds the package `TSCutter.CLI_<stage>_<platform>_<version>.zip` with the executable and the third-party notices. When a `both` run publishes a release, the release also contains the six CLI packages, and `SHA256SUMS.txt` lists them. `update-manifest.json` still lists only the desktop packages, because the CLI does not update itself. A `cli` run never creates a release or tag. Downloading and running a CLI build is described in the [command-line guide](../docs/CLI.md#ci-builds).

## Application layers

| Directory | Responsibility |
| --- | --- |
| `Models` | Configuration, projects, media state, and data models for the tools |
| `Services` | File scanning, export, repair, and other workflows, plus configuration and localization services |
| `ViewModels` | Window state, commands, and interaction coordination |
| `Views` | Window XAML and event handlers |
| `Utils` | Reusable file, media, timestamp, and reporting helpers |
| `FFmpeg` | Desktop-only FFmpeg helpers (video frame conversion, static runtime smoke test); bindings, wrappers and runtime loading are in `TSCutter.FFmpeg` |
| `Player` | Continuous playback sessions, clock, audio decode/resample/output, and video scheduling |
| `Rendering` | Video frame presentation and thumbnail sheet composition |
| `Controls`, `Converters` | Shared controls and binding converters |
| `Themes`, `Lang`, `Assets` | Themes, translations, and static resources |

## Feature groups

`MainWindow` lives directly in `Views`, and `MainWindowViewModel` and its partial files live directly in `ViewModels`, because they coordinate the application as a whole. Feature-specific windows and workflows stay in their feature directories.

Larger layer directories are organized by feature:

| Group | Contents |
| --- | --- |
| `Application` | Configuration, languages, themes, About, and updates |
| `Editing` | Clips, projects, export queue, cutting, and merging |
| `Preview` | Video and subtitle preview, keyframe overview, thumbnail sheets, screenshots, and media information |
| `Media` | Media muxing and track metadata editing |
| `Player` | Playback performance test windows and their state |
| `Discs` | Disc title selection, DVD/Blu-ray metadata, and ISO/folder input workflows |
| `FrameSearch` | Frame searching, matching, and template management |
| `TransportStream/Analysis` | TS inspection, program tables, packet viewing, and reports |
| `TransportStream/Processing` | Binary TS merging, ES extraction, stream filtering, and editing |
| `TransportStream/Repair` | TS timeline repair, repair from multiple sources, and result inspection (the repair engines are in `TSCutter.Core`) |

`Player` owns the continuous playback engine: `PlaybackSession` coordinates a per-session input context and decoders isolated from keyframe navigation, `PlaybackClock` follows the audio device's actual playback position (falling back to a monotonic clock), and `Audio/` contains the swresample resampler, the PCM pipeline, and the miniaudio-backed device output compiled from `native/audio`. Pausing retains the session and bounded queues; seeking stops the previous tasks, clears their queues and decoder state, and reuses the input, codecs, audio device and presenter with a new generation. `Diagnostics/` reuses these paths for the playback performance test. The main-window playback partials coordinate UI integration; export and keyframe navigation keep their own paths.

`Utils/Files` contains file path, natural sorting, and drag-and-drop helpers. `Utils/Media` handles runtime loading and general media reading. `Utils/TransportStream/Packets` contains lower-level TS packet and timestamp helpers. Collections and basic utilities shared across features remain in the `Utils` root.

## Directories and namespaces

C# namespaces follow the directory structure within each project. For example:

```text
Services/Editing/CutterProjectService.cs
  → TSCutter.GUI.Services.Editing
ViewModels/TransportStream/Repair/TsTimelineRepairWindowViewModel.cs
  → TSCutter.GUI.ViewModels.TransportStream.Repair
Views/TransportStream/Repair/TsTimelineRepairWindow.axaml.cs
  → TSCutter.GUI.Views.TransportStream.Repair
```

A window's View and ViewModel use the same feature directory. `ViewLocatorBase` locates windows by replacing `.ViewModels.` with `.Views.` in the namespace. XAML `x:Class` declarations, type namespaces, and binding types follow the corresponding C# declarations.

`LocalizationManager` lives in `Utils/Application`. The localization generator outputs to `TSCutter.GUI.Utils.Application`, matching the handwritten partial class. Native APIs remain centralized in `TSCutter.FFmpeg`; new features reuse that layer.

## Tests

Tests are grouped by feature. `FFmpeg` contains native interop tests, while `UI` contains theme, control layout, and window placement tests.

```sh
dotnet test src/TSCutter.GUI.Tests -c Debug
```

Ordinary logic and headless UI tests run by default. Run `python tools/prepare-test-media.py` to prepare synthetic media for keyframe, remux export, and subtitle tests without sample environment variables. Generated videos stay in a Git-ignored directory. See the [test setup guide](TSCutter.GUI.Tests/README.md) for Windows, macOS, and Linux instructions, runtime lookup, and optional real media. Integration tests report an explicit skip reason when a prerequisite is missing.
