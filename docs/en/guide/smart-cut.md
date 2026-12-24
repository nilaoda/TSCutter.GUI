# Smart cut

Turn on the **Smart cut** switch on the right side of the toolbar to place clip boundaries on any frame instead of keyframes. On export, only a few pictures near the start and end are re-encoded; the compressed video in between is copied directly, and audio and subtitles are copied packet by packet without re-encoding. When a boundary falls exactly on a keyframe that can be joined, that side is not re-encoded at all.

## Steps

1. After opening a video, turn on the **Smart cut** switch on the right side of the toolbar.
2. Find frames with the timeline, the navigation strip, or the <kbd>,</kbd> / <kbd>.</kbd> keys, then mark the start and end. Scrolling the mouse wheel over the navigation strip moves to the previous or next keyframe per notch; Settings can make it step by frames or seconds instead (see [Playback and preview](./playback#mouse-wheel)).
3. Save, queue, or merge the clips; the export window shows re-encoding and copying progress.

The switch state is remembered and saved with projects, and queued exports keep the mode chosen when they were added. If any clip boundaries fall outside keyframes, the app lists those clips. Adjust their boundaries before switching back to keyframe cutting.

<Screenshot name="smart-cut" alt="Smart cut: the navigation strip shows every frame" />

## Features

- **Frame-by-frame navigation**: The navigation strip shows every frame, and <kbd>,</kbd> / <kbd>.</kbd> step one frame backward or forward. Marking after pausing playback no longer snaps to a keyframe.
- **Broadcast recordings**: Some H.264 and HEVC open-GOP recordings without IDR frames are supported. The app checks whether video can be copied at the join and re-encodes leading pictures where needed. If a safe join is not possible, the export stops with an explanation.
- **Gradual refresh recordings**: H.264 and MPEG-2 with no complete keyframes, where the picture is rebuilt only by a rolling intra refresh (common in satellite contribution feeds, such as feeds carrying Dolby E), can also be smart cut. The copied part starts at a refresh entry point; the first few seconds differ slightly from the source and match it exactly after one refresh cycle, usually under 5 seconds.
- **Soft pulldown**: MPEG-2 that stores 24 pictures per second and relies on repeat marks to play at 29.97 fps (common on NTSC film DVDs) can also be smart cut. Re-encoded pictures keep the source's repeat marks and display times, so the cadence stays the same around the cut points. Film mixed with interlaced video works too.
- **Bitmap subtitles**: PGS and DVD bitmap subtitles (VobSub) from MP4, MKV and similar sources are kept in MKV output. The subtitle on screen at a cut is kept, and nothing stays on screen past the end of a segment. Smart cut reads back about 30 seconds, so a subtitle that started earlier and is still on screen at the cut isn't restored. Other formats can't hold these subtitles.
- **Export progress**: The export window shows a plan bar with re-encoded (orange) and copied (green) parts, the current phase, and the share that needs no re-encoding.
- **Saving and merging**: Save single clips, use the batch export queue, or merge several clips from one file.

## Supported video

| Codec | Supported |
| --- | --- |
| H.264 | Baseline, Main and High (8-bit) and High 4:2:2 (8/10-bit), including interlaced |
| HEVC | Main, Main 10 and 4:2:2 |
| MPEG-2 | Main, Simple and 4:2:2, including open GOP, interlaced and soft pulldown |
| AV1 | Main (not in TS/M2TS) |
| VP9 | Profile 0/2 (not in TS/M2TS) |

Re-encoded pictures keep HDR10, HLG and single-layer Dolby Vision Profile 5/8.1/8.4.

Supported HEVC sources also retain HDR10+ and HDR Vivid dynamic metadata for each picture, including re-encoded boundaries and the copied middle. This applies to MP4/MKV and TS/M2TS, using the output formats below. If the dynamic metadata cannot be safely preserved, the export stops with an explanation.

## Output formats

- The output keeps the source format by default and can be changed to MP4 or MKV in Export settings, and MP4, MKV and similar sources also to TS; see [Output format](./editing#output-format).
- **TS checks**: Directly copied parts of TS/M2TS output retain source transport packets, so continuity counter gaps, TEI, PCR/PTS jumps and similar source problems may still appear in the output. Use [TS Quick Check](./ts-tools) to inspect them. Multi-program TS outputs only the program being previewed.
- **DVD and Blu-ray titles**: Output uses the container chosen in the export options (DVD: VOB, MKV or MP4; Blu-ray: M2TS, MKV or MP4) and is written by the muxer. See [DVD and Blu-ray](./discs#smart-cut).

## Limitations

The switch is disabled for unsupported sources, and hovering over it explains why (for example 4:4:4). Soft pulldown in other codecs such as H.264 is not supported; the export stops with an explanation. Each re-encoded part is limited to 60 seconds; if no joinable keyframe can be found, the export stops with a clear error before writing. Re-encoded pictures differ slightly from the original. The runtime bundled with official releases includes the required encoders.
