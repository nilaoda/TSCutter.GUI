<div align="center">
  <img src="design/icons/app/logo.svg" alt="TSCutter.GUI" width="112">
  <h1>TSCutter.GUI</h1>
  <p><strong>English</strong> | <a href="README_CN.md">中文版</a></p>
  <p>
    <a href="https://discord.gg/qG7kk9GQ44"><img src="https://img.shields.io/badge/Discord-Community-5865F2?logo=discord&amp;logoColor=white" alt="Join the Discord community"></a>
    <a href="https://buymeacoffee.com/nilaoda"><img src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-FFDD00?logo=buymeacoffee&amp;logoColor=black" alt="Support development on Buy Me a Coffee"></a>
  </p>
</div>

TSCutter.GUI is a cross-platform video editor. Cut quickly at keyframes or precisely at any frame with smart cut, then transcode, mux, or analyze and repair MPEG-TS files in the same app. Available for **Windows, macOS and Linux**.

**[Download the latest Beta](https://github.com/nilaoda/TSCutter.GUI/releases/latest)** · [User guide](docs/USAGE.md) · [Report an issue](https://github.com/nilaoda/TSCutter.GUI/issues)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="img/dark_en.png">
  <img alt="Smart cut with frame thumbnails and multiple selected clips in the Windows 11 theme" src="img/light_en.png">
</picture>

## Video editing

Cut TS/M2TS, MP4/MOV, MKV/WebM, AVI and FLV files, as well as DVD and Blu-ray. Other formats supported by FFmpeg can be previewed.

| Mode | How it works |
| --- | --- |
| **Keyframe cutting** — default | Cut at compatible keyframes without re-encoding audio or video. |
| **Smart cut** | Choose any frame. Re-encode video near the cut points and copy the middle; audio and subtitles are not re-encoded. |

Turn on **Remove** to mark sections to discard, such as commercials or opening credits, then export the remaining video as one file. Remove mode works with either cutting mode; its end mark is the frame where playback resumes.

Save clips individually, merge them into one file, or add them to the export queue to write several files in one go. **Video Joiner** joins different videos into one file. Save a `.tscut` project to resume editing later with clip names, notes and colors intact.

<details>
  <summary>See smart cut export progress and remove mode</summary>

  <p>Smart cut shows which parts are re-encoded and which are copied.</p>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="img/smart-cut_dark_en.png">
    <img alt="Smart cut export with an encode/copy plan and progress" src="img/smart-cut_light_en.png" width="620">
  </picture>

  <p>Remove mode marks discarded ranges in red across the timeline, frame strip and clip list.</p>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="img/remove_dark_en.png">
    <img alt="Remove mode with two marked ranges to discard" src="img/remove_light_en.png">
  </picture>
</details>

Keyframe-mode MP4/MKV exports rewrite the container and timestamps. Smart cut supports specific video formats, and re-encoded frames may differ slightly from the original. The app explains why smart cut is unavailable for a file. See [formats and limitations](docs/USAGE.md#smart-cut).

## Other features

- **Preview and navigate**: Audio playback, full screen, keyframe or frame thumbnails, a zoomable timeline, embedded subtitles and image search. Preview the finished result before exporting and check each joint.
- **HDR preview**: Shows HDR10/PQ, HLG and Dolby Vision Profile 5 mapped to SDR, using the GPU when possible and the CPU otherwise.
- **Transcoder**: Re-encode files or clips one by one to H.264, HEVC or AV1 using an NVIDIA or Intel GPU, Apple silicon or software encoding (AMD GPUs are experimental), with 2-pass and 10-bit output, and save your settings as presets.
- **Media muxer**: Select and reorder tracks, edit languages and time offsets, and output MP4, MKV, TS or M2TS. Text subtitles are converted to suit the output format.
- **Audio tracks**: Choose audio tracks on TS export, detect silent tracks, transcode Dolby E to regular audio tracks, or merge three stereo tracks into 5.1.
- **DVD and Blu-ray**: Open ISO images or disc folders, select titles and playlists, preview VOB/PGS subtitles, and export clips. Disc menus and protected Blu-ray are not supported.
- **Remote editing**: Edit videos on another computer from a browser, with a separate workspace for each account. It also runs on Linux servers without a desktop.
- **AI assistants**: Assistants that support MCP can look at frames, write cut points and projects, or export directly.
- **Command line**: Use `tscutter` in scripts to check and repair TS files, cut, mux and transcode.
- **Reports and captures**: View export records, TS checks made during export, media information and playback performance, and save frames and thumbnail sheets.

### TS inspection and repair

| Tools | Purpose |
| --- | --- |
| **Quick Check** | Find continuity, TEI/PES, clock and timestamp problems; export reports. |
| **Packet Viewer** | Inspect packet fields alongside Hex data and navigate by PID, packet or offset. |
| **Stream Filter / Editor** | Select tracks or services, remap PIDs, and edit service metadata. |
| **Multi-source Repair** | Repair damaged regions using compatible recordings of the same feed. |
| **Timeline Repair** | Check clock and timestamp jumps and correct them where possible. |
| **ES Extractor / Raw Stream Cutter** | Extract elementary streams or original byte and packet ranges. |
| **Binary Merge** | Join segments in order and remove matching overlaps. |

Supported packet sizes vary by tool; see the [user guide](docs/USAGE.md#ts-tools-and-packet-layouts).

## Install

Download the package for your system from the [releases page](https://github.com/nilaoda/TSCutter.GUI/releases/latest). All three systems have x64 and Arm64 versions. The required [FFmpeg runtime](https://github.com/nilaoda/FFmpegSharedLibraries) is included and does not need to be installed separately.

| System | Requirements |
| --- | --- |
| **Windows** | Extract and run. |
| **macOS** | macOS 14 or later. If the system blocks the app, run `xattr -dr com.apple.quarantine TSCutter.GUI.app`. |
| **Linux** | glibc 2.39 or later, such as Ubuntu 24.04. On servers without a desktop, use a `linux-musl` package and edit in a browser; see [remote editing](docs/USAGE.md#command-line). |

Older x64 computers may not be able to run the app; see [system requirements](docs/USAGE.md#system-requirements).

## Get started

1. Open a video or drag it into the window.
2. Navigate to the desired frames and mark a clip's start and end. Enable **Smart cut** for frame-level boundaries, or **Remove** to mark unwanted ranges.
3. Click the export button to export every checked clip, merged or as separate files, or the video without the marked ranges.
4. Save a `.tscut` project to continue later.

## Appearance and documentation

Choose from Windows Classic, XP, 7, 8, 10 and 11 themes, with separate light and dark palettes. macOS also offers a native macOS appearance. The interface supports English, Simplified Chinese and Traditional Chinese.

- [User guide](docs/USAGE.md) — editing, playback, transcoding, muxing and format limitations.
- [Command-line tool](docs/CLI.md) — every `tscutter` command, option and JSON output, plus the MCP service.
- [Theme gallery](docs/THEMES.md).
- [Documentation index](docs/README.md) — design documents, building, testing and tools.

The footage in the screenshots is generated with FFmpeg. [How the screenshots are made](img/SOURCES.md).

## Thanks and license

Inspired by [VidePub](https://sourceforge.net/projects/videpub/). Licensed under [GPL-3.0](LICENSE).
