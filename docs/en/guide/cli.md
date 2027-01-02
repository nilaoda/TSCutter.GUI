# Command-line tool

`tscutter` is a standalone command-line program that shares the desktop app's media processing engines. Use it in a terminal, scripts or batch jobs to inspect media, check and repair TS files, cut, transcode and mux video. It also reads `.tscut` projects and `.tscutpoints` clip point files saved by the desktop app, and can run as an MCP server for AI assistants.

## Download and run

The CLI and desktop app have separate packages. On [GitHub Releases](https://github.com/nilaoda/TSCutter.GUI/releases/latest), choose a ZIP starting with `TSCutter.CLI_` for your operating system and CPU:

| System | Platform identifiers | Notes |
| --- | --- | --- |
| Windows | `win-x64`, `win-arm64` | Run `tscutter.exe` |
| macOS | `osx-arm64`, `osx-x64` | Arm64 for Apple silicon, x64 for Intel; requires macOS 14 or later |
| Linux | `linux-x64`, `linux-arm64` | Fully static; works on glibc and musl systems without a separate musl package |

Official CLI packages include FFmpeg and need no separate FFmpeg or .NET installation. See [Getting started](./getting-started) for the x64 CPU requirement. To upgrade, replace the executable.

::: info No CLI package in the release yet?
The CLI is provided by the new build workflow, so older releases may contain only desktop packages. Check [Build and Release](https://github.com/nilaoda/TSCutter.GUI/actions/workflows/build-desktop.yml) runs started with `build_target=cli` or `both`. After a build completes, download the `TSCutter.CLI_<platform>` artifact from its Artifacts section. Artifacts are kept for 7 days and require a GitHub login to download.

The ZIP downloaded from Actions contains another ZIP with the package itself. Extract both layers. The final directory contains `tscutter` (`tscutter.exe` on Windows) and `THIRD_PARTY_NOTICES.txt`.
:::

Run the tool from the extracted directory:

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

On macOS and Linux, use `unzip` to preserve executable permissions. The examples below assume the program's directory is on your `PATH`; otherwise, replace `tscutter` with the invocation for your system above. Quote file paths that contain spaces.

## Inspect before processing

```sh
tscutter probe recording.ts --programs
tscutter mediainfo recording.mkv
tscutter audio recording.ts
tscutter check recording.ts
```

- `probe` lists track summaries; `--programs` lists TS program numbers and PIDs.
- `mediainfo` generates the detailed report shared with the desktop Media Info window, including HDR, color and interlacing details such as scan type and field order; `--format json` returns them as structured fields.
- `audio` analyzes silent tracks, Dolby E and stereo tracks that may carry a split surround mix.
- `check` checks the transport stream and lists every error and warning. PCR, PTS and DTS jumps show their size in seconds, and the verdict and error counts come after the list. It returns exit code `4` when errors are found, so scripts can act on the result.

## Capture frames

```sh
tscutter snapshot recording.ts -o cover.png
tscutter snapshot recording.ts -o frame.jpg --at 00:12:30.500
tscutter snapshot recording.ts -o shots --count 12 --width 640
tscutter snapshot recording.ts -o shots --every 60 --keyframe
```

`snapshot` saves frames as PNG or JPG the way the desktop app captures a frame: HDR and Dolby Vision frames are tone mapped to SDR, and non-square pixels are corrected to square pixels. Times work as in `cut --range`; `--at` also accepts `HH:MM:SS.mmm` and can be repeated. Without it, the first frame is captured. `--count` captures evenly spread frames, `--every` captures one frame every few seconds, and `--keyframe` picks keyframes only. With several images, `-o` is a folder and the images are named after the source and the frame time.

## Cut and export

### Cut by time

```sh
tscutter cut recording.ts -o highlights.ts --range 10:20 --range 35:40
tscutter cut recording.ts -o no-ads.ts --range 10:20 --range 35:40 --remove
tscutter cut recording.ts -o clip.mkv --range 10.5:20.5 --frame-accurate
```

`--range start:end` uses seconds from the start of the selected video and accepts decimals; `35:` runs to the end. A kept range includes the frame shown at its end time, like a desktop out point, so entering the time the desktop app shows for a frame selects that frame. Repeat it for several ranges, which are exported in source order. Add `--remove` to discard those ranges and keep the rest; the frame at the end of a removed range is kept.

By default, cuts align to keyframes without re-encoding audio or video, so the actual range can extend beyond the requested times. With `--frame-accurate`, frames are selected precisely by display time and only video near the cuts is re-encoded. These correspond to desktop [keyframe cutting](./editing) and [Smart cut](./smart-cut).

For any source, you can set a [track language](./editing#track-language): `--audio-language track=code` for audio and `--subtitle-language track=code` for subtitles. Repeat them for several tracks:

```sh
tscutter cut recording.ts -o clip.ts --range 10:20 --audio-language 0x0101=yue --audio-language 0x0102=cmn
tscutter cut recording.ts -o clip.ts --range 10:20 --subtitle-language 0x0104=chi
```

The track is a PID for TS and M2TS sources and a stream index for others such as MP4 and MKV; `tscutter probe` lists both. Tracks you don't give keep their language.

For TS sources, you can also select a program, exclude tracks or adjust audio delay:

```sh
tscutter cut recording.ts -o clip.ts --range 10:20 --program 1 --audio-delay-ms 120
```

Use the program number reported by `probe --programs`. A positive audio delay plays the sound later. See the full reference for `--exclude-pid`, Dolby E transcoding and merging three stereo tracks into 5.1.

### Use desktop projects and clip points

```sh
tscutter cut recording.ts -o clips.ts --points recording.tscutpoints
tscutter export editing.tscut -o clips.ts
tscutter export night.tscut --by-name --output-dir episodes
tscutter export night.tscut --by-name --clip all --output-dir episodes
tscutter export editing.tscut --queue --output-dir exports
```

`cut --points` uses a clip point file, `export -o` joins the clips checked for export in a project, `export --separate` writes each of them to its own file, `export --by-name` merges those that share a name into one file named after them (one file per episode, for example), and `export --queue` runs its saved export queue in order. Clip points and projects use the cut mode saved in the file; each queue item uses its own saved mode. `--frame-accurate` applies only to manual `cut --range` input, is not an export option, and cannot be combined with `--points`. Export leaves the project and clip point files unchanged.

By default only the clips checked in the project are exported, as in the desktop app. To choose others, pass `--clip` with the numbers `tscutter project` lists (`3`, `1,3` or `2-5`), `--clip all` for every clip, or `--name` to choose by name; unchecked clips can be exported this way too.

For `cut` and `export -o`, the filename extension sets the output format. A TS source can be written as TS/M2TS like the source (188-byte TS can also use `.tp` or `.trp`), or as `.mp4` or `.mkv`. MP4, MOV, MKV, WebM and similar sources can be written as `.mp4`, `.mov`, `.m4v`, `.mkv` or `.webm`, provided the format can hold their tracks. They can also be written as `.ts`; tracks TS cannot hold are left out and listed on standard error, see [Output format](./editing#changing-mp4-mkv-and-similar-sources-to-ts). `export --by-name` uses the output format saved in the project. If none is saved, it keeps the source format, such as `.mov` for a MOV source, or uses MP4 or MKV when only those can hold every track.

Projects with a DVD or Blu-ray source (an ISO image or a disc folder) can be listed with `project` and exported with `export` too; the `-o` extension must match the output format saved in the project. Other commands do not read discs directly, so open the title in the desktop app and save a project first.

### Clips without program tables at the start

When writing TS or M2TS, `cut` and `export` check, as the desktop export does, whether there are complete program tables (PAT/PMT) near the start of the clip. If not, by default they add the tables found near the cut to the start when possible, otherwise export only the current program with rebuilt tables, otherwise write the packets unchanged, and a note on standard error says which was done. Clips with complete tables are written unchanged as before. `--missing-tables` picks a fix instead: `keep` writes the packets unchanged, `supplement` adds the tables, `current-program` exports only the current program, and `stop` writes nothing (exit code `3`). None of these re-encode anything. When a TS source is written as MP4 or MKV, tables found near the cut are used automatically to identify the tracks, with nothing to set.

## Transcoding

`transcode` re-encodes a video to HEVC (the default), H.264 or AV1 and writes MP4, MKV or TS, like the [Transcoder](./transcoder) in the desktop app.

```sh
tscutter transcode recording.ts -o movie.mkv
tscutter transcode recording.ts -o movie.mp4 --codec h264 --bitrate 6000 --two-pass
tscutter transcode recording.ts -o clip.mkv --range 60:300 --height 1080
```

`--range`, `--remove` and `--points` work as in `cut`, and starts and ends are always exact to the frame. Available GPUs are tried first and software encoding is used if none works; choose one yourself with `--encoder`. The Linux command-line build encodes in software only, so use the desktop app there for GPU encoding. See the full reference for quality, audio and track options.

## Common TS processing and muxing

```sh
tscutter filter recording.ts -o program.ts --program 1
tscutter concat part1.ts part2.ts -o full.ts
tscutter remux -i recording.ts -o recording.mkv
tscutter timeline recording.ts --analyze-only
tscutter repair damaged.ts --donor backup.ts --analyze-only
```

| Command | Purpose |
| --- | --- |
| `filter` | Export a program or selected PIDs from a whole recording |
| `concat` | Join complete 188-byte TS files in argument order, with optional overlap matching and CC continuation |
| `remux` | Select tracks from one or more sources and mux them into a new container |
| `timeline` | Analyze or repair the clock of one 188-byte TS recording |
| `repair` | Repair an 188-byte TS using other recordings of the same program, with optional combined coverage |
| `extract`, `edit` | Extract raw elementary streams, or edit TS programs, PIDs, languages and other fields; `edit --detect-codecs` checks codec declarations and `--fix-codecs` corrects them from the detection |
| `copy-range`, `merge` | Copy a byte range, or join several ranges from the same TS file |

Give every `remux` source with `-i`. When writing from multiple sources, select tracks with `--track source:stream`, using the stream indices from `probe`. **Stream indices and TS PIDs are different**: `extract --pid`, `filter --keep-pid` and similar options use PIDs. Check each command's help for supported packet formats and options.

`--analyze-only` generates no media file. After reviewing the analysis, use `-o fixed.ts` instead with `timeline` or `repair` to write the result.

Use `timeline` for recordings that switched servers partway and show a wrong duration. A forward jump of more than 10 seconds that never returns may mean missing content, so it is not corrected and is listed separately at the end of the analysis (`kept_gaps` in JSON). The rules are the same as in the desktop app, see [Repairing recordings with a wrong duration](./ts-tools#repairing-recordings-with-a-wrong-duration).

### Repair and combine recording coverage

By default, `repair` writes only the reference range. Add `--extend` to repair packet loss while adding available head/tail content from donors:

```sh
tscutter repair live.ts --donor replay.ts --extend --analyze-only
tscutter repair live.ts --donor replay.ts --extend -o combined.ts
```

`live.ts` is the reference; repeat `--donor` to add more recordings. Sources must share verifiable identical media content. Output retains the reference tracks, PIDs and audio/video offsets. The report lists coverage intervals, added duration, omitted extensions and uncovered intervals. Unverified joins are omitted, and uncovered intervals retain their original time gaps. For the desktop workflow, see [TS tools](./ts-tools#multi-source-repair-and-combined-coverage).

## Script output and exit codes

```sh
tscutter probe recording.ts --format json > probe.json
tscutter check recording.ts --format json > check.json
tscutter --lang en-US cut --help
```

Output defaults to localized text. `--format json` returns structured results whose keys do not change with the language. The supported languages are `en-US`, `zh-CN` and `zh-TW`. Diagnostics and progress go to standard error, so standard output can be saved separately. `--color never` disables color; progress bars are hidden when standard error is redirected. If reading the subtitles before a clip takes a while, a message replaces the remaining time.

When another program runs the CLI, `--progress plain` or `--progress json` writes progress as text lines or JSON lines, `--progress-output` sends it to a file or named pipe, and `--progress never` turns it off. The `TSCUTTER_PROGRESS` environment variable sets the default.

| Exit code | Meaning |
| --- | --- |
| `0` | Success |
| `1` | Invalid arguments |
| `2` | File error |
| `3` | Invalid input or range, or repair cannot improve the recording |
| `4` | TS check found errors |
| `5` | FFmpeg runtime unavailable |
| `130` | Cancelled |

Ctrl+C, SIGTERM and SIGHUP (terminal closed) all cancel the running command, which cleans up and exits with `130`; sending it again ends the process immediately.

Source media stays unchanged and results are written to new files. Existing targets are rejected by default. Add `--overwrite` to replace one; the old file may already be gone if the operation fails. On failure or cancellation, output that cannot be safely identified and removed is retained, with its path reported.

## Use with AI assistants (MCP)

`tscutter mcp` runs as an MCP (Model Context Protocol) server, so AI assistants that support MCP can view frames of a recording, find where programs and commercials meet, write clip point files or projects, and export them. The client starts the server as a child process. For example, in Claude Code:

```sh
claude mcp add tscutter -- tscutter mcp
```

In other clients, set the command to `tscutter` (or its full path) and the argument to `mcp`. If the assistant cannot start programs itself, it can connect over HTTP to the desktop app's MCP service (see below); from another computer, it can use `/mcp` on the [Remote editing](./remote) service.

| Tool | Purpose |
| --- | --- |
| `media_info` | Duration, video format, cut precision and whether each track can be decoded; for TS recordings, also the channel name and EPG schedule |
| `contact_sheet` | A grid image of frames sampled over a time span, labeled with times and marking nearly black frames |
| `frames_around` | Consecutive frames or keyframes around a moment, for choosing cut points |
| `black_frames` | Black frames in a time span, decoded frame by frame, as candidate boundaries |
| `audio_waveform` | A level waveform of one audio track, with quiet passages |
| `write_clip_points`, `write_project` | Write the clips to keep as a clip point file or project, with check images of the frames on both sides of each boundary; uncertain clips can stay in a project unchecked, and a project can also save an audio delay |
| `read_project` | A project's source, mode, audio delay and clips, like `project` |
| `export` | Export a video from a clip point file or project, like `cut --points` and `export`; a project exports its checked clips by default, or the clips you choose or all of them, and can be written as one file per clip or per name; an audio delay can be set |
| `list_files` | The subfolders and files of a folder, so the assistant can find recordings |

Boundaries from an AI are suggestions, and every clip it writes is marked as not yet checked. Open the project in the desktop app, or import the clip points with **File → Import cut points…**, check each clip, then export. Files that cannot use Smart cut are cut only at keyframes. The tools do not overwrite existing files unless the call asks to, and cancelling an export deletes the partial file.

If the sound is out of sync, tell the assistant how many milliseconds later or earlier it should play. It can adjust the [audio delay](./playback#audio-delay) when exporting, or save the delay in the project so that the desktop app previews with it. The assistant cannot judge sync itself; if you are not sure of the value, have it export a short clip first and listen to it.

### MCP service in the desktop app

In **MCP → Local MCP Service…**, **Start service** offers the same tools over HTTP, at `http://127.0.0.1:5361/mcp` by default; you can change the port or **Allow access from the local network**. The service runs until you stop it or quit TSCutter, and has to be started again after reopening; the port and network setting take effect when it starts and cannot be changed while it runs. Clients connect with an access token. It is created the first time you start the service and shown only once, together with a client configuration example; all clients on this computer share it. For example, in Claude Code:

```sh
claude mcp add --transport http tscutter http://127.0.0.1:5361/mcp --header "Authorization: Bearer <token>"
```

- As with `tscutter mcp`, the tools can read and write any file your account can access. Requests from web pages in a browser are refused, and wrong tokens are limited per address.
- **Regenerate** replaces the token: clients that use the old one are disconnected, and their running and waiting calls stop; an export stopped this way leaves no partial file. Closing TSCutter also stops the service and any running call; while the service is running, it asks before quitting.
- Up to four tool calls run at the same time and further calls wait. A waiting call sends progress notifications, so clients do not give up on it while it waits.
- On the local network the token travels in plain text over HTTP. For an assistant on the same computer that can start programs, `tscutter mcp` needs neither TSCutter open nor a token.

## Full reference

- `tscutter --help`: commands grouped by task.
- `tscutter help <command>` or `tscutter <command> --help`: options and examples for one command.
- [Complete CLI reference](https://github.com/nilaoda/TSCutter.GUI/blob/main/docs/CLI.md): all options, JSON fields, audio rebuilding and format limits.
