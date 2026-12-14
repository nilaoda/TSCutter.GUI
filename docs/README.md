# Documentation

English | [简体中文](README_CN.md) · [Back to README](../README.md)

## User guides

- [User guide](USAGE.md) — editing, delete mode, playback, muxing and format limitations.
- [Command-line tool](CLI.md) — `tscutter` for scripts and batch jobs: TS tools, cutting, project export and remux.
- [Theme gallery](THEMES.md) — screenshots of each desktop theme.

## Building and development

- [Building and source layout](../src/README.md) — build steps and how the source is organized.
- [Running tests](../src/TSCutter.GUI.Tests/README.md) — synthetic test media, FFmpeg runtime lookup and optional real samples.
- [Release and test tools](../tools/README.md) — musl packages, icon generation and test media scripts.
- [Native audio output bridge](../src/TSCutter.GUI/native/audio/README.md) — build requirements and the silent build option.
- Desktop themes and icons (Chinese): [themes](../design/themes/README.md), [native title bar checks](../design/themes/native-window-behavior.md), [theme icons](../design/icons/README.md), [app icon](../design/icons/app/README.md).
- [Screenshot footage sources](../img/SOURCES.md).

## Design documents

Design and implementation notes for each feature. Most are in Chinese; the [design document index](technical/README.md) also covers the shared TS concepts and design principles.

- Editing and export: [smart cut](technical/smart-cut.md), [remote editing](technical/remote-editing.md), [media muxing](technical/media-mux.md).
- TS tools: [quick check](technical/ts-quick-check.md), [packet viewer](technical/ts-packet-viewer.md), [stream filter](technical/ts-stream-filter.md), [stream editor](technical/ts-stream-editor.md), [ES extractor](technical/ts-es-extractor.md), [timeline repair](technical/ts-timeline-repair.md), [multi-source repair](technical/ts-multi-source-repair.md), [binary merge](technical/ts-binary-merge.md).
- Audio: [Dolby E transcoding](technical/dolby-e-transcode.md), [multitrack to 5.1](technical/multitrack-to-5-1.md).
- Application (English): [in-place update](technical/in-place-update.md), [GPU preview presentation](technical/gpu-preview.md), [portable mode](PORTABLE_MODE.md) · [简体中文](PORTABLE_MODE_CN.md).
