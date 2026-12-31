# Command-line tool

**English** | [简体中文](CLI_CN.md) · [Back to README](../README.md)

`tscutter` runs TSCutter's TS tools from scripts and batch jobs: `probe` lists media tracks, `mediainfo` prints the desktop detailed report, `audio` detects silent tracks, Dolby E and split 5.1, `check` inspects TS, `snapshot` saves video frames as PNG or JPG images, `copy-range` copies a byte range and `merge` joins several ranges within one source and `concat` joins complete TS files, `extract` exports raw ES tracks, `filter` writes one program or chosen PIDs of a whole recording, `edit` changes TS programs and tracks, `repair` repairs a recording from other recordings of the same broadcast, `timeline` repairs the clock of one recording, `cut` and `export` cut by time or export desktop projects, `remux` muxes tracks from one or more sources, and `transcode` re-encodes a video, or parts of it, as H.264, HEVC or AV1. `tscutter --help` shows a grouped command index, and `tscutter help <command>` shows the options and examples of one command.

## Command syntax at a glance

| Command | Input | Only the input given | Writing |
|---|---|---|---|
| `probe` | one file, positional | track summary; `--programs` lists TS programs | report only |
| `mediainfo` | one file, positional | the full sectioned report | report only |
| `audio` | one file, positional | silent tracks, Dolby E and split 5.1 analysis | report only |
| `check` | one TS, positional | the full TS check | report only |
| `snapshot` | one video file, positional | argument error: `-o` is required | `-o`; `--at`, `--count` or `--every` pick the frames, otherwise the first frame |
| `copy-range` | one file, positional | file size and the byte range that can be copied | `--start-byte`, `--end-byte`, `-o` |
| `merge` | one TS, positional | packet layout and programs | `--segment`, `-o` |
| `concat` | every positional argument, in order | the inputs in order with size and packet size | `-o` |
| `extract` | one TS, positional | packet layout and programs with every stream PID | `--pid PID=path` for each track |
| `filter` | one TS or M2TS, positional (188-byte TS for PID filtering) | packet layout and programs with every stream PID | `--program` or `--keep-pid`, `-o` |
| `edit` | one 188-byte TS, positional | program numbers, service names and providers, PMT and PCR PIDs, and track PIDs, types and languages | edit or output policy options plus `-o` |
| `repair` | the reference recording as a positional argument. Repeat `--donor` for backup recordings | the reference and any donors in order | `--analyze-only` for analysis or `-o` to write. Both require at least one donor |
| `timeline` | one TS, positional | packet layout and programs | `--analyze-only` for analysis or `-o` to write |
| `cut` | one TS, M2TS or other remuxable media file such as MP4 or MKV, positional | the programs of a TS, or the tracks of other files | `--range` or `--points`, `-o` |
| `export` | a `.tscut` project, positional | source, mode, clips and queue from the project file, with every timeline clip | `-o`; `--separate` or `--by-name` with `--output-dir`; or `--queue` |
| `project` | a `.tscut` project, positional | the same as `export` with only the project | report only |
| `remux` | every source with `-i` | sources and tracks; with `--track` or track settings, also the mapping | `-o` |
| `transcode` | one video file, positional | track summary | `-o`; `--range` or `--points` transcode only parts of it |
| `mcp` | none | not applicable: runs as an MCP server and waits for client requests | clip point files, projects and exported videos, written by tool calls |

## CI builds

Releases include the CLI packages next to the desktop packages: the workflow's default `build_target`, `both`, builds them (a release published from a `gui` run has none). Download `TSCutter.CLI_<stage>_<platform>_<version>.zip` from the release and extract it as described below. To upgrade, replace the executable with the one from the newer package; `tscutter --version` shows the installed version.

CLI builds are produced by the `Build and Release` GitHub Actions workflow. To try one, open a run of the workflow that was started manually with `build_target` set to `cli` or `both`, and download the artifact for your platform from the run's Artifacts section. Artifacts are named `TSCutter.CLI_<platform>` for `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64` and `osx-x64`, and are kept for 7 days. The Linux builds are fully static executables that need no system libraries, so they run on any Linux distribution, glibc- or musl-based. GitHub delivers every artifact as a ZIP named after it, so downloading `TSCutter.CLI_linux-x64` gives `TSCutter.CLI_linux-x64.zip`, which contains a single file: the package itself, named like the desktop packages as `TSCutter.CLI_<stage>_<platform>_<version>.zip`, for example `TSCutter.CLI_Beta_linux-x64_0.11.1.zip`. Extract that inner ZIP; its top level holds `tscutter` (`tscutter.exe` on Windows) and `THIRD_PARTY_NOTICES.txt`, with no further folders. On Linux and macOS, extract the inner ZIP with a tool that restores Unix permissions, such as `unzip TSCutter.CLI_Beta_linux-x64_0.11.1.zip -d tscutter-cli`, then run `./tscutter --help` in that folder; the package records the executable bit, which some other extraction tools drop. On Windows, extract the inner ZIP with File Explorer or `Expand-Archive` and run `tscutter.exe --help`.

## Language and output

`tscutter --lang zh-TW check recording.ts` selects the UI language for one invocation. English, Simplified Chinese and Traditional Chinese are supported (`en-US`, `zh-CN`, `zh-TW`). Without `--lang`, the CLI reads the user's preferred UI language on Windows and the first non-empty `LC_ALL`, `LC_MESSAGES` or `LANG` value on Linux and macOS (macOS falls back to the system language list). Script subtags take precedence over regions: `Hant`, `TW`, `HK` and `MO` select Traditional Chinese, other Chinese tags select Simplified Chinese, and `C`, `POSIX` and other languages fall back to English. Help, parse errors, progress and diagnostics use the selected language. The CLI runs in .NET invariant globalization mode and does not need ICU.

Reports default to localized text in the terminal and when stdout is redirected. Use `--format json` for a JSON result or `--format text` to select text explicitly. Diagnostics and progress go to stderr. Command names, options and exit codes are independent of language. An argument error prints the diagnostic and the help command to run, such as `tscutter cut --help`, and a misspelled option or command name comes with the closest match. Help text wraps to the width of the terminal; redirected help keeps each paragraph on one line. `tscutter --version` prints the version.

On a terminal, long operations show a progress bar on stderr with the current stage, percentage, elapsed time and an estimate of the time left. When reading earlier subtitles before a clip takes more than about half a second, the bar pauses and says so in place of the time left. The line is redrawn in place at most about ten times a second and fits the window width. Redirected stderr gets no progress bar. Errors, warnings, result headings and verdicts are colored. `--color auto` (default) colors only output that goes to a terminal and turns color off when `NO_COLOR` is set or `TERM` is `dumb`; `--color always` keeps color even when output is redirected, and `--color never` turns it off. JSON output is never colored.

`--progress` chooses how progress is reported, so that a program running the CLI can follow it:

- `auto` (default): the progress bar above, only when stderr is a terminal.
- `plain`: one line of text per update in the same form as the bar, without the bar, at most once a second per stage, plus a final line when the stage ends.
- `json`: one JSON object per line, at most four times a second per stage, plus a line with `"state": "end"` when the stage ends. See [Progress lines](#progress-lines).
- `never`: no progress.

The `TSCUTTER_PROGRESS` environment variable sets the default with the same values; `--progress` overrides it and unknown values are ignored. `--progress-output <file>` writes progress to that file or named pipe instead of stderr, emptying an existing file first, so it cannot be a file the command reads or writes. It uses `json` unless `--progress plain` (or `TSCUTTER_PROGRESS=plain`) is given; `never` in `TSCUTTER_PROGRESS` does not turn it off, and `--progress never` cannot be combined with it. With `--progress json` and no `--progress-output`, TSCutter's own errors, warnings and notices on stderr, argument errors included, are also written as JSON lines; messages that libraries such as some decoders print themselves can still appear and should be skipped.

| Code | Meaning |
| --- | --- |
| 0 | Success |
| 1 | Argument error |
| 2 | File error |
| 3 | Invalid input or range, or no repair improvement |
| 4 | Check found errors |
| 5 | FFmpeg runtime unavailable |
| 130 | Cancelled |

Ctrl+C, SIGTERM (a request to end the process, for example from a service manager) and SIGHUP (the terminal closing) all cancel the running command the same way: it cleans up and exits with 130. A second signal ends the process at once.

## FFmpeg runtime

Track details in `probe`, `mediainfo`, `audio`, `remux` and `transcode` need FFmpeg 9, as does `snapshot`, and so do `cut` and `export` when they cut frame-accurately, write MKV or MP4, read a source other than TS, or rebuild audio (`--dolby-e`, `--merge-stereo`). CI builds link FFmpeg statically and need no other files; their help does not list `--ffmpeg-root`. A development build without built-in FFmpeg looks for the runtime in this order:

1. `--ffmpeg-root <dir>`: only this directory is used; the libraries may be in it or in its `lib` folder.
2. The directory of the `tscutter` executable.
3. The `TSCUTTER_FFMPEG_ROOT` and then `FFMPEG_ROOT` environment variables.
4. On macOS and Linux, the system library directories.

When no runtime is found, the command stops with exit code 5 and names the missing libraries. TS inspection (`probe` on a TS, the program lists and `check`) still works without FFmpeg; when `--ffmpeg-root` was given, the message also says why that directory could not be used.

## Inputs and outputs

Each command takes its input in one way only. Commands with one main input take it as a positional argument; `concat` takes every positional argument as an input, in order; `repair` takes the recording to repair as the positional argument and each donor with `--donor`; `remux` takes every source with `-i`/`--input`, numbered from 0 in the order given, and accepts no bare paths. Every single-file output uses `-o`/`--output`; there is no positional output. `extract` names one output per track with `--pid PID=path`, and `export --queue` writes to the targets saved in the queue, or into `--output-dir`.

A command given only its input shows what helps to complete it (see the table above) and writes nothing. These views reuse the readers of the commands themselves and read only the start of the file: TS programs need no FFmpeg, only the tracks of other media do. When job options such as `cut --range`, `merge --segment`, `copy-range --start-byte`, `filter --keep-pid` or `concat --overlap` are given without `-o`, the command stops with an argument error (exit 1) before reading anything. An `-o` in a folder that does not exist is reported as a file error (exit 2), also before reading. `snapshot` always writes images, so it requires `-o`. `remux` without `-o` is a preview, `extract --pid PID=path` and `export --queue` write as given, and `repair` and `timeline` offer a detailed report with `--analyze-only`.

An existing target is refused by default (exit 2), and the message suggests `--overwrite`. Every command that writes files accepts `--overwrite`, which replaces existing targets the way the desktop app does after you confirm a replacement: once the checks pass, the old file is deleted when writing starts (its directory entry is removed and a new file is created, so other hard links keep their data) or replaced when the finished temporary file is published. The old file is not restored if the command then fails. An output that is the same file as an input, or a folder, is still refused. `--overwrite` covers every file the command writes, including `extract` tracks, `export --queue` targets and separate FLAC files; without an output (`-o`, `--pid` or `--queue`) it is an argument error.

```
tscutter cut recording.ts
tscutter cut recording.ts --range 10:20 -o clip.ts
tscutter merge recording.ts -o joined.ts --segment 0:3760000:0:10 --segment 7520000:11280000:20:30
tscutter concat part1.ts part2.ts part3.ts -o full.ts
tscutter repair damaged.ts --donor backup1.ts --donor backup2.ts --analyze-only
tscutter export editing.tscut
```

`cut --range start:end` takes playback seconds, `merge --segment` takes byte offsets with seconds, `filter --keep-pid` and `extract --pid` take TS PIDs, and `remux --track` takes source:stream with the FFmpeg stream index from the remux listing or `probe`. For a command's complete syntax and examples, use `tscutter help <command>` or `tscutter <command> --help`.

## Track summary and full media report

```
tscutter probe recording.mkv
tscutter probe recording.ts --programs
tscutter mediainfo recording.mkv
tscutter mediainfo recording.ts > report.txt
```

Default `probe` lists original FFmpeg stream indices, type, codec, and available language, title and default flags. TS PID is shown separately when reliable: **remux --track uses the FFmpeg stream index (as source:stream); extract --pid uses TS PID**. Unselectable data streams remain visible without renumbering selectable tracks. TS/M2TS retain packet layout and scrambling fields; `--programs` still expands TS programs and PIDs. Without FFmpeg, TS/M2TS inspection succeeds with a track-details warning on stderr; MKV/MP4 and other containers that need FFmpeg fail clearly (exit 5). Format routing uses bounded content evidence rather than the filename: TS/M2TS renamed to `.mp4` or with no suffix retain transport fields, while MKV/MP4 renamed to `.ts` still require FFmpeg and report their actual container. A short accidental sync sequence does not confirm TS; real 204-byte TS remains unsupported (exit 3). File-level scrambling flags describe the bounded probe window, not every PID. In a partly scrambled TS, FFmpeg adds only tracks whose PID has confirmed clear PES payload and no observed scrambled payload in that window. These keep their original FFmpeg indices; omitted audio does not renumber a clear video track. PMT declarations alone do not make a track selectable. Fully scrambled or table-only input can report TS information without indices and explains the limitation on stderr. This does not extend remux to exporting encrypted tracks.

Probe is a concise demuxer summary and does not generate the full report or perform HDR packet sampling.

`mediainfo` shares the ordinary local-file report with the desktop media-info window: the same sections, fields and ordering, including programs, HDR/Dolby Vision, AV3A and scrambled TS handling. The report body keeps the desktop format and English field labels; `--lang` controls CLI help and diagnostics. No external mediainfo or ffprobe is needed.

**mediainfo defaults to UTF-8 sectioned text even when stdout is redirected**. Use `--format json` for structured media information. mediainfo requires FFmpeg; see [FFmpeg runtime](#ffmpeg-runtime).

## Audio probing

`tscutter audio` inspects the audio tracks and writes nothing. Run it before transcoding Dolby E or merging split 5.1 with `cut`:

```
tscutter audio recording.ts
tscutter audio recording.ts --merge 0x0101,0x0102,0x0103
tscutter audio recording.ts --format json
```

For each audio track it lists:
- the TS PID, programs, codec, channels and language;
- whether the track is silent, from short segments sampled across the whole file, the same way as the desktop silence detection. A track that is only audible outside those segments may still be reported silent;
- whether an SMPTE 302M track carries Dolby E, with its configuration (for example `5.1 + 2.0`), the peak of each channel group, and the default output `cut --dolby-e` would write for it (AC-3 in the group's own layout);
- for stereo tracks that can be merged (MPEG audio, AAC, AC-3 or E-AC-3 with the same sample rate in one program), which channel carries only low frequencies (an LFE), and whether the track is mono, a test tone or a copy of another track.

For each program with at least three merge candidates it reports a merge analysis, like the desktop channel merge window. A program with exactly three candidates is checked as is. With more candidates, every group of three is tried, and a mapping is suggested only when exactly one group fits. `--merge` checks three given tracks instead. The verdict is `suggested`, `ambiguous` (several groups fit), `none`, `not-surround` (silent, mono or duplicate tracks), `tone-only`, `undetermined` (no low-frequency-only channel, for example because the LFE is silent in the samples) or `too-many`. The suggestion is written as a `--merge-stereo` value: front (L/R), center and LFE (C/LFE), surround (Ls/Rs), with `s` after a PID whose left and right channels are swapped. The analysis is a guide; the desktop app likewise leaves the decision to the user.

`audio` needs FFmpeg. The `--format json` keys and values do not depend on `--lang`.

## Frame snapshots

`tscutter snapshot` saves frames of a video as PNG or JPG images, the way the desktop app captures a frame: HDR and Dolby Vision frames are tone mapped to SDR with the same mapping as the preview, non-square pixels are scaled to square pixels (a 720×576 frame with a 64:45 sample aspect ratio becomes 1024×576), and frames are not deinterlaced.

```
tscutter snapshot recording.ts -o cover.png
tscutter snapshot recording.ts -o frame.jpg --at 00:12:30.500 --quality 85
tscutter snapshot recording.ts -o shots --at 10 --at 95.5 --at 01:02:03
tscutter snapshot recording.ts -o shots --count 12 --width 640
tscutter snapshot recording.ts -o shots --every 60 --keyframe --image-format jpg
```

- Times use the same axis as `cut --range`: seconds from the start of the selected video. `--at` also accepts `HH:MM:SS.mmm` (or `MM:SS`). Each time captures the first frame shown at or after it, the same frame a frame-accurate cut would start with; `--keyframe` captures the last keyframe at or before it instead. Without `--at`, `--count` or `--every`, the first frame is captured.
- `--count N` splits the video into N equal parts and captures the middle of each part, as the desktop thumbnail sheet does. `--every S` captures a frame at 0, S, 2S, … seconds before the end of the video. Times that resolve to the same frame produce one image, and images are listed in display order. A time after the end of the video is an error (exit 3) and nothing is written.
- With one image, `-o` is the image file (`.png`, `.jpg` or `.jpeg`) or an existing folder. With `--count`, `--every` or several `--at`, `-o` is a folder and is created if it does not exist. Images in a folder are named `<source>_<HH.MM.SS.mmm>.<png|jpg>` after the frame time, like the desktop default file name.
- The format comes from `--image-format`, otherwise from the `-o` extension, otherwise PNG. JPG quality is 1–100 (`--quality`, default 90, as in the desktop app). `--width` or `--height` scales the image and keeps the display aspect ratio; give only one of them.
- `--program` and `--video-pid` choose the video as in `cut`. Existing images are replaced only with `--overwrite`. Images are written to temporary files and published only after every frame has been captured.

`snapshot` needs FFmpeg. Like the desktop app, it does not read the whole file: it reads the start of the video to find the timeline origin, then reads and decodes only around each requested time. `cut` and `export` locate their cut points the same way.

## Programs and merging

List the programs of a multi-program TS or M2TS, then export one program from several ranges:

```
tscutter probe recording.ts --programs
tscutter merge recording.ts -o news.ts --program 1024 --segment 0:3760000:0:10 --segment 7520000:11280000:20:30 --audio-delay-ms 120
```

`probe --programs` lists each program number with its SDT name, PMT and PCR PIDs, and video and audio PIDs (PIDs as `0x` hexadecimal; DVB private streams such as AC-3 signalled by a descriptor count as audio). `merge --segment` takes `<start-byte>:<end-byte>:<start-seconds>:<end-seconds>` per range. Use `cut --points` for a clip point file exported by the desktop app. `--program` writes only that program, with its PAT, PMT and SDT rewritten, and selects its first video stream unless `--video-pid` names another video stream of the program. `--audio-delay-ms` (-5000 to 5000, positive plays the sound later) shifts only the audio PES timestamps of the selected program; for a multi-program input, give the program with `--program`. When the program tables near the cut point do not list that program, its audio tracks are taken from the program tables at the start of the file; if they still cannot be determined, the command fails without writing output. The report's `audio_delay_pids` lists the tracks that were shifted. Existing files are replaced only with `--overwrite`, and a failed or cancelled run removes only its own partial output. `merge` joins byte ranges. For manual time ranges, `cut --range` cuts at keyframes by default; add `--frame-accurate` for frame-accurate cutting. `cut --points` and `export` use the cut mode saved in the file; each queue item uses its own saved mode.

## Concatenating complete TS files

`concat` joins two or more complete TS files in the exact order given. `merge` continues to join multiple byte ranges within one source file. Neither command needs FFmpeg for TS output.

```
tscutter concat part1.ts part2.ts part3.ts -o full.ts
tscutter concat live-cut.ts replay-cut.ts -o out.ts --join-cc
tscutter concat part1.ts part2.ts -o full.ts --overlap exact
tscutter concat part1.ts part2.ts -o full.ts --overlap content
tscutter concat part1.ts part2.ts part3.ts -o full.ts --overlap exact --append-unmatched
```

`-o` / `--output` is required. Inputs are neither sorted nor deduplicated: repeating a path repeats that input. With neither `--overlap` nor `--join-cc`, the fast streaming copy produces exactly the input bytes joined in argument order, without overlap searches or per-packet CC processing. This tool supports aligned 188-byte TS files with at least five packets per file; M2TS and other packet layouts are rejected.

`--overlap exact` uses the desktop tool's strict suffix/prefix byte matching on the original packets. By default it only trims verified overlaps; adding `--join-cc` continues CC after the cut is determined and does not relax matching. `--overlap content` uses its content matching, allowing continuity counter (CC) differences and recording prefixes, and rewrites CC at matched seams. Both use the desktop default search window of 1024 MiB and bounded, reused buffers. Every seam is analyzed before output begins, and the same analysis is used for writing without searching again. Files are opened as needed and closed between segments, including when concatenating many small files.

An unreliable seam fails with exit code 3 and identifies its reference and current inputs; no output is published. `--append-unmatched` is valid only with `--overlap`: it appends unmatched inputs from byte zero, preserving their bytes and CC unless `--join-cc` is also given; matched seams still skip their overlaps. In content mode an unchanged append also supplies the CC state for later matched seams. If an input is completely contained, the next seam uses the engine's retained reference file, which can precede the immediately previous argument.

`--join-cc` independently continues CC per PID, without enabling overlap analysis or authorizing unmatched appends. For manually chosen live/replay cut points, use `tscutter concat live-cut.ts replay-cut.ts -o out.ts --join-cc`: both files are retained in full. The last packet actually written for each PID supplies the basis for a fixed modulo-16 offset on the next segment; a last payload CC of 7 followed by incoming 12, 13, 15 becomes 8, 9, 11, preserving the internal gap. Adaptation-only packets keep their counting rules, null PID packets are unchanged, and a new PID keeps its original starting CC. Fully trimmed files supply no counter state. CC continuation itself changes only CC bits and leaves byte counts unchanged; payload, order and PCR/PTS/DTS are preserved. This does not repair missing packets or timestamp discontinuities and does not guarantee seamless playback.

| Mode/seam | CLI default CC | Desktop default CC | Explicit override |
| --- | --- | --- | --- |
| Direct append | Preserve | Preserve | `--join-cc` / CC checkbox |
| Exact matched | Preserve | Preserve | `--join-cc` / CC checkbox, after trimming |
| Content matched | Continue automatically | Continue automatically | Always continues at matched seams |
| Allowed unmatched append | Preserve | Content mode: continue; exact mode: preserve | CLI `--join-cc`; desktop checkbox can continue or preserve |

Unmatched appends in overlap modes still require `--append-unmatched` (or the desktop allow-append checkbox); `--join-cc` alone never permits them. The desktop CC label and hint show which seams it controls. Its per-mode manual choices last for the current window and survive analysis, refresh and language changes; no global setting is added.

Overlap summaries give the actual reference and current paths and the number of bytes skipped at each seam. This is the append offset used for writing, including any skipped recording prefix in content mode. The `joins` array is empty in direct mode.

The output cannot be any input, nor an existing file unless `--overwrite` is given. Input size and modification time are checked against analysis and writing snapshots. Output is written to an exclusive temporary file beside the target and published, replacing the target only with `--overwrite`; failure, cancellation, input changes or a target claimed by another process remove only this run's temporary output and preserve inputs and, without `--overwrite`, existing targets. This is the existing single-output publication policy, independent of `extract`'s batch rollback and Windows file identity handling.

## Raw ES extraction

Find the PIDs with `probe --programs`, then export several tracks in one read, without FFmpeg:

```
tscutter probe recording.ts --programs
tscutter extract recording.ts --pid 0x0101=audio.aac
tscutter extract recording.m2ts --pid 0x0100=video.h264 --pid 257=audio.aac
tscutter extract recording.ts --pid "0x0101=D:\Exports\audio=main track.aac" --format json
```

Give `--pid PID=path` at least once; repeat it for each track. PIDs accept decimal or `0x` hexadecimal (0–8190). Each item splits at its first `=` only, preserving spaces, Windows drive letters and any further `=` in the path. Quote the whole item when it contains spaces. Output is the raw payload after removing TS packet and PES headers, with no transcoding or container conversion; the extension does not change the bytes. The desktop app and CLI share the same extraction engine, supporting 188-byte TS and 192-byte M2TS, leading sync offsets, split PES headers, duplicate packets and recovery from transport/continuity errors and sync loss. Explicit PIDs are followed throughout the recording, even if their program membership changes.

All arguments and paths are checked before writing. Duplicate PIDs (including decimal/hex aliases), duplicate output files, the input as output and, without `--overwrite`, existing targets are rejected. Tracks are first written to exclusive temporary files beside their targets. All requested PIDs must write payload before any track is published; a zero-byte track fails the whole command with exit code 3 and reports its PID. Failure or cancellation removes this run's temporary files and rolls back its published outputs, preserving existing files and targets created by another process. If a file has been replaced, or safe identity checking and removal are unavailable, it is retained and its path is reported on stderr. For `extract`, safe removal by file handle is currently enabled on Windows; other platforms retain temporary files and any published tracks requiring rollback, reporting each retained path. `cut` and `export` use the same conservative rollback for final outputs, including FLAC files. The intermediate TS uses a private work directory. See [cut](#cut). The program-filter output also uses this check for its temporary file. Recoverable errors are counted by the engine and do not alone fail extraction.

The success report includes each PID, output path and actual byte count, plus per-track transport, continuity, duplicate, invalid, malformed PES and scrambling counters. The top-level JSON `bytes_written` is the sum across tracks.

## Program and PID filter

`tscutter filter` writes one program, or the chosen PIDs, of a whole recording to a new file; no cut ranges are needed.

```
tscutter probe recording.ts --programs
tscutter filter recording.ts -o news.ts --program 1024
tscutter probe news.ts --programs
tscutter filter recording.ts -o selected.ts --keep-pid 0x0100 --keep-pid 0x0101
tscutter filter recording.ts -o selected.ts --keep-pid 0x0100 --no-service-info
```

Choose exactly one of `--program` and `--keep-pid`:
- `--program` works like the desktop program filter. PAT, PMT and SDT are rewritten for the program, the EIT keeps only that program's events, and the program's streams and PCR are kept; nothing of the other programs is written. TS and M2TS sources keep their packet format (188 or 192 bytes).
- `--keep-pid` works like the desktop PID filter. It can be repeated, takes decimal or `0x` hexadecimal values, and a PID given twice counts once. The chosen PIDs are kept, and the PAT and the PMTs of the programs involved are rewritten for them. When a program's PCR is carried on a PID that was not chosen (for example, only the audio is chosen and the clock is on the video PID), only the PCR is kept from that PID, without its payload, and the PMT still names it as the PCR PID. The service information PIDs (DVB 0x0010–0x0014 and ATSC 0x1FFB) are kept unchanged; `--no-service-info` leaves them out. PID filtering supports 188-byte TS only.
- Both follow the source's program tables as they change. When a PMT update adds, removes or moves a track, or a program starts or ends later in the recording, the output tables and the packets kept follow the PAT and PMT in effect at that point; tables with a bad CRC are ignored. Choosing a dedicated PCR PID (one carrying only the clock and not listed among the program's streams) selects its program, so the PAT and its PMT are written along with that PID. A PCR PID of 0x1FFF means the program has no PCR; the PMT keeps that value. With `--keep-pid`, service information PIDs that first appear later in the recording are kept too, unless `--no-service-info` is given; PIDs chosen explicitly are always kept.

The report describes what was written. For `--program` it gives the program, the PMT and PCR PIDs in effect at the end (`pcr_pid` is null in JSON when the program has no PCR, and both `pmt_pid` and `pcr_pid` are null if the program was withdrawn and has not resumed), the stream PIDs written (`stream_pids`), every PID in the output (`output_pids`) and the packet size. For `--keep-pid` it gives the requested PIDs (`requested_pids`), the PIDs in the output (`output_pids`), the PIDs from which only the PCR was written (`pcr_only_pids`), the service information PIDs added (`service_info_pids`) and the programs the output PAT listed (`programs`). When a program or PID is not found near the start of the file, reading continues until it appears or the file ends. An unknown program, or a PID with no packets in the input (being named in a PMT is not enough), is reported with exit code 3 and no file is created. The result goes to a temporary file in the target directory and becomes the target only when complete; the input is never changed, and an existing target is replaced only with `--overwrite`.

## Edit a TS

Use `edit` to change the program tables and track identifiers of one 188-byte TS. The directory report works without FFmpeg and shows the original identifiers for the next command. Use `filter` to extract a program or chosen PIDs and `remux` to combine tracks across sources or change containers.

```
tscutter edit recording.ts
tscutter edit recording.ts --detect-codecs --format json
tscutter edit recording.ts --fix-codecs -o fixed.ts
tscutter edit recording.ts --codec 0x01F6=ac3 --codec 0x01F7=av3a -o corrected.ts
tscutter edit recording.ts --map-pid 0x0101=0x0201 --language 0x0101=eng -o edited.ts
tscutter edit edited.ts
tscutter check edited.ts
```

All selectors use the input's original program number or PID. The order of the options does not affect the result. PID values accept decimal or `0x` hexadecimal. Repeat options for different targets.

| Option | Effect |
|---|---|
| `--map-pid PID=PID` | Renumber an elementary stream. Any PCR reference to that PID follows the change. |
| `--pmt-pid N=PID` | Set the PMT PID of input program `N`. |
| `--map-program N=N` | Renumber an input program. |
| `--service-name N=name`, `--provider-name N=name` | Set service information for an input program. Quote values containing spaces. Only the first equals sign separates the program from the name. |
| `--language PID=code` | Set a three-letter language code. |
| `--detect-codecs` | Compare the PMT with the detected codecs. Use alone for a read-only report. |
| `--codec PID=name` | Set the codec declaration for an original PID. Repeat for other PIDs. |
| `--fix-codecs` | Correct confirmed mismatches on retained tracks. An explicit `--codec` takes priority for that PID. |
| `--transfer PID=name` | Rewrite the transfer characteristics in the existing HEVC colour description: `bt709`, `bt601`, `srgb`, `pq` or `hlg`. The parameter set length must stay the same. |
| `--drop-program N`, `--drop-pid PID` | Drop a program or elementary stream. A retained program keeps its clock if the dropped stream carried its PCR. |

Supported codec names are `mpeg1video`, `mpeg2video`, `mpeg4video`, `h264`, `hevc`, `cavs`, `avs2`, `avs3`, `mpeg1audio`, `mpeg2audio`, `aac` (ADTS), `aac_latm`, `ac3`, `eac3`, `dts`, `av3a`, `dvb_subtitle`, `dvb_teletext`.

Detection uses FFmpeg 9 and samples up to 20 MiB from the start. Results cover only the sample. Changing a declaration copies the compressed data. Manual edits need FFmpeg only when subtitle or teletext page information must be recovered. Automatic correction skips uncertain or conflicting results and missing pages. Detection reports scrambled tracks. Exclude them with `--drop-pid` before writing.

For example, `--service-name "101=News HD"` selects original program 101 even if `--map-program 101=201` is present. Use an empty value after the equals sign to clear a name or language. DVB subtitles and teletext use `und` when their required language field is cleared. Edits to a shared elementary PID apply to every retained program that uses it. Retained programs must have distinct input PMT PIDs.

The default is compact output with EPG retained and EIT service references updated to match program changes. Use `--preserve-packet-count` to fill unused slots with null packets. With this mode, renumbering or dropping a program requires `--drop-epg`. `--drop-epg` also clears the EIT flags of every output service in the SDT. The edit plan follows the program tables read from the start of the file. If a retained program later changes its PAT entry, its PCR PID, the streams in its PMT, or its program or retained-stream descriptors (compared after any `--language` edit), or a new program appears, the command stops with an invalid-input error that names the program and the change, and leaves no output. The same happens when the tables already changed within the probed part, so that the start of the file differs from the plan; the message says so. A PMT that only changes its version number does not stop the edit, nor do changes confined to dropped programs or a dropped stream disappearing. A dropped stream that moves to a new PID counts as a new stream. Writing requires both `-o` and at least one edit or output policy. The result reports the output mode, packet count and identifier changes.

## Repair from several recordings

`tscutter repair` repairs a damaged recording with other recordings of the same broadcast. It uses the same repair engine as the desktop repair window:

```
tscutter repair damaged.ts --donor backup1.ts --donor backup2.ts
tscutter repair damaged.ts --donor backup1.ts --donor backup2.ts --analyze-only
tscutter repair damaged.ts --donor backup.ts -o fixed.ts
tscutter repair damaged.ts --donor backup1.ts --donor backup2.ts -o fixed.ts --match-large-gaps
```

The positional file is the reference, the recording to repair: its tracks, service information and timeline are kept, and damaged or missing packets are taken from the donors given with `--donor`. With neither `--analyze-only` nor `-o`, `repair` lists the reference and any donors. The reference alone is enough for this summary. Analysis and repair each require at least one `--donor`. The same file can be given only once. When several donors cover the same place, the donor with fewer errors is used, then the one listed first. Only 188-byte TS is supported; M2TS and other packet sizes are refused with exit code 3. The defaults match the repair window after files are added: all reference tracks, service information kept, the timeline normalized during analysis and repaired on output. Long gaps (1 second to 10 minutes missing) are only matched with `--match-large-gaps`, which reads the donors again; the gaps it can restore for all or some tracks are then filled, as the window selects them by default.

`--analyze-only` and `-o`/`--output` are mutually exclusive. `--analyze-only` reports each source's errors, the reference tracks with problem areas and how many of them have donor candidates, the long gaps with their match result, and what a write would fill (`planned_gaps`, `planned_regions`, `planned_long_gaps`). It creates no file, and finding nothing to repair is still a successful result. With `-o`, the output is verified while it is written, and the report gives the errors before and after (`errors_before`, `errors_after`) and what was filled. A partial repair succeeds and leaves the problems no donor covers in the output. Without `--extend`, when no donor covers any problem, or verification finds no improvement, the command fails with exit code 3 and writes no file.

By default, output is limited to the reference recording. Add `--extend` to repair packet loss while extending output to the combined coverage of aligned sources:

```
tscutter repair live.ts --donor replay.ts --extend --analyze-only
tscutter repair live.ts --donor replay.ts --extend -o combined.ts
```

Joins require unique PES content matches and a fixed timestamp offset. Recordings may cross at either end or extend through several overlapping sources; healthy reference content takes priority. Output keeps the reference tracks, PIDs and A/V offset. The `coverage` report lists the estimated duration, added head/tail, chosen sources per interval, omitted extensions and uncovered intervals. Incomplete track alignment, changing clocks, damage within an extension, or the limit of 1,000,000 PES anchors per track are reported instead of being joined without verification. Missing content retains its original time gap. A clean reference can still be written when coverage increases and verification adds no errors; no repair or coverage gain still returns exit code 3. Coverage indexes are built only with `--extend`, reusing the repair scans and PES fingerprints, and output requires no intermediate media file.

The target must differ from the reference and every donor, and must not exist unless `--overwrite` is given; this is checked before anything is read and again before writing. The result goes to a temporary file in the target directory and is moved to the target only after verification, replacing an existing file only with `--overwrite`. A cancelled or failed run, a run without improvement, or a target that appears in the meantime leaves the inputs and existing files unchanged and removes only that temporary file.

## Timeline repair

`tscutter timeline` repairs the clock of a single recording; `repair` instead uses other recordings of the same broadcast to restore damaged or missing content.

```
tscutter check recording.ts
tscutter timeline recording.ts
tscutter timeline recording.ts --analyze-only
tscutter timeline recording.ts -o fixed.ts
tscutter check fixed.ts
```

With neither `--analyze-only` nor `-o`/`--output`, `timeline` displays the TS packet layout and programs. Use `--analyze-only` for a detailed report or `-o` to repair and write. The two options are mutually exclusive. The analysis lists each clock problem (a temporary PCR offset, a gradual PCR drift or a persistent clock discontinuity) with the following details.

- its PCR PID;
- its time and packet range (a problem that lasts to the end of the file ends at `eof`);
- the correction;
- whether it can be repaired;
- whether it affects the stream timestamps (`timestamps=yes`).

Times are positions on the corrected timeline. When a recording switches to another server, its clock can jump several times; as long as it later returns to the original timeline, every part in between is joined back to it. A forward jump of more than 10 seconds that never returns may mean missing content, so it is not corrected and is listed separately at the end of the report.

`--analyze-only` creates no file, and a file without problems is still a successful result.

With `-o` the PCR is repaired and, as in the desktop timeline repair, the PTS/DTS of the streams are corrected where a problem affects them. `--pcr-only` repairs only the PCR and leaves PTS/DTS unchanged. For example, when the PCR and the PTS/DTS all step back 5 seconds at some point and stay there, the default output moves all of them forward by 5 seconds after that point and nothing before it; with `--pcr-only` only the PCR moves, and `check` still reports the PTS/DTS step.

The report gives the repaired problems, the rewritten PCR and PTS/DTS values, and the PCR errors and warnings that remain. When nothing can be repaired, the command fails with exit code 3 and writes no file. Only 188-byte TS is supported; M2TS and other packet sizes are refused with exit code 3 before any file is created. The result goes to a temporary file in the target directory and becomes the target only when complete; the input is never changed, and an existing target is replaced only with `--overwrite`.

## Cut and project export

`tscutter cut` keeps or removes time ranges of one video and writes the result to a new file; `tscutter export` exports a project (`.tscut`) saved by the desktop app. Both use the desktop app's export and keep/remove planning. Neither changes the project or clip point file.

```
tscutter cut recording.ts -o highlights.ts --range 10:20 --range 35:40
tscutter cut recording.ts -o no-ads.ts --range 10:20 --range 35:40 --remove
tscutter cut recording.ts -o no-ads.ts --range 35: --remove
tscutter cut recording.ts -o no-ads.mkv --range 10:20 --range 35:40 --remove --frame-accurate
```

Each `--range start:end` is in decimal seconds (with `.` as the decimal point), counted from the start of the selected video. A kept range includes the frame shown at its end, like the out mark in the desktop app. Times count to the millisecond as the desktop app shows them, so an end copied from a frame's displayed time selects that frame; a removed range covers `[start, end)`, so the frame at its end stays too. `start:` (for example `35:`) runs to the end of the file. All ranges of one output are placed in source order, whatever order they are given in, as in the desktop app's merged export. Ranges whose actual cuts overlap or touch are written once; ranges with a real gap stay separate. With A = `2.5:4.5` and B = `7.2:9.3`, `--range B --range A` plays A and then B, and `--range A --range A` writes A once. With `--remove` the ranges are removed and the rest is joined in source order; a removal may start at 0 or run to the end. If nothing is left, the command exits with code 3 and writes nothing. Negative, reversed, zero-length and empty-start ranges are argument errors. The summary lists `requested` exactly as given (B, A stays B, A; A, A stays two entries), `kept` as the segments of the output in playback order, and `segments` as the number actually written: A, A gives two requested, one kept and one segment.

Cuts snap to keyframes by default, as in the desktop app, and nothing is re-encoded:
- a start moves back to the keyframe at or before it;
- a kept range ends with the keyframe picture at or before its end, and that picture is included;
- after a removal, output resumes at the keyframe at or before the removal's end, and that keyframe is kept;
- when the start and end of a `--range` fall back to the same keyframe, the end moves to the next keyframe instead (or to the end of the file if there is none), for kept and removed ranges alike. With keyframes at 2 s and 3 s, `--range 2.2:2.4 --remove` removes 2–3 s and output resumes at the 3 s keyframe, and `--range 2.2:2.4` keeps 2 s up to and including the 3 s keyframe picture.

With `--frame-accurate` the display time decides instead. Frames shown exactly at the start and end of a kept range are both kept. A frame shown exactly at the start of a removal is removed, and a frame shown exactly at its end is kept. Only the frames around each cut are re-encoded. Example: a 29.97 fps video with a keyframe every 30 frames and `--range 2.5:4.5 --remove`:

| Mode | Frames removed |
| --- | --- |
| Default (keyframes) | 60–119 |
| `--frame-accurate` | 75–134 |

A TS source is written as TS with the same packet size (`.ts`, or `.tp` or `.trp`, for 188-byte packets, `.m2ts` for 192-byte packets), or as `.mkv` or `.mp4`. Other sources, such as MP4, MOV, MKV, WebM, AVI and FLV, are written as `.mp4`, `.mov`, `.m4v`, `.mkv` or `.webm`; the container must be able to hold the tracks. They can also be written as `.ts` (188-byte packets): tracks TS cannot hold, such as text and PGS subtitles, cover art, attachments, and FLAC and PCM audio, are left out and listed on standard error, and AV1, VP9, VC-1 and ProRes video is refused. They cannot be written as `.m2ts`. Keyframe and frame-accurate cuts stream the cut TS into MKV or MP4, including joined ranges, ranges left by `--remove`, `--program` and `--exclude-pid`. Excluded tracks are left out by their TS PID when the output tracks are set up. Except for joined keyframe cuts, the result matches cutting to TS first and muxing that file; joined keyframe cuts move later clips up so that the pictures at the join have no gap. Audio rebuilding (`--dolby-e`, `--merge-stereo`) is applied to the cut TS on its way to the muxer, with the same tracks and PIDs as when writing TS; FLAC tracks go into the MKV or MP4 itself. For MP4, the muxer recovers missing AV3A configuration of the kept audio tracks from a bounded packet prefix of the selected material and writes those packets in order. If that prefix reaches its packet or byte limit before recovery completes, the command produces the same clip a second time in memory to find the configuration, stops as soon as it is found, and continues muxing the first one. No intermediate TS is written at any point. If a frame-accurate cut needs video DTS correction, it cannot also rebuild audio tracks. The command reports this before writing. The same routing applies to a TS project timeline export. Projects with MP4, MKV and similar sources follow the rules above for those sources, including `.ts`.

To leave out tracks, set audio and subtitle languages or move the audio, as in the desktop export settings:

```
tscutter probe recording.ts
tscutter cut recording.ts -o clip.ts --range 10:20 --exclude-pid 0x0102 --exclude-pid 0x0103
tscutter cut recording.ts -o clip.ts --range 10:20 --audio-language 0x0101=yue
tscutter cut recording.ts -o clip.ts --range 10:20 --subtitle-language 0x0104=chi
tscutter cut recording.ts -o clip.mkv --range 10:20 --audio-delay-ms 120
```

- `--exclude-pid PID` (TS and M2TS sources only, repeatable, decimal or `0x` hexadecimal) leaves out that track (the default `tscutter probe` lists the TS PID of every track): its packets and its PMT entry are removed, and if it carries the program's PCR, the PCR is kept in packets without payload. The PID must be a track listed in the program tables at the start of the input, and with `--program` a track of that program; the video being cut is always written. A PID given twice, also in decimal and hexadecimal, counts once. For MP4 and MKV sources, choose tracks with `tscutter remux --track`.
- `--audio-language track=code` (repeatable) writes this three-letter language code for an audio track, such as `0x0101=yue`, like the track language in the desktop export settings. The track is a PID (decimal or `0x` hexadecimal) for TS and M2TS sources and a stream index for others such as MP4 and MKV; `tscutter probe` lists both. Only the language tag changes: the audio is copied as is, and tracks not given keep their language. It must be an audio track of the input and cannot also be given to `--exclude-pid`; new tracks from `--dolby-e` and `--merge-stereo` take their language from their own outputs.
- `--subtitle-language track=code` (repeatable) writes the language of a subtitle track, with the same form and rules as `--audio-language`; the subtitle data is copied as is. One DVB subtitle or teletext track can hold several languages on separate pages; such a track cannot be given one language, and naming it is an error.
- `--audio-delay-ms N` (-5000 to 5000, positive plays the sound later) moves the audio timestamps and leaves the video unchanged. For a TS source, the audio of the cut video's program moves (the program given with `--program` if there is one); when a multi-program input does not show which program that is, the command asks for `--program`.

These work with keyframe and frame-accurate cuts, with `--points`, and with every output format. The summary adds `excluded-pids`, `audio-languages`, `subtitle-languages`, `audio-delay-ms` and, for TS sources, `audio-delay-program`.

To transcode Dolby E or merge three stereo tracks into 5.1 while cutting, as the desktop export does (TS and M2TS sources only):

```
tscutter audio recording.ts
tscutter cut recording.ts -o clip.ts --range 10:20 --dolby-e 0x0100
tscutter cut recording.ts -o clip.ts --range 10:20 --merge-stereo auto
tscutter cut recording.ts -o clip.ts --range 10:20 --merge-stereo 0x0101,0x0102s,0x0103 --merge-unverified
tscutter cut recording.ts -o clip.ts --range 10:20 --dolby-e-output 0x0100:1=eac3,eng --dolby-e-keep 0x0100
tscutter cut recording.ts -o clip.ts --range 10:20 --merge-stereo auto --merge-output aac,stereo,192 --merge-keep
```

By default both use the desktop default outputs: each Dolby E channel group becomes an AC-3 track in its own layout, and the three merged tracks become one 5.1 AC-3 track on the front track's PID. The new tracks replace their sources unless the sources are kept (see below). Before anything is written, both run the same detection as `tscutter audio`:
- `--dolby-e PID` (repeatable) is refused unless Dolby E frames are found in that track; the error lists the Dolby E tracks of the input.
- `--merge-stereo auto` merges only when the analysis derives a single mapping for the program of the video being cut (or `--program`), and is refused otherwise.
- A given `--merge-stereo front,center,surround` is merged only when it matches the mapping the analysis derives. Otherwise the command stops, prints the verdict and the suggested mapping, and writes nothing.
- `--merge-unverified` merges a given mapping even when the analysis cannot confirm it, for example when the LFE is silent in the samples. The verdict is then printed on standard error, and the summary shows `merge-verified: no`.

The outputs can be set as in the desktop output settings:

| Option | Effect |
|---|---|
| `--dolby-e-output PID[:group]=output` | Write only the listed outputs for this Dolby E track (repeatable; implies `--dolby-e` for the PID). Without a group, every channel group gets this output. A group that does not exist is refused with the list of groups. |
| `--dolby-e-keep PID` | Keep the original Dolby E track next to its outputs. The track must be transcoded. |
| `--merge-output output` | Write only the listed outputs for the merged 5.1 track (repeatable; needs `--merge-stereo`). |
| `--merge-keep` | Keep the three stereo tracks next to the merged track (needs `--merge-stereo`). |

An output is `codec[,layout][,kbps][,lang]`: the codec is `ac3`, `eac3`, `aac`, `flac` or `pcm`, and the other parts may come in any order. The layout is `original`, `stereo` (sources with more than two channels) or `mono` (not with `pcm`). Lossy codecs keep at most 5.1, so a 7.1 group is downmixed. The bitrate must be one the desktop offers for that codec and output channel count, for example 128 to 320 kbps for stereo AC-3; FLAC and PCM take none. Omitted parts keep the original layout, the default bitrate and the language of the source track. An output that does not fit its source is refused with the available layouts or bitrates. New tracks next to kept sources get new PIDs.

In MKV and MP4 output, FLAC is a track in the file. TS cannot hold FLAC, so TS output saves it next to the final output in files named from its base name, such as `clip.51.flac` for `clip.ts`. Names include channel-group, PID and sequence suffixes as needed. The text summary lists each FLAC path. JSON lists those paths in `output_flac`. If you select only FLAC and omit the source audio, the TS may contain only video. PCM is carried as SMPTE 302M in TS or M2TS. For MKV or MP4, choose a codec the target supports, such as AC-3 or AAC.

These tracks cannot also be given to `--exclude-pid`, and with `--program` they must belong to that program. The summary adds `dolby-e-pids`, `merge-stereo` and `merge-verified`, then one `dolby-e-output` (`PID:group=output`) or `merge-output` line per written output in the same notation, `dolby-e-keep` for kept Dolby E tracks, and `merge-keep`. If the exported range or program does not carry the tracks, the output is still written and a note on standard error says that nothing was transcoded or merged.

TS and M2TS output can be post-processed in three ways, matching the options of the same names in the desktop app's settings:
- `--zero-start-time` shifts every PCR, PTS and DTS so the output starts at time zero. Nothing is re-encoded, and programs with separate clocks each start at zero.
- `--remove-null-packets` drops null packets (PID 0x1FFF).
- `--remove-stuffing-packets` drops packets that hold nothing but padding. It applies to 188-byte TS only.

The last two can change the bitrate, so devices or workflows that need a constant bitrate may not accept the result. Giving any of them for MKV or MP4 output, or `--remove-stuffing-packets` for M2TS output, is an argument error. They work the same with `export -o`. With `export --queue` they apply to the items that write TS or M2TS. The summary lists the processing actually applied under `output_processing`.

Before writing TS or M2TS, `cut` and `export` check, as the desktop export does, whether the start of the clip has complete program tables (PAT/PMT). When they are missing, the tables near the cut are looked up and `--missing-tables` decides what happens. A single keyframe clip with complete tables within about the first 2.5 MB is copied byte for byte whatever the option says. Beyond that, if a complete set of tables sits right before the keyframe, the copy starts from those tables; it is still byte for byte and the tables do not count as missing.
- `auto` (default) picks the fix: `supplement` when this source allows it, otherwise `current-program`, otherwise the packets are written unchanged. A note on standard error says which was done.
- `keep` writes the packets unchanged. When tables are missing, a note on standard error says so and names the fix that would work for this source.
- `supplement` adds the PAT/PMT found near the cut to the start of the output. This needs complete tables for every program listed near the cut.
- `current-program` writes only the program of the cut video and rebuilds its tables; other programs are dropped. This needs the complete mapping of that program.
- `stop` writes nothing and exits with code 3.

Smart cut, merged clips, audio delay and other exports that rewrite data anyway also get tables at the start when the first ones are more than about 1 MB away, without a note. `keep` turns this off.

Nothing is re-encoded in any case. If the chosen fix cannot be used for this source, the command reports why and writes nothing (exit 3). With `export --queue` a chosen fix applies to every item that lacks tables, and nothing is written if any of them cannot use it; with `auto` each item gets the fix that works for it. As in the desktop batch export, an item that cannot be read during the check is skipped with a note, and its error is reported when it is exported. Exports limited to one program, such as `cut --program`, already write that program's tables and are not checked. When a TS source is written to MKV or MP4, missing tables that can be found near the cut are added automatically so that every track is identified while muxing. The output has no program tables, so nothing is reported, and giving `--missing-tables` other than `auto` or `keep` is an argument error.

There are three ways to remove ads:

1. Ranges with `--remove`, as above.
2. A clip point file saved by the desktop app in Remove mode:
   ```
   tscutter cut recording.ts -o no-ads.ts --points remove-ads.tscutpoints
   ```
   The file's saved mode, cut points and track apply, including where output resumes after each removal. `--remove` and `--frame-accurate` apply only to manual `--range` input and cannot be combined with `--points`. Keyframe or frame-accurate cutting follows the saved settings without an extra flag. Removal ends saved by older versions lack the resume position and must be marked again in the desktop app. `--program` and `--video-pid` select another program or video track.
3. A project saved in Remove mode:
   ```
   tscutter export remove-ads.tscut -o no-ads.ts
   ```

```
tscutter export highlights.tscut -o highlights.ts
tscutter export remove-ads-exact.tscut -o no-ads-exact.mkv
tscutter project night.tscut
tscutter export night.tscut -o episode-3.ts --name "Episode 3"
tscutter export night.tscut --by-name --output-dir episodes
tscutter export night.tscut --by-name --clip all --output-dir episodes
tscutter export editing.tscut --separate --clip 1-4 --output-dir clips
tscutter export editing.tscut --queue
tscutter export editing.tscut --queue --output-dir exports
```

`-o` writes the timeline clips checked for export to one file, as the desktop app's merged export does: in source order, with overlapping or touching clips written once. It uses the project's keep or remove mode and cut mode, and its saved settings: program, preview track, program-only output, remux settings, audio delay (only when enabled) and excluded PIDs. Dolby E decoding and channel merging saved in the project use the same shared code. An output extension that the project cannot produce is an argument error. When a TS project has its export format changed to MP4 or MKV in the desktop app, exporting in that format leaves out the tracks it cannot hold and lists them, as the desktop app does; with `-o` in the other format every track must still be kept, and the export fails if one does not fit.

`tscutter project` shows a project without exporting it, the same as `export` with only the project: the source, mode, precision, saved audio delay, Joiner entries and queue, and every timeline clip with its number, name, start and end, notes, and whether it is checked for export and still needs boundary review.

By default `-o`, `--separate` and `--by-name` all use the clips checked for export in the project, as the desktop app does. `--clip` chooses clips by the numbers `project` lists (`3`, `1,3` or `2-5`), or every clip with `--clip all`, and `--name` chooses every clip with that name; both can be repeated, and a clip matching either is used. They replace the saved selection, so clips that are not checked in the project can be exported too. In projects saved by an older version with no more than one clip selected, every clip counts as checked, as when the desktop app opens them. In remove mode they choose which removals apply.

Two options write several files into the folder given with `--output-dir`, for projects that keep their clips:
- `--separate` writes each clip to its own file, named as when the desktop app exports one file per clip: the source name followed by the clip's start and end.
- `--by-name` joins the clips with the same name into one file named after them. When the clips of each episode in a recording share a name such as `Episode 3`, this exports one file per episode. Each clip without a name gets its own file, named as with `--separate`. Files are written in the order of each group's first clip in the source.

The format follows the project: for a TS or M2TS source, the format chosen in the desktop export settings, or the same as the source if it was not changed, so a `.tp` or `.trp` source gives files with that extension; the saved container of a remux project; any other project keeps the format of its source, such as `.mov` for a MOV source, or uses MP4 or MKV when only those can hold its tracks. Audio and subtitle languages chosen in the desktop export settings are written too, as they are for queued items. Names that collide within one run get `_2`, `_3` and so on. As with `--queue`, every target is checked before anything is written, an existing file needs `--overwrite`, and if one file fails the files already written are kept. The summary lists each file, and the JSON report also gives the clips in it.

`--queue` runs the export queue in its saved order and writes one file per item; items are not sorted or merged with each other. An item is a single clip or several segments of one source merged together, and the file is the same as the desktop app writes; an item added in remove mode holds the segments left after the removed ranges. A project that contains only a queue is valid. Each item uses its saved snapshot (source, cut points, program, settings and target), so a Remove-mode project's queue is not inverted a second time. By default each item goes to its saved path. `--output-dir` writes every item into that folder, keeping its file name.

Before anything is written, the queue checks:
- every source and its fingerprint;
- each item's saved cut mode and frame-accurate support;
- that no target is used twice or is the same file as a source or the project, and, without `--overwrite`, that none already exists;
- that each requested TS output processing option applies to at least one item.

Items are then written one after another. If one fails or is cancelled, the items already written are kept and only that item's unfinished output is removed. The summary lists the done, failed and not-run items.

Sources moved together with the project are found in the project folder by file name and must match the saved fingerprint.

Projects whose source is a DVD or Blu-ray (an image or a disc folder) can also be listed and exported; the `-o` extension must match the output format saved in the project. Other commands don't read discs directly, so open the title in the desktop app and save a project first.

The remote workspace and interactive confirmations remain in the desktop app. The CLI handles those cases without asking:
- When a frame-accurate source needs timestamp normalization, the CLI normalizes it and says so on stderr.
- Clips marked for boundary review are exported, and their number is reported on stderr.
- A missing program table near a cut is reported as a warning.

## Remux

`tscutter remux` writes tracks from one or more sources into a new file with the desktop app's mux engine, without re-encoding. Every source is given with `-i`/`--input` (the short and long forms may be mixed); sources are numbered from 0 in the order given, and the same file cannot be given twice. The work goes in three steps with the same arguments:

```
tscutter remux -i main.mkv -i commentary.m4a -i captions.srt
tscutter remux -i main.mkv -i commentary.m4a -i captions.srt --track 0:0 --track 1:0 --track 2:0 --track-language 1:0=eng --track-delay-ms 1:0=120
tscutter remux -i main.mkv -i commentary.m4a -i captions.srt --track 0:0 --track 1:0 --track 2:0 --track-language 1:0=eng --track-delay-ms 1:0=120 --convert-subtitles -o final.mp4
```

1. With only `-i`, remux lists each source (number, path, container) with all of its tracks. Each track shows its identifier for `--track`, such as `1:0`, the FFmpeg stream index and, for TS, the PID as a separate field, with the type, codec, language, title, default and forced flags, and whether it can be selected.
2. With `--track` or track settings and no `-o`, it also lists the mapping in output order with the settings in effect. Nothing is written, and compatibility with a container is not judged yet.
3. Adding `-o` writes exactly that mapping. The output extension selects `mkv`, `mp4`, `ts` or `m2ts`.

`--track source:stream` selects a track: the stream is the source's original FFmpeg stream index, the same as `probe` shows for that file, and the output follows the order of `--track`. With one source, `--track 2` means `0:2`, and leaving out `--track` keeps the default selection: all tracks, with only the first default track of each type marked as default. Several sources need `--track` to write; without it they are only listed. Stream 0 of different sources can all be selected.

Track settings take `track=value` and belong to that input track, wherever they are written on the command line:
- `--track-language`: a three-letter code such as `eng`, or nothing to clear the language;
- `--track-title`: any text, split at the first `=` only;
- `--track-delay-ms`: milliseconds with up to three decimals, up to one day either way; positive plays the track later. Attachments and cover images cannot be shifted;
- `--track-default`, `--track-forced`: `yes` or `no`. Making a track default clears the default mark of the other tracks of its type, as in the desktop mux window; only one track of each type can be set as default.

The sources' own language tags are written as three-letter codes: two-letter codes are mapped with a fixed ISO 639 table without ICU (for example, `ja` becomes `jpn`), existing three-letter codes such as `fra` are kept, and codes that cannot be mapped are left out.

Before reading any source, remux reports an argument error (exit 1) for a source number that was not given, a stream index without a source number when there are several sources, a track selected twice, a setting for a track that is not in the mapping, or the same setting given twice for one track. After reading the sources it also rejects tracks that do not exist or cannot be selected. Each source is read once per run; the listing, the mapping and the output all use that reading.

By default, every selected track must be copied as it is into the container. `--convert-subtitles` lets the muxer convert supported text subtitles when the container requires it: an SRT (SubRip) track stays SubRip in MKV and becomes `mov_text` in MP4. A selected track that the container cannot take, such as PGS in MP4 or TS, ends the command with exit code 3 before any output is created. Only selected tracks are checked, so leaving out an incompatible subtitle gives a video/audio-only MP4.

The output must differ from every input, including sources without a selected track, and an existing file is replaced only with `--overwrite`. The muxer writes to a temporary file next to the target and publishes it when complete; on failure or cancellation it removes only that temporary file. TS PIDs are used by other commands, such as `extract recording.ts --pid 0x0101=audio.aac`.

## Transcoding

`tscutter transcode` re-encodes one video file as H.264, HEVC or AV1 with the same engine as the desktop app's transcoder. The output extension selects the container: `.mp4`, `.mkv` or `.ts`; `.ts` cannot hold AV1. Without `-o`, the tracks are listed and nothing is written.

```sh
tscutter transcode recording.ts
tscutter transcode recording.ts -o movie.mkv
tscutter transcode recording.ts -o movie.mp4 --codec h264 --bitrate 6000 --two-pass
tscutter transcode recording.ts -o clip.mkv --range 60:300 --height 1080 --audio aac,stereo,192
tscutter transcode recording.ts -o no-ads.mkv --range 600:780 --remove
```

**Ranges**: without a range the whole file is transcoded. `--range start:end` is written as in `cut`, in seconds from the start of the transcoded video. Repeat it for several ranges, or add `--remove` to leave them out instead. `--points` takes a clip point file saved by the desktop app. Several ranges are joined into one file. Starts and ends are always exact to the frame, whatever cut precision the clip point file was saved with.

**Video options**

| Option | Values | Meaning |
| --- | --- | --- |
| `--codec` | `h264`, `hevc`, `av1` | Default `hevc` |
| `--encoder` | `auto`, `software`, `nvidia`, `intel`, `amd`, `apple` | Default `auto`: tries the hardware encoders of this computer in turn and uses software encoding when none works; if one fails midway, encoding starts over in software. When a hardware encoder named here is unavailable or fails, the command stops with an error |
| `--quality` | `highest`, `higher`, `balanced`, `smaller`, `smallest` or a number | Default `balanced`. A number is the encoder's own quality value (CRF or similar); lower means higher quality, except with `apple`, and values are not comparable between encoders. With `auto`, a number rules out Apple silicon |
| `--bitrate` | 100–200000 kbps | Encode to an average bitrate; not with `--quality` |
| `--max-bitrate` | 100–200000 kbps | Highest bitrate |
| `--two-pass` | | Analyze first, then encode; needs `--bitrate` |
| `--speed` | `slowest`, `slow`, `balanced`, `fast`, `fastest` | Default `balanced`; slower compresses better |
| `--bit-depth` | `8`, `10` | Follows the source by default, with 8-bit H.264; HDR is always 10-bit |
| `--tune` | `film`, `animation`, `grain` | Tune for the content; software encoding only |
| `--height` | `2160`, `1440`, `1080`, `720`, `576`, `480` | Largest height; never enlarges, and keeps the aspect ratio |
| `--frame-rate` | `23.976`, `24`, `25`, `29.97`, `30`, `50`, `59.94`, `60` | Follows the source by default; the output has a constant frame rate |
| `--keyframe-interval` | `1`, `2`, `4`, `5`, `10` seconds | Time between keyframes |
| `--keep-interlaced` | | Keep interlaced video; by default it becomes progressive at double the frame rate, such as 25 to 50 |

Options that do not work with the chosen codec or encoder are reported as argument errors before the file is read. `amd`, and `intel` with AV1, are experimental, and `auto` does not use them. The Linux CLI builds are fully static, cannot load GPU drivers and only have software encoding; to use an NVIDIA or AMD GPU, use the transcoder in the Linux desktop app.

HDR stays HDR and cannot be written as H.264. HEVC output can keep Dolby Vision profiles 5 and 8. Otherwise only the base picture is written, with a warning on stderr; profile 5 can only be written as HEVC.

**Audio and tracks**: by default the first video track and the other tracks of its program are written, and audio is copied. `--audio codec[,layout][,kbps]` converts the audio; the codec is `aac`, `ac3`, `eac3` or `flac` and the layout is `original`, `stereo` or `mono`, for example `--audio aac,stereo,192`. Audio the container cannot hold becomes AAC, text subtitles are converted to a format it can hold, and other tracks it cannot hold are left out; warnings on stderr name them. `--track` picks the tracks to write by FFmpeg stream index; repeat it, and include the video to transcode. With several video tracks, times and ranges follow the first one selected, and only one can be selected when ranges are given. `--track-language index=code` sets a language, and `--audio-delay-ms` moves all audio tracks (−5000 to 5000 ms).

The result is written to a temporary file in the output folder and published when complete, so a failure or cancellation leaves no file. An existing file is replaced only with `--overwrite`. The result names the encoder that was used.

## MCP server

`tscutter mcp` runs a Model Context Protocol (MCP) server over standard input and output, so AI assistants that support MCP can view frames, write clip point files and projects, and export them. The client starts the command as a child process, and it runs until the client closes its input. When the client closes its input or exits, a tool call still running is cancelled (an export leaves no partial file) and the server exits; standard output carries only protocol messages. For example, in Claude Code:

```
claude mcp add tscutter -- tscutter mcp
```

Other clients set the command to `tscutter` and the argument to `mcp`; development builds that need the FFmpeg runtime also take `--ffmpeg-root`.

The server has ten tools. They keep no state: each call opens the file at the given absolute path and closes it when done. Frames are located on demand as in `cut` and `snapshot`, without reading the whole file. The server does not load FFmpeg itself; each call runs in a separate `tscutter` child process, so log output written by decoders and other native libraries never reaches the protocol and is included only in the error text of a failed call, and a decoder crash ends only that call.

| Tool | Purpose |
|---|---|
| `media_info` | Duration, video format, cut precision (frame or keyframe, with the reason), the average keyframe interval and the audio tracks, each marked with whether TSCutter can decode it; for TS recordings also the channel name and the EPG programmes found in the file |
| `contact_sheet` | Samples frames over a time range, a given number of them or one every given number of seconds, into one JPEG grid image. Each tile shows its number and time in its top-left corner, and the text lists the time and PTS of each tile and marks frames that are almost entirely black, where programmes and breaks usually meet; these tiles are drawn brightened so that a dark scene can be told from a black break. The image stays within 1568×1568 pixels and about 1.2 megapixels, the size vision models see without downscaling; with more frames the tiles get smaller, and with a few frames they can be up to 960 pixels wide to read small text |
| `frames_around` | Consecutive frames (or keyframes) before and after a time, up to 24 on each side, for choosing a cut point |
| `black_frames` | Decodes every frame over up to 30 minutes and lists the stretches of (almost) entirely black frames, with how many of the frames still show a faint picture, the last frame before and the first frame after each, as candidate boundaries; no image |
| `audio_waveform` | The level of one audio track over up to 10 minutes as a JPEG waveform on a dB scale, with the quiet stretches and the gaps without audio data listed in text |
| `write_clip_points` | Writes the clips to keep as a clip point file (`.tscutpoints`) |
| `write_project` | Writes the clips to keep as a project (`.tscut`) with default export settings; `audio_delay_ms` and `audio_delay_enabled` save an audio delay in it and whether it is applied, and `selected` set to `false` keeps a clip in the project without exporting it |
| `read_project` | Lists a project's source, mode, precision, audio delay, queue and timeline clips, the same as `project` |
| `export` | Exports a clip point file or project, the same as `cut --points` and `export`: one video file, or for a project one file per clip or per clip name |
| `list_files` | Lists the subfolders and files of a folder with their sizes and modification times |

A video that TSCutter has no decoder for cannot be opened in the desktop app either: `media_info` says so, and the tools that show frames and the clip writers report that there is no decoder. An audio track without a decoder, such as Audio Vivid (AV3A), has no waveform.

The cut precision is decided as when the desktop app loads the video: a file that does not support smart cutting can only be cut at keyframes, so `frames_around` lists keyframes only by default and clip points are written with keyframe precision by default. Times are seconds from the start of the selected video, or `HH:MM:SS.mmm`. The tools list every frame with its seconds and its PTS (presentation timestamp in the video stream's time base, which `media_info` gives together with the PTS of the first frame). To select exactly a listed frame, pass its PTS back: `pts` in `frames_around`, `start_pts` and `end_pts` in a clip. Finding a frame by PTS reads only the part of the file around it, as finding it by time does. A clip keeps both its start frame and its end frame, like the in and out marks in the desktop app: a start time selects the first frame at or after it and an end time the last frame at or before it, comparing displayed times truncated to the millisecond, so a time copied from a tile label or the desktop app selects that frame; with keyframe precision both move back to the keyframe at or before them. The EPG is found as in the desktop app, by reading a few places in the file rather than all of it; its times follow the broadcaster's schedule and can be minutes or even tens of minutes away from the actual programme boundaries, so they only tell roughly what is on air; the fields are named `epg_start_seconds` and `epg_end_seconds` for that reason. A frame that cannot be decoded, such as an incomplete last frame of a recording, appears in a grid as a crossed-out tile and is marked in the text, and the other tiles are returned as usual; if a clip starts or ends on such a frame, the clip is written without that thumbnail. The server instructions ask the assistant to finish every boundary with `frames_around` and pass the PTS of the chosen frame back. `write_clip_points` and `write_project` return the name, actual boundaries, length and notes of each clip written, followed by a boundary check: one row per boundary with two frames on each side, kept frames bordered in green and cut frames in red, up to eight rows per image; with keyframe precision on a TS file the borders follow which frames lie in the cut bytes. The server instructions ask the assistant to look at every row and write the clips again if a boundary is wrong. A clip field the tools do not know, such as a misspelled `note`, is rejected with the list of clip fields rather than ignored, so notes and boundaries are never dropped silently.

`black_frames` judges each frame by the same rule as the black marks in a grid: a small logo on black still counts as black, while a fade in which the picture can still be seen does not. Black frames between programmes and breaks often last only a few frames, which sampling would miss, so the tool decodes every frame from the keyframe before the range. Films and old series can flash black for a frame or two many times, so `min_frames` lists only longer stretches; it defaults to 1 because black frames between programmes and breaks can be only a few frames long. A scene that is almost entirely black, such as a night shot, is judged black as well, so each stretch is listed as plain black or with the number of frames that show a faint picture: in a stretch of only a few frames, or in fewer than about half of the frames, this is usually a fade, while in most or all frames of a longer stretch it is usually a dark scene that belongs to the programme, and the boundary may be at either end of it. A scene lit only by one small lamp cannot be told from black with a logo and may still be listed as plain black; a dark scene that still shows more of the picture is not listed. The black marks in `contact_sheet` apply the same rule to the scaled tile, so frames close to the limit can be marked differently there. Not every black stretch is a boundary and not every boundary has one; the server instructions ask the assistant to scan the recording with it and then check each candidate with `frames_around`.

`audio_waveform` reads only the requested range of one audio track, as the desktop app reads the waveform under the navigation strip: tracks are numbered in the order `media_info` lists them (those of the video's programme), and a track that carries Dolby E is decoded as Dolby E with all its programmes together. The waveform uses the same dB scale as the desktop app, from -60 dBFS at the bottom to 0 dBFS at the top; columns without audio data are gray. The text lists the loudest moment, the stretches that stay below -50 dBFS (adjustable with `quiet_db`) for at least 0.2 s, and the gaps without audio data, with their start and end times on the video timeline. Cut points are decided from the frames, and the tool description says so: the waveform is only supporting evidence. The server instructions do not mention it yet; it is available to assistants that choose to use it.

The clip points are the same as marking the same frames in the desktop app and exporting them, and the project is the same as saving those clips as a project in the desktop app; every clip is marked for review. Import the clip points with **File → Import cut points…** or open the project with **File → Open Project...**, check each clip, and then export. Boundaries chosen by an AI assistant are suggestions and should be checked before exporting.

`tscutter mcp` can read and write any file the user can, as the other commands do, so `list_files` needs the folder to list. For an assistant on another computer, the Remote Editing service offers the same tools over HTTP at `/mcp`, with a token per account and only inside that account's folders; see "AI assistants (MCP)" in the user guide. The desktop app can also offer the tools over HTTP while it is running, for clients that connect to a server rather than start one; see "AI assistants on this computer (MCP service)" in the user guide.

`read_project` returns the same content as `tscutter project`, plus the PTS of the start and end frame of every clip, which can be passed straight to `frames_around` or `write_project`. An assistant can use it to see which clips an existing project has before exporting them. When a recording holds several episodes, the server instructions ask the assistant to give every clip of one episode the same name in `write_project`.

The `export` tool takes a clip point file or project and an output path whose extension sets the format. For a project, `clips` and `names` choose clips as `--clip` and `--name` do (`clips` set to `all` takes every clip); without them the clips selected for export are written and the result says how many were left out. `mode` set to `separate` or `by_name` writes one file per clip or per clip name into the folder given as the output, as `--separate` and `--by-name` do. Exporting many files with frame-accurate cuts in one call can take longer than some clients wait for a tool call; `clips` or `names` split it into several calls. `missing_tables` chooses what happens when TS or M2TS output has no complete program tables near the start of a clip, with the same values and default as `--missing-tables`; the result says what was done. `audio_delay_ms` (-5000 to 5000, a positive value plays the sound later) moves the audio of the video's program, as `cut --audio-delay-ms` does. `audio_delay_enabled` says whether a delay is applied, like the **Delay** check box in the desktop app: `false` exports without one, and `true` without `audio_delay_ms` applies the value saved in the project. Giving `audio_delay_ms` alone applies it; without either, the project's saved setting is used. Both affect this export only, and the result says when an enabled delay in the project was not used. There are no other options: a clip point file is exported with the defaults of `cut --points`, and a project with the settings saved in it, so tracks and other export settings can be set in the desktop app and saved with the project. Warnings, such as clips not yet reviewed, are returned with the result, followed by a short JSON summary: the output and its size in bytes, the mode, the precision, the kept spans and any audio delay applied, or for several files each file with its size and clip numbers. When the client asks for progress, `contact_sheet`, `frames_around`, `black_frames` and the boundary check of `write_clip_points` and `write_project` report the share of frames decoded and `export` reports the percentage of each file it writes. Cancelling a call stops the export and removes the partial output. Existing files are not replaced unless the call asks for it.

## JSON output

Each result is a single object beginning with `schema_version` (integer 1) and `command` (the command name). It uses two-space indentation, UTF-8 without a BOM and a trailing newline. Keys use snake_case. Program names and titles retain their original values. Structured fields are language-independent.

Results go to stdout. Diagnostics and progress go to stderr, or progress to the file given by `--progress-output`. A failure before a result leaves stdout empty. `check` still writes a report when it finds errors and returns 4. If a queue item fails after execution starts, the result lists the completed, failed and skipped items. Repair may report completed analysis even when no output file is published.

### Progress lines

With `--progress json`, each progress update is one line holding a compact JSON object, unlike results, which are indented:

```json
{"type":"progress","stage":"export","label":"[1/2] part1.ts","state":"running","percent":42.5,"elapsed_seconds":3.1,"remaining_seconds":4.2}
```

| Field | Type | Meaning |
|---|---|---|
| `type` | str | `progress` |
| `stage` | str | Language-independent stage id, such as `export`, `audio_analysis`, `remux`, `transcode`, `copy` or `write` |
| `label` | str | The localized text shown on the progress bar |
| `state` | str | `running`, or `end` when the stage has finished, failed or been followed by another stage |
| `percent` | num | 0–100 |
| `elapsed_seconds` | num | Time spent in this stage |
| `remaining_seconds` | num? | Estimated time left; null at the start of a stage, at 100% and at the end |

A command can run several stages in turn, and a stage id can repeat, for example once per output file with a different `label`. When progress goes to stderr, diagnostics are written as `{"type":"error"|"warning"|"notice","message":"…"}` lines. Readers should skip lines and fields they do not recognize.

Each table lists fields across the command’s result modes. `int` means integer, `num` number, `str` string, `bool` boolean and `obj` object. `[]` denotes an array and `?` means a value can be null. Fields unrelated to the current mode may be omitted.

### probe

| Field | Type | Meaning |
| --- | --- | --- |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS packet length, sync position in a packet and first packet byte offset |
| `support` | `str` | Packet layout support (supported, unsupported or no-sync) |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | Scrambling observed in packets and in program payloads |
| `programs` | `obj[]` | Programs in number order |
| `programs[].program`, `.pmt_pid` | `int` | Program number and PMT PID |
| `programs[].name` | `str?` | SDT name |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | Video and audio PIDs in the current PMT |
| `input_format` | `str` | Container identified by the media reader |
| `tracks` | `obj[]` | Tracks in their original stream order |
| `tracks[].stream_index` | `int` | Original FFmpeg stream index |
| `tracks[].pid` | `int?` | TS PID |
| `tracks[].type`, `.codec` | `str` | Stream type and codec name |
| `tracks[].language`, `.title` | `str?` | Original language and title metadata |
| `tracks[].default`, `.selectable` | `bool` | Default flag and whether remux can select the track |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `general` | `obj` | File and container information |
| `general.complete_name`, `.format` | `str`, `str?` | Absolute path and demuxer format identifier |
| `general.file_size`, `.overall_bit_rate`, `.transport_stream_id` | `int`, `int?`, `int?` | Bytes, bits per second and TS transport stream ID |
| `general.duration`, `.frame_rate` | `num?` | Duration in seconds and frames per second |
| `general.network_names` | `str[]` | Names from TS network tables |
| `general.encrypted` | `bool` | Whether transport payload is encrypted |
| `streams` | `obj[]` | Media streams, or TS table entries for encrypted input |
| `streams[].stream_index`, `.pid` | `int?` | FFmpeg index and TS PID |
| `streams[].type`, `.codec` | `str`, `str?` | Stream type and codec name |
| `streams[].language`, `.title` | `str?` | Original language, and the track title: the title metadata or MP4 track name, or for MP4 a handler name other than a muxer default such as `SoundHandler` |
| `streams[].duration`, `.frame_rate` | `num?` | Seconds and frames per second |
| `streams[].bit_rate`, `.width`, `.height`, `.sample_rate`, `.channels` | `int?` | Bit/s, video size in pixels, Hz and audio channel count |
| `streams[].channel_layout`, `.objects` | `str?`, `int?` | Audio channel layout, and the object count of Audio Vivid (AV3A) |
| `streams[].programs` | `int[]` | Numbers of the programs that contain the stream |
| `streams[].stream_types`, `.languages` | `int[]`, `str[]` | TS stream type IDs and ISO 639 language codes from the PMT |
| `streams[].format_info`, `.commercial_name`, `.codec_id` | `str?` | Codec long name, commercial name (such as Dolby Digital) and the container's codec ID or TS stream type |
| `streams[].profiles` | `str[]` | Format profiles; H.264 includes the level, such as `High@L4.1` |
| `streams[].hdr_format` | `str?` | HDR format description, such as HDR10 or the Dolby Vision configuration |
| `streams[].display_aspect_ratio` | `str?` | Display aspect ratio, such as `16:9` |
| `streams[].color_space`, `.chroma_subsampling`, `.bit_depth` | `str?`, `str?`, `int?` | Pixel color model (`yuv`, `rgb`, `gray`), chroma subsampling such as `4:2:0`, and bits per sample |
| `streams[].scan_type`, `.scan_store_method`, `.scan_order`, `.picture_structure` | `str?` | Video scan type (`progressive`, `interlaced`, `mbaff`), how fields are stored (`interleaved_fields`, `separated_fields`), field order (`tff`, `bff`, `pulldown_2_3`) and picture structure (`frame`, `field`) |
| `streams[].color_range` | `str?` | `limited` or `full` |
| `streams[].color_primaries`, `.transfer_characteristics`, `.matrix_coefficients` | `str?` | FFmpeg color identifiers in lower case, such as `bt2020`, `smpte2084` and `bt2020_ncl` |
| `streams[].delay_relative_to_video` | `num?` | Seconds the audio starts after the first video track |
| `streams[].stream_size` | `int?` | Bytes, estimated from the bit rate and duration |
| `streams[].metadata` | `obj` | Other container metadata, as strings |
| `streams[].encrypted` | `bool` | Whether this TS PID carries encrypted payload |
| `programs` | `obj[]` | Program or service table |
| `programs[].program`, `.pmt_pid`, `.duration` | `int`, `int?`, `num?` | Program number, PMT PID and duration in seconds |
| `programs[].service_names`, `.service_providers` | `str[]` | Original names and providers |
| `programs[].service_types`, `.stream_indices` | `int[]` | DVB service IDs and FFmpeg stream indices |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `input_format` | `str` | FFmpeg demuxer format identifier |
| `tracks`, `merge_programs` | `obj[]` | Audio tracks and per-program stereo merge analyses |
| `tracks[].stream_index`, `.channels` | `int` | FFmpeg index and channel count |
| `tracks[].pid`, `.duplicate_of` | `int?` | TS PID and matching duplicate PID |
| `tracks[].programs` | `int[]` | Program numbers containing the track |
| `tracks[].codec`, `.level` | `str` | Codec and level label (unknown, silent or sound) |
| `tracks[].language`, `.dolby_e_config`, `.low_only` | `str?` | Language, Dolby E configuration and low-frequency-only channels |
| `tracks[].peak_db` | `num?` | Peak in dBFS, null for unknown or zero amplitude |
| `tracks[].dolby_e`, `.merge_candidate` | `bool` | Dolby E and stereo merge candidate flags |
| `tracks[].mono`, `.tone` | `bool?` | Mono and tone flags on merge candidates |
| `tracks[].dolby_e_groups` | `obj[]` | Dolby E channel groups |
| `dolby_e_groups[].dolby_e_group`, `.layout`, `.peak_db` | `int`, `str`, `num?` | Group number, channel layout and peak dBFS |
| `dolby_e_groups[].output_codec`, `.output_kbps`, `.output_language` | `str`, `int?`, `str?` | Default codec, kbps and language |
| `merge_programs[].merge_program`, `.candidates`, `.checked` | `int`, `int[]`, `int[]?` | Program number, candidate PIDs and checked PIDs in check order |
| `merge_programs[].verdict`, `.suggestion` | `str`, `obj[][]` | Analysis status and suggested mappings |
| `suggestion[][].pid`, `.swap` | `int`, `bool` | A PID and stereo channel swap, ordered front, center/LFE, surround |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `verdict` | `str` | pass, warning, error or incomplete |
| `packet_size`, `sync_offset`, `packets`, `errors`, `warnings` | `int` | Layout, checked packets and error and warning counts |
| `events` | `obj[]` | Errors and warnings in the order they were found |
| `events[].severity`, `.type` | `str` | Severity and lowercase event identifier |
| `events[].seconds` | `num?` | Size of a PCR, PTS or DTS step or gap in seconds, taken from the first occurrence; null for other events |
| `events[].pid` | `int?` | Associated PID |
| `events[].packet`, `.offset`, `.occurrences` | `int` | Start packet index, byte offset and occurrences |
| `events[].time` | `num?` | Seconds from the start of the file |
| `events[].source_time` | `num?` | Seconds on the source clock |
| `events[].time_estimated` | `bool` | Time taken from a nearby clock instead of the event's own timestamp |
| `omitted_events` | `int` | Number of entries not listed beyond the first 20,000, normally 0 |

Text output shows the same time from the start of the file as `time=hh:mm:ss.mmm`, followed by `*` when it is estimated, or `-` when it is unknown. The size of a step or gap follows the event name. The verdict and the error counts come after the list; redirect the output to a file when there are many entries.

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

| Field | Type | Meaning |
| --- | --- | --- |
| `format` | `str` | `png` or `jpg` |
| `images` | `obj[]` | Written images in display order |
| `images[].time` | `num` | Frame time in seconds from the start of the selected video |
| `images[].pts` | `int` | Frame presentation timestamp in the video stream's time base |
| `images[].keyframe` | `bool` | The frame is a keyframe |
| `images[].width`, `.height` | `int` | Image size in pixels |
| `images[].output` | `str` | Full image path |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `file` | `str` | Absolute input path |
| `size_bytes` | `int` | Input size in bytes |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS packet length, sync position in a packet and first packet byte offset |
| `support` | `str` | Packet layout support (supported, unsupported or no-sync) |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | Scrambling observed in packets and in program payloads |
| `programs` | `obj[]` | Programs in number order |
| `programs[].program`, `.pmt_pid` | `int` | Program number and PMT PID |
| `programs[].name` | `str?` | SDT name |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | Video and audio PIDs in the current PMT |
| `input_format` | `str` | Container identified by the media reader |
| `tracks` | `obj[]` | Tracks in their original stream order |
| `tracks[].stream_index` | `int` | Original FFmpeg stream index |
| `tracks[].pid` | `int?` | TS PID |
| `tracks[].type`, `.codec` | `str` | Stream type and codec name |
| `tracks[].language`, `.title` | `str?` | Original language and title metadata |
| `tracks[].default`, `.selectable` | `bool` | Default flag and whether remux can select the track |
| `mode`, `precision` | `str` | keep or remove, and keyframe or frame-accurate |
| `excluded_pids`, `dolby_e_pids`, `dolby_e_keep` | `int[]` | Excluded PIDs, transcoded Dolby E PIDs and Dolby E originals kept |
| `audio_languages[].track`, `.language` | `int`, `str` | Audio tracks given a language: the PID for TS sources or the stream index for others, and the language code |
| `subtitle_languages[].track`, `.language` | `int`, `str` | Subtitle tracks given a language, listed the same way |
| `dolby_e_output`, `merge_output` | `obj[]` | Enabled Dolby E and stereo merge output configurations |
| `dolby_e_output[].pid`, `.program` | `int` | Input PID and Dolby E channel group number |
| `dolby_e_output[] / merge_output[].codec`, `.layout`, `.bitrate_kbps`, `.language` | `str`, `str`, `int?`, `str?` | Codec, channel layout, kbps, language |
| `merge_output[].program` | `int` | TS program whose tracks are merged |
| `merge_stereo` | `obj[]?` | Mapping used, in front, center/LFE, surround order, with integer program (TS program) and pid and boolean swap; three entries per merged program |
| `merge_verified`, `merge_keep` | `bool?`, `bool[]` | Whether the mapping was confirmed by analysis, null for a project export because its mapping is not analyzed, and whether original tracks were kept per group |
| `audio_delay_seconds`, `audio_delay_program` | `num?`, `int?` | Delay in seconds and the program receiving it |
| `output_processing` | `str[]` | TS output processing applied: zero_start_time, remove_null_packets, remove_stuffing_packets |
| `requested`, `removed`, `kept` | `obj[]` | Requested, removed and retained ranges |
| `requested[] / removed[] / kept[].start`, `.end` | `num`, `num?` | Range in seconds, null end at EOF; a `kept` end is the last frame in the output |
| `requested[] / removed[] / kept[].start_pts`, `.end_pts` | `int?` | Original PTS ticks when the cut plan has them |
| `segments` | `int` | Number of written segments |
| `output_flac` | `str[]` | Absolute paths of published sidecar FLAC files; empty for MKV and MP4 output, where FLAC is in the file |
| `output` | `str` | Absolute path of the published file |
| `output_bytes` | `int` | Published file size in bytes |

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

With `-o`, the report also includes the fields from the `cut` write summary, giving the tracks, languages, audio rebuilding and delay the export took from the project. `project` reports the same fields as `export` with only the project.

| Field | Type | Meaning |
| --- | --- | --- |
| `project` | `str` | Absolute project path, present for summaries and successful exports |
| `source`, `source_available` | `str?`, `bool?` | Saved timeline source and availability |
| `saved_audio_delay_seconds`, `saved_audio_delay_enabled` | `num?`, `bool?` | Saved audio delay in seconds and whether it is applied when the timeline is exported |
| `disc` | `obj?` | Title of a disc source: `type` (`dvd` or `bluray`) and `title` (DVD title number or Blu-ray playlist number); also present in `queue[]` |
| `mode`, `precision`, `clips`, `selected_clips` | `str?`, `str?`, `int?`, `int?` | Saved list mode, cut precision, total clips and clips checked for export |
| `timeline_clips` | `obj[]?` | Timeline clips on inspection; null without a timeline |
| `timeline_clips[].clip`, `.name`, `.notes`, `.start`, `.end` | `int`, `str`, `str`, `num`, `num?` | One-based number, name, notes, and start and end in seconds; null end when the clip runs to the end of the file |
| `timeline_clips[].start_pts`, `.end_pts` | `int`, `int?` | PTS of the first and last kept frame in the video stream's time base; null end when the clip runs to the end of the file |
| `timeline_clips[].selected`, `.needs_review` | `bool`, `bool` | Checked for export in the project, and boundaries not yet checked in the desktop app |
| `queue` | `obj[]` | Saved queue on inspection |
| `queue[].queue_item`, `.output`, `.source`, `.source_available`, `.frame_accurate` | `int`, `str`, `str`, `bool`, `bool` | One-based index, output, source, source availability and frame-accurate flag |
| `queue[].ranges[].start`, `.end` | `num`, `num?` | Start and end of each segment in the item, in seconds; a single clip has one, and a null end means the end of the file |
| `items` | `obj[]` | Results of `--queue`, `--separate` or `--by-name`, including results when a file failed |
| `items[].index`, `.state`, `.output` | `int`, `str`, `str` | One-based index, done/failed/skipped state and absolute target path |
| `items[].output_processing` | `str[]` | TS output processing applied to the item, named as in `cut` |
| `items[].clips` | `int[]` | With `--separate` or `--by-name`, the numbers of the clips in the file; given when every file was written |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `inputs` | `obj[]` | Inputs in argument order |
| `inputs[].input`, `.size_bytes` | `int` | Zero-based input index and size in bytes |
| `inputs[].role`, `.path` | `str` | Role (part, reference or donor) and absolute path |
| `inputs[].packet_size` | `int?` | Detected TS packet size |
| `mode` | `str` | direct, exact or content |
| `sources`, `removed_overlap_bytes`, `unmatched_joins` | `int` | Input count, skipped bytes and unmatched seams |
| `joins` | `obj[]` | Seams in write order |
| `joins[].join`, `.skipped_bytes` | `int` | One-based seam index and append offset in bytes |
| `joins[].reference`, `.current` | `str` | Actual paths used at that seam |
| `output` | `str` | Absolute path of the published file |
| `output_bytes` | `int` | Published file size in bytes |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `sources` | `obj[]` | Sources in argument order for a preview |
| `sources[].source`, `.path`, `.input_format`, `.tracks` | `int`, `str`, `str`, `obj[]` | Zero-based source index, absolute path, format and track list |
| `sources[].tracks[]` | `obj` | Same track fields as probe plus track reference and forced flag |
| `sources[].tracks[].track / mapping[].track` | `obj` | Reference with integer source and stream_index |
| `sources[].tracks[].forced` | `bool` | Forced disposition flag |
| `mapping` | `obj[]` | Effective output track order when previewing a selection |
| `mapping[].output_track`, `.delay_seconds` | `int`, `num` | Zero-based output index and delay in seconds |
| `mapping[].type`, `.codec`, `.language`, `.title` | `str`, `str`, `str?`, `str?` | Type, codec and effective language and title |
| `mapping[].default`, `.forced` | `bool` | Effective disposition flags |
| `source_count`, `tracks` | `int` | Number of sources and written tracks in a write summary |
| `input_format` | `str[]` | Formats in input order in a write summary |
| `container` | `str` | Output container identifier |
| `av3a_configuration_recovered` | `bool` | Whether AV3A configuration was recovered |
| `output` | `str` | Absolute path of the published file |
| `output_bytes` | `int` | Published file size in bytes |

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

Without `-o`, the fields are those of [probe](#probe).

| Field | Type | Meaning |
| --- | --- | --- |
| `container` | `str` | Output container identifier |
| `video_codec` | `str` | Video codec, written as in `--codec` |
| `encoder` | `str` | The encoder that was used, written as in `--encoder`; never auto |
| `gpu_failure` | `str?` | Why the automatically chosen hardware encoder failed midway, when software encoding replaced it |
| `kept` | `obj[]` | The transcoded parts, with the fields of kept in [cut](#cut); empty when the whole file is transcoded |
| `tracks[].track`, `.type` | `int`, `str` | FFmpeg stream index and type of the source track |
| `tracks[].source_codec`, `.codec` | `str`, `str` | Codec in the source and in the output |
| `tracks[].reencoded` | `bool` | Whether the video or audio was re-encoded |
| `tracks[].bitrate_kbps` | `int?` | Bitrate set for re-encoded audio; null when not set |
| `tracks[].language` | `str?` | The language written |
| `encoded_seconds` | `num` | Length of the output video |
| `output` | `str` | Absolute path of the published file |
| `output_bytes` | `int` | Published file size in bytes |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `file` | `str` | Absolute input path |
| `size_bytes` | `int` | Input size in bytes |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS packet length, sync position in a packet and first packet byte offset |
| `support` | `str` | Packet layout support (supported, unsupported or no-sync) |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | Scrambling observed in packets and in program payloads |
| `programs` | `obj[]` | Programs in number order |
| `programs[].program`, `.pmt_pid` | `int` | Program number and PMT PID |
| `programs[].name` | `str?` | SDT name |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | Video and audio PIDs in the current PMT |
| `programs[].stream_pids` | `int[]` | Every stream PID in the current PMT |
| `mode` | `str` | program or pids |
| `program`, `name`, `pmt_pid`, `pcr_pid`, `packet_size` | `int`, `str?`, `int?`, `int?`, `int` | Selected program, SDT name, final PMT/PCR PIDs and output packet size in program mode |
| `stream_pids`, `output_pids` | `int[]` | Written stream PIDs and every written PID |
| `requested_pids`, `pcr_only_pids`, `service_info_pids`, `programs` | `int[]` | Requested PIDs, PCR-only PIDs, added service information PIDs and written PAT program numbers in PID mode |
| `service_info` | `bool` | Whether service information was included in PID mode |
| `packets_written` | `int` | Written packets |
| `output` | `str` | Absolute path of the published file |
| `output_bytes` | `int` | Published file size in bytes |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `file` | `str` | Absolute input path |
| `size_bytes` | `int` | Input size in bytes |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS packet length, sync position in a packet and first packet byte offset |
| `support` | `str` | Packet layout support (supported, unsupported or no-sync) |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | Scrambling observed in packets and in program payloads |
| `programs` | `obj[]` | Programs in number order |
| `programs[].program`, `.pmt_pid` | `int` | Program number and PMT PID |
| `programs[].name` | `str?` | SDT name |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | Video and audio PIDs in the current PMT |
| `programs[].stream_pids` | `int[]` | Every stream PID in the current PMT |
| `tracks` | `obj[]` | Written tracks in request order |
| `tracks[].track`, `.output`, `.bytes_written` | `int`, `str`, `int` | PID, absolute target path and bytes written |
| `tracks[].transport_errors`, `.continuity_errors`, `.duplicate_packets`, `.invalid_packets`, `.malformed_pes_headers`, `.scrambled_packets` | `int` | Per-track transport, continuity, duplicate, invalid, PES header and scrambling counters |
| `bytes_written`, `sync_loss_bytes`, `anomalies` | `int` | Total written bytes, lost sync bytes and anomalies |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `file` | `str` | Absolute input path |
| `size_bytes` | `int` | Input size in bytes |
| `first_byte`, `end_byte` | `int` | Start and exclusive end for inspection, or exclusive end of the actual copy |
| `packet_size`, `packet_offset` | `int?` | Detected packet size and first packet offset |
| `copied`, `start_byte` | `int` | Bytes copied and actual copy start offset |
| `output` | `str` | Absolute target path |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `file` | `str` | Absolute input path |
| `size_bytes` | `int` | Input size in bytes |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS packet length, sync position in a packet and first packet byte offset |
| `support` | `str` | Packet layout support (supported, unsupported or no-sync) |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | Scrambling observed in packets and in program payloads |
| `programs` | `obj[]` | Programs in number order |
| `programs[].program`, `.pmt_pid` | `int` | Program number and PMT PID |
| `programs[].name` | `str?` | SDT name |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | Video and audio PIDs in the current PMT |
| `segments`, `rewritten_continuity` | `int` | Segments written and continuity counters rewritten |
| `rewritten_video_headers` | `int` | Video slice headers rewritten to continue the picture numbering; 0 when no join needs it |
| `video_pid`, `program` | `int?` | Video PID used for the join and selected program |
| `audio_delay_seconds`, `audio_delay_program` | `num?`, `int?` | Requested delay in seconds and selected delay program |
| `audio_delay_all_programs`, `audio_delay_pids` | `bool`, `int[]` | Whether delay targets all programs and the affected audio PIDs |
| `rewritten_pcr`, `rewritten_timestamps` | `int` | PCR and PTS/DTS values rewritten |
| `output` | `str` | Absolute path of the published file |
| `output_bytes` | `int` | Published file size in bytes |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `programs` | `obj[]` | Programs on inspection |
| `programs[].program`, `.name`, `.provider`, `.pmt_pid`, `.pcr_pid` | `int`, `str?`, `str?`, `int`, `int?` | Program number, original name, provider and table PIDs |
| `programs[].streams` | `obj[]` | Streams from the current PMT |
| `streams[].pid`, `.type`, `.stream_type`, `.language` | `int`, `str`, `int`, `str?` | PID, stream category, PMT stream type and language |
| `output_mode` | `str` | compact or preserve-packet-count |
| `packets_written` | `int` | Written packets |
| `program_map`, `pid_map` | `obj[]` | Changed IDs, with integer source and target |
| `codecs` | `obj[]` | Inspected or edited tracks with original `program` and `pid`, `declared`, `detected`, MPEG audio `layer` and `output_codec` (null when no override is applied) |
| `codecs[].status` | `str` | Before edits: `match`, `mismatch`, `unknown`, `no_payload`, `conflict`, `scrambled`, `missing_page` or `not_checked` |
| `transfer` | `obj[]` | Changed transfer characteristics, with integer pid and string transfer |
| `output` | `str` | Absolute target path |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `inputs` | `obj[]` | Inputs in argument order |
| `inputs[].input`, `.size_bytes` | `int` | Zero-based input index and size in bytes |
| `inputs[].role`, `.path` | `str` | Role (part, reference or donor) and absolute path |
| `inputs[].packet_size` | `int?` | Detected TS packet size |
| `reference` | `str` | Reference input path |
| `sources`, `tracks`, `long_gaps` | `obj[]` | Analyzed sources, tracks with issues, and long gaps |
| `sources[].source`, `.path`, `.role`, `.programs_found` | `int`, `str`, `str`, `bool` | One-based source index, path, role, presence of programs |
| `sources[].continuity_errors`, `.transport_errors`, `.pes_size_errors` | `int` | Source errors by category |
| `track_count`, `issues`, `repairable_issues` | `int` | All analyzed tracks, gaps and repairable gaps |
| `tracks[].pid`, `.issues`, `.repairable` | `int` | Track PID, gap count and repairable gap count |
| `long_gaps_matched` | `bool` | Donors were scanned to match long gaps |
| `long_gaps[].start`, `.end`, `.duration` | `num` | Timeline position and gap length in seconds |
| `long_gaps[].tracks`, `.result` | `int`, `str` | Affected track count and pending/full/partial/none status |
| `timeline_issues`, `planned_gaps`, `planned_regions`, `planned_long_gaps` | `int` | Repairable clock issues and planned fills |
| `errors_before`, `errors_after`, `repaired_gaps`, `repaired_regions`, `repaired_packets`, `repaired_long_gaps` | `int` | Error totals before and after and actual repair counts |
| `repaired_long_gap_seconds` | `num` | Duration recovered in long gaps |
| `timeline_repaired`, `rewritten_pcr`, `remaining_timeline_errors` | `int` | Repaired clock issues, PCR rewrites, remaining clock errors |
| `output` | `str` | Absolute path of the published file |
| `output_bytes` | `int` | Published file size in bytes |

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

| Field | Type | Meaning |
| --- | --- | --- |
| `file` | `str` | Absolute input path |
| `size_bytes` | `int` | Input size in bytes |
| `packet_size`, `sync_offset`, `packet_offset` | `int?` | TS packet length, sync position in a packet and first packet byte offset |
| `support` | `str` | Packet layout support (supported, unsupported or no-sync) |
| `scrambled_packets`, `scrambled_program_streams` | `bool` | Scrambling observed in packets and in program payloads |
| `programs` | `obj[]` | Programs in number order |
| `programs[].program`, `.pmt_pid` | `int` | Program number and PMT PID |
| `programs[].name` | `str?` | SDT name |
| `programs[].pcr_pid` | `int?` | PCR PID |
| `programs[].video_pids`, `.audio_pids` | `int[]` | Video and audio PIDs in the current PMT |
| `issues`, `repairable_issues` | `int` | All detected and repairable clock issues |
| `timestamp_corrections` | `bool` | Analysis includes PTS/DTS corrections |
| `events` | `obj[]` | Clock issues in packet order |
| `events[].kind`, `.pcr_pid` | `str`, `int` | Issue identifier and PCR PID |
| `events[].start`, `.end`, `.correction` | `num` | Range and correction in seconds |
| `events[].start_packet`, `.end_packet` | `int`, `int?` | Packet range, null end when it extends through EOF |
| `events[].repairable`, `.timestamps` | `bool` | Repairable and affects PTS/DTS flags |
| `kept_gaps` | `obj[]` | Forward jumps not corrected (over 10 seconds, content may be missing) |
| `kept_gaps[].pcr_pid`, `.packet` | `int` | PCR PID and packet index after the jump |
| `kept_gaps[].time`, `.gap` | `num` | Position after the jump and the time skipped, in seconds |
| `mode` | `str` | pcr-only or pcr-and-timestamps |
| `repaired_issues`, `remaining_pcr_errors`, `remaining_pcr_warnings` | `int` | Fixed issues and remaining PCR errors and warnings |
| `rewritten_pcr`, `rewritten_timestamps` | `int` | PCR and PTS/DTS values rewritten |
| `output` | `str` | Absolute path of the published file |
| `output_bytes` | `int` | Published file size in bytes |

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
