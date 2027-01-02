# Editing and exporting

## Main editor

1. Open a TS (including `.tp` and `.trp` recordings), M2TS, MP4, MOV, MKV or WebM file, or drag it into the main window.
2. Navigate or zoom the timeline, add a clip, and mark its start and end points. Press <kbd>+</kbd> (or the <kbd>=</kbd> key without Shift) to add a clip and <kbd>I</kbd> / <kbd>O</kbd> to mark its start and end. When the current frame is at or after the end of the current clip, <kbd>I</kbd> starts a new clip, so pressing <kbd>I</kbd> and <kbd>O</kbd> in turn cuts several clips. Press <kbd>Shift</kbd>+<kbd>I</kbd> or <kbd>Shift</kbd>+<kbd>O</kbd> to jump to the start or end of the current clip, which helps when comparing and fine-tuning cut points.
3. Check the clips to export and click the export button at the bottom right; see [Choosing clips to export](#choosing-clips-to-export). You can [preview the result](#previewing-the-result) first. To work with several videos, see [Working with several videos](#working-with-several-videos).
4. Use the File menu to save a `.tscut` project and reopen it later to restore clips and queued exports. A growing source is accepted when verification of its saved portion succeeds.

<Screenshot name="editor" alt="Main editor" />

Files with multiple programs, video tracks, or embedded subtitles show selectors above the preview. Subtitles are off by default and loaded in the background when selected; they can be changed or switched off at any time. After confirmation, switching the program or video track clears current clips and undo history; queued tasks retain their original program and track choices.

For multi-program TS, “Export current program only” keeps all tracks in the selected program and applies to saving, merging, and newly queued tasks.

::: info TS exports in keyframe mode
An ordinary single-clip TS/M2TS export copies the original bytes when all programs and tracks are retained, program tables are not patched, no audio delay is applied and the [extra processing](#start-at-time-zero-and-remove-null-packets) is off. Merged and remuxed exports adjust some structures or timestamps and are not byte-for-byte copies.
:::

## Output format

Choose the **Output container** in **Export settings** below the clip list. It is the same as the source by default and can be changed to MP4, MKV or TS without re-encoding video or audio, except near smart cut points:

| Source | Default output | Can be changed to |
| --- | --- | --- |
| TS, M2TS | Same as source, with the same packet size | MP4, MKV |
| TP, TRP | Same as source | TS, MP4, MKV |
| MP4 | MP4 | MKV, TS |
| MKV | MKV | MP4, TS |
| MOV, M4V, WebM | Same as source | MP4, MKV, TS |
| DVD | VOB | MP4, MKV |
| Blu-ray | M2TS | MP4, MKV |

- Formats that cannot hold the current video are not listed; a ProRes MOV, for example, does not offer MP4 or TS.
- Tracks the chosen format cannot hold are marked with the reason and left out, such as DVB subtitles in MP4. Changing back restores your earlier choice.
- When MOV or WebM cannot hold every track of the source but MP4 or MKV can, the latter is the default; a MOV with cover art, for example, defaults to MP4.
- Every export uses the chosen format: single clips, merged, separate and by-name exports, remove mode and the export queue. It applies to the current file only and is saved with the project and the export queue; older versions cannot open a project that contains it.

::: warning Changing TS to MP4 or MKV
The output no longer carries TS error marks such as TEI and continuity counters. Damaged data is not repaired, and [TS Quick Check](./ts-tools) can no longer find it. Export TS to keep the original state.
:::

When the container of a TS source changes, the clip is written straight into the new file with no intermediate file. If the clip starts without program tables, tables found near the cut are used automatically to identify the tracks. [Start at time zero and remove null packets](#start-at-time-zero-and-remove-null-packets) applies to TS output only.

When M2TS is changed to MKV, a PGS subtitle already on screen at the start of a clip is restored by reading back about 30 seconds at most; one that appeared earlier and was not updated since cannot be restored. Subtitles are cleared at the end of each clip and do not carry over into the next.

### Changing MP4, MKV and similar sources to TS

The output is TS with 188-byte packets, from keyframe cuts and smart cuts alike, with no intermediate file:

- **Kept**: Dolby Vision, HDR Vivid and other HDR information, DVB subtitles and teletext. The file title becomes the program name.
- **Tracks left out**: text and PGS subtitles, cover art, attachments, and audio such as FLAC and PCM. Export settings mark them.
- **Information not kept**: chapters, track names and default/forced flags.
- **Video for which TS is not offered**: AV1, VP9, VC-1, ProRes, and Dolby Vision with its enhancement layer in a separate track.

These sources cannot be exported as M2TS, and disc titles cannot be exported as plain TS.

## Track language

In Export settings, the list to the right of each audio and subtitle track chooses the language written to the output, for example to relabel two tracks both marked Chinese as Mandarin and Cantonese:

- **Keep original** (default) leaves the source language unchanged.
- **Other languages**: if a language isn't in the list, choose **Custom…**, type its three-letter code (such as `fil`) and press Enter.
- **No re-encoding**: TS output only has its program tables rewritten, and MP4, MKV and other formats get the track language tag. Audio and subtitle data is copied as it is.
- **Subtitles without the list**: one DVB subtitle or teletext track can hold several languages on separate pages; such a track stays as it is. Subtitles of Blu-ray discs exported as M2TS can't be set either; export as MKV instead.

This applies to keyframe cuts, smart cuts and the export queue. It is saved with the project and the queue, and returns to the default when you open another file. It isn't available for DVD output as VOB, which doesn't store languages. New tracks from [Dolby E transcoding](#dolby-e-transcoding) or [5.1 merging](#merge-three-stereo-tracks-into-5-1) take the language chosen in their own settings.

## TS export settings

With a TS/M2TS file open, the area below the clip list shows how many tracks will be exported. Click **Export settings** to adjust the options below. They are saved with the project and the export queue, and apply to both keyframe cuts and smart cuts.

### Choose output tracks

Untick tracks you don't need (the current video track can't be removed). Removed tracks are dropped from the output along with their entries in the program tables; all other packets are copied as they are. A dot on the **Export settings** button shows that tracks were removed, the output container was changed or a track language was set.

### Detect silent tracks

**Detect silent tracks** finds audio tracks without sound, such as empty placeholder language tracks. It decodes 12 evenly spaced 1.5-second samples across the file and unticks tracks whose peak stays below −60 dBFS; you can tick them again if needed. Dolby E tracks are checked per program group and unticked only when every group is silent. Detection runs only when you click it, so it adds no overhead otherwise. A track that has sound in only one part of the file may be misjudged. The same option is available in the export settings of other sources.

### Dolby E transcoding

Broadcast contribution feeds often carry Dolby E, which ordinary players can't play. When a file contains Dolby E, a **Dolby E…** button appears next to the audio selector above the preview, where you choose what happens on export:

- **Leave the Dolby E track unchanged**: the track is copied as it is.
- **Transcode to regular audio tracks**: Dolby E packs several program groups into one track (for example a 5.1 main mix and a stereo mix); each group becomes its own track. Each group can produce one or more tracks, each with its own codec (AC3, E-AC3, AAC, FLAC or PCM), channel layout (original, or a stereo or mono downmix), bitrate and language.
- **Also keep the original Dolby E track**: when unticked, the transcoded tracks replace the original. The original takes about 2.3 Mbps, and some players play it as PCM noise.

MP4 and MKV exports include FLAC tracks in the file. TS can't hold FLAC, so TS exports save it as a separate `.flac` file named after the output file. PCM is written to TS as SMPTE 302M (24-bit) at a high bitrate. If the Dolby E configuration changes mid-file, missing program groups are filled with silence. During preview you can also pick a Dolby E program group in the audio selector and listen to it directly.

### Merge three stereo tracks into 5.1

Some broadcast feeds, such as sports world feeds, carry one discrete 5.1 mix as three stereo tracks (L/R, C/LFE, Ls/Rs). When the current program has three or more stereo tracks with the same sample rate, a **Merge 5.1…** button appears next to the audio selector:

1. Pick a track for each of the three slots, swapping left and right if needed.
2. The stream doesn't say how the tracks map to channels, so click **Analyze** to sample-decode them. It finds LFE tracks that contain only low frequencies, silent, duplicated or mono tracks, and suggests a mapping or warns that the tracks don't look like a split 5.1.
3. Choose the codec (AC3, E-AC3, AAC, FLAC or PCM) and language, and whether to replace or keep the original tracks.

Once set, the audio selector gains a "Merged 5.1 (downmix preview)" entry: playback and the waveform use the merged result downmixed to stereo, so you can listen before exporting. The tracks are aligned by timestamp, and parts that start late or are missing are filled with silence. Newly opened files are not merged by default.

### Start at time zero and remove null packets

**Tools → Settings → Export** has two extra processing options for TS output, both off by default. They apply to TS/M2TS output from keyframe cuts and smart cuts, including M2TS exported from Blu-ray discs:

- **Start at time zero**: shifts the PCR, PTS and DTS of the output so the file starts at zero, which avoids wrong durations in some older players that use the first timestamp. Audio and video are not re-encoded and tracks keep their relative timing; programs with different clocks each start at zero, and the arrival timestamps in M2TS headers are unchanged.
- **Remove null packets**: drops the PID 0x1FFF stuffing packets. The file gets smaller and the bitrate becomes variable instead of constant, which devices or workflows that rely on a constant bitrate may not accept.

With either option on, the output is no longer byte-identical to the source, the export is no longer labelled a "TS byte copy", and the TS check during export covers the processed data.

### Add missing program tables automatically

Program tables (PAT/PMT) describe the tracks in a TS file, and some players cannot open a clip that has none near its start. TS/M2TS exports add the tables found near the cut to the start by default. Audio and video data stay unchanged, and the export record shows "Program tables added".

To decide each time, turn off **Add missing program tables automatically** in **Tools → Settings → Export**; you are then asked when tables are missing. You are always asked when tables for every program cannot be found.

### Export types

Export records and the result window label each export by what was actually done: output that is only copied is a "TS byte copy", and a single-clip export with any change is a "TS packet export", with tags listing changes such as current program only, program tables added, selected tracks, track language set, audio delay, Dolby E transcoding, merged 5.1, start time zeroed and null packets removed.

## Choosing clips to export

The check box on each clip card decides whether the clip is exported; new clips are checked. Clicking a card only switches the clip you are editing and does not change the check boxes. Unchecked clips are dimmed in the list and drawn as a thin line on the timeline.

- **Select All** and **Select None** below the list check or uncheck every clip.
- Hold <kbd>Ctrl</kbd> (<kbd>⌘</kbd> on macOS) and click a card to toggle its check box. Hold <kbd>Shift</kbd> and click to give every clip from the last clicked card to this one the same state.

The export button at the bottom right exports every checked clip and says what it will do, such as “Merge 4 clips”. When only one of several clips is checked it shows the number, such as “Save Clip #2”. <kbd>Ctrl</kbd>+<kbd>S</kbd> (<kbd>⌘S</kbd> on macOS) and the first item of the Export menu do the same as this button.

To export a single clip without changing the check boxes, use any of these:

- Click the **save icon** at the bottom right of its card.
- Right-click the card and choose **Export Only This Clip…**.
- Click the card and press <kbd>Ctrl</kbd>+<kbd>E</kbd> (<kbd>⌘E</kbd> on macOS).

Projects saved by an older version with no more than one clip selected open with every clip checked; projects with several selected clips keep their selection.

## Exporting several clips

When several clips are checked, click the arrow beside the export button to choose how they are written. The choice is remembered across launches:

- **Merge into one file** joins the clips in source order.
- **One file per clip** writes each clip to its own file, named with the template under [Output filenames](#output-filenames).
- **By name** merges clips that share a name into one file named after them. Clips without a name are still written to one file each.

The Export menu has all three as well.

Exporting by name can turn a full evening's recording into one file per episode in a single run:

1. Mark each part of an episode you want to keep as a clip, leaving out the ads.
2. Click the **pencil icon** on the clip cards and give all clips of one episode the same name, such as “Episode 3”. Names must match exactly, including upper and lower case.
3. Make sure the clips to export are checked, choose **By name** and click the export button. Check the number of files and the output folder in the confirmation, then start the export.

Clips with the same name are joined in source order, whatever their order in the list. Files exported separately or by name are written to the source file's folder, or to the account's output folder in remote editing. If a file with the same name exists, `_2`, `_3` and so on is added instead of overwriting it. Remove mode always writes one file, so this choice is not available there.

## Working with several videos

The Export menu offers three ways. Choose by the result you want:

- **Export queue**: exports many files in one go. Under **Add to Export Queue**, choose the current clip, the checked clips as one file each, or the checked clips merged into one file, then open the next video and add more. **Open Export Queue** shows the items in their own window, where you can reorder them, change names and folders, and export all or only the selected ones.
- **Video Joiner**: joins different videos into one file. Choose **Add to Video Joiner**, then **Open Video Joiner** to set the order and export.
- **Transcoder**: re-encodes to another format or a smaller size; see [Transcoder](./transcoder).

Each item keeps the cut points and export settings it was added with, even if you open another video or change settings later. Items that fail stay in the queue with the reason and can be exported again.

Video Joiner follows the tracks of the first file and matches the audio and subtitles of the others to them. When that isn't possible, click **Choose tracks** next to the message to pick them yourself. A track that one of the files lacks can be left out.

::: info Older versions
Projects with merged items in the export queue need version 0.16.0 or later.
:::

## Previewing the result

Before exporting, you can watch exactly what will be exported from start to finish, to check the cut points and how the parts connect, without writing a file.

Click **Preview** next to the export button. The picture stops at the first exported frame; click play or press <kbd>Space</kbd> to watch it through, with everything else skipped. The content matches the export button: the checked clips in time order when merging, one file after another when exporting separately or by name, and what is left after the cuts in remove mode. In narrow windows the button is an icon next to the mark buttons.

<Screenshot name="result-preview" alt="Previewing the result: parts that are not exported are greyed out on the timeline and joints are numbered" />

The timeline greys out the parts that are not exported and numbers each joint, the place where two parts meet. The large time is the position in the result; the matching source time is shown on the right.

- Click a joint's number, or use **Prev Joint** and **Next Joint** (<kbd>←</kbd> and <kbd>→</kbd>), to go to 3 seconds before it.
- Turn on **Joints Only** to play just the 3 seconds before and after each joint, for example to check that ads were removed cleanly.
- Pause near a joint and click **Adjust Cut** to leave the preview and return to that cut: the end of the previous part when paused before the joint, the start of the next part when paused after it.
- Click **Exit Preview** or press <kbd>Esc</kbd> to return. Clips cannot be marked or changed during the preview, and it ends by itself when the content to export changes.

::: tip The preview plays the source picture
It shows where the cuts are, but not the quality of frames re-encoded by smart cut. Joins across files in Video Joiner cannot be previewed yet.
:::

## Disk space check

Before an export starts, the size of each output is estimated and compared with the free space on the destination disk. This covers saving a clip, exporting clips separately, merging, remove-mode export and the export queue. Keyframe cuts are measured exactly from the source byte range; smart cuts, remuxes and disc titles are estimated with a margin; Dolby E transcoding and merged 5.1 add the size of the new audio tracks. Queue items writing to the same disk are added up.

A dialog appears only when space is clearly short. It lists each disk's required and available space, defaults to cancelling, and offers **Export Anyway**. When space is enough, or cannot be read (for example a network drive that does not answer), the export starts right away. If the disk still fills up during an export, a clear "destination disk is full" message is shown and the half-written file is removed; in the queue, the remaining items for that disk are marked as failed and items on other disks continue.

## Export results

If reading the subtitles before a clip takes a while during export, the progress bar pauses and "Reading earlier subtitles…" appears in place of the speed until it finishes.

After saving a clip, merging clips or exporting in remove mode, a result window shows the output location, size, elapsed time and average speed, the clip content, the smart cut re-encoding share and the TS check result, with buttons to open the file, show it in its folder or copy a summary.

- Failed exports show the error in the same window; cancelled exports show nothing and remove the unfinished file.
- After choosing “Don't show again” or turning the option off in Settings, successful exports no longer open the window, while failures still do.
- After the export queue or an export written separately or by name, a summary window instead shows how many files succeeded, failed or were not run, the total size and time, and each file's size, time, export type and TS check result, or the reason it failed. Failures and files with TS check problems are listed first; select one and choose **View Record**, or double-click it, to open its export record. The same setting applies: a batch where everything succeeded no longer opens the summary, while a batch with failures still does.

## Clip labels

Click the **pencil icon** on a clip card to edit its name, notes, and color. Changes support undo/redo. Timeline bars use the assigned color, with names and notes in the hover tooltip. Queued clips keep the labels and boundaries they had when added.

## Cut point transfer

**File → Export cut points…** saves the current clip list as a `.tscutpoints` file, with names, notes, colors, boundaries and the keep/remove mode. After opening media, **File → Import cut points…** applies the marks. To save the full workspace, including export queue items and output settings, use a project file.

- **Exact restoration**: when the media content and video track match the file and the offset is zero, the saved PTS, byte positions and cut mode are restored, even for renamed or moved copies. If the saved smart cut mode is not available for the media, exact restoration is not offered and the dialog explains why.
- **Transfer by time**: for another recording, or with an offset, boundaries are located again in the target's current cut mode, in the background and with cancel. A positive offset moves points later and a negative one earlier: if the same picture is at `10:00.000` in the source and `10:02.400` in the target, enter `2.400` seconds. Or position the target at the picture of the first cut point and choose **Align first point to current picture**.

The dialog shows a reference thumbnail and each clip's target times. Out-of-range clips are skipped in full rather than shortened. Transferred clips are marked for boundary review; keyframe cuts follow the target's keyframe spacing, and a clip shorter than that spacing is extended to the next keyframe. Missing sections or timing drift between recordings need individual adjustments.

Clear **Replace the current clips** to append to the list. When the cut mode or keep/remove mode cannot be mixed, select Replace. A completed import can be undone in one step, including the cut mode and keep/remove mode it changed; export queue items are kept.

## Output filenames

In **Tools → Settings → Export**, set the filename template used by single-clip saves, individual batch exports, and newly queued clips. The default is `{source}_({start}-{end})`; merged outputs are named separately, and exporting by name names each merged file after its clips.

| Placeholder | Value |
| --- | --- |
| `{source}` | Source filename without extension |
| `{name}` | Clip name, or `clip001` when empty (using that clip's index) |
| `{index}` | Current position in the clip list, padded to 3 digits |
| `{start}`, `{end}` | Start/end time, such as `00.00.10.000`; an unset end uses the video duration |

For example, `{source}_{index}_{name}` produces `Recording_001_Opening.ts`. The extension of the selected format is added automatically. Unsafe filename characters are replaced; batch exports append `_2`, `_3`, etc. to avoid duplicate names and existing files. The template applies to future exports; queued output paths stay as chosen.
