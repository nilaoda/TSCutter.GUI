# Running tests

English | [简体中文](README_CN.md)

Windows, macOS, and Linux use the same test project. The .NET 11 SDK is required.

```sh
dotnet test src/TSCutter.GUI.Tests -c Debug
```

Ordinary logic, NAL type parsing, and headless UI tests require no video samples or environment variables.
Native media integration tests report **Skipped** when a prerequisite is missing, identifying the missing fixtures or FFmpeg runtime and explaining how to prepare them.

## Prepare synthetic media once

Install Python 3 and an FFmpeg CLI with the `libx264`, `libx265`, and `dvbsub` encoders. With `ffmpeg` and `ffprobe` on PATH, run these commands from the repository root:

```sh
python tools/prepare-test-media.py
dotnet test src/TSCutter.GUI.Tests -c Debug
```

The same commands work in Windows PowerShell. On macOS/Linux, use `python3` if that is your Python command.
If the tools are not on PATH, specify their executable paths explicitly. Quote paths containing spaces. For example, on Windows:

```powershell
python tools/prepare-test-media.py --ffmpeg "D:\Media Tools\ffmpeg.exe" --ffprobe "D:\Media Tools\ffprobe.exe"
```

Fixtures are generated in `artifacts/test-media/`, which is ignored by Git; videos are not checked in. The test build copies generated fixtures to its output directory, where tests discover them automatically without sample variables. If preparation fails, resolve the missing tool or encoder and regenerate before running the integration tests.

You can also prepare selected groups:

```sh
python tools/prepare-test-media.py --group keyframes
python tools/prepare-test-media.py --group remux subtitles
```

| Group | Coverage |
| --- | --- |
| `keyframes` | H.264/HEVC, fixed and variable GOPs, dense GOPs, B frames, fractional frame rates, TS with nonzero PTS, HLG, HEVC TS mixing IDR and scene-cut CRA keyframes with a reorder depth of 4, short clips, and single frames |
| `remux` | MP4/MKV export, multiple audio tracks, text/PGS subtitles, fractional-frame-rate HEVC, chapters, attachments, cover art, HDR, and open GOPs |
| `subtitles` | Preview, local-window seeking, sparse/empty tracks, and track switching for mov_text, animated ASS, PGS, and DVB subtitles |
| `frameaccurate` | Frame-accurate cuts: frame numbers drawn into each picture, closed-GOP H.264 with B frames in TS/M2TS/MP4/MKV, 10-bit HEVC with RADL pictures (HLG/HDR10), open-GOP HEVC with only CRA keyframes and RASL leading pictures (TS and MP4), interlaced open-GOP MPEG-2, soft-pulldown MPEG-2 (repeated fields in TS/MKV/MP4, repeated frames, and film mixed with interlaced video), fractional frame rate, large and wrapping TS PTS, mov_text, H.264 High 4:2:2 and HEVC 4:2:2 (HEVC: 10-bit TS with RADL pictures, 8-bit MP4; H.264: 8-bit, 10-bit open GOP with a B pyramid and no reorder depth in the SPS, interlaced MBAFF), AV1 in MP4/MKV (8-bit with Opus audio, 10-bit; hidden frames and a sequence header in every key frame), VP9 in MP4/MKV (two-pass 8-bit with Opus audio, 10-bit Profile 2; superframes with hidden alt-ref frames), an MOV whose PCM audio has no channel layout, a recording with a signal loss (truncated PES, 90 s timestamp jump, missing references), open-GOP H.264 with only non-IDR I frames (CABAC, CAVLC, MBAFF, and a B pyramid with referenced leading pictures), plus a 4:4:4 input that must be rejected |
| `avi` | Display times, seeking, cutting, muxing and A/V sync of AVI sources: H.264 without B frames, with B frames and with open GOPs, HEVC, Xvid, DivX with B frames, with packed B frames and with a header that does not mention them, and MPEG-2, plus WMV 8 that can only be previewed, with frame numbers drawn into each picture |

Each generator can also run independently. Omitting its directory argument uses the same default location. `--font` accepts a TTF/OTF font for subtitle attachment tests.
The generators prepare test data only. They do not download tools, change application settings, or re-encode media on each `dotnet test` run.

`JoinerExportServiceTests` uses only synthetic media and temporary files. Run `python tools/prepare-test-media.py --group frameaccurate remux` to generate the fixtures. `joiner-dvb-a.ts` and `joiner-split-ac3.ts` have identical audio and timestamps. The latter splits AC-3 frames across PES packets to check for truncated frames at joins.

## Optional disc image tests

Run `python tools/prepare-test-media.py --group iso` to prepare synthetic DVD and
Blu-ray images. This group is opt-in because it additionally needs `dvdauthor` /
`spumux` and a UDF-capable ISO authoring tool. The tests require a disc-enabled
FFmpeg runtime. See the [ISO tool guide](../../tools/README.md#disc-image-iso-test-media)
for dependencies and coverage.

## FFmpeg runtime

Subtitle conversion tests also require the SRT and mov_text encoders. Older runtimes without these encoders skip only the corresponding conversion and muxer UI tests.

Fixture generation uses the `ffmpeg` / `ffprobe` command-line tools. The C# decoding tests load the application's **FFmpeg 9 shared libraries**; `ffmpeg.exe` alone does not replace them.

Prepare the complete runtime from [FFmpegSharedLibraries](https://github.com/nilaoda/FFmpegSharedLibraries), matching the operating system and test process architecture. Automatic lookup includes:

- The test output directory: `src/TSCutter.GUI.Tests/bin/Debug/net11.0/`.
- The application output directory: `src/TSCutter.GUI/bin/Debug/net11.0/`, including its RID subdirectory.
- Directories specified by `TSCUTTER_FFMPEG_ROOT` / `FFMPEG_ROOT`.
- The system library directories supported by the application on macOS/Linux.

Release tests look in the corresponding `Release` directories. Windows uses DLLs, macOS uses dylibs, and Linux uses shared objects. Keep the complete package and its dependencies together; do not mix operating systems, CPU architectures, or ABI versions.

Tests reuse the runtime already prepared for the local application in the current build configuration. If it is stored elsewhere, specify its location in Windows PowerShell:

```powershell
$env:TSCUTTER_FFMPEG_ROOT = "D:\Tools\ffmpeg-runtime"
dotnet test src/TSCutter.GUI.Tests -c Debug
```

On macOS/Linux:

```sh
TSCUTTER_FFMPEG_ROOT=/path/to/ffmpeg-runtime dotnet test src/TSCutter.GUI.Tests -c Debug
```

If library files are found but loading fails, or their architecture or ABI is incompatible, the tests fail with a loading error rather than treating a broken runtime as a normal skip.

## Playback and audio devices

Playback tests use the generated `keyframes` and `remux` fixtures. Most audio tests
use an in-memory output and do not open a speaker. The three real-device checks are
opt-in and output digital silence. Set `TSCUTTER_ENABLE_AUDIO_DEVICE_TESTS=1` to run
them on a machine with an available default audio device; they are skipped otherwise.

The application build compiles a small native PCM output bridge. Compiler prerequisites
and the silent-build option are documented in the [audio bridge guide](../TSCutter.GUI/native/audio/README.md).
FFmpeg decoding and resampling reuse the existing runtime described above.

## Optional custom directories and real media

The default synthetic tests do not depend on the following environment variables. These overrides let you reuse existing directories or run checks that require real media:

| Variable | Purpose |
| --- | --- |
| `TSCUTTER_TEST_MEDIA_ROOT` | Optional synthetic media root containing `keyframes/`, `remux/`, and `subtitles/`; use with the preparation script's `--output-dir` |
| `TSCUTTER_REMUX_TEST_SAMPLES` | Legacy remux fixture directory override, taking precedence over the shared root |
| `TSCUTTER_SUBTITLE_TEST_SAMPLES` | Legacy subtitle fixture directory override, taking precedence over the shared root |
| `TSCUTTER_HDR_TEST_SAMPLES` | Optional HDR sample directory containing `hdr-vivid-hevc.mp4`, `hdr-vivid-avs2.ts`, `hlg-hevc.ts`, and `hdr10plus.mkv`, for HDR Vivid, HLG, and HDR10+ media info checks |
| `TSCUTTER_SMART_HDR_TEST_SAMPLES` | Optional smart-cut HDR samples using generic names: `hdr-vivid-hevc.mp4`, `hdr10plus.mkv` and their video-only stream-copy TS versions (`hdr-vivid-hevc.ts`, `hdr10plus.ts`). Use HEVC 4:2:0 10-bit samples with per-frame metadata and at least three keyframes in the first 320 video packets. Checks re-encoded and copied metadata, single-frame cuts, TS/MP4 output, and decoded-frame metadata. |
| `TSCUTTER_FFMPEG_TEST_SAMPLES` | Optional real codec sample directory containing `1080i.ts`, `4K.ts`, `AVS+.ts`, `AVS+_2.ts`, `AVS+_P.ts`, `AVS2.ts`, and `AVS3.ts`, for checks such as packet position metadata from specialized decoders |
| `TSCUTTER_DOVI_P81_TEST_SAMPLE` | Optional single-layer Dolby Vision Profile 8.1 (HDR10-compatible) MP4 for the keyframe export check (MP4 keeps `hvc1`) and the frame-accurate check; the latter cuts it between 2 and 12 seconds, so that window should contain at least two IDR frames |
| `TSCUTTER_DOVI_P84_TEST_SAMPLE` | Optional single-layer Dolby Vision Profile 8.4 (HLG-compatible) MP4 with video at track 0 and audio at track 1, for the keyframe export check (MP4 keeps `hvc1`) and the frame-accurate check; the latter cuts it between 2 and 12 seconds, so that window should contain at least two IDR frames |
| `TSCUTTER_DOVI_TEST_SAMPLE` | Optional Dolby Vision Profile 5 MP4 with video at track 0 and audio at track 1, for export and HDR preview checks; the frame-accurate check cuts it between 2 and 12 seconds, so that window should contain at least two IDR frames |
| `TSCUTTER_AV3A_TEST_SAMPLE` | Optional Audio Vivid MP4 for AV3A export checks |
| `TSCUTTER_ENCODER_SAMPLES`, `TSCUTTER_ENCODER_OUTPUT` | Only for calibrating the quality levels of a GPU encoder: a folder of progressive videos and an empty output folder. A few seconds from the middle of up to five files, chosen by bitrate from 1080p and 4K in SDR and HDR, are encoded with software at every quality level and with the GPU at every level and several quality values; the clips, the results and `report.txt` go to the output folder. `TSCUTTER_ENCODER_FILTER` limits a run to results whose names start with it, such as `1080-sdr-1_apple_hevc` |
| `TSCUTTER_AVS_STARTUP_TEST_SAMPLE` | Optional CAVS TS with dense initial keyframes and differing drained frame PTS, at least 30 seconds with decodable audio; checks startup thumbnails, waveform reading and resumed parallel scanning |
| `TSCUTTER_SUBTITLE_REAL_SAMPLE` | Optional MP4 with exactly one subtitle track and an active subtitle at 2.5 seconds |
| `TSCUTTER_DVD_TEST_SAMPLE` | Optional real DVD-Video ISO or folder; the recommended title should be long enough to mark keyframes at 35% and 65% of its duration with about four seconds before each, for checks that DVD exports cut at the keyframes seen in the preview |
| `TSCUTTER_DISC_PROJECT_SAMPLE` | Optional real DVD or Blu-ray ISO or folder; marks clips, saves a project, reopens it and checks that the desktop and CLI exports contain the same packets as before saving. Also merges two smart-cut clips into MKV at different frames, and checks that stepping forward stops at the last keyframe of the title. `TSCUTTER_DISC_PROJECT_TITLE` selects a title number; the recommended title is used by default |
| `TSCUTTER_GRADUAL_REFRESH_H264_SAMPLE` | Optional full path of a gradual-intra-refresh H.264 TS (no IDR or I pictures, only recovery points on P pictures), at least 40 seconds long; smart cuts between 20 and 30 seconds and checks that copied pictures stay close to the original and match it exactly within 8 seconds |
| `TSCUTTER_GRADUAL_REFRESH_MPEG2_SAMPLE` | Optional full path of a gradual-refresh MPEG-2 TS (no I pictures, sequence headers repeated before some P pictures); same checks as above |
| `TSCUTTER_CHANNEL_MERGE_SAMPLE` | Optional full path of a TS whose program carries one 5.1 mix as three stereo tracks (L/R, C/LFE, Ls/Rs) with a non-silent LFE in the sampled segments; checks that the channel analysis suggests a mapping and that merging produces a 5.1 track |
| `TSCUTTER_DOLBY_E_SAMPLES` | Optional directory of TS files that each carry one Dolby E track in SMPTE 302M, for detection, per-channel-group decoding, silent-track detection and TS rebuild checks (the rebuild check cuts the first 24 MB of each file and injects transport errors) |

Real media are not downloaded, generated, or checked in. If an override is unset, only the corresponding real-media tests are skipped; synthetic and ordinary tests remain available.
Keyframe tests use the shared `keyframes` directory without a separate sample directory variable.
`TSCUTTER_KEYFRAME_STRIP_CAPTURE`, `TSCUTTER_SUBTITLE_PREVIEW_IMAGE` and `TSCUTTER_FRAME_ACCURATE_CAPTURE` are optional screenshot output locations, not prerequisites for running tests.
The frame-accurate real-media check uses `4K.ts` (HEVC), `1080i.ts` (interlaced H.264) and `MPEG2.ts` (interlaced open-GOP MPEG-2) from `TSCUTTER_FFMPEG_TEST_SAMPLES`; the Dolby Vision checks use `TSCUTTER_DOVI_TEST_SAMPLE` (Profile 5) and `TSCUTTER_DOVI_P81_TEST_SAMPLE` (Profile 8.1) and `TSCUTTER_DOVI_P84_TEST_SAMPLE` (Profile 8.4), cutting each sample as MP4 and MKV and, after converting it to TS with a Dolby Vision descriptor added to the PMT, as TS. Set `TSCUTTER_FRAME_ACCURATE_KEEP_DIR` to an existing directory to keep the Dolby Vision outputs (`dovi50-cut.mp4`, `dovi81-cut.mkv`, `dovi84-cut.ts` and so on) for inspection with external tools.

The transcoding checks use the same Dolby Vision samples and `TSCUTTER_SMART_HDR_TEST_SAMPLES`; each sample is transcoded in full, so short clips are enough.
