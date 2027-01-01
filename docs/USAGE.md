# User guide

**English** | [简体中文](USAGE_CN.md) · [Back to README](../README.md) · [Command-line tool](CLI.md)

## Main editor

1. Open a TS, M2TS, TP, MP4 or MKV file, or drag it into the main window.
2. Navigate or zoom the timeline, add a clip, and mark its start and end points. Press **+** to add a clip and **I** / **O** to mark its start and end; when the current frame is at or after the end of the current clip, **I** starts a new clip, so pressing **I** and **O** in turn cuts several clips. Press **Shift+I** / **Shift+O** to go to the start or end frame of the current clip, which makes it easy to compare and fine-tune the cut points.
3. Click the export button at the bottom right to export the checked clips, or add the current clip to the export queue.
4. Use the File menu to save a `.tscut` project and reopen it later to restore clips and queued exports. A growing source is accepted when verification of its saved portion succeeds.

The Export menu gathers exporting the checked clips, the export queue, Video Joiner and export settings. When working with several videos, choose by the result you want:

- **Export queue**: exports several files in one go. Each item becomes its own file: a single clip, or several clips of one video merged together. Choose how to add clips under **Add to Export Queue**. You can then open other videos and add more. **Open Export Queue** shows the items in their own window, where you can change their order, file names and folders, remove items, and export all of them or only the selected ones. Items that fail stay in the queue with the reason, so you can export them again. The status bar shows the number of items; click it to open the window.
  - **Current Clip**: adds only the clip you are editing and asks where to save it.
  - **Checked Clips, One File Each**: adds one item per clip. Files go to the same folder as exporting one file per clip and are named with your filename template. A number is added when a file or a queued item already has that name, so you are not asked for each one.
  - **Checked Clips, Merged into One File**: adds these clips as one item and asks where to save it. Parts that overlap or follow each other directly are written once, and the file is the same as with **Merge Checked Clips**.
- **Video Joiner**: joins different videos into one file. Choose **Add to Video Joiner**, then **Open Video Joiner** to arrange the order and export. The window is also available from **Tools → Merge and Mux**.
- **Transcoder**: re-encodes to another format or a smaller size. Choose how to add clips under **Add to Transcoder**, then **Open Transcoder** to adjust the settings and start. See [Transcoder](#transcoder).

Each item keeps the cut points and export settings it was added with, so opening another video or changing settings later does not affect it. A project with merged items needs a version that supports them (project version 10); other projects are unaffected.

To merge clips from the current video just once, no queue is needed: use **Merge Checked Clips**.

The check box on each clip card decides whether the clip is exported; new clips are checked. Clicking a card only makes it the current clip, the one whose start and end you edit, and does not change the check boxes. **Select All** and **Select None** below the list check or uncheck every clip. Ctrl-click (⌘-click on macOS) a card to toggle its box, and Shift-click to give every clip from the last clicked card to this one the same state. Unchecked clips are dimmed in the list and drawn as a thin line on the timeline.

The export button at the bottom right exports every checked clip and shows how many there are. When several clips are checked, the arrow beside it chooses how, and the choice is remembered:

- **Merge into one file** joins the clips in source order.
- **One file per clip** writes each clip to its own file.
- **By name** merges clips that share a name into one file named after them, in source order, and writes each unnamed clip to its own file. To export a full evening's recording one episode per file, give each episode's clips the same name (such as “Episode 3”) and export once.

The last two write to the same output folder and add a number when a file with the same name already exists. The Export menu has all three as well. When only one clip is checked, the button shows its number, such as **Save Clip #2**. To export a single clip without changing the check boxes, click the save icon at the bottom right of its card, or right-click the card and choose **Export Only This Clip…**; you can also click the card and press **Ctrl+E** (**⌘E** on macOS). The first item of the Export menu and **Ctrl+S** (**⌘S** on macOS) do the same as the export button. Projects saved by an older version with no more than one clip selected open with every clip checked.

Recently opened videos, discs and projects can be reopened from File → Open Recent, which keeps up to 10 items; press a number key to pick one of the first nine. An item is recorded only after it opens successfully, and saving a project also records it; opening a project records the project itself. Reopening a disc preselects the title chosen last time. Files that cannot be found are marked, and opening one asks whether to remove it; nothing is removed automatically, so files on a disconnected drive stay listed. Recording can be turned off (which also clears the list) or the list cleared on the General page of Tools → Settings. With no file open, the black preview area shows where to drop files and the open shortcut.

Files with multiple programs, video tracks, or embedded subtitles show selectors above the preview. Subtitles are off by default and loaded in the background when selected; they can be changed or switched off at any time. After confirmation, switching the program or video track clears current clips and undo history; queued tasks retain their original program and track choices.

For multi-program TS, “Export current program only” keeps all tracks in the selected program and applies to saving, merging, and newly queued tasks. Projects using newer editing features require a compatible app version.

In keyframe mode, an ordinary single-clip TS/M2TS export copies the original bytes when all programs and tracks are retained, program tables are not patched, no audio delay is set and all extra processing options below are off. Merged and remuxed exports adjust some structures or timestamps and are not byte-for-byte copies. When open-GOP H.264 or HEVC video is merged, the picture numbers in the video headers of the later clips are also rewritten so that players do not drop pictures at the join. The pictures are not re-encoded, and errors already in the source (such as TEI and continuity counter gaps) stay as they are. When merged TS clips are written to MKV or MP4, later clips move up so that the pictures at the join have no gap. In TS output, a later clip starts only after the audio and clocks of the previous one have ended, so the join may pause briefly.

For TS/M2TS files, Export settings below the clip list lets you uncheck tracks you don't need (the current video can't be unchecked). Unchecked tracks are removed from the output and dropped from the program tables; all other packets are copied unchanged. The selection is saved with the project and the export queue, and applies to keyframe cuts and Smart cut.

Export settings keep the source format by default: TS/M2TS stays TS with the same packet size (TP and TRP recordings keep their extension and can be changed to TS), MP4, MOV, M4V, MKV and WebM keep their format, AVI and FLV are written as MKV, DVD as VOB and Blu-ray as M2TS. When MOV or WebM cannot hold every track of the source but MP4 or MKV can, the latter is the default; a MOV with cover art, for example, defaults to MP4. These sources can also be changed to MP4 or MKV, and files other than disc titles to TS as well; MOV, M4V and WebM are offered only when the source has that format. TS/M2TS can also be changed to MP4 or MKV. Video and audio are not re-encoded, except near smart cut points, and the clip is written straight into the new container with no intermediate file. When M2TS with PGS bitmap subtitles is changed to MKV, the subtitle already on screen at the start of each clip is restored (looking back about 30 seconds at most), and one clip's subtitle does not carry over into the next; M2TS output keeps the subtitle packets as they are. If reading the subtitles before a clip takes a while during export, the progress bar pauses and "Reading earlier subtitles…" appears in place of the speed. Saving, separate export, export by name, merging, remove mode and the export queue all use the chosen format. Tracks the format cannot hold are marked and left out, such as DVB subtitles in MP4; changing back restores your earlier choice. The format applies to the current file only, and opening another file returns to the source format. It is saved with the project and with queued items; a project that contains it needs an app version that supports it.

AVI sources are cut without re-encoding and can be written as MKV, MP4 or TS; AVI output is not offered. H.264, HEVC and MPEG-2 in AVI can use smart cut, while other codecs such as DivX and Xvid are cut at keyframes. In the Joiner, AVI sources are always joined at keyframes. Some older codecs, such as WMV 8 and DV, have no suitable output format and can only be previewed.

FLV sources are cut without re-encoding as well and can be written as MKV, MP4 or TS; FLV output is not offered. H.264, HEVC and AV1 in FLV can use smart cut, and AV1 cannot be written as TS. In the Joiner, FLV sources are always joined at keyframes. Old videos encoded as Sorenson H.263 or VP6 can only be previewed. When a live recording was interrupted and its timestamps start over partway through, the main window shows a notice after opening it, and the file cannot be exported: repair the timestamps first, for example with the FLV repair feature of your recording software. A pause in the recording that leaves a gap in time does not prevent cutting; a clip that spans the gap keeps it. If the stream switched resolution or other settings partway, a clip cannot span that point; end it before the change. Pictures after the change may not display correctly.

When an MP4, MKV or similar source is changed to TS, the output is TS with 188-byte packets. Video and audio are not re-encoded, except near smart cut points, and there is no intermediate file. TS cannot store chapters, track names or default/forced flags, and the title becomes the program name. DVB subtitles and teletext are kept. Text and PGS subtitles, cover art, attachments and audio that TS cannot hold, such as FLAC and PCM, are marked and left out. Dolby Vision, HDR Vivid and other HDR information is kept. TS is not offered when the video is AV1, VP9, VC-1 or ProRes. The extra TS output options in Settings, such as Start at time zero, apply to this output too.

After a container change, the output no longer carries TS error marks such as TEI and continuity counters. Damaged data is not repaired, and TS Quick Check can no longer find it. Export TS to keep the original state. With checking during export turned on, the cut TS data is checked while it is written to the new container and the error counts are kept in the export record; positions do not match the output file, so per-item details are not available. The extra TS output options, such as Start at time zero, apply to TS output only.

Export settings has a language list to the right of each audio and subtitle track, for example to relabel two tracks both marked Chinese as Mandarin and Cantonese. For a language not in the list, choose Custom…, type its three-letter code (such as `fil`) and press Enter. The default, Keep original, leaves the source language unchanged. TS/M2TS output only has its program tables rewritten and the audio and subtitle data is copied unchanged; MP4, MKV and other formats get the track language tag. Nothing is re-encoded for this. One DVB subtitle or teletext track can hold several languages on separate pages; such a track stays as it is and has no list. It applies to keyframe cuts and Smart cut, is saved with the project and the export queue, and returns to the default when another file is opened. It is not available for DVD output as VOB, because a VOB file does not store languages; for Blu-ray output as M2TS, subtitles have no language list. New tracks from Dolby E transcoding or 5.1 merging take the language chosen in their own settings. Media Muxer, TS Stream Editor and those two settings use the same language list, including custom codes. Clips added to the Joiner do not carry this setting.

Detect silent tracks in Export settings finds audio tracks without sound, such as empty placeholder language tracks. It decodes 12 samples of 1.5 seconds spread over the file; tracks peaking below −60 dBFS are marked silent and unchecked, and you can check them again. Dolby E tracks are decoded as Dolby E and list the peak of each channel group; they are unchecked only when every group is silent. Detection only runs when you click the button, so it adds no cost otherwise. A track with sound in only one part of the file may be misjudged. The same button is available in MP4/MKV export settings.

Broadcast contribution feeds often carry Dolby E, which ordinary players cannot play. When a file contains Dolby E, Dolby E… appears next to the audio list above the preview, where you choose what happens on export: leave the track unchanged, or transcode it to regular audio tracks. Dolby E packs several program groups into one track (for example a 5.1 main mix and a stereo mix), and each group becomes its own track; each group can produce one or more tracks, each with its own codec (AC3, E-AC3, AAC, FLAC or PCM), channel layout (original, or a stereo or mono downmix), bitrate and language. Unless “Also keep the original Dolby E track” is ticked, the transcoded tracks replace the original; the original takes about 2.3 Mbps, and some players play it as PCM noise. FLAC cannot be stored in TS: MP4 and MKV exports include it in the file, while TS exports save it as a separate `.flac` file named after the output file; PCM is written to TS as SMPTE 302M (24-bit) at a high bitrate. If the Dolby E configuration changes mid-file, missing program groups are filled with silence. The setting is saved with the project and the export queue.

Some broadcast feeds, such as sports host feeds, split one discrete 5.1 mix into three stereo tracks (L/R, C/LFE, Ls/Rs). When the current program has three or more stereo tracks with the same sample rate, Merge 5.1… appears next to the audio list: choose the track for each of the three slots (optionally swapping left and right), and on export they are merged into one 5.1 track encoded as AC3, E-AC3, AAC, FLAC or PCM, replacing or keeping the original tracks. The stream does not describe this mapping, so Analyze decodes samples of each track, finds the low-frequency-only LFE channel and silent, duplicate or mono tracks, and suggests a mapping or warns that the tracks do not look like a split 5.1 mix. Tracks are aligned by timestamp; parts that start later or have missing frames are filled with silence. Once set, the audio list gains a “Merged 5.1 (downmix preview)” entry that plays and draws the waveform of the merged result downmixed to stereo, so you can listen before exporting. The setting is saved with the project and the export queue; newly opened files are not merged.

Program tables (PAT/PMT) describe the tracks in a file. Some players look for them only in the first few MB and cannot open the file otherwise, and in high-bitrate recordings such as 4K they can be several MB apart. When a TS/M2TS clip has no complete program tables near its start, the tables found near the cut are therefore added to the start of the output by default. Audio and video data stay unchanged, and the export type shows the “Program tables added” tag. A single-clip export in keyframe mode is still a byte-for-byte copy when tables appear within about the first 2.5 MB. Beyond that, if a set of tables sits right before the keyframe, the copy starts from those tables instead and remains byte-for-byte. Smart cut, merged clips and other exports that adjust data anyway get them when they are more than about 1 MB away. To turn this off, clear **Add missing program tables automatically** in Settings → Export; nothing is then added automatically, and you are asked when tables are missing.

When tables for every program cannot be found near the cut, you still choose what to do. If the current program's map is recoverable, **Export current program only** rebuilds its tables; other programs are not retained, and audio/video are not re-encoded. **Export as-is** keeps the existing tables and may leave tracks unrecognized. When the output is MP4 or MKV, tables found nearby are used automatically to identify the tracks, without a prompt.

Smart cuts, container changes, joins, and muxing first write a temporary file whose name starts with `.tscutter-` in the destination folder. It is removed or renamed when the export finishes, fails, or is canceled. If the app crashes or is forcibly closed, the leftover file is removed the next time you start the app or export again.

Export records and the result window label each export by what was actually done: only an untouched copy is called “TS byte copy”; a single clip with any change is called “TS packet export”, with tags for current program only, program tables added, tracks selected, track language set, audio delay, Dolby E transcoding, 5.1 merging, picture numbering continued, start keyframe rewritten, start time zeroed, null packets removed, and pure stuffing packets removed.

The extra TS output options in Settings → Export are off by default. **Start at time zero** shifts PCR, PTS and DTS while preserving their relative timing. This helps older players that use the first timestamp as the start calculate the duration correctly. The shift keeps audio and video in sync without re-encoding. Programs with separate clocks each start at zero, and M2TS arrival timestamps are preserved. **Remove null packets** drops packets on PID `0x1FFF`. Both options apply to TS and M2TS output from keyframe cuts, smart cuts, and Blu-ray exports.

**Remove pure stuffing packets** applies to ordinary 188-byte TS. It can be used independently of Remove null packets. It drops whole packets that contain only adaptation-field padding on non-null PIDs, while preserving payload, PCR and other adaptation-field information. Removing packets can reduce file size and change the bitrate. The export-time TS check uses the bytes actually written.

After saving a clip, merging clips or exporting in remove mode, a result window shows the output location, size, elapsed time and average speed, the clip content, the Smart cut re-encoding share and the TS check result, with buttons to open the file, show it in its folder or copy a summary. Failed exports show the error in the same window; cancelled exports show nothing and remove the unfinished file. After choosing “Don't show again” or turning the option off in Settings, successful exports no longer open the window, while failures still do. After the export queue, or exporting one file per clip or by name, a summary window instead shows how many files succeeded, failed or were not run, the total size and time, and one line per file with its size, time, export type and TS check result, or the reason it failed. Failures and files with TS check problems are listed first; select one and choose View Record, or double-click it, to open it in Export records. The same setting applies: a batch where everything succeeded no longer opens the summary, while a batch with failures still does.

## Cut point transfer

Use **File → Export cut points…** to save the current clip list as a `.tscutpoints` file, including names, notes, colors, boundaries and keep/remove mode. Open media and use **File → Import cut points…** to apply the marks. Use a project file to save the full workspace, including export queue items and output settings.

When media content and the video track match and the offset is zero, the dialog shows **Exact restoration**. It restores the saved PTS, byte positions and cut mode; renamed or moved copies can also match. Frame-accurate output follows the Smart cut support available for the media.

For another recording, the dialog shows **Transfer by time** and locates boundaries using the target's current cut mode. A positive offset moves points later; a negative offset moves them earlier. If the same picture appears at `10:00.000` in the source and `10:02.400` in the target, enter `2.400` seconds. Alternatively, position the target at the picture corresponding to the first cut point before opening the dialog, then choose **Align first point to current picture**. The dialog shows a reference thumbnail and target times. Out-of-range clips are skipped in full rather than shortened. Transfers to different media or with an offset are marked for boundary review. Keyframe cutting follows the target's keyframe spacing; missing sections or timing drift between recordings need individual adjustments.

Clear **Replace the current clips** to append to the list. When the modes cannot be mixed, select Replace. Boundary lookup runs in the background and can be cancelled. A completed import can be undone once, including changes to cut mode and keep/remove mode. Existing export queue items are kept.

## Remote editing

### Start and sign in

1. On the host, open **Tools → Remote Editing**. Select existing default open and save folders. They can be the same or contain one another.
2. Add usernames and passwords under **User accounts**. Each account can use the default folders or have its own locations.
3. Start the service, copy an access link, and give it to the user along with their account credentials. Users open the link in a browser and sign in. Each account allows one controlling browser at a time. When another browser is already connected, for example a page left open elsewhere or one whose network dropped, **Continue here** disconnects it and moves the workspace to this browser; the other page shows that the workspace is in use elsewhere.

**Allow access from this local network** is enabled by default. Turn it off to accept connections only from this computer. The host's local editor is locked while the service runs. Closing the remote settings window keeps the service running; **Stop remote editing** or confirming that you want to close the host stops all its workspaces.

### Folders, login and workspaces

Under **User accounts**, clear **Use global default** for **Default open folder** or **Default save folder**, choose a location, and save. Accounts can only access these two folders and their subfolders, with read and write access throughout. The folders can be the same or contain one another. Administrators control isolation between accounts: accounts sharing a folder can modify its files; use separate, non-overlapping folders when independent access is required.

Open, save and folder dialogs allow switching between the media and output folders. When both locations are the same, only **Workspace folder** is shown. Reopen repaired or exported files to continue editing, and save updates directly to projects in either folder. Manual saves ask before replacing an existing file; automatically generated outputs choose another name or report a conflict instead of silently overwriting. Media exports delete the old output after validation and before writing, so a failed export cannot restore it. Projects, cut points, reports and images are fully written to a temporary file before replacement. Select an existing file in the save dialog to reuse and edit its name; **New folder** in save and folder dialogs creates a subfolder in the current location. Remote workspaces support media files and projects; open disc sources in the desktop app.

Changing a running workspace's media or output folder requires confirmation and discards its unsaved editing state. Only that account's workspace is stopped; its browser can reconnect with the same login. Finish exports or media loading and close workspace dialogs before applying a folder change.

Each account has its own editing process, state and preferences. Disconnecting or signing out retains the workspace. Resetting a password revokes that account's logins and disconnects its browser while retaining the workspace. Stopping a workspace, disabling or deleting its account, stopping the service or exiting the host discards unsaved edits and remote saved-frame templates. Saved projects and exported files remain on disk.

Workspaces start on demand, with a default limit of four retained processes configurable before starting. Empty disconnected workspaces are reclaimed after 30 minutes. Workspaces with loaded media, clips, queued exports or open dialogs are retained until stopped. Stop unused workspaces to free capacity.

The same browser can reconnect from a bookmark while the host stays open, the access address is unchanged and its login remains valid. Stopping and restarting the service also retains login when the default media and output folders and access address are unchanged. Restarting the host requires signing in again.

Default folders, connection settings, accounts and account preferences are saved in `TSCutter.GUI/remote-editing.json` under the application data directory. Passwords are stored as salted hashes. Closing the settings window saves the default folders even before starting the service; use the save button to apply per-account folder changes. Desktop preferences use `config.json`.

### Browser controls

Use **Open** to select media. Mark cuts and save clips as in the desktop app; results default to the account's default save folder, and the save dialog can select either assigned folder. The open and save dialogs list file names, sizes and modified dates; select a column header to sort by it and select it again to reverse the order. Folders stay first, numbers in names sort by value (2 before 10), and the order is kept while the workspace runs. The floating **Controls** panel has **Picture**, **Input** and **Connection** tabs. It opens from the bottom on phones and floats at the bottom-right on desktop. Closing it leaves a small button on the right edge, which can be dragged up or down so it does not cover content; the browser remembers its position. Clicking outside or pressing Escape closes the panel without clicking the editor underneath. Enable sound or show the phone keyboard in **Input**; audio is transmitted only while sound is enabled. Text copied in the editor is written to this device's clipboard; when the browser does not allow that automatically, a prompt appears at the top of the page and **Copy to this device** finishes the copy. Copied images are shown in the prompt, where they can be copied with a right-click or long-press or downloaded; for large images the prompt shows preparation and transfer progress, and the transfer can be cancelled at any time. Pressing Ctrl+V or using the browser's paste menu in an editor input pastes text from this device's clipboard. This also works over plain HTTP on a local network. Shortcuts in the editor accept both Ctrl and ⌘, so they also work on a Mac with the two keys swapped.

**Quality** defaults to **Sharp** and **Resolution** to **Automatic**. Automatic uses the device's pixel density within the quality preset's size limit. If text looks blurred, try Sharp or select a higher resolution explicitly. The 720p, 1080p, 1440p and 4K options set output pixel limits while preserving the workspace aspect ratio; with a fixed resolution, Quality controls encoding quality and bitrate rather than output dimensions. The maximum is 3840 × 2160, or 2160 × 3840 in portrait orientation. **Aspect ratio** defaults to **Follow screen**; choose **16:9** for a widescreen workspace. Interface scaling follows the browser device's display density and page zoom. Lower resolution to reduce encoding load, or lower quality to reduce bandwidth requirements.

Phones start in **Touchpad mode**: slide one finger to move the cursor, tap to left-click, tap with two fingers to right-click, or slide two fingers in parallel to scroll. Hold one finger, then slide to drag. The virtual cursor and desktop mouse cursor reflect text, link and resize shapes; draggable areas show a hold-to-drag hint in the upper-left corner. Pinch to zoom, and use **Fit picture to window** to restore the full picture. Touching the workspace does not open the keyboard automatically; choose **Show keyboard** in **Controls → Input**. Turning off Touchpad mode enables direct touch; sliding one finger pans a zoomed picture.

### Video and network

Video uses WebSocket transport with software-encoded H.264 selected by default, at up to 60 fps. In **Controls → Picture**, select AV1 for screen-optimized AV1 encoding or JPEG for image transmission. The selected video mode must be supported by the host and browser. Actual frame rate and clarity depend on resolution, host performance, browser and network conditions. H.264 adjusts bitrate and capture frequency using playback feedback; congestion does not change the selected video mode or resolution option. In H.264 and AV1 modes, capture pauses while the page is hidden and refreshes when you return.

For recoverable playback or delivery errors, the browser retains the last picture and retries the selected video stream up to three consecutive times. The workspace and edits remain intact. If playback cannot recover, **Controls → Connection** shows the reason. Choose **Retry selected video mode** or select another mode manually.

The service uses HTTP. Allow inbound TCP traffic on the configured web port for other devices to connect. IPv4 is enabled by default. To add IPv6, allow LAN access and select **Enable IPv6 listening**, which is off by default. Both address families use the same port, and the address list includes available IPv6 addresses when enabled. IPv6 URLs need square brackets, for example `http://[2001:db8::1]:5360/`.

### Command line

Use the same `--web-ui` entry point for headless services, including the musl packages. The media and export folders must exist. Use port `0` to assign a port automatically, or specify 1024–65535. Without `--lan`, the service listens only on IPv4 loopback; `--lan` allows IPv4 LAN access, and `--lan --ipv6` enables both IPv4 and IPv6.

For account login, add a user and start with `--accounts`:

```sh
TSCutterGUI --web-user add alice
TSCutterGUI --web-ui 5360 /data/media /data/exports --accounts --lan
```

The add command prompts for a password twice without displaying it. Browsers sign in with the username and password; no pairing code is used. Accounts, folder permissions and separate editing processes work the same as in the desktop service. Accounts inherit the two startup folders unless `--input <directory>` and/or `--output <directory>` are supplied when adding them. Both assigned folders allow opening, saving and replacing files; administrators are responsible for isolating accounts.

Manage accounts from another terminal:

```sh
TSCutterGUI --web-user list
TSCutterGUI --web-user password alice
TSCutterGUI --web-user disable alice
TSCutterGUI --web-user enable alice
TSCutterGUI --web-user delete alice
```

A running `--accounts` service listens for account configuration changes and applies them after a short notification-coalescing delay, without periodically reading the configuration. Resetting a password revokes that user's logins; disabling or deleting an account also stops its workspace. Other users are unaffected. Up to 32 accounts are supported. `--max-workers <1-16>` sets the limit of retained editing processes; the default is four, or the value saved in the remote settings. These processes start on demand and share the host's CPU and memory. Press Ctrl+C to stop the service and its workspaces. If any accounts are in use, the service lists them first and stops only when you press Ctrl+C again within 10 seconds. Stopping ends running exports and discards unsaved edits. SIGTERM, for example from `kill`, systemd or Docker, stops the service without asking.

The commands share the desktop's `remote-editing.json` account configuration. While a desktop service is running, manage its accounts in the desktop settings window. Use `--config <path>` on both account commands and `--web-ui ... --accounts` for an independent configuration. Account commands update the latest file under a lock, preserving concurrently saved user preferences. Manual changes to folder assignments or connection settings require restarting the service. For automation, `add` and `password` accept `--password-stdin` to read one password line from standard input. Passwords are stored only as salted hashes. Use `--web-user --help` or `--web-ui --help` for syntax. In a .NET 11 SDK environment, the same arguments can be passed to `dotnet TSCutterGUI.dll`.

Without `--accounts`, `TSCutterGUI --web-ui <port> <media-folder> <export-folder> [--lan [--ipv6]]` starts a single-user service using the pairing code printed in the terminal. It does not use desktop accounts. Enter `pair` to generate a new code, revoke paired browser access and disconnect the current browser. It stops in the same way as the service with accounts.

### AI assistants (MCP)

With accounts, the service also offers the tools of `tscutter mcp` (see the CLI guide) at `/mcp` on the same address, so an AI assistant on another computer can view frames, write clip point files and projects, and export them in an account's folders. Under **User accounts**, select the account, choose **New token…** and give the token a name to tell it apart; **MCP → Remote Editing Account Tokens…** in the main menu opens the same window. The token is shown once, together with the address and a client configuration example; only its digest is saved, so it cannot be viewed again. One token can be set up in several assistants; create a separate token for an assistant you may want to disconnect on its own. An account can have up to eight tokens. **Revoke** disconnects every client that uses the token; disabling or deleting the account stops all of its tokens. Calls already running or waiting stop as well, and an export stopped this way leaves no partial file; changing the account's folders stops its running calls in the same way. Clients send the token as `Authorization: Bearer <token>`, for example in Claude Code:

```sh
claude mcp add --transport http tscutter http://192.168.1.10:5360/mcp --header "Authorization: Bearer <token>"
```

The tools can only read and write files in the account's two folders. A path outside them is refused without saying whether a file exists there, and clip point files and projects must refer to sources inside the folders too. `list_files` without a folder lists the two folders, so the assistant can find the recordings. Each account runs one tool call at a time and further calls wait, sending progress notifications while they wait; all accounts together run at most as many calls as the workspace process limit. Tool calls run in their own processes, apart from the account's browser workspace, so the browser can be used at the same time. Wrong tokens count towards the same limit as failed logins. The token travels in plain text over HTTP; put the service behind an HTTPS reverse proxy if it can be reached from the internet.

Signed-in users can also manage their own tokens under **MCP → My MCP Tokens…** in the Web UI: the window shows the `/mcp` address as the browser reaches the service, lists the account's tokens, and creates or revokes them. A token created there is shown once and works like one created by the administrator, so it can only use the account's folders. **Let accounts create their own MCP tokens in the Web UI** on the **Connection** tab, on by default, turns this off without affecting existing tokens.

On a headless service, manage tokens with `--web-user`; a running service applies the change like other account changes:

```sh
TSCutterGUI --web-user token-add alice claude-code
TSCutterGUI --web-user token-list alice
TSCutterGUI --web-user token-revoke alice claude-code
TSCutterGUI --web-user mcp-self-service off
```

`mcp-self-service on|off` decides whether accounts can manage their own tokens in the Web UI.

The single-user service with a pairing code has no accounts, so its `/mcp` accepts no token and its Web UI has no **MCP** menu.

## AI assistants on this computer (MCP service)

In **MCP → Local MCP Service…**, **Start service** offers the tools of `tscutter mcp` over HTTP at `http://127.0.0.1:5361/mcp` by default. The service stays on until you stop it or quit TSCutter, and does not start again by itself the next time TSCutter opens. Starting it without an access token creates one; the token is shown once, together with a client configuration example, and only its digest is saved. All clients on this computer share this token. **Regenerate** replaces the token: clients that use the old one are disconnected, and their running or waiting calls stop (an export stopped this way leaves no partial file). The port and **Allow access from the local network** are saved and take effect when the service starts; they cannot be changed while it runs. The window shows the addresses clients connect to, or why the service could not start, for example when the port is in use. Clients send the token as `Authorization: Bearer <token>`, for example in Claude Code:

```sh
claude mcp add --transport http tscutter http://127.0.0.1:5361/mcp --header "Authorization: Bearer <token>"
```

As with `tscutter mcp`, the tools can read and write any file your account can access. Up to four calls run at the same time and further calls wait. A waiting call sends progress notifications that say how many calls are ahead of it, so clients that give up on calls without progress keep waiting. Requests from web pages in a browser are refused, and wrong tokens are limited per address. On the local network the token travels in plain text over HTTP. Closing TSCutter stops the service and any running call; while the service is running, it asks before quitting. For an assistant on the same computer that can start programs, `tscutter mcp` needs neither the app nor a token.

## Remove mode

1. Turn on **Remove** in the toolbar, to the left of **Smart cut**. The setting is remembered across launches.
2. Mark ranges to remove as you would mark clips: the start is the first removed frame and the end is the frame where playback resumes, which is kept. A range without an end is removed up to the end of the file.
3. Click the export button, which shows how many ranges it removes; the rest is joined into one file. Uncheck a range to keep that part of the video.

Ranges to remove are shown in red on the timeline, the frame strip and the clip cards (the resume frame stays unmarked). Clip cards show the removed size (N/A for sources that are remuxed), and the summary shows the number of ranges, the remaining duration and the estimated size, replaced by the actual output size after export.

In keyframe cut mode both ends fall on keyframes, so an open-GOP source may lose a few leading pictures at a removal start. For MKV, MP4 and similar sources and for discs, later video, audio and subtitles then move up so that no gap is left. Smart cut mode removes exact frames.

Clips cannot be saved, exported separately or exported by name in remove mode. **Add to Export Queue** and **Add to Transcoder** can only add the video that remains after removing the checked ranges, as one item. The mode is saved with projects (project version 6, which older versions cannot open).

## Smart cut mode

1. After opening a video, turn on the **Smart cut** switch on the right side of the toolbar.
2. Find frames with the timeline, the navigation strip, or the **,** / **.** keys, then mark the start and end. Scrolling the mouse wheel over the navigation strip moves to the previous or next keyframe per notch; Settings can make it step by frames or seconds instead (see Preview options).
3. Save, queue, or merge the clips; the export window shows re-encoding and copying progress.

The switch state is remembered and saved with projects, and queued exports keep the mode chosen when they were added. If any clip boundaries fall outside keyframes, the app lists those clips. Adjust their boundaries before switching back to keyframe cutting.

## Playback

Click the play button or press **Space** to play from the displayed frame; press again to pause. Right-click the play button and choose **Play Current Clip** to play just that clip and pause at its end. Seeking through the timeline or thumbnails resumes playback if it was running, and stays paused otherwise. DVD and Blu-ray titles can also be played.

Choose an audio track above the preview. The first decodable track is selected by default. Unsupported tracks, such as AV3A, remain visible but disabled; video plays silently if no track can be decoded. Dolby E tracks are listed per program group and can be played directly. The volume button and slider affect preview audio only, not exports.

Double-click the video, click the full-screen button, or choose **View → Full-screen Playback** to enter full screen. **F11** toggles full screen; macOS also supports **Control + Command + F**. Press **Esc** to return to the editor. Controls hide after three seconds of inactivity during playback and reappear when the pointer moves. They stay visible while paused.

In keyframe mode, marking a boundary while paused snaps to a compatible keyframe at or before the displayed frame and shows the aligned frame. Smart cut uses the displayed frame itself.

Playback uses the GPU for color conversion, scaling and HDR mapping when supported, with a CPU fallback. The status bar shows presentation FPS: green means decoding and display keep up without dropping frames, yellow indicates reduced smoothness, and red means the frame rate is below 70% of the source rate. Playback may skip frames to keep up when performance is insufficient.

### Previewing the Result

Click **Preview** next to the export button to go to the first picture that will be exported. Press Play or **Space** to watch it from start to finish, skipping everything else: the checked clips in time order when merging, one file after another when exporting separately or by name, and what is left after the cuts in remove mode. In narrow windows the button is an icon next to the mark buttons.

During the preview the timeline greys out the parts that are not exported and numbers each joint, the place where two parts meet. Click a number to go to 3 seconds before that joint; click a grey part to show the next exported content after it. The large time is the position in the result; the matching source time is shown on the right.

- **Prev Joint** / **Next Joint**: go to 3 seconds before the neighbouring joint, also with **←** / **→**.
- **Joints Only**: play only the 3 seconds before and after each joint, for example to check that ads were removed cleanly.
- **Adjust Cut**: available when paused near a joint. Leaves the preview and returns to that cut: the end of the previous part when paused before the joint, the start of the next part when paused after it.

Clips cannot be marked or changed during the preview. Click **Exit Preview** or press **Esc** to return. Changing what is exported, or going to a frame that is not exported from another window such as image search, also ends the preview.

The preview plays the source picture. It shows where the cuts are and how the parts connect, but not the quality of the frames re-encoded by smart cut. Joins across files in **Video Joiner** cannot be previewed yet.

Video Joiner matches the audio and subtitle tracks of each file by language, title and format. When these cannot tell several tracks apart, two TS files whose track PIDs are exactly the same are matched by PID; otherwise a track mismatch is reported.

When tracks cannot be matched, or the files have a different number of tracks, click **Choose tracks…** next to the error message (or select the entry and use the button of the same name in the toolbar or context menu). For each audio and subtitle track of the first file, choose the track of this file that continues it:

- The first file decides which tracks the output has and their languages, so there is nothing to choose for the first file itself.
- Tracks that are not chosen are not written. If this file lacks a track, choose **Leave out this output track**, and that track is not written for any file in the queue.
- Several entries of the same file share one choice. The choice can be undone and is saved in the project. When another file becomes the first entry, matching is automatic again.
- If the chosen audio has another codec or channel layout, the shorter part is re-encoded as before; if it cannot be converted, the reason is shown.

### Playback performance test

Use **Playback performance test…** in the toolbar's Tools dropdown to test the current file, track, position and preview settings. **Tools → Analyze and Inspect → Playback performance test…** in the menu bar asks for another file.

The test shows separate FPS results for decoding, frame processing and playback, along with the CPU or GPU path used. Slow CPU frame conversion does not necessarily limit GPU playback; check the playback result to see whether it keeps up. Adjust the output size to compare performance at different window sizes. Tests run silently and pause main-window playback. Results apply to the tested section and settings.

## Preview options

In **Tools → Settings → Video**, choose the default HDR to SDR mapping and hardware decoding preferences for newly opened files. The status bar temporarily overrides these preferences for the current file.

- The **SDR mapping** control appears only when an HDR frame is detected. The selected mapping is also used when opening keyframe overviews, thumbnail sheets, and frame searches.
- **H/W / S/W** shows the current decoding mode. Switching is available on Windows and macOS when the current video and device support hardware decoding; the control is disabled when hardware decoding is unavailable or has failed and fallen back to software.
- Mapping and decoder switches preserve the displayed frame and clip boundaries.
- **Decoding device**: in **Tools → Settings → Video**, choose which graphics card hardware decoding uses (available when **Prefer hardware decoding** is checked). **Automatic** (default) lets the system choose. On Windows each graphics card is listed once (virtual displays and remote desktop adapters are hidden), which helps on computers with integrated and dedicated graphics where the default card cannot decode a codec. A chosen card is used for preview, frame stepping and playback; if it can't decode the current video, software decoding is used; if it has been removed, automatic selection is used and the saved choice is kept until you change it. Playback on a card other than the one drawing the window copies frames through system memory. macOS always lets the system choose the GPU, and Linux builds don't use hardware decoding, so only **Automatic** is available there. The setting applies to videos opened and playback started afterwards.
- **Audio waveform**: Below the navigation strip, thin peak bars show the selected preview audio track's level in a lane as tall as the program band. In both keyframe and smart-cut modes, each thumbnail's center marks the audio time of that picture. The waveform stretches or compresses to match the intervals between pictures and moves with them when stepping frames. Levels use a fixed −60 to 0 dBFS scale without automatic gain changes as the visible range changes. Loaded silence has a thin baseline; hatching to the left of the first frame's center marks the area outside the timeline. The waveform preserves the source audio/video timestamp offset and applies any enabled manual audio delay. The full visible range is read in chunks of up to 30 seconds, prioritizing the current position. Updates pause during playback. No waveform is shown when the audio track can't be decoded. Turn it off in **View → Audio waveform** or **Settings → Preview** to stop reading waveform data.
- **Audio delay**: Next to the audio track selector above the preview, check **Delay** and enter milliseconds: positive values make the sound later, negative values earlier (within ±5 seconds; right-click to reset to 0). When unchecked, the delay has no effect and exports are copied unchanged; the value is kept. Preview playback and the navigation strip waveform shift by the delay so you can match it against the picture. The delay applies to every audio track of the current program, not only the one selected for preview; in a multi-program TS, other programs keep their audio unchanged. Whether it is enabled and its value are saved with projects, and queued exports keep the delay that was in effect when they were added. Exports only rewrite the audio timestamps: keyframe-mode TS clips are still copied packet by packet, keeping packet count, continuity counters, PCR and other PIDs unchanged and changing only the timestamps in audio PES headers; smart cut and MP4/MKV remux likewise shift only the audio. Clips are cut by picture, so a delay leaves one end of the clip without sound for the length of the delay. Large offsets may make some hardware players drop the first moments of sound.
- **Navigation strip thumbnail size**: in **Tools → Settings → Preview**, choose Small, Medium (default) or Large thumbnails for the navigation strip. Larger thumbnails make the strip taller and fit fewer frames across the same width; the change applies immediately.
- **Expanding the navigation strip**: Click the button at the right end of the navigation strip to expand it in place to three rows, adding one row above and one below. Read from top left to bottom right, the rows form one continuous run of frames, and the middle row is the original strip. In smart cut mode the rows show every frame, which helps find a boundary; in keyframe mode they show more keyframes. Click a frame to go there and collapse. Scrolling over the expanded strip moves one row per notch. Click the collapse button, click elsewhere or press Esc to collapse; starting playback also collapses it.
- **Mouse wheel**: in **Tools → Settings → Preview**, choose the wheel step unit (keyframes, frames or seconds), how many units each notch moves, the step while holding Shift (10 by default, like Shift+arrow keys) and the scroll direction. Frames apply only in Smart cut mode; other modes move by keyframes. With seconds, Smart cut mode goes to the frame at the target time, and keyframe cut mode goes to a keyframe near it, as clicking the timeline does, always moving at least one keyframe. The wheel over the preview can navigate instead of zooming (hold Ctrl, or ⌘ on macOS, to zoom); over the timeline it can navigate or, when zoomed in, pan left and right. Ctrl/⌘ plus the wheel always zooms the timeline.
- **Tools → Settings → Shortcuts** lists every keyboard and mouse action for the current platform and can be searched by action or key; key bindings cannot be changed yet.

## Clip labels and output filenames

Click the **pencil icon** on a clip card to edit its name, notes, and color. Changes support undo/redo. Timeline bars use the assigned color, with names and notes in the hover tooltip. Queued clips keep the labels and boundaries they had when added.

In **Tools → Settings → Export**, set the filename template used by single-clip saves, individual batch exports, and newly queued clips. The default is `{source}_({start}-{end})`; merged outputs are named separately, and Export by Name names each merged file after its clips' name.

| Placeholder | Value |
| --- | --- |
| `{source}` | Source filename without extension |
| `{name}` | Clip name, or `clip001` when empty (using that clip's index) |
| `{index}` | Current position in the clip list, padded to 3 digits |
| `{start}`, `{end}` | Start/end time, such as `00.00.10.000`; an unset end uses the video duration |

For example, `{source}_{index}_{name}` produces `Recording_001_Opening.ts`. The extension of the selected format is added automatically. Unsafe filename characters are replaced; batch exports append `_2`, `_3`, etc. to avoid duplicate names and existing files. The template setting applies to future exports; queued output paths stay as chosen.

## Chapters and recorded programs (EPG)

When a file or disc title has chapters (MP4, MKV, DVD, Blu-ray), or a TV recording carries EPG (the DVB present/following table), a band above the timeline splits it by chapter or by the program on air, and the status bar shows the chapter or program count. Chapters take precedence when both are present. The band follows the timeline zoom and highlights the segment under the playhead.

- Hover to see a chapter's range and length, or a program's schedule (with date), range in the recording and description; click to go to the segment start.
- Right-click to go to the chapter (program) start or end, or **Add clip for chapter** (**Add clip for program**). The new clip is named after the chapter or program, or "Chapter N" when the chapter has no name, and its boundaries follow the current cut mode.
- EPG is read only near the start of the file; if none is found there, the file is treated as having no EPG and is not scanned further. After you jump elsewhere and stay for a moment, that position is checked once. EPG switches at scheduled times, so the actual broadcast is often a few minutes early or late. A clip added for a program shows "EPG times, check the start and end" until you mark the start or end again.
- Turn the band off in **View → Chapters / program band** or **Tools → Settings → Preview**. Chapters and EPG are then not read at all, and the band, the count in the status bar and the Chapters / EPG tab of the **Info** window are hidden; turning it back on reads them for the open file. Turning it off also avoids the EPG reads on network or slow drives.
- The Chapters or EPG tab of the toolbar's **Info** window lists every chapter, or every program read from the file with its air date and time and whether it is in this recording; click a chapter or a program in the recording to jump to it.

## Independent TS tools

Open any utility directly from the **Tools** menu. Each tool opens in its own window and prompts for the required source file or files; no file needs to be loaded in the main editor first.

## Smart cut

Turn on the **Smart cut** switch on the right side of the toolbar to place clip boundaries on any frame instead of keyframes. On export, only a few pictures near the start and end are re-encoded; the compressed video in between is copied directly, and audio and subtitles are copied packet by packet without re-encoding. When a boundary falls exactly on a keyframe that can be joined, that side is not re-encoded at all.

- **Frame-by-frame navigation**: The navigation strip shows every frame, and **,** / **.** step one frame backward or forward. Marking after pausing playback no longer snaps to a keyframe.
- **Supported video**: H.264 (Baseline, Main and High (8-bit) and High 4:2:2 (8/10-bit), including interlaced), HEVC (Main, Main 10 and 4:2:2), MPEG-2 (Main, Simple and 4:2:2, including open GOP and interlaced), AV1 (Main) and VP9 (Profile 0/2). Re-encoded pictures keep HDR10, HLG and single-layer Dolby Vision Profile 5/8.1/8.4. Supported HEVC sources also keep each picture's HDR10+ and HDR Vivid metadata in MP4/MKV and TS/M2TS output; export is refused if the metadata cannot be associated with its picture.
- **Broadcast recordings**: Some H.264 and HEVC open-GOP recordings without IDR frames are supported. The app checks whether video can be copied at the join and re-encodes leading pictures where needed. If a safe join is not possible, the export stops with an explanation.
- **Gradual intra refresh**: H.264 and MPEG-2 recordings that have no complete keyframes and rely on gradual intra refresh (common on satellite contribution feeds, such as feeds carrying Dolby E) can also be smart cut. The copied part starts at a refresh entry point, so for its first few seconds the picture differs slightly from the original; after one refresh period (usually under 5 seconds) it matches the original exactly.
- **Output formats**: The source format by default; change it in Export settings. TS/M2TS sources can be changed to MP4 or MKV; MP4, MOV, M4V, MKV, WebM, AVI, FLV and other remuxable sources can be changed to MP4, MKV or TS. AV1 and VP9 work with the latter sources only, and not with TS output.
- **Subtitles**: The subtitle on screen at a cut is kept, and nothing stays on screen past the end of a segment. Smart cut reads back about 30 seconds, so a subtitle that started earlier and is still on screen at the cut is not restored. PGS and DVD bitmap subtitles (VobSub) from MP4, MKV and similar sources are kept only in MKV output; other formats cannot hold them. PGS subtitles from M2TS sources are kept in M2TS or MKV output. DVB subtitles are kept in MKV, TS or M2TS output.
- **DVD and Blu-ray titles**: Smart cut works on disc titles too, using the container chosen in the export options (DVD: VOB, MKV or MP4; Blu-ray: M2TS, MKV or MP4). Output is written by the muxer, so the packet-level preservation described under TS checks does not apply. DVD jumps rebuild timestamps, so each selected picture is remembered by a nearby keyframe and its offset, and the export reads forward from shortly before the first cut to find exactly that picture. DVD subtitles are kept in VOB and MKV output. Blu-ray PGS subtitles are kept in M2TS and MKV output: the subtitle on screen at a cut is restored by reading about 30 seconds back (if its start is not found there, the cut point is treated as having no subtitle), and the screen is cleared at each segment end.
- **TS checks**: Directly copied parts of TS/M2TS output retain source transport packets, so continuity counter gaps, TEI, PCR/PTS jumps and similar source problems may still appear in the output. Use TS Quick Check to inspect them. Multi-program TS outputs only the program being previewed.
- **Export progress**: The export window shows a plan bar with re-encoded (orange) and copied (green) parts, the current phase, and the share that needs no re-encoding.
- **Saving and merging**: Save single clips, export many with the export queue, or merge several clips from one file.

The switch is disabled for unsupported sources, and hovering over it explains why (for example 4:4:4). Each re-encoded part is limited to 60 seconds; if no joinable keyframe can be found, the export stops with a clear error before writing. Re-encoded pictures differ slightly from the original. The runtime bundled with official releases includes the required encoders. Implementation notes are in [the smart cut design document](technical/smart-cut.md) (Chinese).

## MP4 / MKV remux editing and merging

The following describes keyframe-mode exports. Smart cut re-encodes video near cut points as described above.

- Choose the output container and retained tracks in **Export settings**. Track order, language, titles, and default/forced flags follow the source; you can also choose another language for each audio or subtitle track.
- Export individual clips or batches, or merge checked clips from one source. Overlapping clips are combined once.
- Video cuts use keyframes and include the marked end frame; audio cuts use compressed packet boundaries. Compatible text subtitles, including MP4 mov_text and MKV ASS, and chapters are trimmed and retimed. ASS movement, fades, transforms and karaoke are adjusted to match, so they look the same as in the source. MKV also supports PGS bitmap subtitles, restoring the picture active at each cut and clearing it at the end. DVB subtitles, and PGS subtitles when an M2TS source is written as M2TS, are likewise restored at the start of each segment, and the picture left by the previous segment is cleared. A single TS or M2TS clip is copied byte for byte from the source, so no subtitle is added to it. MKV attachments and MP4 cover art can be retained.
- Copy compressed audio/video and codec configuration, preserving container-supported color, HDR static data, and Dolby Vision configuration. Dynamic metadata in the bitstream travels with the packets.
- Open-GOP sources: leading pictures after the end keyframe, which display before it, are kept with it. Leading pictures after the start keyframe lack their references and are dropped; a clip can start at that keyframe only when no later picture depends on them. MPEG-2, HEVC RASL/RADL and non-reference H.264 B-frames are simply dropped. When the leading pictures of H.264 include reference pictures, the GOP at the start is decoded and compared first; the clip is exported only when every picture matches. The start is then rewritten as an IDR and later pictures are renumbered without re-encoding, and the result is tagged “start keyframe rewritten”. If this cannot be confirmed, the export is rejected and the error lists keyframes within 20 seconds that can be used as the start, if any; you can also use smart cut instead.
- Check codec and track compatibility, with clear errors when content cannot be safely cut or merged.

**Keyframe-mode MP4/MKV export does not re-encode audio/video, but is not byte-for-byte lossless.** Container structures, timestamps, and metadata are rewritten, so file hashes and sizes change. Metadata fields depend on the output container. MP4 exports retaining cover art use standard metadata fields; other MP4 exports can write custom metadata. MKV stores cover art as an image attachment. MOV keeps the original tags of video such as ProRes and DNxHD, and PCM audio. When the source video has a start timecode, the output timecode starts from the frame at the cut.

Keyframe cuts of MKV files seek quickly to text and DVD bitmap (VobSub) subtitles by default, reading from about 30 seconds before each cut. Earlier subtitles spanning the cut may be omitted; disable this option in export settings to retain them. PGS subtitles separately restore their required display state.

Failed or cancelled exports preserve existing destinations and remove temporary output.

## Media muxing

Open **Tools → Merge and Mux → Media Muxer** to combine tracks from video, audio and subtitle files. Select tracks, drag them into output order, and edit their names, language codes, default/forced flags and time offsets. Output supports MKV, MP4, TS and M2TS without re-encoding audio or video.

HEVC MP4 outputs use hvc1, or dvh1 when Dolby Vision is signaled, while preserving in-band decoder parameters.

**Optimize for web playback** is available for MP4 and off by default; it moves the index to the beginning and requires an additional move of data within the output file when finishing.

Positive offsets delay a track; negative offsets advance it, like FFmpeg `-itsoffset`. The output container handles timestamps before zero: MP4 uses an edit list to skip leading content, while MKV and TS/M2TS may shift the timeline.

**Stop at the shortest track** is off by default; enable it to stop at the earliest audio/video end after offsets, and optionally include subtitles. Cover art and attachments are ignored. Cuts follow compressed packet boundaries; subtitle display durations are clipped to the end. Tracks without duration information require an initial packet read to determine their end.

Compatible subtitle tracks are copied. Other text subtitles are automatically converted to mov_text for MP4 or SRT for MKV, with the conversion and possible style loss shown before starting. Bitmap subtitles are not converted to text; unsupported tracks must be deselected or use another container. The official runtime includes the required subtitle encoders.

TS output keeps Dolby Vision, HDR Vivid and other HDR information as well as DVB subtitles. TS cannot hold PGS subtitles; use M2TS or MKV instead. TS/M2TS does not preserve track names or default/forced flags.

Failed or cancelled operations retain an existing destination and remove the temporary output. Errors include the muxing stage and expandable FFmpeg diagnostics.

## Transcoder

**Tools → Transcoder** re-encodes videos to H.264, HEVC or AV1 and writes MP4, MKV or TS (AV1 cannot be stored in TS). Drop or add files; each one becomes a task, and tasks run one at a time. While it runs you can still add, remove, reorder and edit waiting tasks. Every task has its own settings, and new tasks start with the settings you used last. Select several tasks to edit them together: options that differ show "Multiple values" and stay as they are unless you change them. Settings can be saved as presets.

You can also transcode just the parts you cut from the video open in the main window. Under **Export → Add to Transcoder**, choose the current clip, the checked clips as one file each, or the checked clips merged into one file. In remove mode, the video that remains after removing the checked ranges is added. **Add current clip** in the transcoder does the same as the first choice. Clips start and end on the exact frame, whichever cut mode the main window uses. Tracks, audio languages and audio delay are taken from the settings at that moment, and later changes in the main window do not affect tasks already added. Dolby E decoding and channel merging are not applied when transcoding. Disc titles have to be exported to a file first. Projects do not store transcoding tasks.

Before you start, **Try 10 seconds** transcodes 10 seconds from the middle of the selected tasks so you can check the quality in a player. The task then shows an estimated size and time. The trial is saved in the same folder as the output, with `_trial` in its name. It is deleted when you change the settings, remove the task, finish transcoding, or exit the app; rename or move it first if you want to keep it. Some parts of a video are more complex than others, so the actual size will differ. After changing settings, run the trial again. If a task uses an average bitrate or has been tried, and its estimated size exceeds the free space, you are asked before transcoding starts.

- **Encoder**: "Automatic" prefers an NVIDIA or Intel GPU, or Apple silicon on a Mac, and shows its choice in brackets. On a Mac with Apple silicon it uses software encoding when an exact quality value is set. If the GPU fails midway, the file starts over with software encoding. You can also pick a GPU or software encoding yourself. Encoders marked "experimental" (AMD GPUs and AV1 on Intel GPUs) have not been verified on real hardware, and "Automatic" never picks them. On Linux, NVIDIA GPUs are supported with driver version 530 or later. AMD GPUs need the VAAPI library (libva) and the Mesa video driver, and your user account needs access to the GPU device, usually through the `render` or `video` group. Intel GPUs and the musl packages use software encoding.
- **Rate control**: Five quality levels by default, or set an exact quality value (CRF) or an average bitrate. Lower quality values mean better quality, except on Apple silicon, where higher is better. With an average bitrate, the size of the video is estimated from its length.
- **2-pass**: Works with an average bitrate. Software encoding analyzes the whole video first and then gives complex parts more bits, which hits the bitrate more closely but takes longer. NVIDIA GPUs cannot analyze the whole video and encode each picture twice instead. Intel and AMD GPUs and Apple silicon do not have this option.
- **Peak limit**: Limits the bitrate of complex parts. It is not available for software AV1 encoding, nor on Intel and AMD GPUs and Apple silicon when encoding by quality. On NVIDIA GPUs the lowest limit when encoding by quality is 2000 kb/s.
- **Bit depth**: "Automatic" keeps 10-bit sources at 10 bits in HEVC and AV1 and writes 8 bits otherwise. You can also choose 8 or 10 bits. 10-bit H.264 needs software encoding, and many TVs and browsers cannot play it.
- **Encoding speed and tuning**: Five speeds, shown with the encoder's own preset name. Slower speeds give better quality at the same size. Software H.264 and HEVC encoding can be tuned for animation or film grain, and H.264 also for film.
- **Keyframes**: A shorter interval makes seeking faster and files slightly larger.
- **Resolution and frame rate**: Videos are only made smaller, never enlarged. Changing the frame rate repeats or drops pictures as needed; the length stays the same.
- **Deinterlace**: "Automatic" turns interlaced video into progressive video at double the frame rate. "Off" keeps it interlaced.
- **Tracks**: The first video and the audio and subtitles of the same program are included by default. Audio is copied, or converted to AAC when the output format cannot hold it. When converting audio you can choose the codec, bitrate and channels. Subtitles that do not fit are left out, with a note next to the track.
- **HDR**: Written as 10-bit HEVC or AV1; H.264 is not available. HEVC keeps single-layer Dolby Vision with both software and GPU encoding, and Dolby Vision Profile 5 can only be written as HEVC. HDR10+ and HDR Vivid dynamic metadata is also kept in HEVC. AV1 output keeps none of these and plays as standard HDR.

Files are saved next to the source unless you choose a folder. Existing files are never replaced; a number is added instead. You can pause at any time. Stopping deletes the unfinished file and puts the current task back in the queue. Failed tasks show the reason and can be retried, with software encoding instead if the GPU failed. If the output folder does not exist or cannot be written to, click **Choose output folder** on the task; it is retried as soon as you pick another folder. The status bar of the main window shows the progress or the number of waiting tasks; click it to open the transcoder. The list is kept after you close the window, until you exit the app. In the web UI, transcoding uses the server's GPU and folders, and trials only show the estimated size and time.

## DVD and Blu-ray

Open DVD-Video and unencrypted Blu-ray sources from ISO images or disc folders (`VIDEO_TS` / `BDMV`), choose a title or playlist, navigate across its files, and preview VOB or PGS subtitles. Cut without re-encoding, defaulting to VOB for DVD and M2TS for Blu-ray; MP4/MKV remain available for compatible tracks. DVD CSS protection is supported where the runtime can handle it.

Lossless export rejects playlist joins that enter a clip inside a GOP. Disc M2TS output is remuxed with timestamps rebuilt for the exported timeline.

Playlists whose stream layout changes between PlayItems have not been validated; track selection reflects the streams detected when opening the title. Disc menus and protected Blu-ray discs are not supported.

Disc sources can be saved in projects (project version 9, which older versions cannot open), including the selected title, clips, export settings and export queue. Reopening the project checks the disc contents and selects the same title. If the image or disc folder has moved, the app first looks for the same name in the project folder, then asks you to locate it: choose the ISO file for an image, or the folder containing `VIDEO_TS` or `BDMV` for a disc folder. Cut point files, Video Joiner and remote editing do not support disc sources.

Standalone VOB does not carry the IFO subtitle palette; use MKV to preserve subtitle colors in one file.

DVD seeking is only VOBU-accurate, so preview times may be off by less than a second; export cut points use the keyframes displayed when marking.

## TS tools and packet layouts

- **TS Raw Stream Cutter**: Extract a byte or packet range directly from a TS file.
- **TS Quick Check**: Scan for synchronization loss, TEI/continuity/PES errors, PCR/PTS/DTS issues, A/V drift, bitrate changes, and export a text report.
- **TS Packet Viewer**: Inspect 188-byte TS or 192-byte M2TS packets, navigate by packet number, offset, or PID, and link parsed fields to highlighted Hex bytes. M2TS arrival headers and timestamps are also shown.
- **TS ES Extractor**: Select one or more tracks and export their raw video, audio, subtitle, or data payload after removing TS and PES encapsulation.
- **TS Filter by PID / TS Filter by Service**: Keep selected PIDs or split selected services while rebuilding the required program and service tables.
- **TS Stream Editor**: Remove tracks or services, remap identifiers and PIDs, and edit service or language metadata while preserving the original encoded media.
- **TS Timeline Repair**: Analyze and safely correct supported PCR and timestamp discontinuities without hiding transport or packet-loss errors. When a recording switches to a server with a different clock, time can jump back and forth and the duration may show as dozens of hours; if the clock later returns to the original timeline, the parts in between are joined back to it. Long forward jumps that never return may mean missing content, so they are not corrected and the analysis reports them. When a TS is opened and the displayed duration is several times off from its content, the top of the main window shows an estimated duration and a Repair Timeline... button; smaller differences still need a quick check.
- **TS Multi-source Repair**: Compare compatible recordings of the same feed and time period, then use healthy packet, PES, or elementary-stream data to repair damaged regions and long gaps where safe. Set **Output range** to **Combined coverage** to add healthy head/tail content while repairing; reference content takes priority within overlaps.
- **TS Binary Merge**: Append ordered TS segments, remove byte-identical overlaps, or merge overlapping recordings from the same source when only TS continuity counters differ.

Lossless clipping supports 188-byte TS and 192-byte M2TS based on the actual packet layout. M2TS defaults to `.m2ts` output and retains arrival headers. `.tp` and `.trp` files are 188-byte TS, and output keeps the source extension by default. Quick checks (including batch checks), raw cutting, packet viewing, service splitting, and ES extraction also support M2TS. Timeline repair, stream filtering, stream editing, multi-source repair, and TS binary merge currently require 188-byte TS; unsupported packet sizes are reported explicitly.

## Themes

A window lets you choose a theme the first time the app starts, and each choice applies right away. It also appears once after an upgrade if you still use the default theme. You can switch later in **View → Theme**; every theme includes light and dark colors. To change the theme mode (auto detect, light or dark) or combine light and dark themes freely, open **Tools → Settings → Appearance**. See the [theme gallery](THEMES.md) for how each one looks.

## System requirements

- **macOS**: macOS 14 or later.
- **Linux**: The desktop package needs glibc 2.39 or later, such as Ubuntu 24.04. The `linux-musl-x64` and `linux-musl-arm64` packages have no desktop interface. They only run remote editing, started from the [command line](#command-line), and use the installed system fonts for Chinese text.
- **x64 CPUs**: SSE4.2 and POPCNT (x86-64-v2) are required. Unsupported CPUs include Intel Core 2 and Atom models before 2013, and AMD Athlon 64, Phenom, Athlon II, A-series 3000 and E-series (Bobcat). On these, the app exits right after launch; use version 0.7.1 or earlier. Apple silicon and Arm64 devices are not affected.

See the [documentation index](README.md) and [theme gallery](THEMES.md).
