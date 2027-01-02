# Transcoder

Open **Tools → Transcoder** to change a video's codec, make the file smaller or lower its resolution. It re-encodes to H.264, HEVC or AV1, saves as MP4, MKV or TS, and can use your GPU. To cut without re-encoding, use [keyframe cutting](./editing) or [smart cut](./smart-cut) instead.

<Screenshot name="transcoder" alt="Transcoder with the task list on the left and the settings of the selected task on the right" width="1020" />

## Adding videos

- **Whole files**: Drop files into the window or click **Add files**. Each file is a task, and tasks run one at a time.
- **Clips you have cut**: In the main window, open **Export → Add to Transcoder** and choose the current clip, the checked clips as one file each, or the checked clips merged into one file. In remove mode, the video without the checked ranges is added.

Clips start and end on the exact frame, whichever cut mode you use, and don't need to be exported first. Changing clips in the main window later doesn't affect tasks you have already added. Disc titles have to be exported to a file first.

## Choosing settings

If you are new to encoding, pick a preset, or just a codec and a quality level. Select several tasks to change them together, and save settings you use often as your own presets.

- **Codec**: HEVC and AV1 make smaller files at the same quality; H.264 plays on the most devices. AV1 cannot be saved as TS.
- **Quality**: Choose one of five levels, enter a quality value (CRF), or set an average bitrate. With an average bitrate, **2-pass** hits the target more closely and spreads the bits better.
- **Encoding speed**: Slower speeds give better quality at the same size.
- **Resolution and frame rate**: Videos are made smaller, never enlarged. Changing the frame rate doesn't change the length.
- **Deinterlace**: Interlaced video becomes progressive by default, or can be kept interlaced.
- **Bit depth**: Follows the source by default; 8 or 10 bits can be chosen.
- **Audio and subtitles**: Audio is copied unless you choose another codec, bitrate or channel layout. Audio that the output format cannot hold is converted to AAC, and subtitles that do not fit are noted next to the track.

## Try 10 seconds first

**Try 10 seconds** transcodes 10 seconds from the middle of the selected tasks. Open the result in a player to check the quality; the task also shows an estimated file size and time. Try again after changing settings.

The trial is saved in the same folder as the output with `_trial` in its name, and is deleted when it is no longer needed. Rename or move it first if you want to keep it.

## GPU encoding

With **Encoder** set to Automatic, a GPU is used when one is available. Without one, or if the GPU fails partway, software encoding is used. You can also choose an encoder yourself. Software encoding usually looks better at the same size but is much slower.

| Encoder | System | Notes |
| --- | --- | --- |
| NVIDIA GPU | Windows, Linux | AV1 depends on the GPU model. Linux needs driver 530 or later |
| Intel GPU | Windows | H.264 and HEVC; AV1 is experimental |
| Apple silicon | macOS | H.264 and HEVC |
| AMD GPU | Windows, Linux | Experimental |
| Software | All | No GPU needed |

Encoders marked “experimental” have not been verified on real hardware. They are never chosen automatically, but you can select them yourself.

::: details AMD GPUs on Linux
Install the VAAPI library (libva) and the Mesa video driver. Your user account also needs access to the GPU, usually through the `render` or `video` group.
:::

## HDR and Dolby Vision

HDR video stays HDR and can be written as HEVC or AV1. HEVC also keeps single-layer Dolby Vision, HDR10+ and HDR Vivid, with both software and GPU encoding. Dolby Vision Profile 5 can only be written as HEVC.

## Output and errors

Files are saved next to the source unless you choose a folder. A number is added when the name is taken, so nothing is overwritten. You can pause at any time. Stopping deletes the unfinished file and puts the task back in line.

A failed task shows the reason and can be retried. If the output folder is missing or cannot be written to, click **Choose output folder** on the task and pick another one; the task is then retried for you.

Tasks stay in the list after you close the window, until you exit the app, but are not saved in projects. In [remote editing](./remote), the server's GPU and folders are used, and trials only show the estimates.

::: tip Transcoding in scripts
The command-line tool can transcode too; see [Command-line tool](./cli#transcoding).
:::
