# TS tools

Open any utility directly from the **Tools** menu. Each tool opens in its own window and prompts for the required source file or files; no file needs to be loaded in the main editor first.

These tool windows can stay open alongside the main editor. Escape does not close them. An explicit close request needs confirmation only while a task is running.

## Tools

| Tool | Purpose |
| --- | --- |
| **TS Raw Stream Cutter** | Extract a byte or packet range directly from a TS file. |
| **TS Quick Check** | Scan for synchronization loss, TEI/continuity/PES errors, PCR/PTS/DTS issues, A/V drift and bitrate changes, and export a text report. **Details** lists each problem and says how many seconds a timestamp jumped. |
| **TS Packet Viewer** | Inspect 188-byte TS or 192-byte M2TS packets, navigate by packet number, offset or PID, and link parsed fields to highlighted Hex bytes. M2TS arrival headers and timestamps are also shown. |
| **TS ES Extractor** | Select one or more tracks and export their raw video, audio, subtitle or data payload after removing TS and PES encapsulation. |
| **TS Filter by PID** | Keep selected PIDs while rebuilding the required program and service tables. |
| **TS Filter by Service** | Split selected services into separate files while rebuilding the required program and service tables. |
| **TS Stream Editor** | Remove tracks or services, remap identifiers and PIDs, and edit service or language metadata while preserving the original encoded media. It can also rewrite the transfer characteristics already signaled in an HEVC stream to match what the media actually uses. **Detect codecs** compares each track's actual codec with what the program table declares, and can correct mismatched declarations to the detected codecs in one step; only the declaration changes, nothing is re-encoded. |
| **TS Timeline Repair** | Analyze and safely correct supported PCR and timestamp discontinuities without hiding transport or packet-loss errors. See [Repairing recordings with a wrong duration](#repairing-recordings-with-a-wrong-duration). |
| **TS Multi-source Repair** | Compare compatible recordings of the same feed and time period, then use healthy packet, PES or elementary-stream data to repair damaged regions and long gaps where safe, with optional extension to the combined coverage of overlapping recordings. |
| **TS Binary Merge** | Append ordered TS segments, remove byte-identical overlaps, or merge overlapping recordings from the same source when only TS continuity counters differ. |

## Repairing recordings with a wrong duration

When a recorder loses its connection and reconnects to a server with a different clock, the time in the recording jumps back and forth, and the duration may show as dozens of hours. To repair such a file:

1. Open the recording. When the displayed duration is several times off from the content, a notice at the top of the main window shows an estimated duration and a **Repair Timeline...** button.
2. Click the button to open **TS Timeline Repair**. The analysis lists the position and correction of each problem. The tool can also be opened directly from the **Tools** menu.
3. Click **Create Repaired File**. The result is written to a new file and the original recording stays unchanged.

The notice does not appear for smaller differences. If the time still looks wrong, scan the recording with **TS Quick Check**, which also shows a **Repair Timeline...** button when it finds a timeline problem that may be repairable. The duration is not checked when opening MP4, MKV and other formats.

When the clock later returns to the original timeline, every part in between is joined back to it, even if the recording passed through several different clocks. A forward jump of more than 10 seconds that never returns may mean missing content, so it is not corrected; the repair window shows how many there are, where the first one is and how long the longest one is.

Timeline repair only corrects the time; lost or damaged data is not restored. To fill it in from other recordings, repair the timeline first and then use [multi-source repair](#multi-source-repair-and-combined-coverage).

## Multi-source repair and combined coverage

Choose the recording to repair as the **Reference to repair**. Other files act as donors of matching content. Output retains the reference tracks, PIDs and audio/video offsets.

**Output range** has two choices:

- **Reference range** (default): repair errors within the reference without adding content beyond it.
- **Combined coverage**: repair errors and add available head/tail content from aligned donors. Several overlapping sources can extend the range in sequence, with the reference taking priority within overlaps.

Choose the output range before clicking **Analyze Sources**. Changing it clears the analysis and requires another scan. After analysis, the coverage list and repair map show the chosen sources, estimated output duration and added head/tail content.

Sources must share verifiable identical media content. Ambiguous joins, incomplete track alignment, unstable clocks and damaged extension ranges are omitted with an explanation. Uncovered intervals retain their original time gaps. A clean reference can also be written when its coverage can be safely extended.

## TS checks during export

TS/M2TS exports are checked as the output is written, without a second scan; results appear in the export result window and in Export records. When a TS source is [changed to MP4 or MKV](./editing#output-format), the cut TS data is checked in the same way and the error counts are kept; positions do not match the output file, so per-item details are not available.

## Packet sizes

Lossless clipping supports 188-byte TS and 192-byte M2TS based on the actual packet layout. M2TS defaults to `.m2ts` output and retains arrival headers. `.tp` and `.trp` files are 188-byte TS, and output keeps the source extension by default.

| Tools | 188-byte TS | 192-byte M2TS |
| --- | :---: | :---: |
| Quick Check (including batch), raw cutting, packet viewing, filtering by service, ES extraction | ✓ | ✓ |
| Timeline repair, filtering by PID, stream editing, multi-source repair, binary merge | ✓ | — |

Unsupported packet sizes are reported explicitly.
