<div align="center">
  <img src="design/icons/app/logo.svg" alt="TSCutter.GUI" width="112">
  <h1>TSCutter.GUI</h1>
  <p><strong>English</strong> | <a href="README_CN.md">中文版</a></p>
  <p>
    <a href="https://discord.gg/qG7kk9GQ44"><img src="https://img.shields.io/badge/Discord-Community-5865F2?logo=discord&amp;logoColor=white" alt="Join the Discord community"></a>
    <a href="https://buymeacoffee.com/nilaoda"><img src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-FFDD00?logo=buymeacoffee&amp;logoColor=black" alt="Support development on Buy Me a Coffee"></a>
  </p>
</div>

TSCutter.GUI is a cross-platform video editor with fast keyframe cutting, frame-accurate smart cutting, media muxing, and MPEG-TS analysis and repair tools. Available for **Windows, macOS and Linux**.

**[Download the latest Beta](https://github.com/nilaoda/TSCutter.GUI/releases/latest)** · [User guide](docs/USAGE.md) · [Report an issue](https://github.com/nilaoda/TSCutter.GUI/issues)

To start the headless WebUI on Linux, run `TSCutterGUI --web-ui <port> <media-folder> <export-folder> [--lan [--ipv6]]`. Use `0` to assign a port automatically, or choose a port from 1024 to 65535. The two arguments name existing directories for opening media and saving exports, and can point to the same directory. The service listens on loopback by default. Use `--lan` to allow LAN access over IPv4, and add `--ipv6` to enable IPv6 as well.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="img/dark_en.png">
  <img alt="Smart cut with frame thumbnails and multiple selected clips in the Windows 11 theme" src="img/light_en.png">
</picture>

## Video editing

| Mode | How it works |
| --- | --- |
| **Keyframe cutting** — default | Cut at compatible keyframes without re-encoding audio or video. |
| **Smart cut** | Choose any frame. Re-encode video near the cut points and copy the middle; audio and subtitles are not re-encoded. |

Turn on **Remove** to mark sections to discard, such as commercials or opening credits, then export the remaining video as one file. Remove mode works with either cutting mode; its end mark is the frame where playback resumes.

Save individual clips, merge selected ranges, or queue exports from multiple files. Keep clip names, notes and colors in a `.tscut` project and resume editing later.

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
- **HDR preview**: SDR mapping for HDR10/PQ, HLG and Dolby Vision Profile 5, with GPU presentation and CPU fallback.
- **Media muxer**: Select and reorder tracks, edit languages and time offsets, convert text subtitles to suit the output format, and output MP4, MKV, TS or M2TS.
- **Transcoder**: Re-encode files or clips one by one to H.264, HEVC or AV1 using an NVIDIA or Intel GPU, Apple silicon or software encoding, with 2-pass and 10-bit output, and save your settings as presets.
- **Audio tracks**: Choose output tracks on TS export, detect silent tracks, transcode Dolby E to regular audio tracks, or merge three stereo tracks into 5.1.
- **DVD and Blu-ray**: Open ISO images or disc folders, select titles and playlists, preview VOB/PGS subtitles, and export clips. Disc menus and protected Blu-ray are not supported.
- **Export summaries**: View export records and TS check results. Checks run as the output is written, without a second scan.
- **Capture and diagnostics**: Save frames and thumbnail sheets, inspect media information, or test playback performance.
- **Recent files**: Reopen recent videos, discs and projects from File → Open Recent; discs preselect the last title.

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

Cut TS/M2TS, remux MP4/MOV, MKV/WebM, AVI and FLV, and preview other video formats supported by FFmpeg. Supported TS packet sizes vary by tool; see the [user guide](docs/USAGE.md#ts-tools-and-packet-layouts).

## Get started

1. Open a video or drag it into the window.
2. Navigate to the desired frames and mark a clip's start and end. Enable **Smart cut** for frame-level boundaries, or **Remove** to mark unwanted ranges.
3. Click the export button to export every checked clip, merged or as separate files, or the video without the marked ranges.
4. Save a `.tscut` project to continue later.

Official packages include the required [FFmpeg runtime](https://github.com/nilaoda/FFmpegSharedLibraries); no separate FFmpeg installation is needed.

Windows, macOS and Linux downloads are available for x64 and Arm64. The macOS package requires macOS 14 or later. The Linux glibc package requires glibc 2.39 or later, which is available in Ubuntu 24.04.

The Windows, macOS and Linux desktop apps all support WebUI. Start the service from **Tools → Remote Editing**. The `linux-musl-x64` and `linux-musl-arm64` packages run headless and use `--web-ui`; add `--accounts` for multi-user account login and manage users with `--web-user`. The musl packages use installed system fonts for Chinese text. See the [remote editing guide](docs/USAGE.md#remote-editing) and [musl build instructions](tools/README.md#linux-musl-packages).

On x64, the CPU must support SSE4.2 and POPCNT (x86-64-v2). Unsupported CPUs include Intel Core 2 and Atom models before 2013, and AMD Athlon 64, Phenom, Athlon II, A-series 3000 and E-series (Bobcat); on these the app exits right after launch, so use version 0.7.1 or earlier. Apple silicon and Arm64 are not affected.

On macOS, if quarantine blocks the app, run `xattr -dr com.apple.quarantine TSCutter.GUI.app`.

## Appearance and documentation

Choose from Windows Classic, XP, 7, 8, 10 and 11 themes, with separate light and dark palettes. macOS also offers a native macOS appearance. The interface supports English, Simplified Chinese and Traditional Chinese.

- [User guide](docs/USAGE.md) — editing, playback, muxing and format limitations.
- [Command-line tool](docs/CLI.md) — `tscutter` for scripts: `probe` track summaries, `mediainfo` detailed reports, `snapshot` frame images, TS concatenation and ES extraction, cutting, project export, repair multi-source `remux` with per-track settings, and transcoding to H.264, HEVC or AV1 (`-o` output).
- [Theme gallery](docs/THEMES.md).
- [Documentation index](docs/README.md) — design documents, building, testing and tools.

The footage in the screenshots is generated with FFmpeg. [How the screenshots are made](img/SOURCES.md).

## Thanks and license

Inspired by [VidePub](https://sourceforge.net/projects/videpub/). Licensed under [GPL-3.0](LICENSE).
