"""Run against the Release CLI, or set TSCUTTER_CLI_EXECUTABLE to a published executable."""

import hashlib
import json
import os
import re
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import unittest
import wave

if __package__:
    from .pgs_sample import write_pgs_sample
else:
    from pgs_sample import write_pgs_sample


ROOT = Path(__file__).resolve().parents[1]
EXE = Path(os.environ.get("TSCUTTER_CLI_EXECUTABLE",
           ROOT / "src/TSCutter.CLI/bin/Release/net11.0" / ("tscutter.exe" if os.name == "nt" else "tscutter")))


TWO_PROGRAMS = ROOT / "artifacts/test-media/frameaccurate/two-programs.ts"
PERIODIC_AUDIO = ROOT / "artifacts/test-media/frameaccurate/mpeg2-refresh-numbered.ts"
# 每帧顶部带帧序号的 H.264 TS：29.97 帧/秒，每 30 帧一个关键帧，含 B 帧，PTS 起点不为 0，共 360 帧。
FRAME_NUMBERED = ROOT / "artifacts/test-media/frameaccurate/h264.ts"
FRAME_NUMBERED_M2TS = ROOT / "artifacts/test-media/frameaccurate/h264.m2ts"
# remux 成功路径需要 FFmpeg 9 运行库；测试显式用 --ffmpeg-root 传入，命令本身在不含它的环境中运行。
FFMPEG_RUNTIME = os.environ.get("TSCUTTER_FFMPEG_ROOT")
# 一个节目中三条立体声音轨承载同一个 5.1（0x101 L/R、0x102 C/LFE、0x103 Ls/Rs），由 --group remux 生成。
CHANNEL_MERGE = ROOT / "artifacts/test-media/remux/channel-merge.ts"
# 混流样本目录（--group remux）：multi.mkv、long-audio.mp4、events.srt 等。
REMUX_MEDIA = ROOT / "artifacts/test-media/remux"
# 可选：放若干 TS 的目录，每个文件含一条杜比 E（SMPTE 302M 承载）轨，与桌面端测试共用。
DOLBY_E_SAMPLES = os.environ.get("TSCUTTER_DOLBY_E_SAMPLES")
# 可选：带真实 AV3A 音轨的 TS/M2TS（完整路径），需要支持 AV3A 的 FFmpeg 运行库。
AV3A_TS_SAMPLE = os.environ.get("TSCUTTER_AV3A_TS_SAMPLE")
FIELD_CODED_H264_SAMPLE = os.environ.get("TSCUTTER_FIELD_CODED_H264_SAMPLE")


class CLITests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)

    def cli(self, code, *args):
        result = subprocess.run([EXE, *args], cwd=self.directory, capture_output=True,
                                encoding="utf-8", timeout=15)
        self.assertEqual(result.returncode, code, result.stdout + result.stderr)
        return result

    @unittest.skipUnless(FFMPEG_RUNTIME, "set TSCUTTER_FFMPEG_ROOT to the FFmpeg 9 runtime directory")
    def test_each_command_writes_one_json_document(self):
        (self.directory / "source.ts").write_bytes(edit_source())
        damaged = bytearray((self.directory / "source.ts").read_bytes())
        damaged[3] = 0
        (self.directory / "damaged.ts").write_bytes(damaged)
        wav = self.wav()
        project = {"Version": 6, "Source": {"Path": str(self.directory / "offline.ts"), "Length": 188,
                                            "AnchorOffsets": [], "PrefixFingerprint": "00"},
                   "CutMode": "KeyFrame", "ClipMode": "Keep"}
        (self.directory / "project.tscut").write_text(json.dumps(project), encoding="utf-8")
        commands = [
            (0, "probe", "source.ts", "--programs"),
            (0, "mediainfo", wav),
            (0, "audio", wav),
            (4, "check", "damaged.ts"),
            (0, "cut", "source.ts"),
            (0, "export", "project.tscut"),
            (0, "concat", "source.ts", "source.ts"),
            (0, "remux", "-i", wav),
            (0, "filter", "source.ts"),
            (0, "extract", "source.ts"),
            (0, "copy-range", "source.ts", "-o", "copied.ts", "--start-byte", "0", "--end-byte", "188"),
            (0, "merge", "source.ts"),
            (0, "edit", "source.ts"),
            (0, "repair", "source.ts"),
            (0, "timeline", "source.ts"),
        ]
        for expected, command, *args in commands:
            with self.subTest(command=command):
                result = subprocess.run([EXE, command, *args, "--format", "json", "--lang", "en-US",
                                         *(("--ffmpeg-root", FFMPEG_RUNTIME) if command in ("mediainfo", "audio", "remux") else ())],
                                        cwd=self.directory, capture_output=True, timeout=15)
                self.assertEqual(expected, result.returncode, result.stderr.decode("utf-8"))
                self.assertTrue(result.stdout.endswith(b"}\n"))
                self.assertFalse(result.stdout.startswith(b"\xef\xbb\xbf"))
                self.assertEqual(command, fields(result.stdout.decode("utf-8").replace("\r\n", "\n"))["command"])

        default = self.cli(0, "mediainfo", wav, "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", "en-US")
        self.assertTrue(default.stdout.startswith("General"))

    def test_removed_kv_format_is_a_usage_error(self):
        result = self.cli(1, "check", "missing.ts", "--format", "kv", "--lang", "en-US")
        self.assertIn("Allowed values: text, json", result.stderr)
        self.assertIn("Run tscutter check --help", result.stderr)
        self.assertEqual("", result.stdout)

    def test_language_applies_to_help_parser_and_core_diagnostics(self):
        Path(self.directory, "invalid.ts").write_bytes(b"not a transport stream")
        for lang, hint, diagnostic in [
            ("en-US", "Source TS", "No valid TS packet layout"),
            ("zh-CN", "源 TS", "未找到有效的 TS 包结构"),
            ("zh-TW", "來源 TS", "未找到有效的 TS 封包結構"),
        ]:
            with self.subTest(lang=lang):
                self.assertIn(hint, self.cli(0, "help", "probe", "--lang", lang).stdout)
                self.assertIn(diagnostic, self.cli(3, "--lang", lang, "probe", "invalid.ts", "--programs").stderr)
        invalid = self.cli(1, "copy-range", "a", "-o", "b", "--start-byte", "-1", "--end-byte", "2", "--lang", "zh-CN")
        self.assertIn("非负整数", invalid.stderr)
        self.assertEqual(invalid.stdout, "")

    def test_help_and_parse_errors_follow_the_selected_language(self):
        for lang, heading, unknown, missing in [
            ("en-US", "Usage:", "Unrecognized command or argument: --bogus", "Missing required option --end-byte."),
            ("zh-CN", "用法：", "无法识别的命令或参数：--bogus", "缺少必填选项 --end-byte。"),
            ("zh-TW", "用法：", "無法辨識的命令或引數：--bogus", "缺少必填選項 --end-byte。"),
        ]:
            with self.subTest(lang=lang):
                self.assertIn(heading, self.cli(0, "--lang", lang, "--help").stdout)
                self.assertIn(heading, self.cli(0, "copy-range", "-h", "--lang", lang).stdout)
                error = self.cli(1, "probe", "a.ts", "--bogus", "--lang", lang)
                self.assertIn(unknown, error.stderr)
                self.assertEqual(error.stdout, "")
                self.assertIn(missing, self.cli(1, "--lang", lang, "copy-range", "a", "-o", "b", "--start-byte", "0").stderr)

    def test_redirected_output_defaults_to_text_and_json_is_language_independent(self):
        packet = bytes([0x47, 0x01, 0x00, 0x10]) + bytes(184)
        Path(self.directory, "sample.ts").write_bytes(packet * 8)
        args = ("probe", "sample.ts", "--lang", "zh-TW")
        default = self.cli(0, *args).stdout
        self.assertIn("封包長度: 188", default)
        self.assertEqual(default, self.cli(0, *args, "--format", "text").stdout)

        machine = self.cli(0, "probe", "sample.ts", "--lang", "en-US", "--format", "json").stdout
        self.assertEqual(188, fields(machine)["packet_size"])
        for lang in ["zh-CN", "zh-TW"]:
            self.assertEqual(self.cli(0, "--lang", lang, "probe", "sample.ts", "--format", "json").stdout, machine)
        # A damaged header produces an error verdict independent of the display language.
        damaged = bytearray(packet * 8)
        damaged[3] = 0
        Path(self.directory, "damaged.ts").write_bytes(damaged)
        check = self.cli(4, "check", "damaged.ts", "--format", "json", "--lang", "en-US").stdout
        self.assertIn("invalidpacketheader", [event["type"] for event in fields(check)["events"]])
        for lang in ["zh-CN", "zh-TW"]:
            self.assertEqual(self.cli(4, "check", "damaged.ts", "--format", "json", "--lang", lang).stdout, check)
        args = ("check", "damaged.ts", "--lang", "zh-CN")
        report = self.cli(4, *args).stdout
        self.assertIn("错误数:", report)
        self.assertIn("TS 包头无效", report)
        self.assertEqual(report, self.cli(4, *args, "--format", "text").stdout)

    def test_extract_multiple_tracks_without_an_ffmpeg_runtime(self):
        # A standalone Release process with only managed dependencies, no native FFmpeg libraries.
        isolated = self.directory / "cli"
        isolated.mkdir()
        shutil.copy2(EXE, isolated / EXE.name)
        for name in ("tscutter.dll", "tscutter.runtimeconfig.json", "tscutter.deps.json",
                     "System.CommandLine.dll", "TSCutter.Core.dll", "TSCutter.FFmpeg.dll",
                     "FFmpeg.AutoGen.Abstractions.dll"):
            dependency = EXE.parent / name
            if dependency.exists():
                shutil.copy2(dependency, isolated / name)

        def packet(pid, payload):
            pes = bytes([0, 0, 1, 0xE0, 0, 0, 0x80, 0, 0]) + payload
            adaptation = 183 - len(pes)
            ts = bytes([0x47, 0x40 | (pid >> 8), pid & 255, 0x30, adaptation, 0])
            return bytes([0, 1, 2, 3]) + ts + bytes([255]) * (adaptation - 1) + pes

        source = self.directory / "recording.m2ts"
        source.write_bytes(packet(256, b"video") + packet(257, b"audio"))
        environment = os.environ.copy()
        environment.pop("TSCUTTER_FFMPEG_ROOT", None)
        environment["PATH"] = str(Path(os.environ.get("SystemRoot", "C:/Windows")) / "System32") if os.name == "nt" else "/usr/bin:/bin"
        result = subprocess.run([isolated / EXE.name, "extract", source, "--pid", "0x0100=video.h264",
                                 "--pid", "257=audio=main track.aac", "--format", "json", "--lang", "en-US"],
                                cwd=self.directory, env=environment, capture_output=True, encoding="utf-8", timeout=15)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual((self.directory / "video.h264").read_bytes(), b"video")
        self.assertEqual((self.directory / "audio=main track.aac").read_bytes(), b"audio")
        self.assertEqual(10, fields(result.stdout)["bytes_written"])

    def test_m2ts_copy_preserves_packet_prefix_and_existing_output(self):
        packet = bytes(4) + bytes([0x47, 0x01, 0x00, 0x10]) + bytes(184)
        Path(self.directory, "source file.m2ts").write_bytes(packet * 8)
        args = ["copy-range", "source file.m2ts", "-o", "out.m2ts", "--end-byte", "1536", "--start-byte"]
        self.cli(3, *args, "1348")
        out = self.directory / "out.m2ts"
        self.assertFalse(out.exists())
        self.cli(0, *args, "1344")
        self.assertEqual(out.read_bytes(), packet)
        self.cli(2, *args, "0")
        self.assertEqual(out.read_bytes(), packet)

    def test_invalid_merge_inputs_do_not_create_output(self):
        packet = bytes([0x47, 0x01, 0x00, 0x10]) + bytes(184)
        Path(self.directory, "source.ts").write_bytes(packet * 8)
        args = ["merge", "source.ts", "-o", "out.ts", "--lang", "zh-CN"]
        self.assertIn("NaN", self.cli(1, *args, "--segment", "0:752:NaN:2").stderr)
        self.assertFalse(Path(self.directory, "out.ts").exists())

    def test_cut_points_validation_diagnostics(self):
        source = write_video_stream(self.directory / "source.ts", 40, set())
        points = write_points(source, self.directory / "valid.tscutpoints", [(0, -1, 0, 10)], 0x101, 1)
        valid = json.loads(points.read_text(encoding="utf-8"))
        output = self.directory / "out.ts"
        other_source = ("exported from a different file", "导出自另一个文件", "匯出自另一個檔案")
        invalid_points = ("The clip point file is not a valid TSCutter clip point file.",
                          "剪辑点文件无效，不是 TSCutter 导出的剪辑点文件。",
                          "剪輯點檔案無效，不是 TSCutter 匯出的剪輯點檔案。")
        cases = [
            ("unclosed-object", "{", 3, invalid_points),
            ("empty-file", "", 3, invalid_points),
            ("invalid-time-base", dict(valid, TimeBaseDenominator=0), 3, invalid_points),
            ("wrong-length", dict(valid, Source=dict(valid["Source"], Length=source.stat().st_size + 188)), 3, other_source),
            ("wrong-fingerprint", dict(valid, Source=dict(valid["Source"], PrefixFingerprint="0" * 64)), 3, other_source),
            ("oversized", valid, 3, invalid_points),
            ("missing", None, 2, ("File error:", "文件错误：", "檔案錯誤：")),
            ("null-clip", dict(valid, Clips=[None]), 3, invalid_points),
            ("invalid-boundary", dict(valid, Clips=[dict(StartTime=0, EndTime=1, StartPosition=-1, EndPosition=752)]),
             3, invalid_points),
        ]
        for name, content, code, messages in cases:
            candidate = self.directory / f"{name}.tscutpoints"
            if content is not None:
                payload = content if isinstance(content, str) else json.dumps(content)
                candidate.write_text(payload, encoding="utf-8")
            if name == "oversized":
                with candidate.open("r+b") as stream:
                    stream.truncate(16 * 1024 * 1024 + 1)
            for language, message in zip(("en-US", "zh-CN", "zh-TW"), messages):
                with self.subTest(case=name, language=language):
                    result = self.cli(code, "cut", source, "-o", output, "--points", candidate, "--lang", language)
                    if messages == invalid_points:
                        self.assertEqual(message, result.stderr.rstrip("\n"))
                    else:
                        self.assertIn(message, result.stderr)
                    if name == "missing":
                        self.assertIn(candidate.name, result.stderr)
                    self.assertEqual("", result.stdout)
                    self.assertFalse(output.exists())

    @unittest.skipUnless(FFMPEG_RUNTIME and FRAME_NUMBERED.exists(), "needs TSCUTTER_FFMPEG_ROOT and the generated frameaccurate media")
    def test_cut_points_rejects_time_based_keyframes_for_ts(self):
        source = FRAME_NUMBERED
        data = source.read_bytes()
        # 以第一个视频随机访问点的 PTS 对齐时间轴。
        first_key = next(offset for offset in range(0, len(data) - 187, 188)
                         if packet_pid(data, offset) == 0x100 and data[offset + 1] & 0x40
                         and data[offset + 3] & 0x20 and data[offset + 4] and data[offset + 5] & 0x40)
        origin, _ = pes_timestamps(data, first_key)
        self.assertIsNotNone(origin)
        points = write_points(source, self.directory / "time-based.tscutpoints", [(0, -1, 0, 10)], 0x100, 1)
        content = json.loads(points.read_text(encoding="utf-8"))
        points.write_text(json.dumps(dict(content, TimeBasedSource=True, FirstFramePts=origin)), encoding="utf-8")
        output = self.directory / "out.ts"
        for language, message in (
                ("en-US", "time-based source and have no usable byte offsets"),
                ("zh-CN", "来自按时间定位的素材，没有可用的字节位置"),
                ("zh-TW", "來自按時間定位的素材，沒有可用的位元組位置")):
            with self.subTest(language=language):
                result = self.cli(3, "cut", source, "-o", output, "--points", points,
                                  "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", language)
                self.assertIn(message, result.stderr)
                self.assertEqual("", result.stdout)
                self.assertFalse(output.exists())

    def test_cut_points_remove_mode_keeps_only_the_expected_packets(self):
        source = write_video_stream(self.directory / "source.ts", 40, set())
        # 两个节目表包之后是视频包，从第 10 帧开始删除到结尾。
        points = write_points(source, self.directory / "remove.tscutpoints", [(12 * 188, -1, 0.4, 10)], 0x101, 1)
        content = json.loads(points.read_text(encoding="utf-8"))
        points.write_text(json.dumps(dict(content, ClipMode="Remove")), encoding="utf-8")
        output = self.directory / "out.ts"
        for language, message in (
                ("en-US", "Mode: remove ranges"), ("zh-CN", "模式: 删除区间"), ("zh-TW", "模式: 刪除區間")):
            with self.subTest(language=language):
                result = self.cli(0, "cut", source, "-o", output, "--points", points, "--lang", language)
                self.assertIn(message, result.stdout)
                self.assertEqual("", result.stderr)
                self.assertEqual(source.read_bytes()[:12 * 188], output.read_bytes())
                output.unlink()

    def test_merge_reports_the_same_fields_in_every_language_and_protects_outputs(self):
        # 带 PCR 与 PTS 的 188 字节视频包，两段之间在原时间线上相隔 10 包。
        def packet(index):
            data = bytearray([0xFF] * 188)
            data[0:4] = bytes([0x47, 0x41, 0x00, 0x30 | (index & 15)])
            data[4:6] = bytes([7, 0x10])
            pcr = index * 9000
            data[6:12] = bytes([(pcr >> 25) & 255, (pcr >> 17) & 255, (pcr >> 9) & 255, (pcr >> 1) & 255,
                                ((pcr & 1) << 7) | 0x7E, 0])
            pts = index * 9000
            data[12:26] = bytes([0, 0, 1, 0xE0, 0, 0, 0x80, 0x80, 5,
                                 0x21 | (((pts >> 30) & 7) << 1), (pts >> 22) & 255, (((pts >> 15) & 127) << 1) | 1,
                                 (pts >> 7) & 255, ((pts & 127) << 1) | 1])
            return bytes(data)
        source = self.directory / "source.ts"
        source.write_bytes(b"".join(packet(index) for index in range(40)))
        ranges = ["--segment", f"{5 * 188}:{15 * 188}:0.5:1.5", "--segment", f"{25 * 188}:{35 * 188}:2.5:3.5"]
        reports = []
        for lang in ["en-US", "zh-CN", "zh-TW"]:
            result = self.cli(0, "merge", "source.ts", "-o", f"out-{lang}.ts", *ranges, "--lang", lang, "--format", "json")
            self.assertEqual(result.stderr, "")
            reports.append(without_output(result.stdout))
            self.assertEqual(Path(self.directory, f"out-{lang}.ts").read_bytes(),
                             Path(self.directory, "out-en-US.ts").read_bytes())
        self.assertEqual(reports[0], reports[1])
        self.assertEqual(reports[0], reports[2])
        self.assertEqual(2, reports[0]["segments"])
        self.assertEqual(3760, reports[0]["output_bytes"])
        self.assertIn("片段数: 2", self.cli(0, "merge", "source.ts", "-o", "text.ts", *ranges, "--lang", "zh-CN",
                                         "--format", "text").stdout)

        Path(self.directory, "existing.ts").write_bytes(b"keep")
        self.assertIn("已存在", self.cli(2, "merge", "source.ts", "-o", "existing.ts", *ranges, "--lang", "zh-CN").stderr)
        self.assertEqual(Path(self.directory, "existing.ts").read_bytes(), b"keep")
        self.cli(3, "merge", "source.ts", "-o", "odd.ts", "--segment", "0:100:0:1", "--segment", f"{25 * 188}:{35 * 188}:2.5:3.5")
        self.assertFalse(Path(self.directory, "odd.ts").exists())
        missing = self.cli(1, "merge", "source.ts", "-o", "none.ts", "--lang", "zh-TW")
        self.assertIn("--segment", missing.stderr)
        self.assertIn("執行 tscutter merge --help", missing.stderr)
        self.assertIn("無效", self.cli(1, "merge", "source.ts", "-o", "none.ts", "--segment", "5:1:0:1", "--lang", "zh-TW").stderr)
        self.assertIn("--segment 0:3760000:0:10 --segment 7520000:11280000:20:30",
                      self.cli(0, "help", "merge", "--lang", "zh-CN").stdout)

    @unittest.skipUnless(TWO_PROGRAMS.exists(), "two-programs.ts is generated by tools/prepare-test-media.py --group frameaccurate")
    def test_programs_can_be_listed_and_one_program_merged_with_delayed_audio(self):
        listings = [self.cli(0, "probe", str(TWO_PROGRAMS), "--programs", "--lang", lang, "--format", "json").stdout
                    for lang in ["en-US", "zh-CN", "zh-TW"]]
        self.assertEqual(listings[0], listings[1])
        self.assertEqual(listings[0], listings[2])
        expected = [
            {"program": 1, "name": "First", "pmt_pid": 0x1000, "pcr_pid": 0x100,
             "video_pids": [0x100], "audio_pids": [0x101]},
            {"program": 2, "name": "Second", "pmt_pid": 0x1001, "pcr_pid": 0x102,
             "video_pids": [0x102], "audio_pids": [0x103]},
        ]
        self.assertEqual(expected, fields(listings[0])["programs"])
        self.assertIn("節目 2", self.cli(0, "probe", str(TWO_PROGRAMS), "--programs", "--lang", "zh-TW",
                                        "--format", "text").stdout)

        # 节目 2 视频 0x102 的随机访问点（适配字段 RAI）。
        data = TWO_PROGRAMS.read_bytes()
        keys = []
        for offset in range(0, len(data) - 187, 188):
            packet = data[offset:offset + 188]
            pid = ((packet[1] & 31) << 8) | packet[2]
            if pid == 0x102 and packet[1] & 0x40 and packet[3] & 0x20 and packet[4] and packet[5] & 0x40:
                keys.append(offset)
        ranges = ["--segment", f"{keys[1]}:{keys[3]}:1:3", "--segment", f"{keys[5]}:{keys[7]}:5:7"]
        reports = []
        for lang in ["en-US", "zh-CN", "zh-TW"]:
            result = self.cli(0, "merge", str(TWO_PROGRAMS), "-o", f"p-{lang}.ts", "--program", "2", *ranges,
                              "--audio-delay-ms", "120", "--lang", lang, "--format", "json")
            reports.append(without_output(result.stdout))
            size = Path(self.directory, f"p-{lang}.ts").stat().st_size
            self.assertEqual(size, reports[-1]["output_bytes"])
        self.assertEqual(reports[0], reports[1])
        self.assertEqual(reports[0], reports[2])
        expected = {"video_pid": 258, "program": 2, "audio_delay_seconds": 0.12,
                    "audio_delay_program": 2, "audio_delay_pids": [0x103]}
        self.assertEqual(expected, {key: reports[0][key] for key in expected})
        # 不指定节目或延迟时，报告没有对应的值。
        plain = self.cli(0, "merge", str(TWO_PROGRAMS), "-o", "plain.ts", *ranges, "--format", "json").stdout
        self.assertIsNone(fields(plain)["program"])
        self.assertIsNone(fields(plain)["audio_delay_seconds"])

        self.assertIn("節目 9", self.cli(3, "merge", str(TWO_PROGRAMS), "-o", "none.ts", "--program", "9", *ranges,
                                        "--lang", "zh-TW").stderr)
        self.assertIn("--program", self.cli(1, "merge", str(TWO_PROGRAMS), "-o", "none.ts", "--audio-delay-ms", "120",
                                            *ranges, "--lang", "zh-CN").stderr)
        self.assertIn("0x0100", self.cli(1, "merge", str(TWO_PROGRAMS), "-o", "none.ts", "--program", "2",
                                         "--video-pid", "256", *ranges).stderr)
        self.assertIn("-5000", self.cli(1, "merge", str(TWO_PROGRAMS), "-o", "none.ts", "--program", "2",
                                        "--audio-delay-ms", "-6000", *ranges).stderr)
        self.assertFalse(Path(self.directory, "none.ts").exists())
        Path(self.directory, "kept.ts").write_bytes(b"keep")
        self.cli(2, "merge", str(TWO_PROGRAMS), "-o", "kept.ts", "--program", "2", *ranges)
        self.assertEqual(Path(self.directory, "kept.ts").read_bytes(), b"keep")
        self.assertIn("tscutter probe recording.ts --programs", self.cli(0, "help", "merge").stdout)

        # 同一节目中的音频 PID 不是视频流；延迟边界值可用，越界（含 int 最小值）按参数错误处理。
        for lang, word in [("en-US", "video stream"), ("zh-CN", "视频流"), ("zh-TW", "視訊串流")]:
            with self.subTest(lang=lang):
                error = self.cli(1, "merge", str(TWO_PROGRAMS), "-o", "none.ts", "--program", "2", "--video-pid", "0x103",
                                 *ranges, "--lang", lang).stderr
                self.assertIn("0x0103", error)
                self.assertIn(word, error)
                for value in ["-2147483648", "2147483648", "5001"]:
                    self.assertIn("5000", self.cli(1, "merge", str(TWO_PROGRAMS), "-o", "none.ts", "--program", "2",
                                                   "--audio-delay-ms", value, *ranges, "--lang", lang).stderr)
        self.assertFalse(Path(self.directory, "none.ts").exists())
        for value in ["-5000", "5000"]:
            report = self.cli(0, "merge", str(TWO_PROGRAMS), "-o", f"bound{value}.ts", "--program", "2",
                              "--audio-delay-ms", value, *ranges, "--format", "json").stdout
            self.assertEqual(int(value) / 1000, fields(report)["audio_delay_seconds"])

    @unittest.skipUnless(TWO_PROGRAMS.exists(), "two-programs.ts is generated by tools/prepare-test-media.py --group frameaccurate")
    def test_audio_delay_only_moves_the_preview_program_when_its_pmt_is_missing_near_the_cut(self):
        # 切点之后把节目 2 的 PMT 换成空包（偏移不变），文件开头仍有完整的节目表，两个节目的音视频都保留。
        data = bytearray(TWO_PROGRAMS.read_bytes())
        keys = [offset for offset in range(0, len(data) - 187, 188) if packet_pid(data, offset) == 0x102 and
                data[offset + 1] & 0x40 and data[offset + 3] & 0x20 and data[offset + 4] and data[offset + 5] & 0x40]
        removed = 0
        for offset in range(keys[1], len(data) - 187, 188):
            if packet_pid(data, offset) == 0x1001:
                data[offset:offset + 188] = bytes([0x47, 0x1F, 0xFF, 0x10]) + bytes([0xFF]) * 184
                removed += 1
        self.assertGreater(removed, 0)
        source = Path(self.directory, "missing-pmt.ts")
        source.write_bytes(bytes(data))
        clips = [(keys[1], keys[3], 1, 3), (keys[5], keys[7], 5, 7)]
        points = write_points(source, Path(self.directory, "preview2.tscutpoints"), clips, 0x102, 2)

        plain = self.cli(0, "cut", str(source), "-o", "plain.ts", "--points", str(points), "--format", "json").stdout
        self.assertIsNone(fields(plain)["audio_delay_seconds"])
        reports = []
        for lang in ["en-US", "zh-CN", "zh-TW"]:
            result = self.cli(0, "cut", str(source), "-o", f"delayed-{lang}.ts", "--points", str(points),
                              "--audio-delay-ms", "120", "--lang", lang, "--format", "json")
            reports.append(without_output(result.stdout))
        self.assertEqual(reports[0], reports[1])
        self.assertEqual(reports[0], reports[2])
        self.assertEqual(2, reports[0]["audio_delay_program"])
        self.assertNotIn("program", reports[0])

        # 全节目输出：只有节目 2 音轨 PES 的 PTS/DTS 推后 10800；节目 1 的音轨、全部视频与 PCR 不变。
        before = Path(self.directory, "plain.ts").read_bytes()
        after = Path(self.directory, "delayed-en-US.ts").read_bytes()
        self.assertEqual(len(before), len(after))
        shifted = other = 0
        for offset in range(0, len(before), 188):
            pid = packet_pid(before, offset)
            if pid == 0x103 and before[offset + 1] & 0x40:
                old, new = pes_timestamps(before, offset), pes_timestamps(after, offset)
                self.assertIsNotNone(old[0])
                for a, b in zip(old, new):
                    self.assertEqual(a is None, b is None)
                    if a is not None:
                        self.assertEqual(10800, (b - a) % (1 << 33))
                shifted += 1
                continue
            other += pid == 0x101 and bool(before[offset + 1] & 0x40)
            self.assertEqual(before[offset:offset + 188], after[offset:offset + 188], f"PID {pid:#06x} at {offset}")
        self.assertGreater(shifted, 10)
        self.assertGreater(other, 10)

    @unittest.skipUnless(shutil.which("ffmpeg"), "ffmpeg is required to generate DVB AC-3")
    def test_dvb_private_ac3_is_listed_as_audio(self):
        # DVB（System B）把 AC-3 写成私有流 0x06 加 AC-3 descriptor。
        source = Path(self.directory, "dvb-ac3.ts")
        subprocess.run(["ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                        "testsrc=size=160x90:rate=25:duration=2", "-f", "lavfi", "-i",
                        "sine=frequency=440:sample_rate=48000:duration=2", "-c:v", "libx264", "-preset", "ultrafast",
                        "-c:a", "ac3", "-mpegts_flags", "system_b", str(source)], check=True, timeout=60)
        data = source.read_bytes()
        pmt = next(offset for offset in range(0, len(data), 188) if packet_pid(data, offset) == 0x1000)
        section = data[pmt + 5:pmt + 188]
        end = 3 + (((section[1] & 15) << 8) | section[2]) - 4
        streams = section[12 + (((section[10] & 15) << 8) | section[11]):end]
        types = {}
        while len(streams) >= 5:
            types[((streams[1] & 31) << 8) | streams[2]] = streams[0]
            streams = streams[5 + (((streams[3] & 15) << 8) | streams[4]):]
        self.assertEqual({0x100: 0x1B, 0x101: 0x06}, types)
        listings = [self.cli(0, "probe", str(source), "--programs", "--lang", lang, "--format", "json").stdout
                    for lang in ["en-US", "zh-CN", "zh-TW"]]
        self.assertEqual(listings[0], listings[1])
        self.assertEqual(listings[0], listings[2])
        self.assertEqual(([0x100], [0x101]), tuple(fields(listings[0])["programs"][0][key] for key in ("video_pids", "audio_pids")))

    def remux_env(self):
        """去掉会被自动发现的 FFmpeg 位置：只保留系统目录，不带 FFmpeg 环境变量。"""
        env = {key: value for key, value in os.environ.items()
               if key not in ("TSCUTTER_FFMPEG_ROOT", "FFMPEG_ROOT", "LD_LIBRARY_PATH", "DYLD_LIBRARY_PATH")}
        if os.name == "nt":
            windows = env.get("SYSTEMROOT", "C:\\Windows")
            env["PATH"] = os.pathsep.join([os.path.join(windows, "System32"), windows])
        else:
            env["PATH"] = "/usr/bin:/bin"
        return env

    def remux(self, code, *args, env=None):
        result = subprocess.run([EXE, "remux", *args], cwd=self.directory, capture_output=True,
                                encoding="utf-8", timeout=120, env=env or self.remux_env())
        self.assertEqual(result.returncode, code, result.stdout + result.stderr)
        return result

    def wav(self, name="tone.wav"):
        path = Path(self.directory, name)
        with wave.open(str(path), "wb") as output:
            output.setparams((1, 2, 48000, 0, "NONE", "not compressed"))
            output.writeframes(b"\0\0" * 4800)
        return path

    def test_remux_diagnoses_a_missing_or_mismatched_ffmpeg_runtime(self):
        source = self.wav()
        if self.remux_static(source):
            self.skipTest("this executable links FFmpeg statically")
        for lang, text in [("en-US", "FFmpeg 9 was not found"), ("zh-CN", "找不到 FFmpeg 9"), ("zh-TW", "找不到 FFmpeg 9")]:
            with self.subTest(lang=lang):
                error = self.remux(5, "-i", str(source), "-o", "out.mkv", "--lang", lang).stderr
                self.assertIn(text, error)
                self.assertIn("--ffmpeg-root", error)
        missing = self.directory / "missing-runtime"
        for command in ("probe", "mediainfo"):
            with self.subTest(command=command):
                unavailable = self.cli(5, command, source, "--ffmpeg-root", missing, "--lang", "en-US")
                self.assertIn("FFmpeg 9", unavailable.stderr)
                self.assertEqual("", unavailable.stdout)
                self.cli(2, command, "missing.wav", "--ffmpeg-root", missing, "--lang", "en-US")
        empty = Path(self.directory, "empty")
        empty.mkdir()
        self.assertIn("must contain", self.remux(5, "-i", str(source), "-o", "out.mkv", "--ffmpeg-root", str(empty), "--lang", "en-US").stderr)
        # 只放一个看起来对的文件：目录不完整，列出缺少的文件。
        names = ["avutil-61.dll", "swresample-7.dll", "swscale-10.dll", "avcodec-63.dll", "avformat-63.dll",
                 "avfilter-12.dll", "avdevice-63.dll"] if os.name == "nt" else None
        if names:
            partial = Path(self.directory, "partial")
            partial.mkdir()
            Path(partial, names[0]).write_bytes(b"MZ")
            error = self.remux(5, "-i", str(source), "-o", "out.mkv", "--ffmpeg-root", str(partial), "--lang", "zh-CN").stderr
            self.assertIn("不完整", error)
            self.assertIn("avcodec-63.dll", error)
            self.assertNotIn("avutil-61.dll", error)
            # 文件齐全但不是本机可加载的库：报告损坏或架构不符。
            broken = Path(self.directory, "broken")
            broken.mkdir()
            for name in names:
                Path(broken, name).write_bytes(b"not a library")
            for lang, text in [("en-US", "another operating system or CPU architecture"), ("zh-CN", "其他操作系统或 CPU 架构"),
                               ("zh-TW", "其他作業系統或 CPU 架構")]:
                with self.subTest(lang=lang):
                    self.assertIn(text, self.remux(5, "-i", str(source), "-o", "out.mkv", "--ffmpeg-root", str(broken), "--lang", lang).stderr)
        self.assertFalse(Path(self.directory, "out.mkv").exists())
        self.assertEqual([], [p.name for p in Path(self.directory).glob(".tscutter-*")])

    def remux_static(self, source):
        result = subprocess.run([EXE, "remux", "-i", str(source), "-o", "static-check.mkv", "--format", "json"], cwd=self.directory,
                                capture_output=True, encoding="utf-8", timeout=120, env=self.remux_env())
        Path(self.directory, "static-check.mkv").unlink(missing_ok=True)
        return result.returncode == 0

    @unittest.skipUnless(FFMPEG_RUNTIME, "set TSCUTTER_FFMPEG_ROOT to the FFmpeg 9 runtime directory")
    def test_remux_with_an_explicit_runtime_reports_the_same_fields_in_every_language(self):
        source = self.wav()
        reports = []
        for lang in ["en-US", "zh-CN", "zh-TW"]:
            result = self.remux(0, "-i", str(source), "-o", f"tone-{lang}.mkv", "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", lang,
                                "--format", "json")
            reports.append(without_output(result.stdout))
            size = Path(self.directory, f"tone-{lang}.mkv").stat().st_size
            self.assertEqual(size, reports[-1]["output_bytes"])
        self.assertEqual(reports[0], reports[1])
        self.assertEqual(reports[0], reports[2])
        self.assertEqual((1, ["WAV"], "mkv", 1), tuple(reports[0][key] for key in ("source_count", "input_format", "container", "tracks")))
        self.assertIn("容器", self.remux(0, "-i", str(source), "-o", "tone-text.mkv", "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", "zh-CN",
                                        "--format", "text").stdout)
        # PCM 不能不经重编码写进 TS：列出轨道，退出 3，不创建输出。
        error = self.remux(3, "-i", str(source), "-o", "tone.ts", "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", "zh-TW").stderr
        self.assertIn("0:0 PCM_S16LE", error)
        self.assertFalse(Path(self.directory, "tone.ts").exists())
        # 已有目标、与输入相同、不支持的扩展名：都不修改任何文件。
        Path(self.directory, "kept.mp4").write_bytes(b"keep")
        self.assertIn("already exists", self.remux(2, "-i", str(source), "-o", "kept.mp4", "--ffmpeg-root", FFMPEG_RUNTIME,
                                                   "--lang", "en-US").stderr)
        self.assertEqual(Path(self.directory, "kept.mp4").read_bytes(), b"keep")
        same = str(Path(self.directory, "tone-en-US.mkv"))
        self.assertIn("different file", self.remux(2, "-i", same, "-o", same, "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", "en-US").stderr)
        self.assertIn("mkv, mp4, ts, m2ts", self.remux(1, "-i", str(source), "-o", "tone.avi", "--lang", "en-US").stderr)
        self.assertEqual([], [p.name for p in Path(self.directory).glob(".tscutter-*")])

    def test_remux_help_shows_runnable_examples(self):
        for lang in ["en-US", "zh-CN", "zh-TW"]:
            with self.subTest(lang=lang):
                help_text = self.cli(0, "help", "remux", "--lang", lang).stdout
                self.assertIn("tscutter remux -i recording.ts -o recording.mkv", help_text)
                self.assertIn("tscutter remux -i main.mkv -i commentary.m4a -i captions.srt\n", help_text)
                self.assertIn("--track 0:0 --track 1:0 --track 2:0 --track-language 1:0=eng",
                              help_text)
                self.assertIn("--convert-subtitles -o final.mp4", help_text)
                self.assertTrue(any(line.lstrip().startswith("--ffmpeg-root") for line in help_text.splitlines()))
                self.assertTrue(any(line.lstrip().startswith("--convert-subtitles") for line in help_text.splitlines()))

    def ffmpeg(self, *args):
        subprocess.run(["ffmpeg", "-hide_banner", "-loglevel", "error", "-y", *map(str, args)], cwd=self.directory,
                       check=True, timeout=120)

    def probe_streams(self, name):
        """用 ffprobe 读回每条流的编码和语言标签。"""
        return [(stream["codec_type"], stream["codec_name"], stream.get("tags", {}).get("language", ""))
                for stream in self.probe_stream_entries(name, "codec_type,codec_name:stream_tags=language")]

    def probe_stream_entries(self, name, entries="codec_type,codec_name,channels"):
        output = subprocess.run(["ffprobe", "-v", "error", "-show_entries", f"stream={entries}", "-of", "json", name],
                                cwd=self.directory, capture_output=True, encoding="utf-8", check=True, timeout=60).stdout
        return json.loads(output)["streams"]

    @unittest.skipUnless(FFMPEG_RUNTIME and shutil.which("ffmpeg") and shutil.which("ffprobe"),
                         "needs TSCUTTER_FFMPEG_ROOT, ffmpeg and ffprobe")
    def test_remux_only_converts_subtitles_when_allowed_and_required(self):
        Path(self.directory, "cues.srt").write_text(
            "1\n00:00:00,500 --> 00:00:01,500\nhello\n\n2\n00:00:02,000 --> 00:00:03,000\nworld\n", encoding="utf-8")
        self.ffmpeg("-f", "lavfi", "-i", "testsrc=size=160x90:rate=25:duration=4", "-f", "lavfi", "-i",
                    "sine=frequency=440:sample_rate=48000:duration=4", "-i", "cues.srt", "-map", "0", "-map", "1",
                    "-map", "2", "-c:v", "mpeg4", "-c:a", "aac", "-c:s", "srt", "-avoid_negative_ts", "disabled", "sub.mkv")
        runtime = ["--ffmpeg-root", FFMPEG_RUNTIME]
        video, audio, subtitle = [stream[:2] for stream in self.probe_streams("sub.mkv")]
        self.assertEqual((("video", "mpeg4"), ("audio", "aac"), ("subtitle", "subrip")), (video, audio, subtitle))

        self.remux(0, "-i", "sub.mkv", "-o", "copy.mkv", *runtime, "--convert-subtitles")
        self.assertEqual(self.probe_streams("sub.mkv"), self.probe_streams("copy.mkv"))

        for lang, word in [("en-US", "The mp4 container cannot hold"), ("zh-CN", "mp4 容器不重新编码"),
                           ("zh-TW", "mp4 容器不重新編碼")]:
            with self.subTest(lang=lang):
                error = self.remux(3, "-i", "sub.mkv", "-o", "rejected.mp4", *runtime, "--lang", lang).stderr
                self.assertIn(word, error)
                self.assertIn("0:2 SUBRIP", error.upper())
        self.assertFalse(Path(self.directory, "rejected.mp4").exists())
        self.assertEqual([], list(self.directory.glob(".tscutter-*")))

        self.remux(0, "-i", "sub.mkv", "-o", "without.mp4", *runtime, "--track", "0", "--track", "1")
        self.assertEqual([video, audio], [stream[:2] for stream in self.probe_streams("without.mp4")])
        self.remux(0, "-i", "sub.mkv", "-o", "converted.mp4", *runtime, "--convert-subtitles")
        for second in ("-o", "--output"):
            with self.subTest(second_output_option=second):
                self.remux(1, "-i", "converted.mp4", "-o", second, "duplicate.mkv", *runtime)
                self.assertFalse((self.directory / "duplicate.mkv").exists())
        self.assertEqual([], list(self.directory.glob(".tscutter-*")))

        write_pgs_sample(self.directory / "bitmap.sup")
        self.ffmpeg("-i", "sub.mkv", "-i", "bitmap.sup", "-map", "0", "-map", "1", "-c", "copy",
                    "-avoid_negative_ts", "disabled", "bitmap.mkv")
        error = self.remux(3, "-i", "bitmap.mkv", "-o", "bitmap.mp4", *runtime, "--convert-subtitles", "--lang", "en-US").stderr
        self.assertIn("The mp4 container cannot hold", error)
        self.assertIn("0:3 HDMV_PGS_SUBTITLE", error.upper())
        self.assertNotIn("0:2 ", error)
        self.assertFalse(Path(self.directory, "bitmap.mp4").exists())
        self.assertEqual([], list(self.directory.glob(".tscutter-*")))
        self.remux(0, "-i", "bitmap.mkv", "-o", "ordered.mp4", *runtime, "--track", "2", "--track", "0", "--convert-subtitles")

        def milliseconds(stamp):
            hours, minutes, seconds, fraction = map(int, stamp.replace(",", ":").split(":"))
            return ((hours * 60 + minutes) * 60 + seconds) * 1000 + fraction

        converted = ("subtitle", "mov_text")
        for name, expected in (("converted.mp4", [video, audio, converted]), ("ordered.mp4", [converted, video])):
            with self.subTest(name=name):
                self.assertEqual(expected, [stream[:2] for stream in self.probe_streams(name)])
                output = subprocess.run(
                    ["ffmpeg", "-v", "error", "-i", name, "-map", "0:s:0", "-f", "srt", "-"],
                    cwd=self.directory, capture_output=True, encoding="utf-8", check=True, timeout=60).stdout.strip()
                cues = output.split("\n\n")
                self.assertEqual(2, len(cues))
                for cue, (start, end, text) in zip(cues, ((500, 1500, "hello"), (2000, 3000, "world"))):
                    _, times, line = cue.splitlines()
                    self.assertEqual(text, line)
                    actual_start, actual_end = map(milliseconds, times.split(" --> "))
                    self.assertAlmostEqual(start, actual_start, delta=2)
                    self.assertAlmostEqual(end, actual_end, delta=2)

        Path(self.directory, "kept.mkv").write_bytes(b"keep")
        self.remux(2, "-i", "sub.mkv", "-o", "kept.mkv", *runtime, "--convert-subtitles")
        self.assertEqual(Path(self.directory, "kept.mkv").read_bytes(), b"keep")
        self.assertEqual([], list(self.directory.glob(".tscutter-*")))

    @unittest.skipUnless(FFMPEG_RUNTIME and shutil.which("ffmpeg") and shutil.which("ffprobe"),
                         "needs TSCUTTER_FFMPEG_ROOT, ffmpeg and ffprobe")
    def test_remux_keeps_two_and_three_letter_languages(self):
        self.ffmpeg("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3", "-f", "lavfi", "-i",
                    "sine=frequency=660:sample_rate=48000:duration=3", "-map", "0", "-map", "1", "-c:a", "aac",
                    "-metadata:s:a:0", "language=ja", "-metadata:s:a:1", "language=fra", "lang-source.mkv")
        source = self.probe_streams("lang-source.mkv")
        self.assertEqual(["ja", "fra"], [stream[2] for stream in source])
        for container in ("mkv", "mp4"):
            with self.subTest(container=container):
                self.remux(0, "-i", "lang-source.mkv", "-o", f"lang.{container}", "--ffmpeg-root", FFMPEG_RUNTIME)
                output = self.probe_streams(f"lang.{container}")
                self.assertEqual([stream[:2] for stream in source], [stream[:2] for stream in output])
                # 日语的两字母代码换成 ISO 639-2 的 jpn；已有的三字母代码原样保留。
                self.assertEqual(["jpn", "fra"], [stream[2] for stream in output])

    def test_repair_fills_gaps_from_a_donor_without_ffmpeg(self):
        # 第一处缺失 2 帧；第二处缺失 40 帧（1.6 秒），是大段缺口。两处间隔超过 2 秒，按两次独立故障修复。
        write_video_stream(Path(self.directory, "reference.ts"), 160, {10, 11, *range(80, 120)})
        write_video_stream(Path(self.directory, "donor.ts"), 160, set())
        env = self.remux_env()

        def repair(code, *args):
            result = subprocess.run([EXE, "repair", "reference.ts", "--donor", "donor.ts", *args, "--format", "json"],
                                    cwd=self.directory,
                                    capture_output=True, encoding="utf-8", timeout=60, env=env)
            self.assertEqual(result.returncode, code, result.stdout + result.stderr)
            return result

        self.assertGreater(int(fields(self.cli(4, "check", "reference.ts", "--format", "json").stdout)["errors"]), 0)
        analysis = repair(0, "--analyze-only", "--match-large-gaps")
        self.assertEqual(2, fields(analysis.stdout)["repairable_issues"])
        self.assertIs(fields(analysis.stdout)["long_gaps_matched"], True)
        self.assertIn("full", [gap["result"] for gap in fields(analysis.stdout)["long_gaps"]])
        self.assertEqual(["donor.ts", "reference.ts"], sorted(p.name for p in Path(self.directory).iterdir()))

        result = fields(repair(0, "-o", "repaired.ts", "--match-large-gaps").stdout)
        self.assertEqual((2, 0), (result["errors_before"], result["errors_after"]))
        self.assertEqual(0, fields(self.cli(0, "check", "repaired.ts", "--format", "json").stdout)["errors"])
        donor = Path(self.directory, "donor.ts").read_bytes()
        repaired = Path(self.directory, "repaired.ts").read_bytes()
        self.assertEqual(packets_of(donor, 0x101), packets_of(repaired, 0x101))

        # 目标是输入或已存在时不写任何文件，已有文件保持不变。
        self.assertIn("different file", repair(2, "-o", "donor.ts", "--lang", "en-US").stderr)
        self.assertIn("already exists", repair(2, "-o", "repaired.ts", "--lang", "en-US").stderr)
        self.assertEqual(repaired, Path(self.directory, "repaired.ts").read_bytes())
        self.assertEqual([], [p.name for p in Path(self.directory).glob(".tscutter-*")])
        for lang in ["en-US", "zh-CN", "zh-TW"]:
            with self.subTest(lang=lang):
                self.assertIn("tscutter repair damaged.ts --donor backup.ts -o fixed.ts",
                              self.cli(0, "help", "repair", "--lang", lang).stdout)

    def test_repair_restores_frames_missing_just_before_a_long_gap_in_both_modes(self):
        # 第 30、31 帧缺失后不到 2 秒又缺第 80–119 帧；匹配大段缺口时两处合并为同一次故障，仍须逐帧补齐。
        write_video_stream(Path(self.directory, "reference.ts"), 160, {30, 31, *range(80, 120)})
        donor = packets_of(write_video_stream(Path(self.directory, "donor.ts"), 160, set()).read_bytes(), 0x101)
        env = self.remux_env()
        for name, options in (("normal.ts", []), ("matched.ts", ["--match-large-gaps"])):
            with self.subTest(mode=name):
                result = subprocess.run([EXE, "repair", "reference.ts", "--donor", "donor.ts", "-o", name, *options],
                                        cwd=self.directory, capture_output=True, encoding="utf-8", timeout=60, env=env)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                video = packets_of(Path(self.directory, name).read_bytes(), 0x101)
                frames = [struct.unpack(">i", video[offset + 18:offset + 22])[0] for offset in range(0, len(video), 188)]
                self.assertEqual(list(range(160)), frames)
                self.assertEqual(donor, video)

    @unittest.skipUnless(PERIODIC_AUDIO.exists(),
                         "mpeg2-refresh-numbered.ts is generated by tools/prepare-test-media.py --group frameaccurate")
    def test_repair_starts_periodic_audio_at_the_reference_time_with_long_gap_matching(self):
        # 素材音频是周期音，同一 PES 负载每 0.6 秒重复。视频在 PES 中段丢 3 包，随后整段丢失约 2.7 秒，
        # 两处合并为一次故障；音频轨的辅助源起点必须落在与参考源相同的时刻，而不是更早的同负载 PES。
        source = PERIODIC_AUDIO.read_bytes()
        packets = [source[offset:offset + 188] for offset in range(0, len(source) - 187, 188)]
        video = [index for index in range(8543, 10269) if packet_pid(packets[index], 0) == 0x100]
        drop = set(video[3:6]) | set(range(10269, 12788))
        Path(self.directory, "reference.ts").write_bytes(
            b"".join(packet for index, packet in enumerate(packets) if index not in drop))
        Path(self.directory, "donor.ts").write_bytes(source)
        result = subprocess.run([EXE, "repair", "reference.ts", "--donor", "donor.ts", "-o", "repaired.ts",
                                 "--match-large-gaps", "--format", "json"], cwd=self.directory, capture_output=True, encoding="utf-8", timeout=120, env=self.remux_env())
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("full", [gap["result"] for gap in fields(result.stdout)["long_gaps"]])
        repaired = Path(self.directory, "repaired.ts").read_bytes()
        for pid in (0x100, 0x101):
            with self.subTest(pid=hex(pid)):
                expected, actual = packets_of(source, pid), packets_of(repaired, pid)
                self.assertEqual(len(expected), len(actual))
                self.assertEqual([expected[o + 4:o + 188] for o in range(0, len(expected), 188)],
                                 [actual[o + 4:o + 188] for o in range(0, len(actual), 188)])
                pts = [pes_timestamps(actual, offset)[0] for offset in range(0, len(actual), 188)]
                pts = [value for value in pts if value is not None]
                self.assertEqual([pes_timestamps(expected, o)[0] for o in range(0, len(expected), 188)
                                  if pes_timestamps(expected, o)[0] is not None], pts)

    def test_cut_and_export_help_show_three_ways_to_remove_ads(self):
        for lang in ["en-US", "zh-CN", "zh-TW"]:
            with self.subTest(lang=lang):
                cut = self.cli(0, "help", "cut", "--lang", lang).stdout
                self.assertIn("tscutter cut recording.ts -o highlights.ts --range 10:20 --range 35:40", cut)
                self.assertIn("tscutter cut recording.ts -o no-ads.ts --range 10:20 --range 35: --remove", cut)
                self.assertIn("tscutter cut recording.ts -o no-ads.ts --points remove-ads.tscutpoints", cut)
                self.assertIn("tscutter cut recording.ts -o highlights.mkv --range 10:20 --range 35:40 --frame-accurate", cut)
                export = self.cli(0, "help", "export", "--lang", lang).stdout
                self.assertIn("tscutter export remove-ads-exact.tscut -o no-ads-exact.mkv", export)
                self.assertIn("tscutter export editing.tscut --queue --output-dir exports", export)

    def test_export_reports_invalid_project_json_in_all_modes(self):
        project = self.directory / "invalid.tscut"
        output = self.directory / "out.ts"
        for case, content in (("unclosed-object", "{"), ("empty-file", ""), ("null-queue-item", '{"Version":6,"Queue":[null]}')):
            project.write_text(content, encoding="utf-8")
            for mode in ((), ("-o", output), ("--queue",)):
                with self.subTest(case=case, mode=mode):
                    result = self.cli(3, "export", project, *mode, "--lang", "zh-CN")
                    self.assertIn("工程文件无效：", result.stderr)
                    self.assertEqual("", result.stdout)
                    self.assertEqual([project], list(self.directory.iterdir()))

    def test_cut_and_export_arguments_are_checked_before_anything_is_written(self):
        Path(self.directory, "source.ts").write_bytes(b"\x47" + bytes(187))
        Path(self.directory, "edit.tscutpoints").write_text("{}", encoding="utf-8")
        Path(self.directory, "edit.tscut").write_text("{}", encoding="utf-8")
        for args, text in [
            (["cut", "source.ts", "-o", "out.ts", "--range=-1:3"], "Invalid range"),
            (["cut", "source.ts", "-o", "out.ts", "--range", "5:3"], "Invalid range"),
            (["cut", "source.ts", "-o", "out.ts", "--range", "3:3"], "Invalid range"),
            (["cut", "source.ts", "-o", "out.ts", "--range", ":3"], "Invalid range"),
            (["cut", "source.ts", "-o", "out.ts", "--range", "1,5:3"], "Invalid range"),
            (["cut", "source.ts", "-o", "out.ts", "--remove"], "Use either --range or --points."),
            (["cut", "source.ts", "-o", "out.ts", "--range", "1:2", "--points", "edit.tscutpoints"], "Use either --range or --points."),
            (["cut", "source.ts", "-o", "out.ts", "--points", "edit.tscutpoints", "--remove"], "--remove only applies to --range"),
            (["cut", "source.ts", "-o", "out.ts", "--range", "1:2", "--exclude-pid", "0x2000"], "Invalid --exclude-pid '0x2000'"),
            (["cut", "source.ts", "-o", "out.ts", "--range", "1:2", "--exclude-pid", "audio"], "Invalid --exclude-pid 'audio'"),
            (["cut", "source.ts", "-o", "out.ts", "--range", "1:2", "--audio-delay-ms", "5001"], "Invalid --audio-delay-ms '5001'"),
            (["export", "edit.tscut", "-o", "out.ts", "--queue"], "Use either -o/--output or --queue, not both."),
            (["cut", "source.ts", "--range", "1:2"], "--range needs -o/--output."),
            (["export", "edit.tscut", "-o", "out.ts", "--output-dir", "."], "--output-dir only applies to --queue."),
            (["export", "edit.tscut", "-o", "out.ts", "--remove"], "--remove"),
        ]:
            with self.subTest(args=args):
                self.assertIn(text, self.cli(1, *args, "--lang", "en-US").stderr)
        self.assertEqual(["edit.tscut", "edit.tscutpoints", "source.ts"], sorted(p.name for p in self.directory.iterdir()))

    @unittest.skipUnless(FFMPEG_RUNTIME and shutil.which("ffmpeg") and FRAME_NUMBERED.exists(),
                         "needs TSCUTTER_FFMPEG_ROOT, ffmpeg and h264.ts from tools/prepare-test-media.py --group frameaccurate")
    def test_cut_keeps_or_removes_the_expected_frames(self):
        # 2.5–4.5 秒与 7.2–9.3 秒都不在关键帧上（关键帧为第 0、30、60……帧）。
        ranges = ["--range", "2.5:4.5", "--range", "7.2:9.3"]
        for name, options, expected, precision in [
            # 关键帧：起点退到不晚于它的关键帧，保留时含终点关键帧，删除时从终点关键帧恢复。
            ("keep.ts", [], [(60, 120), (210, 270)], "keyframe"),
            ("remove.ts", ["--remove"], [(0, 59), (120, 209), (270, 359)], "keyframe"),
            # 帧精确：按显示时间 [起点, 终点) 取舍，恰在终点的帧不在范围内。
            ("keep-exact.ts", ["--frame-accurate"], [(75, 134), (216, 278)], "frame-accurate"),
            ("remove-exact.mkv", ["--remove", "--frame-accurate"], [(0, 74), (135, 215), (279, 359)], "frame-accurate"),
        ]:
            with self.subTest(name=name):
                result = self.cut(0, name, *ranges, *options)
                self.assertEqual(precision, fields(result.stdout)["precision"])
                self.assertEqual(expand(expected), frame_numbers(Path(self.directory, name)))
        with self.subTest(name="to the end"):
            self.cut(0, "head.ts", "--range", "9:", "--remove", "--frame-accurate")
            self.assertEqual(list(range(270)), frame_numbers(Path(self.directory, "head.ts")))
        with self.subTest(name="nothing left"):
            self.assertIn("Nothing is left", self.cut(3, "empty.ts", "--range", "0:", "--remove", "--lang", "en-US").stderr)
            self.assertFalse(Path(self.directory, "empty.ts").exists())

        self.assertEqual([], [p.name for p in Path(self.directory).glob(".tscutter-*")])

    @unittest.skipUnless(TWO_PROGRAMS.exists(), "two-programs.ts is generated by tools/prepare-test-media.py --group frameaccurate")
    def test_cut_leaves_out_tracks_and_delays_audio_without_ffmpeg(self):
        # 剪辑点文件记录了字节位置（预览节目 2 的视频 0x102），按关键帧剪辑不需要 FFmpeg。
        data = TWO_PROGRAMS.read_bytes()
        keys = [offset for offset in range(0, len(data) - 187, 188) if packet_pid(data, offset) == 0x102 and
                data[offset + 1] & 0x40 and data[offset + 3] & 0x20 and data[offset + 4] and data[offset + 5] & 0x40]
        clips = [(keys[1], keys[3], 1, 3), (keys[5], keys[7], 5, 7)]
        points = write_points(TWO_PROGRAMS, Path(self.directory, "two.tscutpoints"), clips, 0x102, 2)

        def cut(code, output, *args):
            result = subprocess.run([EXE, "cut", str(TWO_PROGRAMS), "-o", output, "--points", str(points), *args, "--format", "json"],
                                    cwd=self.directory, capture_output=True, encoding="utf-8", timeout=60,
                                    env=self.remux_env())
            self.assertEqual(result.returncode, code, result.stdout + result.stderr)
            return result

        plain_report = cut(0, "plain.ts").stdout
        self.assertEqual([], fields(plain_report)["excluded_pids"])
        self.assertIsNone(fields(plain_report)["audio_delay_seconds"])
        plain = Path(self.directory, "plain.ts").read_bytes()

        # 去掉节目 1 的音轨：包与 PMT 条目一起去掉，十进制和十六进制的同一 PID 只算一次，其余 PID 原样保留。
        reports = []
        for lang in ["en-US", "zh-CN", "zh-TW"]:
            result = cut(0, f"dropped-{lang}.ts", "--exclude-pid", "0x0101", "--exclude-pid", "257", "--lang", lang)
            reports.append(without_output(result.stdout, "output_bytes", "output_flac"))
        self.assertEqual(reports[0], reports[1])
        self.assertEqual(reports[0], reports[2])
        self.assertEqual([0x101], reports[0]["excluded_pids"])
        dropped = Path(self.directory, "dropped-en-US.ts").read_bytes()
        self.assertEqual(set(pids_of(plain)) - {0x101}, set(pids_of(dropped)))
        self.assertEqual((0x100, [(0x1B, 0x100)]), pmt_streams(dropped, 0x1000))
        self.assertEqual(pmt_streams(plain, 0x1001), pmt_streams(dropped, 0x1001))
        for pid in (0x100, 0x102, 0x103):
            self.assertEqual(packets_of(plain, pid), packets_of(dropped, pid))

        # 音频延迟作用于所剪视频所属的节目 2：只有 0x103 的 PTS 推后 10800，节目 1 的音轨不变。
        delayed_report = fields(cut(0, "delayed.ts", "--audio-delay-ms", "120").stdout)
        self.assertEqual((0.12, 2), (delayed_report["audio_delay_seconds"], delayed_report["audio_delay_program"]))
        delayed = Path(self.directory, "delayed.ts").read_bytes()

        def first_pts(stream, pid):
            return next(pes_timestamps(stream, offset)[0] for offset in range(0, len(stream), 188)
                        if packet_pid(stream, offset) == pid and stream[offset + 1] & 0x40 and
                        pes_timestamps(stream, offset)[0] is not None)
        self.assertEqual(10800, (first_pts(delayed, 0x103) - first_pts(plain, 0x103)) % (1 << 33))
        self.assertEqual(first_pts(plain, 0x101), first_pts(delayed, 0x101))
        self.assertEqual(first_pts(plain, 0x102), first_pts(delayed, 0x102))

        # 写出前拒绝：所剪的视频、输入中没有的 PID、不属于 --program 的 PID；都不创建输出。
        for args, code, words in [
            (["--exclude-pid", "0x102"], 1, ["0x0102 is the video being cut", "0x0102 是所剪的视频", "0x0102 是所剪的視訊"]),
            (["--exclude-pid", "0x200"], 3, ["0x0200 is not a track in the input", "PID 为 0x0200 的轨道",
                                             "PID 為 0x0200 的軌道"]),
            (["--program", "1", "--exclude-pid", "0x103"], 1, ["0x0103 is not a track of program 1",
                                                                "0x0103 不是节目 1 的轨道", "0x0103 不是節目 1 的軌道"]),
        ]:
            for lang, word in zip(["en-US", "zh-CN", "zh-TW"], words):
                with self.subTest(args=args, lang=lang):
                    self.assertIn(word, cut(code, "none.ts", *args, "--lang", lang).stderr)
        self.assertFalse(Path(self.directory, "none.ts").exists())

        # 去掉节目 1 的视频 0x100（它承载节目 1 的 PCR）：负载包全部去掉，带 PCR 的包改为只含适配字段，个数不变。
        cut(0, "no-video1.ts", "--exclude-pid", "0x100")
        no_video1 = Path(self.directory, "no-video1.ts").read_bytes()

        def pcr_packets(stream, pid):
            return [offset for offset in range(0, len(stream), 188) if packet_pid(stream, offset) == pid and
                    stream[offset + 3] & 0x20 and stream[offset + 4] and stream[offset + 5] & 0x10]
        self.assertFalse(any(no_video1[offset + 3] & 0x10 for offset in range(0, len(no_video1), 188)
                             if packet_pid(no_video1, offset) == 0x100))
        self.assertGreater(len(pcr_packets(no_video1, 0x100)), 0)
        self.assertEqual(len(pcr_packets(plain, 0x100)), len(pcr_packets(no_video1, 0x100)))
        self.assertEqual((0x100, [(0x0F, 0x101)]), pmt_streams(no_video1, 0x1000))

        # 只导出节目 2 的单个片段（按节目筛选写出）：去掉它的音轨后只剩视频与节目 2 的节目表。
        single = json.loads(points.read_text(encoding="utf-8"))
        single["Clips"] = single["Clips"][:1]
        Path(self.directory, "one.tscutpoints").write_text(json.dumps(single), encoding="utf-8")
        result = subprocess.run([EXE, "cut", str(TWO_PROGRAMS), "-o", "program2.ts", "--points", "one.tscutpoints",
                                 "--program", "2", "--exclude-pid", "0x103"], cwd=self.directory,
                                capture_output=True, encoding="utf-8", timeout=60, env=self.remux_env())
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        program2 = Path(self.directory, "program2.ts").read_bytes()
        self.assertNotIn(0x103, pids_of(program2))
        self.assertEqual([(2, 0x1001)], pat_programs(program2))
        self.assertEqual((0x102, [(0x1B, 0x102)]), pmt_streams(program2, 0x1001))

        # 剪辑点文件保存的视频轨不在输入中：即使要改写音频，也报告视频轨缺失，而不是要求指定节目。
        stale = json.loads(points.read_text(encoding="utf-8"))
        stale["PreviewSelection"]["StreamId"] = 0x200
        Path(self.directory, "stale.tscutpoints").write_text(json.dumps(stale), encoding="utf-8")
        result = subprocess.run([EXE, "cut", str(TWO_PROGRAMS), "-o", "none.ts", "--points", "stale.tscutpoints",
                                 "--audio-delay-ms", "120", "--lang", "en-US"], cwd=self.directory,
                                capture_output=True, encoding="utf-8", timeout=60, env=self.remux_env())
        self.assertEqual(3, result.returncode, result.stdout + result.stderr)
        self.assertIn("saved video track 0x0200", result.stderr)
        self.assertFalse(Path(self.directory, "none.ts").exists())

    @unittest.skipUnless(FFMPEG_RUNTIME and TWO_PROGRAMS.exists() and FRAME_NUMBERED.exists(),
                         "needs TSCUTTER_FFMPEG_ROOT and the frameaccurate media from tools/prepare-test-media.py")
    def test_cut_track_options_apply_to_frame_accurate_and_remuxed_output(self):
        def cut(code, source, output, *args):
            result = subprocess.run([EXE, "cut", str(source), "-o", output, "--range", "1:3", *args, "--ffmpeg-root",
                                     FFMPEG_RUNTIME], cwd=self.directory, capture_output=True, encoding="utf-8",
                                    timeout=120, env=self.remux_env())
            self.assertEqual(result.returncode, code, result.stdout + result.stderr)
            return result

        # 帧精确剪辑节目 1 的视频并去掉它的音轨：输出只剩视频和节目表。
        self.assertEqual([0x101], fields(cut(0, TWO_PROGRAMS, "exact.ts", "--frame-accurate", "--exclude-pid", "0x101",
                                              "--format", "json").stdout)["excluded_pids"])
        exact = Path(self.directory, "exact.ts").read_bytes()
        self.assertNotIn(0x101, pids_of(exact))
        self.assertEqual([(0x1B, 0x100)], pmt_streams(exact, 0x1000)[1])
        # TS 来源写成 MKV：先按 TS 剪辑（去掉轨道），再封装；两个节目原有 4 条轨道，剩 3 条。
        cut(0, TWO_PROGRAMS, "dropped.mkv", "--exclude-pid", "0x101")
        streams = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "stream=codec_type", "-of", "csv=p=0",
                                  "dropped.mkv"], cwd=self.directory, capture_output=True, text=True).stdout.split()
        self.assertEqual(["audio", "video", "video"], sorted(streams))
        # MP4/MKV 来源没有 TS PID：在读取媒体之前拒绝，并指向 remux --track。
        mp4 = FRAME_NUMBERED.with_suffix(".mp4")
        self.assertIn("remux --track", cut(1, mp4, "none.mp4", "--exclude-pid", "0x101", "--lang", "en-US").stderr)
        self.assertFalse(Path(self.directory, "none.mp4").exists())
        self.assertEqual(0.12, fields(cut(0, mp4, "delayed.mp4", "--audio-delay-ms", "120", "--format", "json").stdout)[
            "audio_delay_seconds"])
        cut(0, mp4, "plain.mp4")

        def start(name, kind):
            return float(subprocess.run(["ffprobe", "-v", "error", "-select_streams", kind, "-show_entries",
                                         "stream=start_time", "-of", "csv=p=0", name], cwd=self.directory,
                                        capture_output=True, text=True).stdout.split()[0])
        # 音频相对视频推后 120 毫秒。
        self.assertAlmostEqual(0.12, (start("delayed.mp4", "a:0") - start("delayed.mp4", "v:0")) -
                               (start("plain.mp4", "a:0") - start("plain.mp4", "v:0")), delta=0.002)

        # M2TS（192 字节包）：去掉的轨道在输出中没有包，PMT 中也没有条目，包长不变。
        cut(0, FRAME_NUMBERED_M2TS, "no-audio.m2ts", "--exclude-pid", "0x1100")
        m2ts = Path(self.directory, "no-audio.m2ts").read_bytes()
        self.assertEqual(0, len(m2ts) % 192)
        packets = b"".join(m2ts[offset + 4:offset + 192] for offset in range(0, len(m2ts), 192))
        self.assertNotIn(0x1100, pids_of(packets))
        self.assertIn(0x1011, pids_of(packets))
        self.assertEqual([(0x1B, 0x1011)], pmt_streams(packets, 0x100)[1])

        # export：工程中保存的轨道选择写成 MKV 时，同样不留下中间 TS 文件。
        data = TWO_PROGRAMS.read_bytes()
        keys = [offset for offset in range(0, len(data) - 187, 188) if packet_pid(data, offset) == 0x102 and
                data[offset + 1] & 0x40 and data[offset + 3] & 0x20 and data[offset + 4] and data[offset + 5] & 0x40]
        # 借用剪辑点文件的来源指纹与片段格式（预览节目 2 的视频 0x102）。
        saved = json.loads(write_points(TWO_PROGRAMS, Path(self.directory, "two.tscutpoints"),
                                        [(keys[1], keys[3], 1, 3)], 0x102, 2).read_text(encoding="utf-8"))
        project = {
            "Version": 6, "Source": dict(saved["Source"], Path=str(TWO_PROGRAMS)),
            "PreviewSelection": saved["PreviewSelection"], "CutMode": "KeyFrame", "ClipMode": "Keep",
            "ExcludedTsPids": [0x101], "Clips": [dict(clip, IsSelected=True) for clip in saved["Clips"]],
        }
        Path(self.directory, "tracks.tscut").write_text(json.dumps(project), encoding="utf-8")
        result = subprocess.run([EXE, "export", "tracks.tscut", "-o", "project.mkv", "--ffmpeg-root", FFMPEG_RUNTIME],
                                cwd=self.directory, capture_output=True, encoding="utf-8", timeout=120,
                                env=self.remux_env())
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        streams = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "stream=codec_type", "-of", "csv=p=0",
                                  "project.mkv"], cwd=self.directory, capture_output=True, text=True).stdout.split()
        self.assertEqual(["audio", "video", "video"], sorted(streams))
        self.assertEqual([], [p.name for p in Path(self.directory).glob(".tscutter-*")])

    def assert_failed_output_cleanup(self, error, pattern):
        retained = list(self.directory.glob(pattern))
        self.assertEqual(0 if os.name == "nt" else 1, len(retained))
        for path in retained:
            self.assertIn(f"Output retained because its identity changed or safe removal is unavailable: {path}", error)
            # 已验证保留文件和提示；清理测试目录，后续操作继续检查各自的输出。
            path.unlink()

    def run_cli(self, code, *args, timeout=120):
        result = subprocess.run([EXE, *args], cwd=self.directory, capture_output=True, encoding="utf-8",
                                timeout=timeout, env=self.remux_env())
        self.assertEqual(result.returncode, code, result.stdout + result.stderr)
        return result

    @unittest.skipUnless(FFMPEG_RUNTIME and FIELD_CODED_H264_SAMPLE and shutil.which("ffprobe"),
                         "needs TSCUTTER_FFMPEG_ROOT, TSCUTTER_FIELD_CODED_H264_SAMPLE and ffprobe")
    def test_frame_accurate_cut_at_second_field(self):
        source = Path(FIELD_CODED_H264_SAMPLE).resolve()

        def probe(path, section, entries):
            result = subprocess.run(
                ["ffprobe", "-v", "error", "-select_streams", "v:0", "-read_intervals", "%+5",
                 f"-show_{section}s", "-show_entries", f"{section}={entries}", "-of", "json", path],
                capture_output=True, check=True, timeout=60)
            return json.loads(result.stdout)[f"{section}s"]

        packets = probe(source, "packet", "pts,flags")
        origin = next(int(packet["pts"]) for packet in packets if "pts" in packet and "K" in packet["flags"])
        packet_pts = {int(packet["pts"]) for packet in packets if "pts" in packet}
        displayed = [int(frame["best_effort_timestamp"]) for frame in probe(source, "frame", "best_effort_timestamp")
                     if "best_effort_timestamp" in frame]
        pairs = []
        for first, following in zip(displayed, displayed[1:]):
            if first < origin + 90_000:
                continue
            midpoint = (first + following) // 2
            second = next((pts for pts in (midpoint, midpoint + 1) if first < pts < following and pts in packet_pts), None)
            if second is not None:
                pairs.append((second, following))
            if len(pairs) == 3:
                break
        self.assertEqual(3, len(pairs), "expected a field-coded H.264 transport stream")

        for number, (second, following) in enumerate(pairs):
            with self.subTest(second_field_pts=second):
                start = (second - origin) / 90_000
                output = self.directory / f"field-{number}.ts"
                result = self.run_cli(0, "cut", source, "-o", output, "--frame-accurate", "--range",
                                      f"{start:.9f}:{start + 1:.9f}", "--ffmpeg-root", FFMPEG_RUNTIME, "--format", "json")
                # 第二场的时刻与逐帧编码的视频一样取下一帧。
                self.assertEqual(following, fields(result.stdout)["kept"][0]["start_pts"])
                first_output = probe(output, "frame", "best_effort_timestamp")[0]
                self.assertEqual(following, int(first_output["best_effort_timestamp"]))

    @unittest.skipUnless(FFMPEG_RUNTIME and shutil.which("ffmpeg"), "needs TSCUTTER_FFMPEG_ROOT and ffmpeg")
    def test_audio_and_cut_inspection_use_mp4_content_despite_ts_sync_bytes(self):
        runtime = ["--ffmpeg-root", FFMPEG_RUNTIME, "--format", "json"]
        self.ffmpeg("-f", "lavfi", "-i", "sine=duration=0.25", "-c:a", "aac", "-f", "ipod", "aac.ts")
        payload = bytearray(188 * 8)
        payload[::188] = b"\x47" * 8
        with (self.directory / "aac.ts").open("ab") as output:
            output.write(struct.pack(">I4s", len(payload) + 8, b"free") + payload)
        probe = self.run_cli(0, "probe", "aac.ts", *runtime).stdout
        self.assertEqual("MP4 / MOV", fields(probe)["input_format"])
        self.assertIn("AAC", [track["codec"] for track in fields(probe)["tracks"]])
        audio = self.run_cli(0, "audio", "aac.ts", *runtime).stdout
        self.assertTrue(fields(audio)["input_format"].startswith("mov,"))
        self.assertEqual(1, len(fields(audio)["tracks"]))
        self.assertIn("AAC", [track["codec"] for track in fields(audio)["tracks"]])
        self.assertIn("sound", [track["level"] for track in fields(audio)["tracks"]])
        self.assertTrue(all(track["pid"] is None for track in fields(audio)["tracks"]))
        cut = self.run_cli(0, "cut", "aac.ts", *runtime).stdout
        self.assertEqual("MP4 / MOV", fields(cut)["input_format"])
        self.assertIn("AAC", [track["codec"] for track in fields(cut)["tracks"]])
        self.assertNotIn("packet_size", fields(cut))

    @unittest.skipUnless(FFMPEG_RUNTIME and FRAME_NUMBERED.exists() and FRAME_NUMBERED_M2TS.exists(),
                         "needs TSCUTTER_FFMPEG_ROOT and the frameaccurate media")
    def test_audio_preserves_ts_layouts_and_prefixed_input(self):
        ts = FRAME_NUMBERED.read_bytes()
        prefix = b"preamble" * 1009
        no_runtime = self.directory / "empty-runtime"
        no_runtime.mkdir()
        for name, data, pid, size, offset in (("plain.mp4", ts, "0x0101", 188, 0),
                                              ("m2ts.bin", FRAME_NUMBERED_M2TS.read_bytes(), "0x1100", 192, 0),
                                              ("prefixed.bin", prefix + ts, "0x0101", 188, len(prefix))):
            with self.subTest(name=name):
                (self.directory / name).write_bytes(data)
                audio = self.run_cli(0, "audio", name, "--ffmpeg-root", FFMPEG_RUNTIME, "--format", "json").stdout
                self.assertEqual("mpegts", fields(audio)["input_format"])
                self.assertEqual(1, len(fields(audio)["tracks"]))
                self.assertIn(int(pid, 16), [track["pid"] for track in fields(audio)["tracks"]])
                self.assertIn("sound", [track["level"] for track in fields(audio)["tracks"]])
                cut = self.run_cli(0, "cut", name, "--ffmpeg-root", str(no_runtime), "--format", "json")
                report = fields(cut.stdout)
                self.assertEqual((size, offset, 1),
                                 (report["packet_size"], report["packet_offset"], len(report["programs"])))
                self.assertEqual("", cut.stderr)

    @unittest.skipUnless(FFMPEG_RUNTIME and shutil.which("ffmpeg") and shutil.which("ffprobe") and FRAME_NUMBERED.exists(),
                         "needs TSCUTTER_FFMPEG_ROOT, ffmpeg, ffprobe and the frameaccurate media")
    def test_explicit_merge_accepts_the_second_sample_rate_group(self):
        runtime = ["--ffmpeg-root", FFMPEG_RUNTIME, "--format", "json", "--lang", "en-US"]
        source = "six-tracks.ts"
        self.ffmpeg("-i", FRAME_NUMBERED, "-f", "lavfi", "-i", "sine=sample_rate=48000:duration=4",
                    "-f", "lavfi", "-i", "sine=sample_rate=44100:duration=4", "-map", "0:v:0",
                    *["-map", "1:a:0"] * 3, *["-map", "2:a:0"] * 3, "-t", "4",
                    "-c:v", "copy", "-c:a", "mp2", "-ac", "2", "-streamid", "0:0x120",
                    *[arg for i in range(6) for arg in ("-streamid", f"{i + 1}:{0x100 + i}")], source)
        mapping = "0x105,0x103s,0x104"
        automatic = self.run_cli(0, "audio", source, *runtime)
        self.assertIn([0x100, 0x101, 0x102], [row["candidates"] for row in fields(automatic.stdout)["merge_programs"]])
        selected = self.run_cli(0, "audio", source, "--merge", mapping, *runtime)
        self.assertIn([0x103, 0x104, 0x105], [row["candidates"] for row in fields(selected.stdout)["merge_programs"]])
        self.assertIn([0x105, 0x103, 0x104], [row["checked"] for row in fields(selected.stdout)["merge_programs"]])
        merged = self.run_cli(0, "cut", source, "-o", "merged.ts", "--range", "1:3", "--merge-stereo",
                              mapping, "--merge-unverified", *runtime)
        self.assertEqual(merge_mapping(0x105, -0x103, 0x104), fields(merged.stdout)["merge_stereo"])
        self.assertIn("ac3,6,0x105", subprocess.run(
            ["ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "stream=codec_name,channels,id",
             "-of", "csv=p=0", "merged.ts"], cwd=self.directory, capture_output=True, text=True, check=True).stdout.split())

        self.ffmpeg("-i", source, "-map", "0", "-c", "copy",
                    *[arg for i in range(6) for arg in ("-streamid", f"{i + 1}:{0x100 + i}")],
                    "-streamid", "0:0x120", "-program", "program_num=1:st=0:st=1:st=2:st=3:st=4:st=5",
                    "-program", "program_num=2:st=6", "split.ts")
        for name, invalid in ((source, "0x100,0x103,0x104"), ("split.ts", mapping)):
            with self.subTest(name=name):
                audio = self.run_cli(3, "audio", name, "--merge", invalid, *runtime)
                self.assertIn("are not three stereo tracks", audio.stderr)
                cut = self.run_cli(3, "cut", name, "-o", "rejected.ts", "--range", "1:3", "--merge-stereo",
                                   invalid, "--merge-unverified", *runtime)
                self.assertIn("are not three stereo tracks", cut.stderr)
                self.assertFalse((self.directory / "rejected.ts").exists())

    @unittest.skipUnless(FFMPEG_RUNTIME and CHANNEL_MERGE.exists() and FRAME_NUMBERED.exists(),
                         "needs TSCUTTER_FFMPEG_ROOT and the media from tools/prepare-test-media.py --group remux/frameaccurate")
    def test_audio_analysis_decides_whether_cut_merges_three_stereo_tracks(self):
        runtime = ["--ffmpeg-root", FFMPEG_RUNTIME]
        # 探测：三条候选音轨，0x102 的右声道只有低频（LFE），分析推出 L/R、C/LFE、Ls/Rs 的映射；各语言的 JSON 输出相同。
        reports = [self.run_cli(0, "audio", str(CHANNEL_MERGE), *runtime, "--format", "json", "--lang", lang).stdout
                   for lang in ["en-US", "zh-CN", "zh-TW"]]
        self.assertEqual(reports[0], reports[1])
        self.assertEqual(reports[0], reports[2])
        tracks = audio_tracks(reports[0])
        self.assertEqual([0x101, 0x102, 0x103], sorted(tracks))
        self.assertEqual(["right", "none", "none"], [tracks[pid]["low_only"] for pid in (0x102, 0x101, 0x103)])
        self.assertTrue(all(track["merge_candidate"] is True and track["dolby_e"] is False for track in tracks.values()))
        self.assertEqual([{"merge_program": 1, "candidates": [0x101, 0x102, 0x103], "checked": [0x101, 0x102, 0x103],
                           "verdict": "suggested", "suggestion": [merge_mapping(0x101, 0x102, 0x103)]}],
                         fields(reports[0])["merge_programs"])
        self.assertIn("可以推出映射", self.run_cli(0, "audio", str(CHANNEL_MERGE), *runtime, "--format", "text",
                                                   "--lang", "zh-CN").stdout)
        # --merge 按给定顺序检查，建议仍是分析推出的映射；不是同一节目中可合并的立体声音轨时拒绝。
        given = self.run_cli(0, "audio", str(CHANNEL_MERGE), "--merge", "0x103,0x102,0x101", *runtime, "--format", "json")
        self.assertEqual([0x103, 0x102, 0x101], fields(given.stdout)["merge_programs"][0]["checked"])
        self.assertEqual([merge_mapping(0x101, 0x102, 0x103)], fields(given.stdout)["merge_programs"][0]["suggestion"])
        self.assertIn("are not three stereo tracks", self.run_cli(3, "audio", str(CHANNEL_MERGE), "--merge",
                                                                  "0x100,0x102,0x103", *runtime, "--lang", "en-US").stderr)
        self.assertIn("Invalid --merge", self.run_cli(1, "audio", str(CHANNEL_MERGE), "--merge", "0x101,0x102",
                                                      "--lang", "en-US").stderr)

        def streams(name):
            # TS 的流在节目下与单独各列一次，按内容去重。
            return set(subprocess.run(["ffprobe", "-v", "error", "-show_entries", "stream=codec_name,channels,id",
                                       "-of", "csv=p=0", name], cwd=self.directory, capture_output=True,
                                      text=True).stdout.split())

        def cut(code, output, *args):
            return self.run_cli(code, "cut", str(CHANNEL_MERGE), "-o", output, "--range", "1:3", *args, *runtime,
                                "--format", "json", "--lang", "en-US")

        # auto：采用分析推出的映射，三条音轨替换为一条 5.1 的 AC-3（放在前置来源的 PID 上）。
        summary = fields(cut(0, "auto.ts", "--merge-stereo", "auto").stdout)
        self.assertEqual((merge_mapping(0x101, 0x102, 0x103), True), (summary["merge_stereo"], summary["merge_verified"]))
        self.assertEqual({"ac3,6,0x101", "h264,0x100"}, streams("auto.ts"))
        # 帧精确剪辑与指定节目时同样合并；不存在的节目在探测之前拒绝。
        cut(0, "exact.ts", "--merge-stereo", "auto", "--frame-accurate")
        self.assertEqual({"ac3,6,0x101", "h264,0x100"}, streams("exact.ts"))
        cut(0, "program.ts", "--merge-stereo", "0x101,0x102,0x103", "--program", "1")
        self.assertEqual({"ac3,6,0x101", "h264,0x100"}, streams("program.ts"))
        self.assertIn("Program 2 was not found", cut(3, "none.ts", "--merge-stereo", "auto", "--program", "2").stderr)
        # 给定的映射与分析不一致：拒绝并给出建议，不写出文件；加 --merge-unverified 时照给定映射合并并说明。
        refused = cut(3, "wrong.ts", "--merge-stereo", "0x103,0x102,0x101")
        self.assertIn("Suggested mapping: 0x0101,0x0102,0x0103", refused.stderr)
        self.assertIn("--merge-unverified", refused.stderr)
        self.assertFalse(Path(self.directory, "wrong.ts").exists())
        forced = cut(0, "forced.ts", "--merge-stereo", "0x103,0x102,0x101", "--merge-unverified")
        self.assertIn("although the analysis does not confirm it", forced.stderr)
        self.assertEqual((merge_mapping(0x103, 0x102, 0x101), False),
                         tuple(fields(forced.stdout)[key] for key in ("merge_stereo", "merge_verified")))
        self.assertEqual({"ac3,6,0x103", "h264,0x100"}, streams("forced.ts"))
        # 摘要列出默认输出的编码、布局和码率。
        default = fields(cut(0, "default.ts", "--merge-stereo", "auto").stdout)
        self.assertEqual([{"codec": "ac3", "layout": "original", "bitrate_kbps": 448, "language": None}], default["merge_output"])
        self.assertEqual([False], default["merge_keep"])
        # 指定输出并保留来源：一路英语 AAC 立体声与一路 5.1 E-AC-3 写在新 PID 上，三条立体声来源原样保留。
        custom = cut(0, "custom.ts", "--merge-stereo", "auto", "--merge-output", "aac,stereo,128,eng",
                     "--merge-output", "eac3", "--merge-keep").stdout
        self.assertEqual([{"codec": "aac", "layout": "stereo", "bitrate_kbps": 128, "language": "eng"},
                          {"codec": "eac3", "layout": "original", "bitrate_kbps": 448, "language": None}], fields(custom)["merge_output"])
        self.assertEqual([True], fields(custom)["merge_keep"])
        self.assertEqual({"aac,2,0x104", "eac3,6,0x105", "mp2,2,0x101", "mp2,2,0x102", "mp2,2,0x103", "h264,0x100"},
                         streams("custom.ts"))
        languages = set(subprocess.run(["ffprobe", "-v", "error", "-select_streams", "a", "-show_entries",
                                        "stream=id:stream_tags=language", "-of", "csv=p=0", "custom.ts"],
                                       cwd=self.directory, capture_output=True, text=True).stdout.split())
        self.assertIn("0x104,eng", languages)
        # 输出不适用于 5.1 来源时在探测前拒绝，列出可选的码率或布局；只给输出不给合并是参数错误。
        self.assertIn("aac with 2 output channels supports 128 160 192 256 320 kbps",
                      cut(1, "none.ts", "--merge-stereo", "auto", "--merge-output", "aac,stereo,448").stderr)
        self.assertIn("Available layouts: original stereo.",
                      cut(1, "none.ts", "--merge-stereo", "auto", "--merge-output", "pcm,mono").stderr)
        self.assertIn("--merge-keep needs --merge-stereo.", cut(1, "none.ts", "--merge-keep").stderr)
        # 其他拒绝：不是杜比 E 的 PID、同时被排除的来源、非 TS 来源；都不写出文件。
        self.assertIn("Dolby E tracks in the input: -.", cut(3, "none.ts", "--dolby-e", "0x101").stderr)
        self.assertIn("also given to --exclude-pid",
                      cut(1, "none.ts", "--merge-stereo", "auto", "--exclude-pid", "0x102").stderr)
        self.assertIn("only apply to TS and M2TS sources",
                      self.run_cli(1, "cut", str(FRAME_NUMBERED.with_suffix(".mp4")), "-o", "none.mp4", "--range", "1:3",
                                   "--merge-stereo", "auto", *runtime, "--lang", "en-US").stderr)
        self.assertEqual(sorted(["auto.ts", "custom.ts", "default.ts", "exact.ts", "forced.ts", "program.ts"]),
                         sorted(path.name for path in Path(self.directory).iterdir()))

    @unittest.skipUnless(FFMPEG_RUNTIME and CHANNEL_MERGE.exists() and FRAME_NUMBERED.exists() and shutil.which("ffmpeg"),
                         "needs TSCUTTER_FFMPEG_ROOT, ffmpeg, channel-merge.ts and h264.ts")
    def test_frame_accurate_dts_correction_rejects_audio_rebuilding(self):
        source = self.directory / "late-dts.ts"
        subprocess.run(["ffmpeg", "-v", "error", "-i", FRAME_NUMBERED, "-i", CHANNEL_MERGE,
                        "-map", "0:v:0", "-map", "1:a", "-c", "copy", "-shortest", source],
                       capture_output=True, check=True, timeout=30)
        # 保留压缩画面和三条音轨。
        data = delay_video_dts(source.read_bytes())
        source.write_bytes(data)
        args = ("cut", source, "--range", "1:3", "--frame-accurate", "--ffmpeg-root", FFMPEG_RUNTIME)
        self.run_cli(0, *args, "-o", "normalized.mp4")
        self.run_cli(0, *args, "-o", "excluded.ts", "--exclude-pid", "0x101")
        before = list(self.directory.iterdir())

        for output, lang, diagnostic in [
            ("rebuild.mp4", "en-US", "This source requires video DTS correction."),
            ("rebuild.ts", "zh-CN", "此素材需要修正视频 DTS"),
            ("rebuild.mp4", "zh-TW", "此素材需要修正視訊 DTS"),
        ]:
            with self.subTest(output=output, lang=lang):
                result = self.run_cli(3, *args, "-o", output, "--merge-stereo", "auto", "--merge-output", "flac",
                                      "--lang", lang)
                self.assertIn(diagnostic, result.stderr)
                self.assertCountEqual(before, self.directory.iterdir())

        frames = sorted(pes_timestamps(data, offset)[0] for offset in range(0, len(data), 188)
                        if packet_pid(data, offset) == 0x100 and data[offset + 1] & 0x40)
        points = write_points(source, self.directory / "dts.tscutpoints", [(0, 188, 1, 3)], 0x100, 1)
        saved = json.loads(points.read_text(encoding="utf-8"))
        project = self.directory / "dts.tscut"
        project.write_text(json.dumps({
            "Version": 6, "Source": dict(saved["Source"], Path=str(source)),
            "PreviewSelection": saved["PreviewSelection"], "CutMode": "FrameAccurate", "ClipMode": "Keep",
            "Clips": [dict(saved["Clips"][0], IsSelected=True, StartPts=frames[30], EndPts=frames[90])],
            "ChannelMerge": [{"ProgramId": 1, "Merge": True, "Sources": [{"Pid": pid} for pid in (257, 258, 259)],
                              "Outputs": [{"Codec": 3}]}],
        }), encoding="utf-8")
        before = list(self.directory.iterdir())
        result = self.run_cli(3, "export", project, "-o", "project.mp4",
                              "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", "en-US")
        self.assertIn("This source requires video DTS correction.", result.stderr)
        self.assertCountEqual(before, self.directory.iterdir())

    @unittest.skipUnless(FFMPEG_RUNTIME and CHANNEL_MERGE.exists() and TWO_PROGRAMS.exists() and FRAME_NUMBERED.exists() and
                         shutil.which("ffprobe"), "needs TSCUTTER_FFMPEG_ROOT, ffprobe and the frameaccurate and remux media")
    def test_streamed_cuts_match_cutting_to_ts_first(self):
        runtime = ("--ffmpeg-root", FFMPEG_RUNTIME)
        # 三条同为 MP2 的音轨 0x101–0x103，排除中间一条：按流顺序或编码猜对应关系都会选错轨道。
        third = CHANNEL_MERGE.stat().st_size // 3 // 188 * 188
        points = write_points(CHANNEL_MERGE, self.directory / "clip.tscutpoints",
                              [(0, third, 0, 1), (2 * third, -1, 2, 3)], 0x100, 1)
        saved = json.loads(points.read_text(encoding="utf-8"))
        project = self.directory / "clip.tscut"
        project.write_text(json.dumps({"Version": 6, "Source": saved["Source"], "PreviewSelection": saved["PreviewSelection"],
                                       "CutMode": "KeyFrame", "ClipMode": "Keep", "ExcludedTsPids": [0x102],
                                       "Clips": [dict(clip, IsSelected=True) for clip in saved["Clips"]]}), encoding="utf-8")

        def packets(name):
            probe = subprocess.run(["ffprobe", "-v", "error", "-show_packets", "-show_data_hash", "sha256", "-show_entries",
                                    "packet=stream_index,pts,dts,duration,flags,data_hash", "-of", "json", name],
                                   cwd=self.directory, capture_output=True, encoding="utf-8", check=True, timeout=60)
            return json.loads(probe.stdout)["packets"]

        # 节目表中途变化：开头登记了音频 0x101，所选片段先只有视频（PMT 不列音频），之后音频随新版 PMT 重新出现。
        data = FRAME_NUMBERED.read_bytes()
        body = psi_sections(data, 0x1000)[0][8:-4]
        entries = body[4 + (((body[2] & 0x0F) << 8) | body[3]):]
        video_only = body[:len(body) - len(entries)] + entries[:5 + (((entries[3] & 0x0F) << 8) | entries[4])]
        keys = [offset for offset in range(0, len(data) - 187, 188) if packet_pid(data, offset) == 0x100 and
                data[offset + 1] & 0x40 and data[offset + 3] & 0x20 and data[offset + 4] and data[offset + 5] & 0x40]
        late = bytearray()
        for offset in range(0, len(data), 188):
            packet, pid = data[offset:offset + 188], packet_pid(data, offset)
            if keys[3] <= offset < keys[7] and pid == 0x101:
                continue
            if offset >= keys[3] and pid == 0x1000:
                version, table = (1, video_only) if offset < keys[7] else (2, body)
                packet = section_packet(0x1000, psi_section(0x02, 1, table, version=version), packet[3] & 0x0F)
            late += packet
        late_source = self.directory / "late.ts"
        late_source.write_bytes(bytes(late))
        late_points = write_points(late_source, self.directory / "late.tscutpoints", [(keys[3], -1, 3, 12)], 0x100, 1)
        # 未排除的轨道在剪辑后段出现，仍按输入已变化拒绝。
        failure = self.run_cli(2, "cut", late_source, "--points", late_points, "-o", "late-all.mp4",
                               *runtime, "--lang", "en-US")
        self.assertIn("The input changed", failure.stderr)
        self.assert_failed_output_cleanup(failure.stderr, ".tscutter-mux-*.tmp")

        # 帧精确工程：两个片段按视频帧的源 PTS 保存，同样排除 0x102。
        merge_data = CHANNEL_MERGE.read_bytes()
        frames = sorted(pes_timestamps(merge_data, offset)[0] for offset in range(0, len(merge_data), 188)
                        if packet_pid(merge_data, offset) == 0x100 and merge_data[offset + 1] & 0x40)
        exact_project = self.directory / "exact.tscut"
        exact_project.write_text(json.dumps({
            "Version": 6, "Source": saved["Source"], "PreviewSelection": saved["PreviewSelection"], "CutMode": "FrameAccurate",
            "ClipMode": "Keep", "ExcludedTsPids": [0x102],
            "Clips": [{"StartTime": 0.5, "EndTime": 1.5, "StartPts": frames[12], "EndPts": frames[37], "StartPosition": 0,
                       "EndPosition": 188, "IsSelected": True},
                      {"StartTime": 2, "EndTime": 3, "StartPts": frames[50], "EndPts": frames[75], "StartPosition": 0,
                       "EndPosition": 188, "IsSelected": True}]}), encoding="utf-8")

        streams = "codec_type,codec_name,channels:stream_disposition=default,forced:stream_tags=language"
        # 单段复制、按节目导出、多段合并与工程时间线导出各用一种 TS 写出器；参考结果是先剪成 TS 再整文件封装。
        # 关键帧剪辑的多段合并直接封装时，后一段提前接上，画面不留空档，与前一段重叠的声音不写出。
        joined = {"merge", "project", "merged-kept"}
        for name, args, container, kept in (
                ("copy", ("cut", CHANNEL_MERGE, "--range", "1:3", "--exclude-pid", "0x102"), "mkv", 3),
                ("program", ("cut", CHANNEL_MERGE, "--range", "1:3", "--exclude-pid", "0x102", "--program", "1"), "mp4", 3),
                ("merge", ("cut", CHANNEL_MERGE, "--range", "0.5:1.5", "--range", "2:3", "--exclude-pid", "0x102"), "mkv", 3),
                ("project", ("export", project), "mp4", 3),
                # 节目 2 的 AAC 在顺序读取时有一段帧缺少时长和时间戳，须与读取剪辑文件时推算的结果相同。
                ("two-programs", ("cut", TWO_PROGRAMS, "--range", "1:3", "--exclude-pid", "0x101"), "mp4", 3),
                # 被排除的音频在剪辑后段才出现：跳过它，不当作输入变化。
                ("late-audio", ("cut", late_source, "--points", late_points, "--exclude-pid", "0x101"), "mp4", 1),
                # 帧精确剪辑同样直接封装：按传输包写出的单节目与多节目输出，以及工程时间线导出。
                ("exact", ("cut", CHANNEL_MERGE, "--range", "1:3", "--exclude-pid", "0x102", "--frame-accurate"), "mp4", 3),
                ("exact-two", ("cut", TWO_PROGRAMS, "--range", "1:3", "--frame-accurate"), "mkv", 2),
                ("exact-project", ("export", exact_project), "mkv", 3),
                # 合并立体声：剪辑字节流经重组后直接封装，合并结果取代或保留三条来源。
                ("merged", ("cut", CHANNEL_MERGE, "--range", "1:3", "--merge-stereo", "auto"), "mkv", 2),
                ("merged-kept", ("cut", CHANNEL_MERGE, "--range", "0.5:1.5", "--range", "2:3", "--merge-stereo", "auto",
                                 "--merge-keep"), "mp4", 5),
                ("merged-program", ("cut", CHANNEL_MERGE, "--range", "1:3", "--merge-stereo", "auto", "--program", "1"),
                 "mp4", 2),
                ("merged-exact", ("cut", CHANNEL_MERGE, "--range", "1:3", "--merge-stereo", "auto", "--frame-accurate"),
                 "mkv", 2)):
            with self.subTest(name):
                self.run_cli(0, *args, "-o", f"{name}.ts", *runtime)
                excluded = int(args[args.index("--exclude-pid") + 1], 16) if "--exclude-pid" in args else 0x102
                if "--merge-keep" not in args:
                    self.assertNotIn(excluded, pids_of((self.directory / f"{name}.ts").read_bytes()))
                self.run_cli(0, "remux", "-i", f"{name}.ts", "-o", f"{name}-reference.{container}", *runtime)
                self.run_cli(0, *args, "-o", f"{name}.{container}", *runtime)
                expected = packets(f"{name}-reference.{container}")
                self.assertEqual(set(range(kept)), {packet["stream_index"] for packet in expected})
                actual = packets(f"{name}.{container}")
                if name in joined:
                    for index in range(kept):
                        reference, written = ([packet for packet in source if packet["stream_index"] == index]
                                              for source in (expected, actual))
                        if index == 0:
                            self.assertEqual([packet["data_hash"] for packet in reference], [packet["data_hash"] for packet in written])
                            times = sorted(packet["pts"] for packet in written)
                            self.assertEqual(1, len({later - earlier for earlier, later in zip(times, times[1:])}))
                        else:
                            remaining = iter(packet["data_hash"] for packet in reference)
                            self.assertTrue(all(packet["data_hash"] in remaining for packet in written))
                            self.assertTrue(len(reference) - 6 <= len(written) <= len(reference))
                else:
                    self.assertEqual(expected, actual)
                self.assertEqual(self.probe_stream_entries(f"{name}-reference.{container}", streams),
                                 self.probe_stream_entries(f"{name}.{container}", streams))
        self.assertEqual([], list(self.directory.glob(".tscutter-*")))

    @unittest.skipUnless(AV3A_TS_SAMPLE and FFMPEG_RUNTIME and FRAME_NUMBERED.exists() and
                         shutil.which("ffmpeg") and shutil.which("ffprobe"),
                         "needs TSCUTTER_AV3A_TS_SAMPLE, a compatible FFmpeg runtime, ffmpeg, ffprobe and h264.ts")
    def test_cut_finds_av3a_configuration_after_unrelated_packets_exhaust_the_prefix(self):
        runtime = ("--ffmpeg-root", FFMPEG_RUNTIME, "--format", "json")
        listing = self.run_cli(0, "remux", "-i", AV3A_TS_SAMPLE, *runtime).stdout
        stream = next((track for track in fields(listing)["sources"][0]["tracks"] if track["codec"] == "AV3A"), None)
        self.assertIsNotNone(stream)
        track = stream["stream_index"]
        self.ffmpeg("-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo", "-t", "110", "-c:a", "aac", "lead.m4a")
        # 末尾另加一条同为 AAC 的音轨，供排除后检查；AV3A 仍是第三条流。
        self.ffmpeg("-f", "lavfi", "-i", "sine=f=440:r=48000", "-t", "110", "-c:a", "aac", "extra.m4a")
        self.run_cli(0, "remux", "-i", FRAME_NUMBERED, "-i", "lead.m4a", "-i", AV3A_TS_SAMPLE, "-i", "extra.m4a",
                     "--track", "0:0", "--track", "1:0", "--track", f"2:{track}", "--track", "3:0",
                     "--track-delay-ms", f"2:{track}=105000", "-o", "delayed.ts", *runtime)
        extra = next(int(stream["id"], 16) for stream in self.probe_stream_entries("delayed.ts", "index,id")
                     if stream["index"] == 3)

        # 前段节目表列出 H.264、AAC 和待排除的额外 AAC（前段没有它的包），不列 AV3A；命令行按开头的节目表校验
        # --exclude-pid。剪辑从后段开始，后段的 AAC 包先耗尽 AV3A 流式预读预算。
        original = FRAME_NUMBERED.read_bytes()
        pmt_body = psi_sections(original, 0x1000)[0][8:-4] + bytes([0x0F, 0xE0 | extra >> 8, extra & 0xFF, 0xF0, 0x00])
        lead = b"".join(section_packet(0x1000, psi_section(0x02, 1, pmt_body), original[offset + 3] & 0x0F)
                        if packet_pid(original, offset) == 0x1000 else original[offset:offset + 188]
                        for offset in range(0, len(original), 188))
        self.assertEqual(len(original), len(lead))
        source = self.directory / "recording.ts"
        source.write_bytes(lead + (self.directory / "delayed.ts").read_bytes())
        points = write_points(source, self.directory / "clip.tscutpoints", [(len(lead), -1, 1, 10)], 0x100, 1)
        saved = json.loads(points.read_text(encoding="utf-8"))
        projects = {}
        for name, excluded in (("clip.tscut", []), ("excluded.tscut", [extra])):
            projects[bool(excluded)] = self.directory / name
            projects[bool(excluded)].write_text(json.dumps({
                "Version": 6, "Source": saved["Source"], "PreviewSelection": saved["PreviewSelection"], "CutMode": "KeyFrame",
                "ClipMode": "Keep", "ExcludedTsPids": excluded,
                "Clips": [dict(clip, IsSelected=True) for clip in saved["Clips"]]}), encoding="utf-8")
        for name, tracks in (("reference-all.mp4", ()), ("reference.mp4", ("--track", "0", "--track", "1", "--track", "2"))):
            reference = self.run_cli(0, "remux", "-i", "delayed.ts", *tracks, "-o", name, *runtime)
            self.assertIs(fields(reference.stdout)["av3a_configuration_recovered"], True)

        def packets(name):
            probe = subprocess.run(["ffprobe", "-v", "error", "-show_packets", "-show_data_hash", "sha256", "-show_entries",
                                    "packet=stream_index,pts,dts,duration,data_hash", "-of", "json", name],
                                   cwd=self.directory, capture_output=True, encoding="utf-8", check=True, timeout=60)
            return json.loads(probe.stdout)["packets"]

        def configuration(name):
            data = (self.directory / name).read_bytes()
            start = data.index(b"dca3") - 4
            length = struct.unpack_from(">I", data, start)[0]
            return data[start:start + length]

        baselines = {False: packets("reference-all.mp4"), True: packets("reference.mp4")}
        expected_configuration = configuration("reference.mp4")
        self.assertEqual(expected_configuration, configuration("reference-all.mp4"))
        # 排除的 AAC 不参与预读，未排除的 AAC 仍先耗尽预算，排除前后都要从另一份剪辑流中寻找配置。
        first_av3a = next(index for index, packet in enumerate(baselines[True]) if packet["stream_index"] == 2)
        self.assertGreater(first_av3a, 4096)
        for excluded in (False, True):
            exclude = ("--exclude-pid", hex(extra)) if excluded else ()
            for args, output in ((("cut", source, "--points", points, *exclude), f"cut-{excluded}.mp4"),
                                 (("export", projects[excluded]), f"project-{excluded}.mp4")):
                with self.subTest(output):
                    self.run_cli(0, *args, "-o", output, *runtime)
                    self.assertEqual(baselines[excluded], packets(output))
                    self.assertEqual(expected_configuration, configuration(output))
                    self.assertIn("AV3A", [track["codec"] for track in fields(self.run_cli(0, "remux", "-i", output, *runtime).stdout)["sources"][0]["tracks"]])
        self.assertEqual([], list(self.directory.glob(".tscutter-cut-*")))

    @unittest.skipUnless(FFMPEG_RUNTIME and CHANNEL_MERGE.exists() and shutil.which("ffmpeg") and shutil.which("ffprobe"),
                         "needs TSCUTTER_FFMPEG_ROOT, ffmpeg, ffprobe and channel-merge.ts")
    def test_cut_keeps_flac_in_mkv_and_mp4_and_publishes_it_next_to_ts(self):
        for name, mode, flags in (
                ("clip.mkv", "json", []),
                ("direct.ts", "text", []),
                ("exact.ts", "json", ["--frame-accurate", "--merge-output", "flac"]),
                ("exact.mp4", "json", ["--frame-accurate", "--merge-output", "flac"])):
            with self.subTest(name=name):
                output = self.directory / name
                count = 2 if flags else 1
                side_files = [output.with_suffix(suffix) for suffix in (".51.flac", ".51-2.flac")[:count]] if output.suffix == ".ts" else []
                result = self.run_cli(0, "cut", CHANNEL_MERGE, "-o", output, "--range", "1:3", "--merge-stereo", "auto",
                                      "--merge-output", "flac", *flags, "--ffmpeg-root", FFMPEG_RUNTIME,
                                      "--format", mode, "--lang", "en-US")
                if mode == "json":
                    self.assertEqual([str(path) for path in side_files], fields(result.stdout)["output_flac"])
                else:
                    self.assertEqual([f"FLAC output: {path}" for path in side_files],
                                     [line for line in result.stdout.splitlines() if line.startswith("FLAC output: ")])
                self.assertEqual(["h264"] + ([] if side_files else ["flac"] * count),
                                 [s["codec_name"] for s in self.probe_stream_entries(output)])
                self.ffmpeg("-xerror", "-i", output, "-f", "null", "-")
                for path in side_files:
                    [audio] = self.probe_stream_entries(path)
                    self.assertEqual(("flac", 6), (audio["codec_name"], audio["channels"]))
                    self.ffmpeg("-xerror", "-i", path, "-f", "null", "-")
        occupied = self.directory / "occupied.51-2.flac"
        occupied.write_bytes(b"theirs")
        result = self.run_cli(2, "cut", CHANNEL_MERGE, "-o", "occupied.ts", "--range", "1:3", "--merge-stereo", "auto",
                              "--merge-output", "flac", "--merge-output", "flac", "--ffmpeg-root", FFMPEG_RUNTIME,
                              "--lang", "en-US")
        self.assertIn(f"The output already exists (add --overwrite to replace it): {occupied}", result.stderr)
        self.assertEqual(b"theirs", occupied.read_bytes())
        self.assertEqual([], list(self.directory.glob(".tscutter-cut-*")))
        files = {path.name for path in self.directory.iterdir()}
        self.assertEqual({"clip.mkv", "direct.ts", "direct.51.flac", "exact.mp4", "exact.ts", "exact.51.flac",
                          "exact.51-2.flac", occupied.name}, files)

    @unittest.skipUnless(FFMPEG_RUNTIME and CHANNEL_MERGE.exists() and shutil.which("ffprobe"),
                         "needs TSCUTTER_FFMPEG_ROOT, ffprobe and channel-merge.ts")
    def test_cut_checks_the_pcm_carrier_against_the_final_container(self):
        args = ("--range", "1:3", "--merge-stereo", "auto", "--merge-output", "pcm", "--ffmpeg-root",
                FFMPEG_RUNTIME, "--lang", "en-US")
        self.run_cli(0, "cut", CHANNEL_MERGE, "-o", "pcm.ts", *args)
        data = CHANNEL_MERGE.read_bytes()
        m2ts = self.directory / "input.m2ts"
        m2ts.write_bytes(b"".join(b"\0" * 4 + data[i:i + 188] for i in range(0, len(data), 188)))
        self.run_cli(0, "cut", m2ts, "-o", "pcm.m2ts", *args)
        for name in ("pcm.ts", "pcm.m2ts"):
            self.assertIn(("s302m", 6), {(s["codec_name"], s.get("channels")) for s in self.probe_stream_entries(name)})
        for container in ("mkv", "mp4"):
            rejected = self.run_cli(1, "cut", CHANNEL_MERGE, "-o", f"cut.{container}",
                                    "--merge-output", "flac", *args)
            self.assertIn(f"--merge-output writes PCM as S302M, which {container} cannot hold", rejected.stderr)
            self.assertIn("Choose ts output", rejected.stderr)
        self.assertEqual({"input.m2ts", "pcm.ts", "pcm.m2ts"}, {path.name for path in self.directory.iterdir()})

    @unittest.skipUnless(FFMPEG_RUNTIME and CHANNEL_MERGE.exists() and shutil.which("ffprobe"),
                         "needs TSCUTTER_FFMPEG_ROOT, ffprobe and channel-merge.ts")
    def test_frame_accurate_m2ts_keeps_video_on_pid_0x0100(self):
        # 源视频 PID 为 0x0100，与 FFmpeg m2ts 模式固定的 PMT PID 相同；输出沿用源 PID 与节目表。
        args = ("--range", "1:3", "--frame-accurate", "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", "en-US")
        data = CHANNEL_MERGE.read_bytes()
        m2ts = self.directory / "input.m2ts"
        m2ts.write_bytes(b"".join(b"\0" * 4 + data[i:i + 188] for i in range(0, len(data), 188)))
        self.run_cli(0, "cut", CHANNEL_MERGE, "-o", "exact.ts", *args)
        self.run_cli(0, "cut", m2ts, "-o", "exact.m2ts", *args)
        self.run_cli(0, "cut", m2ts, "-o", "merged.m2ts", "--merge-stereo", "auto", *args)
        out = (self.directory / "exact.m2ts").read_bytes()
        self.assertEqual(0, len(out) % 192)
        self.assertEqual((self.directory / "exact.ts").read_bytes(),
                         b"".join(out[i + 4:i + 192] for i in range(0, len(out), 192)))
        self.assertEqual([("h264", "0x100"), ("mp2", "0x101"), ("mp2", "0x102"), ("mp2", "0x103")],
                         [(s["codec_name"], s["id"]) for s in self.probe_stream_entries("exact.m2ts", "codec_name,id")])
        merged = self.probe_stream_entries("merged.m2ts", "codec_name,id,channels")
        self.assertEqual([("h264", "0x100"), ("0x101", 6)],
                         [(merged[0]["codec_name"], merged[0]["id"]), (merged[1]["id"], merged[1]["channels"])])

    @unittest.skipUnless(FFMPEG_RUNTIME and FRAME_NUMBERED.exists() and shutil.which("ffmpeg") and shutil.which("ffprobe"),
                         "needs TSCUTTER_FFMPEG_ROOT, ffmpeg, ffprobe and h264.ts")
    def test_frame_accurate_m2ts_muxer_avoids_excluded_source_pids(self):
        # 修正 DTS 时由复用器写出，视频 0x0100 与其 m2ts 模式固定的 PMT PID 相同，要改用其他 PID；
        # 被排除的 0x1011 在源中仍有轨道，改用它会让 MP4/MKV 按源 PID 排除时连视频一起去掉。
        source = self.directory / "late-dts.ts"
        subprocess.run(["ffmpeg", "-v", "error", "-i", FRAME_NUMBERED,
                        "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
                        "-f", "lavfi", "-i", "sine=frequency=1500:sample_rate=48000",
                        "-map", "0:v:0", "-map", "1:a", "-map", "2:a", "-c:v", "copy", "-c:a", "aac", "-shortest",
                        "-streamid", "0:256", "-streamid", "1:257", "-streamid", "2:4113", source],
                       capture_output=True, check=True, timeout=30)
        data = delay_video_dts(source.read_bytes())
        m2ts = self.directory / "input.m2ts"
        m2ts.write_bytes(b"".join(b"\0" * 4 + data[i:i + 188] for i in range(0, len(data), 188)))
        self.assertEqual([("h264", "0x100"), ("aac", "0x101"), ("aac", "0x1011")],
                         [(s["codec_name"], s["id"]) for s in self.probe_stream_entries(m2ts, "codec_name,id")])
        args = ("cut", m2ts, "--frame-accurate", "--range", "1:3", "--exclude-pid", "0x1011",
                "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", "en-US")
        for name in ("out.m2ts", "out.mp4", "out.mkv"):
            with self.subTest(name=name):
                self.run_cli(0, *args, "-o", name)
                path = self.directory / name
                streams = self.probe_stream_entries(name, "codec_type,codec_name,id")
                self.assertEqual([("video", "h264"), ("audio", "aac")],
                                 [(s["codec_type"], s["codec_name"]) for s in streams])
                self.assertEqual(list(range(30, 90)), frame_numbers(path))
                # 两条源音轨分别是 440 Hz 与 1500 Hz 的正弦音：留下的是 0x0101。
                self.assertAlmostEqual(440, dominant_frequency(path), delta=20)
                if name == "out.m2ts":
                    self.assertEqual(0, path.stat().st_size % 192)
                    self.assertEqual("0x101", streams[1]["id"])
                    self.assertNotIn(int(streams[0]["id"], 16), (0x100, 0x101, 0x1011))
                    programs = json.loads(subprocess.run(
                        ["ffprobe", "-v", "error", "-show_entries", "program=pmt_pid", "-of", "json", name],
                        cwd=self.directory, capture_output=True, encoding="utf-8", check=True, timeout=60).stdout)
                    self.assertEqual([0x100], [program["pmt_pid"] for program in programs["programs"]])

    @unittest.skipUnless(FFMPEG_RUNTIME and FRAME_NUMBERED.exists() and shutil.which("ffmpeg") and shutil.which("ffprobe"),
                         "needs TSCUTTER_FFMPEG_ROOT, ffmpeg, ffprobe and h264.ts")
    def test_frame_accurate_project_ignores_excluded_pids_missing_from_the_source(self):
        # 源只有视频 0x0100 与 AAC 0x0101，需要修正 DTS，由复用器写出；工程排除的 0x1011 不在源中，应当不起作用，
        # 视频改用新 PID 时也不能落到 0x1011，否则 MP4/MKV 按源 PID 排除时会去掉视频。
        data = delay_video_dts(FRAME_NUMBERED.read_bytes())
        source = self.directory / "input.m2ts"
        source.write_bytes(b"".join(b"\0" * 4 + data[i:i + 188] for i in range(0, len(data), 188)))
        frames = sorted(pes_timestamps(data, offset)[0] for offset in range(0, len(data), 188)
                        if packet_pid(data, offset) == 0x100 and data[offset + 1] & 0x40)
        saved = json.loads(write_points(source, self.directory / "clip.tscutpoints", [(0, 192, 1, 3)], 0x100, 1)
                           .read_text(encoding="utf-8"))

        def packets(name):
            probe = subprocess.run(["ffprobe", "-v", "error", "-show_packets", "-show_data_hash", "sha256", "-show_entries",
                                    "packet=stream_index,pts,dts,flags,data_hash", "-of", "json", name],
                                   cwd=self.directory, capture_output=True, encoding="utf-8", check=True, timeout=60)
            return json.loads(probe.stdout)["packets"]

        for name, excluded in (("control", []), ("excluded", [0x1011])):
            project = self.directory / f"{name}.tscut"
            project.write_text(json.dumps({
                "Version": 6, "Source": dict(saved["Source"], Path=str(source)),
                "PreviewSelection": saved["PreviewSelection"], "CutMode": "FrameAccurate", "ClipMode": "Keep",
                "ExcludedTsPids": excluded,
                "Clips": [dict(saved["Clips"][0], IsSelected=True, StartPts=frames[30], EndPts=frames[90])],
            }), encoding="utf-8")
            for container in ("m2ts", "mp4", "mkv"):
                self.run_cli(0, "export", project, "-o", f"{name}.{container}",
                             "--ffmpeg-root", FFMPEG_RUNTIME, "--lang", "en-US")
        for container in ("m2ts", "mp4", "mkv"):
            with self.subTest(container=container):
                streams = self.probe_stream_entries(f"excluded.{container}", "codec_type,codec_name,id")
                self.assertEqual([("video", "h264"), ("audio", "aac")],
                                 [(s["codec_type"], s["codec_name"]) for s in streams])
                self.assertEqual(list(range(30, 91)), frame_numbers(self.directory / f"excluded.{container}"))
                if container == "m2ts":
                    self.assertEqual(0, (self.directory / "excluded.m2ts").stat().st_size % 192)
                    video = int(streams[0]["id"], 16)
                    self.assertTrue(0x20 <= video <= 0x1FFE and video not in (0x100, 0x101, 0x1011), hex(video))
                    self.assertEqual("0x101", streams[1]["id"])
                    programs = json.loads(subprocess.run(
                        ["ffprobe", "-v", "error", "-show_entries", "program=pmt_pid", "-of", "json", "excluded.m2ts"],
                        cwd=self.directory, capture_output=True, encoding="utf-8", check=True, timeout=60).stdout)
                    self.assertEqual([0x100], [program["pmt_pid"] for program in programs["programs"]])
                else:
                    # 所选视频帧与音频内容逐包与空排除列表的导出相同。
                    self.assertEqual(packets(f"control.{container}"), packets(f"excluded.{container}"))

    @unittest.skipUnless(FFMPEG_RUNTIME and DOLBY_E_SAMPLES and shutil.which("ffprobe"),
                         "needs TSCUTTER_FFMPEG_ROOT, TSCUTTER_DOLBY_E_SAMPLES and ffprobe")
    def test_audio_detects_dolby_e_and_cut_transcodes_only_detected_tracks(self):
        samples = sorted(Path(DOLBY_E_SAMPLES).glob("*.ts"))
        self.assertTrue(samples)
        runtime = ["--ffmpeg-root", FFMPEG_RUNTIME]
        for number, sample in enumerate(samples):
            with self.subTest(sample=number):
                # 取每个文件开头约 16 MiB：足够识别杜比 E，剪辑点文件的指纹按整个文件计算。
                source = Path(self.directory, f"dolby-e-{number}.ts")
                with open(sample, "rb") as handle:
                    source.write_bytes(handle.read(16 * 1024 * 1024 // 188 * 188))
                tracks = audio_tracks(self.run_cli(0, "audio", str(source), *runtime, "--format", "json").stdout)
                dolby_e = [pid for pid, track in tracks.items() if track["dolby_e"] is True]
                self.assertEqual(1, len(dolby_e))
                groups = tracks[dolby_e[0]]["dolby_e_groups"]
                self.assertGreater(len(groups), 0)
                self.assertTrue(all(group["output_codec"] == "ac3" for group in groups))
                # 按字节位置剪辑整个片段（不读取帧索引），转码这条杜比 E：每个声道组一条 AC-3。
                probe = self.run_cli(0, "probe", str(source), "--programs", "--format", "json").stdout
                catalog = fields(probe)["programs"]
                self.assertEqual(1, len(catalog))
                video = catalog[0]["video_pids"][0]
                program = catalog[0]["program"]
                points = write_points(source, Path(self.directory, f"dolby-e-{number}.tscutpoints"),
                                      [(0, source.stat().st_size, 0, 1)], video, program)
                output = f"transcoded-{number}.ts"
                summary = fields(self.run_cli(0, "cut", str(source), "-o", output, "--points", str(points), "--dolby-e",
                                              hex(dolby_e[0]), *runtime, "--format", "json").stdout)
                self.assertEqual([dolby_e[0]], summary["dolby_e_pids"])
                # TS 的流在节目下与单独各列一次，按 PID 去重。
                audio = {pid: codec for codec, pid in (line.split(",") for line in subprocess.run(
                    ["ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "stream=id,codec_name", "-of",
                     "csv=p=0", output], cwd=self.directory, capture_output=True, text=True).stdout.split())}
                before = sum(track["codec"] == "AC3" for track in tracks.values())
                self.assertEqual(len(groups), sum(codec == "ac3" for codec in audio.values()) - before)
                self.assertNotIn("s302m", audio.values())
                # 指定输出并保留原轨：每个声道组一路 AAC，杜比 E 原轨仍在；摘要逐路列出实际输出。
                kept = f"kept-{number}.ts"
                result = self.run_cli(0, "cut", str(source), "-o", kept, "--points", str(points), "--dolby-e-output",
                                      f"{hex(dolby_e[0])}=aac", "--dolby-e-keep", hex(dolby_e[0]), *runtime,
                                      "--format", "json").stdout
                report = fields(result)
                outputs = report["dolby_e_output"]
                self.assertEqual([(dolby_e[0], group) for group in range(1, len(groups) + 1)],
                                 [(output["pid"], output["program"]) for output in outputs])
                self.assertTrue(all(output["codec"] == "aac" and output["layout"] == "original" for output in outputs))
                self.assertEqual([dolby_e[0]], report["dolby_e_keep"])
                codecs = [codec for codec, _ in (line.split(",") for line in set(subprocess.run(
                    ["ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "stream=codec_name,id", "-of",
                     "csv=p=0", kept], cwd=self.directory, capture_output=True, text=True).stdout.split()))]
                self.assertEqual(len(groups), codecs.count("aac") - sum(track["codec"] == "AAC" for track in tracks.values()))
                self.assertIn("s302m", codecs)

                flac_output = self.directory / f"dolby-flac-{number}.mkv"
                result = self.run_cli(0, "cut", source, "-o", flac_output, "--points", points, "--dolby-e-output",
                                      f"{hex(dolby_e[0])}=flac", *runtime, "--format", "json").stdout
                self.assertEqual([], fields(result)["output_flac"])
                self.assertEqual(len(groups), [s["codec_name"] for s in self.probe_stream_entries(flac_output)].count("flac"))

                pcm_output = self.directory / f"dolby-pcm-{number}.ts"
                self.run_cli(0, "cut", source, "-o", pcm_output, "--points", points, "--dolby-e-output",
                             f"{hex(dolby_e[0])}:1=pcm", *runtime)
                self.assertIn("s302m", {stream["codec_name"] for stream in self.probe_stream_entries(pcm_output)})
                for container in ("mkv", "mp4"):
                    target = self.directory / f"dolby-pcm-{number}.{container}"
                    rejected = self.run_cli(1, "cut", source, "-o", target, "--points", points, "--dolby-e-output",
                                            f"{hex(dolby_e[0])}:1=pcm", *runtime, "--lang", "en-US")
                    self.assertIn(f"--dolby-e-output writes PCM as S302M, which {container} cannot hold", rejected.stderr)
                    self.assertFalse(target.exists())
                self.assertEqual([], list(self.directory.glob(".tscutter-*")))

                # 不存在的声道组：探测后拒绝并列出现有声道组，不写出文件。
                if len(groups) < 8:
                    missing = self.run_cli(1, "cut", str(source), "-o", f"none-{number}.ts", "--points", str(points),
                                           "--dolby-e-output", f"{hex(dolby_e[0])}:{len(groups) + 1}=ac3", *runtime,
                                           "--lang", "en-US").stderr
                    self.assertIn(f"has channel groups {' '.join(str(group) for group in range(1, len(groups) + 1))}.",
                                  missing)
                    self.assertFalse(Path(self.directory, f"none-{number}.ts").exists())
                # 普通音轨不是杜比 E：拒绝，并列出输入中的杜比 E 轨（只有杜比 E 一条音轨的素材跳过这一项）。
                other = next((pid for pid in tracks if pid != dolby_e[0]), None)
                if other is None:
                    continue
                refused = self.run_cli(3, "cut", str(source), "-o", f"none-{number}.ts", "--points", str(points), "--dolby-e",
                                       hex(other), *runtime, "--lang", "en-US")
                self.assertIn(f"Dolby E tracks in the input: 0x{dolby_e[0]:04X}.", refused.stderr)
                self.assertFalse(Path(self.directory, f"none-{number}.ts").exists())

    @unittest.skipUnless(FFMPEG_RUNTIME and shutil.which("ffprobe") and REMUX_MEDIA.exists(),
                         "needs TSCUTTER_FFMPEG_ROOT, ffprobe and the media from tools/prepare-test-media.py --group remux")
    def test_remux_writes_the_mapping_its_listing_and_preview_show(self):
        inputs = [str(REMUX_MEDIA / name) for name in ("multi.mkv", "long-audio.mp4", "events.srt")]
        digests = [hashlib.sha256(Path(path).read_bytes()).hexdigest() for path in inputs]
        sources = [arg for path in inputs for arg in ("-i", path)]
        runtime = ["--ffmpeg-root", FFMPEG_RUNTIME]

        def remux(code, *args):
            return self.remux(code, *sources, *args, *runtime, "--format", "json", "--lang", "en-US")

        # 1. 只给输入：按来源列出轨道，取每个来源中需要的轨道标识。
        listing = fields(remux(0).stdout)["sources"]
        self.assertEqual(3, len(listing))
        tracks = {track_reference(track["track"]): track["type"] for source in listing for track in source["tracks"]}
        video = next(track for track, kind in tracks.items() if track.startswith("0:") and kind == "video")
        audio = next(track for track, kind in tracks.items() if track.startswith("1:") and kind == "audio")
        subtitle = next(track for track, kind in tracks.items() if track.startswith("2:") and kind == "subtitle")
        mapping = ["--track", video, "--track", audio, "--track", subtitle, "--track-language", f"{audio}=fra",
                   "--track-delay-ms", f"{audio}=120", "--track-title", f"{subtitle}=Events = test"]

        # 2. 加上映射与设置仍不写文件：按输出顺序列出生效的设置（设置的位置不影响结果）。
        outputs = fields(remux(0, *mapping[6:], *mapping[:6]).stdout)["mapping"]
        self.assertEqual([video, audio, subtitle], [track_reference(row["track"]) for row in outputs])
        self.assertEqual(("fra", "English", 0.12), tuple(outputs[1][key] for key in ("language", "title", "delay_seconds")))
        self.assertEqual("Events = test", outputs[2]["title"])
        self.assertEqual([], [p.name for p in self.directory.iterdir()])

        # 3. 追加 -o 按同一映射写出：轨道顺序、语言、音频偏移与字幕转换都与预览一致。
        remux(0, *mapping, "--convert-subtitles", "-o", "final.mp4")
        remux(0, *mapping[:6], "--convert-subtitles", "-o", "plain.mp4")

        def streams(name):
            output = subprocess.run(["ffprobe", "-v", "error", "-show_entries",
                                     "stream=codec_type,codec_name,start_time:stream_tags=language", "-of", "json", name],
                                    cwd=self.directory, capture_output=True, encoding="utf-8", check=True).stdout
            return json.loads(output)["streams"]
        def first_audio_pts(name):
            # 比较首个音频包的时间戳：AAC 的预滚动样本使 start_time 被截到 0，不能直接相减。
            return float(subprocess.run(["ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "packet=pts_time",
                                         "-read_intervals", "%+#1", "-of", "csv=p=0", name], cwd=self.directory,
                                        capture_output=True, encoding="utf-8", check=True).stdout.split()[0].rstrip(","))
        final = streams("final.mp4")
        self.assertEqual(["video", "audio", "subtitle"], [stream["codec_type"] for stream in final])
        self.assertEqual("mov_text", final[2]["codec_name"])
        self.assertEqual("fra", final[1]["tags"]["language"])
        self.assertAlmostEqual(0.12, first_audio_pts("final.mp4") - first_audio_pts("plain.mp4"), delta=0.002)

        # 默认、强制与标题写进输出：明确设为默认的字幕使同类型的其他字幕（0:3 原为默认）不再默认。
        flags = [video, audio, "0:3", subtitle]
        remux(0, *[arg for track in flags for arg in ("--track", track)], "--track-default", f"{audio}=no",
           "--track-default", f"{subtitle}=yes", "--track-forced", f"{subtitle}=yes", "--track-title", f"{subtitle}=Events",
           "-o", "flags.mkv")
        written = json.loads(subprocess.run(
            ["ffprobe", "-v", "error", "-show_entries", "stream=codec_type:stream_disposition=default,forced:stream_tags=title",
             "-of", "json", "flags.mkv"], cwd=self.directory, capture_output=True, encoding="utf-8", check=True).stdout)["streams"]
        self.assertEqual([(1, 0), (0, 0), (0, 1), (1, 1)],
                         [(stream["disposition"]["default"], stream["disposition"]["forced"]) for stream in written])
        self.assertEqual("Events", written[3]["tags"]["title"])
        self.assertIn(f"Tracks 0:3 and {subtitle} are both set as default",
                      remux(1, "--track", "0:3", "--track", subtitle, "--track-default", "0:3=yes",
                         "--track-default", f"{subtitle}=yes").stderr)
        # 只有一个来源且不给 --track 时，设置不存在的轨道报告轨道不可用。
        self.assertIn("Track 0:99 does not exist or cannot be selected",
                      self.remux(1, "-i", inputs[0], "--track-language", "99=eng", *runtime, "--lang", "en-US").stderr)

        # 4. 错误映射与输出冲突在写出前拒绝，不改动任何输入或已有文件。
        self.assertIn("does not exist or cannot be selected", remux(1, "--track", "0:99", "-o", "bad.mkv").stderr)
        self.assertIn("refers to a source that was not given", remux(1, "--track", "3:0", "-o", "bad.mkv").stderr)
        self.assertIn("choose the tracks to write with --track", remux(1, "-o", "bad.mkv").stderr)
        self.assertIn("is not an option", self.remux(1, inputs[0], "-o", "bad.mkv", "--lang", "en-US").stderr)
        Path(self.directory, "kept.mkv").write_bytes(b"keep")
        self.assertIn("already exists", remux(2, *mapping[:6], "-o", "kept.mkv").stderr)
        self.assertIn("different file", remux(2, *mapping[:6], "-o", inputs[0]).stderr)
        # 输出与后面的输入同名时同样报告“须是不同的文件”，而不是“已存在”。
        copy = Path(self.directory, "second.mp4")
        shutil.copyfile(inputs[1], copy)
        self.assertIn("different file", self.remux(2, "-i", inputs[0], "-i", str(copy), "--track", video, "--track", audio,
                                                   "-o", str(copy), *runtime, "--lang", "en-US").stderr)
        copy.unlink()
        self.assertEqual(b"keep", Path(self.directory, "kept.mkv").read_bytes())
        self.assertFalse(Path(self.directory, "bad.mkv").exists())
        self.assertEqual(digests, [hashlib.sha256(Path(path).read_bytes()).hexdigest() for path in inputs])
        self.assertEqual([], [p.name for p in self.directory.glob(".tscutter-*")])

    @unittest.skipUnless(TWO_PROGRAMS.exists(), "two-programs.ts is generated by tools/prepare-test-media.py --group frameaccurate")
    def test_processing_commands_show_their_inputs_without_writing(self):
        source = str(TWO_PROGRAMS)
        programs = {command: fields(self.cli(0, command, source, "--format", "json").stdout)
                    for command in ("filter", "extract", "merge", "timeline", "cut")}
        for command, report in programs.items():
            with self.subTest(command=command):
                self.assertEqual((188, 2), (report["packet_size"], len(report["programs"])))
        self.assertIn([0x102, 0x103], [program["stream_pids"] for program in programs["filter"]["programs"]])
        self.assertTrue(all("stream_pids" not in program for program in programs["merge"]["programs"]))
        size = TWO_PROGRAMS.stat().st_size
        self.assertEqual((size, 0, size), tuple(fields(self.cli(0, "copy-range", source, "--format", "json").stdout)[key]
                                                 for key in ("size_bytes", "first_byte", "end_byte")))
        concat = self.cli(0, "concat", source, str(FRAME_NUMBERED), source, "--format", "json").stdout
        self.assertEqual([source, str(FRAME_NUMBERED), source], [row["path"] for row in fields(concat)["inputs"]])
        repair = self.cli(0, "repair", source, "--donor", str(FRAME_NUMBERED), "--format", "json").stdout
        self.assertEqual(["reference", "donor"], [row["role"] for row in fields(repair)["inputs"]])
        reference = self.cli(0, "repair", source, "--format", "json").stdout
        self.assertEqual(["reference"], [row["role"] for row in fields(reference)["inputs"]])
        # export 只给工程：源文件不在也显示工程摘要。
        project = {"Version": 6, "Source": {"Path": str(Path(self.directory, "offline.ts")), "Length": 188,
                                            "AnchorOffsets": [], "PrefixFingerprint": "00"},
                   "CutMode": "FrameAccurate", "ClipMode": "Remove",
                   "Clips": [{"StartTime": 1, "EndTime": 2, "StartPosition": 0, "EndPosition": 188, "IsSelected": True}]}
        Path(self.directory, "offline.tscut").write_text(json.dumps(project), encoding="utf-8")
        summary = fields(self.cli(0, "export", "offline.tscut", "--format", "json").stdout)
        self.assertEqual((False, "remove", "frame-accurate", 1, 1, []),
                         tuple(summary[key] for key in ("source_available", "mode", "precision", "clips", "selected_clips", "queue")))

    def test_timeline_repairs_the_clock_and_optionally_the_stream_timestamps(self):
        # 第 200 帧起 PCR 与 PTS/DTS 一起倒退 5 秒（持续时钟跳变）：默认模式把两者都改回连续，--pcr-only 只改 PCR。
        Path(self.directory, "step.ts").write_bytes(clock_step_stream())
        self.assertEqual("error", fields(self.cli(4, "check", "step.ts", "--format", "json").stdout)["verdict"])
        analysis = self.cli(0, "timeline", "step.ts", "--analyze-only", "--format", "json").stdout
        expected = {"issues": 1, "repairable_issues": 1, "timestamp_corrections": True}
        self.assertEqual(expected, {key: fields(analysis)[key] for key in expected})
        self.assert_timeline_issue(analysis, "persistent-clock-discontinuity", 18.960, None)
        self.assertEqual(["step.ts"], sorted(item.name for item in self.directory.iterdir()))

        repaired = fields(self.cli(0, "timeline", "step.ts", "-o", "fixed.ts", "--format", "json").stdout)
        self.assertEqual(("pcr-and-timestamps", 1, 400, 1200, 0, 0),
                         tuple(repaired[key] for key in ("mode", "repaired_issues", "rewritten_pcr", "rewritten_timestamps",
                                                         "remaining_pcr_errors", "remaining_pcr_warnings")))
        pcr_only = fields(self.cli(0, "timeline", "step.ts", "-o", "pcr.ts", "--pcr-only", "--format", "json").stdout)
        self.assertEqual(("pcr-only", 400, 0), (pcr_only["mode"], pcr_only["rewritten_pcr"], pcr_only["rewritten_timestamps"]))

        source, fixed, pcr = (clock_frames(Path(self.directory, name).read_bytes()) for name in ("step.ts", "fixed.ts", "pcr.ts"))
        # 帧 (PCR, 视频 PTS, 视频 DTS, 音频 PTS)：跳变前不变，跳变后默认模式全部加 5 秒，--pcr-only 只有 PCR 加 5 秒。
        self.assertEqual((1607400, 1623600, 1616400, 1620000), source[199])
        self.assertEqual((1161000, 1177200, 1170000, 1173600), source[200])
        self.assertEqual((1611000, 1627200, 1620000, 1623600), fixed[200])
        self.assertEqual((1611000, 1177200, 1170000, 1173600), pcr[200])
        self.assertEqual(source[:200], fixed[:200])
        self.assertEqual(source[:200], pcr[:200])
        self.assertTrue(all(tuple(a - b for a, b in zip(fixed[f], source[f])) == (450_000,) * 4 for f in range(200, 600)))
        self.assertTrue(all(pcr[f][0] - source[f][0] == 450_000 and pcr[f][1:] == source[f][1:] for f in range(200, 600)))
        self.assertEqual(len(Path(self.directory, "step.ts").read_bytes()), len(Path(self.directory, "fixed.ts").read_bytes()))
        self.assertEqual("pass", fields(self.cli(0, "check", "fixed.ts", "--format", "json").stdout)["verdict"])
        # --pcr-only 后 PCR 连续，但 PTS/DTS 仍倒退。
        self.assertEqual("error", fields(self.cli(4, "check", "pcr.ts", "--format", "json").stdout)["verdict"])

    def assert_timeline_issue(self, output, kind, end, end_packet):
        [issue] = fields(output)["events"]
        self.assertEqual({"kind": kind, "pcr_pid": 0x100, "start_packet": 418, "end_packet": end_packet,
                          "repairable": True, "timestamps": True},
                         {key: value for key, value in issue.items() if key not in ("start", "end", "correction")})
        self.assertAlmostEqual(3.0, issue["start"], places=3)
        self.assertAlmostEqual(end, issue["end"], places=3)
        self.assertAlmostEqual(5.0, issue["correction"], places=3)

    def test_timeline_ends_the_correction_where_the_clock_recovers(self):
        # 第 200 帧起 PCR、视频 PTS/DTS 和音频 PTS 一起倒退 5 秒，第 400 帧起一起回到原时间线：修正只覆盖第 200–399 帧。
        Path(self.directory, "back.ts").write_bytes(clock_step_stream(step_until=400))
        analysis = self.cli(0, "timeline", "back.ts", "--analyze-only", "--format", "json").stdout
        self.assert_timeline_issue(analysis, "temporary-pcr-offset", 16.0, 834)
        repaired = fields(self.cli(0, "timeline", "back.ts", "-o", "fixed.ts", "--format", "json").stdout)
        self.assertEqual((200, 600, 0, 0), tuple(repaired[key] for key in (
            "rewritten_pcr", "rewritten_timestamps", "remaining_pcr_errors", "remaining_pcr_warnings")))
        self.cli(0, "timeline", "back.ts", "-o", "pcr.ts", "--pcr-only")
        source, fixed, pcr = (clock_frames(Path(self.directory, name).read_bytes()) for name in ("back.ts", "fixed.ts", "pcr.ts"))
        continuous = [(891_000 + f * 3_600, 907_200 + f * 3_600, 900_000 + f * 3_600, 903_600 + f * 3_600) for f in range(600)]
        # 逐帧：跳变前与恢复后保持原值，跳变期间加 5 秒；恢复后第 400 帧的 PCR 仍是 2331000。
        self.assertEqual(continuous, fixed)
        self.assertEqual(source[:200], fixed[:200])
        self.assertEqual(source[400:], fixed[400:])
        self.assertEqual((2331000, 2347200, 2340000, 2343600), fixed[400])
        self.assertEqual([frame[0] for frame in continuous], [frame[0] for frame in pcr])
        self.assertEqual([frame[1:] for frame in source], [frame[1:] for frame in pcr])
        self.assertEqual("pass", fields(self.cli(0, "check", "fixed.ts", "--format", "json").stdout)["verdict"])

    def test_timeline_ends_a_correction_longer_than_two_minutes_where_the_clock_recovers(self):
        # 偏移从第 200 帧持续到第 3224 帧（121 秒），第 3225 帧起一起恢复：恢复后的 PCR 12501000 不能再被加 5 秒。
        Path(self.directory, "long.ts").write_bytes(clock_step_stream(frames=3_400, step_until=3_225))
        analysis = self.cli(0, "timeline", "long.ts", "--analyze-only", "--format", "json").stdout
        self.assert_timeline_issue(analysis, "temporary-pcr-offset", 129.0, 6710)
        self.cli(0, "timeline", "long.ts", "-o", "fixed.ts")
        self.cli(0, "timeline", "long.ts", "-o", "pcr.ts", "--pcr-only")
        source, fixed, pcr = (clock_frames(Path(self.directory, name).read_bytes()) for name in ("long.ts", "fixed.ts", "pcr.ts"))
        continuous = [(891_000 + f * 3_600, 907_200 + f * 3_600, 900_000 + f * 3_600, 903_600 + f * 3_600) for f in range(3_400)]
        self.assertEqual((12_501_000, 12_517_200, 12_510_000, 12_513_600), fixed[3_225])
        self.assertEqual(continuous, fixed)
        self.assertEqual(source[3_225:], fixed[3_225:])
        self.assertEqual([frame[0] for frame in continuous], [frame[0] for frame in pcr])
        self.assertEqual([frame[1:] for frame in source], [frame[1:] for frame in pcr])

    def test_timeline_writes_nothing_without_repairable_problems_and_refuses_other_layouts(self):
        Path(self.directory, "clean.ts").write_bytes(clock_step_stream(step_from=None))
        self.assertEqual(0, fields(self.cli(0, "timeline", "clean.ts", "--analyze-only", "--format", "json").stdout)["issues"])
        self.assertIn("No repairable clock problem",
                      self.cli(3, "timeline", "clean.ts", "-o", "out.ts", "--lang", "en-US").stderr)
        self.assertIn("--pcr-only only applies to --output",
                      self.cli(1, "timeline", "clean.ts", "--analyze-only", "--pcr-only", "--lang", "en-US").stderr)
        self.assertEqual(188, fields(self.cli(0, "timeline", "clean.ts", "--lang", "en-US", "--format", "json").stdout)["packet_size"])
        self.assertIn("different file", self.cli(2, "timeline", "clean.ts", "-o", "clean.ts", "--lang", "en-US").stderr)
        Path(self.directory, "kept.ts").write_text("kept", encoding="utf-8")
        self.assertIn("already exists", self.cli(2, "timeline", "clean.ts", "-o", "kept.ts", "--lang", "en-US").stderr)
        self.assertEqual("kept", Path(self.directory, "kept.ts").read_text(encoding="utf-8"))
        if FRAME_NUMBERED_M2TS.exists():
            self.assertIn("188-byte", self.cli(3, "timeline", str(FRAME_NUMBERED_M2TS), "-o", "m2ts.ts", "--lang", "en-US").stderr)
        self.assertEqual(["clean.ts", "kept.ts"], sorted(item.name for item in self.directory.iterdir()))

    @unittest.skipUnless(TWO_PROGRAMS.exists(), "two-programs.ts is generated by tools/prepare-test-media.py --group frameaccurate")
    def test_filter_writes_one_program_with_its_tables_and_epg(self):
        # 在两个节目的样本中加入两个节目各自的 EIT，导出节目 2 后只剩它的流、节目表和节目单。
        source = with_eit(TWO_PROGRAMS.read_bytes())
        Path(self.directory, "two.ts").write_bytes(source)
        result = fields(self.cli(0, "filter", "two.ts", "-o", "news.ts", "--program", "2", "--format", "json").stdout)
        self.assertEqual(("program", 2, "Second", 0x1001, 0x102, [0x102, 0x103], 188),
                         tuple(result[key] for key in ("mode", "program", "name", "pmt_pid", "pcr_pid", "stream_pids", "packet_size")))
        probe = self.cli(0, "probe", "news.ts", "--programs", "--format", "json").stdout
        self.assertEqual(1, len(fields(probe)["programs"]))
        self.assertEqual(0x102, fields(probe)["programs"][0]["pcr_pid"])
        output = Path(self.directory, "news.ts").read_bytes()
        self.assertEqual({0x0000, 0x0011, 0x0012, 0x0102, 0x0103, 0x1001}, set(pids_of(output)))
        self.assertEqual([(2, 0x1001)], pat_programs(output))
        self.assertEqual((0x0102, [(0x1B, 0x0102), (0x0F, 0x0103)]), pmt_streams(output, 0x1001))
        self.assertEqual({2}, {(section[3] << 8) | section[4] for section in psi_sections(output, 0x0012)})
        for pid in (0x0102, 0x0103):
            self.assertEqual(packets_of(source, pid), packets_of(output, pid))
        self.assertIn("Program 9 was not found",
                      self.cli(3, "filter", "two.ts", "-o", "none.ts", "--program", "9", "--lang", "en-US").stderr)
        self.assertEqual(["news.ts", "two.ts"], sorted(item.name for item in self.directory.iterdir()))

    def test_edit_uses_original_ids_and_updates_psi_without_ffmpeg(self):
        data = edit_source()
        source = self.directory / "recording.ts"
        source.write_bytes(data)
        report = self.run_cli(0, "edit", source, "--format", "json").stdout
        first, second = fields(report)["programs"]
        self.assertEqual((1, "Service", "Provider", 0x1000, 0x100),
                         tuple(first[key] for key in ("program", "name", "provider", "pmt_pid", "pcr_pid")))
        self.assertIn((0x100, "video", 0x1B),
                      [(stream["pid"], stream["type"], stream["stream_type"]) for stream in first["streams"]])
        self.assertEqual(2, second["program"])
        self.assertEqual([source], list(self.directory.iterdir()))

        for name, options in (("edited.ts", ("--map-pid", "0x100=0x201", "--language", "0x100=eng")),
                              ("reversed.ts", ("--language", "256=eng", "--map-pid", "256=513"))):
            output = self.directory / name
            summary = self.run_cli(0, "edit", source, *options, "-o", output, "--format", "json").stdout
            self.assertIn({"source": 0x100, "target": 0x201}, fields(summary)["pid_map"])
            self.assertEqual("compact", fields(summary)["output_mode"])
            self.assertEqual(int(fields(summary)["packets_written"]) * 188, output.stat().st_size)
        edited = (self.directory / "edited.ts").read_bytes()
        self.assertEqual(edited, (self.directory / "reversed.ts").read_bytes())
        self.assertNotIn(0x100, pids_of(edited))
        self.assertEqual(pcr_of(packets_of(data, 0x100)[:188]), pcr_of(packets_of(edited, 0x201)[:188]))
        for pmt in (0x1000, 0x1001):
            self.assertEqual((0x201, [(0x1B, 0x201), (0x03, 0x101)]), pmt_streams(edited, pmt))
            self.assertIn(b"\x0a\x04eng\x00", psi_sections(edited, pmt)[0])
        edited_programs = fields(self.run_cli(0, "edit", "edited.ts", "--format", "json").stdout)["programs"]
        self.assertEqual(2, sum(stream["language"] == "eng" for program in edited_programs for stream in program["streams"]))
        self.run_cli(0, "edit", "edited.ts", "--language", "0x201=", "--service-name", "1=", "-o", "cleared.ts")
        cleared = self.run_cli(0, "edit", "cleared.ts", "--format", "json").stdout
        programs = fields(cleared)["programs"]
        self.assertTrue(all(stream["language"] != "eng" for program in programs for stream in program["streams"]))
        self.assertEqual((1, None, "Provider"), tuple(programs[0][key] for key in ("program", "name", "provider")))

        self.run_cli(0, "edit", source, "--map-pid", "0x100=0x201", "-o", "pid-only.ts")
        pid_only = (self.directory / "pid-only.ts").read_bytes()
        self.assertEqual(psi_sections(data, 0x11)[0][11:-4], psi_sections(pid_only, 0x11)[0][11:-4])

        summary = self.run_cli(0, "edit", source, "--map-program", "1=101", "--pmt-pid", "1=0x1200",
                               "--service-name", "1=News = HD", "--provider-name", "1=Example TV",
                               "-o", "renamed.ts", "--format", "json").stdout
        self.assertIn({"source": 1, "target": 101}, fields(summary)["program_map"])
        renamed = (self.directory / "renamed.ts").read_bytes()
        self.assertEqual([(2, 0x1001), (101, 0x1200)], pat_programs(renamed))
        self.assertEqual(101, int.from_bytes(psi_sections(renamed, 0x1200)[0][3:5], "big"))
        self.assertEqual({2, 101}, {int.from_bytes(section[3:5], "big") for section in psi_sections(renamed, 0x12)})
        programs = fields(self.run_cli(0, "edit", "renamed.ts", "--format", "json").stdout)["programs"]
        self.assertIn((101, "News = HD", "Example TV"),
                      [tuple(program[key] for key in ("program", "name", "provider")) for program in programs])
        self.assertEqual(data, source.read_bytes())

    def test_edit_preserves_pcr_and_cleans_up_rejected_outputs(self):
        data = edit_source()
        source = self.directory / "recording.ts"
        source.write_bytes(data)
        for options, diagnostic in (
            (("--preserve-packet-count", "--map-program", "1=101"), "--drop-epg"),
            (("--map-program", "1=2"), "Output program number 2"),
            (("--map-pid", "0x100=0x101"), "Conflicting output PID 0x0101"),
            (("--language", "0x100=eng", "--drop-pid", "0x100"), "--language selects input identifier 0x0100"),
            (("--pmt-pid", "9=0x1200"), "--pmt-pid cannot find"),
        ):
            with self.subTest(options=options):
                self.assertIn(diagnostic, self.run_cli(3, "edit", source, *options, "-o", "failed.ts",
                                                      "--lang", "en-US").stderr)
                self.assertFalse((self.directory / "failed.ts").exists())
        self.run_cli(2, "edit", source, "--drop-epg", "-o", source)
        self.assertEqual(data, source.read_bytes())
        self.run_cli(0, "edit", source, "--map-program", "1=2", "--map-program", "2=1",
                     "--map-pid", "0x100=0x101", "--map-pid", "0x101=0x100", "-o", "swapped.ts")
        swapped = (self.directory / "swapped.ts").read_bytes()
        self.assertEqual([(1, 0x1001), (2, 0x1000)], pat_programs(swapped))
        self.assertEqual((0x101, [(0x1B, 0x101), (0x03, 0x100)]), pmt_streams(swapped, 0x1000))

        result = self.run_cli(0, "edit", source, "--drop-program", "2", "--drop-pid", "0x100",
                              "--preserve-packet-count", "--drop-epg", "-o", "trimmed.ts", "--format", "json")
        self.assertEqual("preserve-packet-count", fields(result.stdout)["output_mode"])
        trimmed = (self.directory / "trimmed.ts").read_bytes()
        self.assertEqual(len(data), len(trimmed))
        self.assertEqual([(1, 0x1000)], pat_programs(trimmed))
        self.assertEqual((0x100, [(0x03, 0x101)]), pmt_streams(trimmed, 0x1000))
        self.assertNotIn(0x12, pids_of(trimmed))
        pcr_packets = packets_of(trimmed, 0x100)
        self.assertTrue(pcr_packets)
        for offset in range(0, len(pcr_packets), 188):
            self.assertEqual(0x20, pcr_packets[offset + 3] & 0x30)
            self.assertIsNotNone(pcr_of(pcr_packets[offset:offset + 188]))

        packets = [data[offset:offset + 188] for offset in range(0, len(data), 188)]
        for size, payload in ((192, b"".join(b"\0" * 4 + packet for packet in packets)),
                              (204, b"".join(packet + b"\0" * 16 for packet in packets))):
            other = self.directory / f"{size}.ts"
            other.write_bytes(payload)
            self.assertIn("only 188-byte TS", self.run_cli(3, "edit", other, "--lang", "en-US").stderr)
        self.run_cli(3, "edit", self.wav())

        late = self.directory / "late.ts"
        null = b"\x47\x1f\xff\x10" + b"\xff" * 184
        scrambled = bytearray(packets_of(data, 0x101)[:188])
        scrambled[3] |= 0x80
        with late.open("wb") as output:
            output.write(data)
            # 超过节目清单的最大读取量，确保加扰只在写出时被发现。
            padding = null * 8192
            for _ in range(45):
                output.write(padding)
            output.write(scrambled)
        error = self.run_cli(3, "edit", late, "--drop-epg", "-o", "late-output.ts", "--lang", "en-US").stderr
        self.assertIn("scrambled packets", error)
        self.assertFalse((self.directory / "late-output.ts").exists())
        self.assert_failed_output_cleanup(error, ".tscutter-edit-*.tmp")

    def test_edit_stops_when_a_retained_program_changes_its_tables_after_the_probe(self):
        data = edit_source()
        null = bytes([0x47, 0x1F, 0xFF, 0x10]) + b"\xff" * 184
        audio = packets_of(data, 0x101)[:188]
        # 节目 1 原 PMT：PCR 与视频 0x0100，MPEG 音频 0x0101。
        streams = bytes([0xE1, 0x00, 0xF0, 0x00, 0x1B, 0xE1, 0x00, 0xF0, 0x00, 0x03, 0xE1, 0x01, 0xF0, 0x00])
        change_at = len(data) + 45 * 8192 * 188

        def late(name, audio_pid):
            path = self.directory / name
            with path.open("wb") as output:
                output.write(data)
                # 超过节目清单的最大读取量，确保新版本 PMT 只在写出时出现。
                padding = null * 8192
                for _ in range(45):
                    output.write(padding)
                body = streams[:-4] + bytes([0xE0 | audio_pid >> 8, audio_pid & 0xFF, 0xF0, 0x00])
                output.write(section_packet(0x1000, psi_section(0x02, 1, body, version=1), 0))
                for counter in range(25):
                    packet = bytearray(audio)
                    packet[1] = (packet[1] & 0xE0) | audio_pid >> 8
                    packet[2] = audio_pid & 0xFF
                    packet[3] = (packet[3] & 0xF0) | counter & 15
                    output.write(packet)
            return path, hashlib.sha256(path.read_bytes()).hexdigest()

        changed, digest = late("changed.ts", 0x102)
        error = self.run_cli(3, "edit", changed, "--language", "0x100=eng", "-o", "changed-output.ts",
                             "--lang", "en-US").stderr
        self.assertIn(f"Input program 1 changed its program tables at byte {change_at}", error)
        self.assertIn("retained stream 0x0101 moved to PID 0x0102", error)
        self.assertFalse((self.directory / "changed-output.ts").exists())
        self.assert_failed_output_cleanup(error, ".tscutter-edit-*.tmp")
        self.assertEqual(digest, hashlib.sha256(changed.read_bytes()).hexdigest())

        # 变化落在探测范围内时，节目清单取较晚的一版，文件开头的表就与计划不同。
        early = self.directory / "early.ts"
        body = streams[:-4] + bytes([0xE1, 0x02, 0xF0, 0x00])
        early.write_bytes(data + section_packet(0x1000, psi_section(0x02, 1, body, version=1), 0))
        first_pmt = pids_of(data).index(0x1000) * 188
        error = self.run_cli(3, "edit", early, "--language", "0x100=eng", "-o", "early-output.ts",
                             "--lang", "en-US").stderr
        self.assertIn(f"Input program 1 already differs from the edit plan where its program tables first take effect, "
                      f"at byte {first_pmt}: compared with the plan, retained stream 0x0102 moved to PID 0x0101", error)
        self.assertFalse((self.directory / "early-output.ts").exists())
        self.assert_failed_output_cleanup(error, ".tscutter-edit-*.tmp")

        # 只换版本号、结构不变的 PMT 不影响编辑，之后的音频包全部写出。
        same, _ = late("same.ts", 0x101)
        self.run_cli(0, "edit", same, "--language", "0x100=eng", "-o", "same-output.ts")
        source_audio = packets_of(same.read_bytes(), 0x101)
        self.assertEqual(source_audio, packets_of((self.directory / "same-output.ts").read_bytes(), 0x101))
        self.assertEqual(len(packets_of(data, 0x101)) + 25 * 188, len(source_audio))

    def test_edit_catalog_uses_only_complete_pat_versions(self):
        data = edit_source()
        first = psi_section(0, 1, struct.pack(">HH", 3, 0xF002), version=1, number=0, last=1)
        last = psi_section(0, 1, struct.pack(">HH", 2, 0xF001), version=1, number=1, last=1)
        pmt = psi_section(2, 3, psi_sections(data, 0x1000)[0][8:-4])
        partial = self.directory / "partial.ts"
        partial.write_bytes(data + section_packet(0, first, 0) + section_packet(0x1002, pmt, 0))

        def programs(command, source):
            report = self.run_cli(0, command, source, *(("--programs",) if command == "probe" else ()),
                                  "--format", "json").stdout
            return [program["program"] for program in fields(report)["programs"]]

        for command in ("edit", "probe"):
            self.assertEqual([1, 2], programs(command, partial))
        self.run_cli(0, "edit", partial, "--language", "256=eng", "-o", "fixed.ts")
        fixed = (self.directory / "fixed.ts").read_bytes()
        self.assertEqual([(1, 0x1000), (2, 0x1001)], pat_programs(fixed))
        self.assertIn(b"\x0a\x04eng\x00", psi_sections(fixed, 0x1000)[0])
        self.run_cli(0, "filter", partial, "--program", "2", "-o", "filtered.ts")
        self.assertEqual([(2, 0x1001)], pat_programs((self.directory / "filtered.ts").read_bytes()))

        complete = self.directory / "complete.ts"
        complete.write_bytes(partial.read_bytes() + section_packet(0, last, 1) + section_packet(0x1002, pmt, 1))
        for command in ("edit", "probe"):
            self.assertEqual([2, 3], programs(command, complete))
        never_complete = self.directory / "no-pat.ts"
        never_complete.write_bytes(section_packet(0, first, 0) + b"".join(
            data[i:i + 188] for i in range(0, len(data), 188) if packet_pid(data, i) != 0))
        self.assertEqual([], programs("edit", never_complete))
        self.run_cli(3, "edit", never_complete, "--language", "256=eng", "-o", "invalid.ts")
        self.assertFalse((self.directory / "invalid.ts").exists())

    def test_edit_compares_complete_pat_versions(self):
        data = edit_source()
        programs = [(1, 0x1000), (2, 0x1001)]
        null_packet = b"\x47\x1f\xff\x10" + b"\xff" * 184
        padding = null_packet * 8192

        def entry(program):
            return struct.pack(">HH", program, 0xF000 + program - 1)

        # 一个 section 分在两个 TS 包中，仍是一张单 section PAT。
        single = psi_section(0, 1, entry(1) + entry(2), version=1)
        first = b"\x47\x40\x00\x30\xb0\x00" + b"\xff" * 175 + b"\0" + single[:6]
        second = b"\x47\x00\x00\x11" + single[6:].ljust(184, b"\xff")

        for name, current in (("same", (1, 2)), ("changed", (2, 3))):
            with self.subTest(name=name):
                source = self.directory / f"{name}.ts"
                output = self.directory / f"{name}-out.ts"
                last = psi_section(0, 1, entry(current[1]), version=2, number=1, last=1)
                wrong = psi_section(0, 1, entry(3), version=2, last=1)
                sections = [
                    last, last,                                                # 乱序与同版本重复
                    wrong[:-1] + bytes([wrong[-1] ^ 1]),                        # 无效 CRC
                    psi_section(0, 1, entry(3), version=2, last=1, current=False),  # 未生效
                    psi_section(0, 1, entry(3), version=3, last=1),                # 不同版本
                    psi_section(0, 7, entry(3), version=2, last=1),                # 不同传输流 ID
                    single,                                                    # 已生效版本重播
                    psi_section(0, 1, entry(current[0]), version=2, last=1)
                ]
                with source.open("wb") as handle:
                    handle.write(data)
                    for _ in range(45):
                        handle.write(padding)
                    handle.write(first + second)
                    for cc, section in enumerate(sections, start=2):
                        handle.write(section_packet(0, section, cc))
                    if name == "same":
                        handle.write(section_packet(0, last, 10) + section_packet(0, sections[-1], 11))
                result = self.run_cli(0 if name == "same" else 3, "edit", source, "--language", "256=eng",
                                      "-o", output, "--lang", "en-US")
                if name == "same":
                    self.assertEqual(programs, pat_programs(output.read_bytes()))
                    filtered = self.directory / "filtered.ts"
                    self.run_cli(0, "filter", source, "--program", "2", "-o", filtered)
                    self.assertEqual([programs[1]], pat_programs(filtered.read_bytes()))
                else:
                    change_at = len(data) + 45 * len(padding) + (2 + len(sections) - 1) * 188
                    self.assertIn(f"Input program 1 changed its program tables at byte {change_at}", result.stderr)
                    self.assertIn("the PAT no longer lists it", result.stderr)
                    self.assertFalse(output.exists())
                    self.assert_failed_output_cleanup(result.stderr, ".tscutter-edit-*.tmp")
                self.assertEqual([], list(self.directory.glob(".tscutter-*")))

    def test_edit_drop_epg_also_clears_the_eit_flags_in_sdt(self):
        data = edit_source(eit_flags=0xFF)
        source = self.directory / "recording.ts"
        source.write_bytes(data)
        services = sdt_services(psi_sections(data, 0x11)[0])
        self.assertEqual({1: (True, True), 2: (True, True)}, {key: value[:2] for key, value in services.items()})
        for mode in ((), ("--preserve-packet-count",)):
            for drop in (False, True):
                with self.subTest(mode=mode, drop_epg=drop):
                    name = f"{len(mode)}-{drop}.ts"
                    self.run_cli(0, "edit", source, "--language", "0x101=eng", *mode,
                                 *(("--drop-epg",) if drop else ()), "-o", name)
                    output = (self.directory / name).read_bytes()
                    eit = psi_sections(output, 0x12)
                    self.assertEqual(set() if drop else {1, 2}, {int.from_bytes(item[3:5], "big") for item in eit})
                    sections = psi_sections(output, 0x11)
                    self.assertTrue(sections)
                    for section in sections:
                        written = sdt_services(section)
                        self.assertEqual({1: (not drop, not drop), 2: (not drop, not drop)},
                                         {key: value[:2] for key, value in written.items()})
                        # 运行状态、免费 CA 标记和描述符保持原样。
                        self.assertEqual({key: value[2] for key, value in services.items()},
                                         {key: value[2] for key, value in written.items()})
                    if mode:
                        self.assertEqual(len(data), len(output))

    def test_edit_rewrites_hevc_transfer_characteristics(self):
        source = self.directory / "hdr.ts"
        data = hevc_transfer_source()
        source.write_bytes(data)
        summary = self.run_cli(0, "edit", source, "--transfer", "0x100=BT709", "-o", "bt709.ts", "--format", "json").stdout
        self.assertIn({"pid": 0x100, "transfer": "bt709"}, fields(summary)["transfer"])
        bt709 = (self.directory / "bt709.ts").read_bytes()
        self.assertEqual(len(packets_of(data, 0x100)), len(packets_of(bt709, 0x100)))
        self.assertNotEqual(packets_of(data, 0x100), packets_of(bt709, 0x100))
        self.assertEqual(packets_of(data, 0x101), packets_of(bt709, 0x101))
        # 改回 HLG 后视频包与源逐字节一致，说明只改动了传输特性。
        self.run_cli(0, "edit", "bt709.ts", "--transfer", "0x100=hlg", "-o", "hlg.ts")
        self.assertEqual(packets_of(data, 0x100), packets_of((self.directory / "hlg.ts").read_bytes(), 0x100))

        self.assertIn("is not HEVC", self.run_cli(3, "edit", source, "--transfer", "0x101=pq", "-o", "audio.ts",
                                                  "--lang", "en-US").stderr)
        self.run_cli(1, "edit", source, "--transfer", "0x100=log", "-o", "unknown.ts")
        no_sps = self.directory / "no-sps.ts"
        no_sps.write_bytes(hevc_transfer_source(with_sps=False))
        # 同时改了 PID 时，提示的仍是用户在 --transfer 中写的原 PID。
        failure = self.run_cli(3, "edit", no_sps, "--map-pid", "0x100=0x200", "--transfer", "0x100=pq",
                               "-o", "no-sps-output.ts", "--lang", "en-US")
        self.assertIn("Could not safely rewrite the transfer characteristics of input PID 0x0100", failure.stderr)
        self.assert_failed_output_cleanup(failure.stderr, ".tscutter-edit-*.tmp")
        self.assertEqual(["bt709.ts", "hdr.ts", "hlg.ts", "no-sps.ts"], sorted(item.name for item in self.directory.iterdir()))
        self.assertEqual(data, source.read_bytes())

    def cut(self, code, output, *args):
        result = subprocess.run([EXE, "cut", str(FRAME_NUMBERED), "-o", output, *args, "--ffmpeg-root", FFMPEG_RUNTIME,
                                 "--format", "json"], cwd=self.directory, capture_output=True, encoding="utf-8",
                                timeout=120, env=self.remux_env())
        self.assertEqual(result.returncode, code, result.stdout + result.stderr)
        return result


def frame_numbers(path):
    """解码视频，读出每帧顶部 16 个亮暗块表示的帧序号（低位在左）；按解码顺序输出，不补帧也不丢帧。"""
    width, height = 256, 16
    raw = subprocess.run(["ffmpeg", "-v", "error", "-i", str(path), "-map", "0:v:0", "-fps_mode", "passthrough",
                          "-vf", f"crop={width}:{height}:0:0,format=gray", "-f", "rawvideo", "-"],
                         capture_output=True, check=True, timeout=120).stdout
    size = width * height
    return [sum(1 << bit for bit in range(16) if raw[start + 8 * width + bit * 16 + 8] > 128)
            for start in range(0, len(raw) - size + 1, size)]


def expand(runs):
    return [number for first, last in runs for number in range(first, last + 1)]


def packet_pid(data, offset):
    return ((data[offset + 1] & 31) << 8) | data[offset + 2]


def pes_timestamps(data, offset):
    """返回 PES 首包的 (PTS, DTS)，没有时为 None。"""
    packet = data[offset:offset + 188]
    start = 4 + (1 + packet[4] if packet[3] & 0x20 else 0)
    payload = packet[start:]
    if payload[:3] != bytes([0, 0, 1]):
        return None, None
    flags = payload[7] >> 6

    def read(value):
        return ((value[0] & 0x0E) << 29) | (value[1] << 22) | ((value[2] & 0xFE) << 14) | (value[3] << 7) | (value[4] >> 1)
    return (read(payload[9:]) if flags & 2 else None, read(payload[14:]) if flags == 3 else None)


def write_points(source, path, clips, pid, program):
    """写出桌面端格式的剪辑点文件：关键帧、保留模式，指纹算法与 SourceFingerprint 相同（16 MiB 以内全读）。"""
    data = source.read_bytes()
    digest = hashlib.sha256(struct.pack("<q", len(data)))
    for offset in range(0, len(data), 8192):
        digest.update(struct.pack("<q", offset))
        digest.update(data[offset:offset + 8192])
    path.write_text(json.dumps({
        "Format": "TSCutter.ClipPoints", "Version": 1,
        "Source": {"Path": str(source.resolve()), "Length": len(data), "AnchorOffsets": [],
                   "PrefixFingerprint": digest.hexdigest().upper()},
        "Duration": 10, "FirstFramePts": 0, "TimeBaseNumerator": 1, "TimeBaseDenominator": 90000,
        "PreviewSelection": {"StreamIndex": 0, "StreamId": pid, "ProgramId": program},
        "TimeBasedSource": False, "CutMode": "KeyFrame", "ClipMode": "Keep",
        "Clips": [{"StartTime": start_time, "EndTime": end_time, "StartPosition": start, "EndPosition": end}
                  for start, end, start_time, end_time in clips]}), encoding="utf-8")
    return path


def audio_tracks(output):
    return {track["pid"]: track for track in fields(output)["tracks"] if track["pid"] is not None}


def fields(output):
    """校验并读取完整的命令结果。"""
    assert output.startswith('{\n  "schema_version": 1,\n  "command": '), output
    assert output.endswith("}\n"), output
    report = json.loads(output)
    assert type(report["schema_version"]) is int and report["schema_version"] == 1
    assert isinstance(report["command"], str)
    return report


def without_output(output, *more):
    return {key: value for key, value in fields(output).items() if key not in ("output", *more)}


def merge_mapping(*pids):
    return [{"pid": abs(pid), "swap": pid < 0} for pid in pids]


def track_reference(track):
    return f'{track["source"]}:{track["stream_index"]}'


def packets_of(data, pid):
    return b"".join(data[offset:offset + 188] for offset in range(0, len(data), 188) if packet_pid(data, offset) == pid)


def write_video_stream(path, frame_count, missing):
    """单节目单视频轨 TS：开头一份 PAT/PMT，之后每帧一个带 PTS 的视频 PES 包（40 毫秒一帧）；
    跳过的帧不改变后续包的连续计数，从而形成真实的连续性缺口。"""
    def section_packet(pid, section):
        packet = bytearray([0xFF] * 188)
        packet[0:5] = bytes([0x47, 0x40 | pid >> 8, pid & 0xFF, 0x10, 0])
        packet[5:5 + len(section) + 4] = section + struct.pack(">I", crc32_mpeg(section))
        return bytes(packet)

    def pts(value):
        return bytes([0x21 | (value >> 30 & 7) << 1, value >> 22 & 0xFF, 0x01 | (value >> 15 & 0x7F) << 1,
                      value >> 7 & 0xFF, 0x01 | (value & 0x7F) << 1])

    with open(path, "xb") as output:
        output.write(section_packet(0, bytes([0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01, 0xE1, 0x00])))
        output.write(section_packet(0x100, bytes([0x02, 0xB0, 0x12, 0x00, 0x01, 0xC1, 0x00, 0x00, 0xE1, 0x01, 0xF0,
                                                  0x00, 0x1B, 0xE1, 0x01, 0xF0, 0x00])))
        for frame in range(frame_count):
            if frame in missing:
                continue
            payload = bytearray((frame * 17 + index) & 0xFF for index in range(184))
            payload[0:14] = bytes([0, 0, 1, 0xE0, 0, 0, 0x80, 0x80, 5]) + pts(frame * 3600)
            payload[14:18] = struct.pack(">i", frame)
            output.write(bytes([0x47, 0x41, 0x01, 0x10 | frame & 15]) + bytes(payload))
    return path


def clock_step_stream(frames=600, step_from=200, step=450_000, step_until=None):
    """单节目 TS：PAT/PMT（节目 1，PMT 0x1000，PCR 与 H.264 视频 0x0100，MPEG 音频 0x0101），每帧一个带 PCR 与 PTS/DTS 的
    视频 PES 起始包和一个音频 PES 起始包，帧间隔 40 毫秒。从 step_from 帧起 PCR 与 PTS/DTS 一起倒退 step；
    给出 step_until 时从该帧起一起恢复原时间线，否则一直保持（持续时钟跳变）。"""
    out = bytearray()
    pat = psi_section(0x00, 1, struct.pack(">HH", 1, 0xE000 | 0x1000))
    pmt = psi_section(0x02, 1, bytes([0xE1, 0x00, 0xF0, 0x00, 0x1B, 0xE1, 0x00, 0xF0, 0x00, 0x03, 0xE1, 0x01, 0xF0, 0x00]))
    for frame in range(frames):
        if frame % 25 == 0:
            out += section_packet(0x0000, pat, frame // 25) + section_packet(0x1000, pmt, frame // 25)
        offset = step if step_from is not None and frame >= step_from and (step_until is None or frame < step_until) else 0
        dts = 900_000 + frame * 3_600 - offset
        out += pes_packet(0x0100, frame, dts + 7_200, dts, dts - 9_000, 0xE0, 0x55)
        out += pes_packet(0x0101, frame, dts + 3_600, None, None, 0xC0, 0xAA)
    return bytes(out)


def edit_source(eit_flags=0xFC):
    """两个节目共用 0x0100/0x0101 的 edit 样本，带 SDT 与 EIT；eit_flags 是两个服务在 SDT 中的 EIT 标志字节。"""
    base = clock_step_stream(frames=40, step_from=None)
    pat = psi_section(0, 1, struct.pack(">HHHH", 1, 0xF000, 2, 0xF001))
    second_pmt = psi_section(2, 2, psi_sections(base, 0x1000)[0][8:-4])
    descriptors = b"\x48\x12\x01\x08Provider\x07Service\x99\x01\x12"
    sdt = psi_section(0x42, 1, b"\x00\x01\xff" + struct.pack(">HBH", 1, eit_flags, 0x8000 | len(descriptors)) +
                      descriptors + struct.pack(">HBH", 2, eit_flags, 0x8000))
    data = bytearray(section_packet(0x11, sdt, 0))
    for offset in range(0, len(base), 188):
        packet = base[offset:offset + 188]
        if packet_pid(packet, 0) == 0:
            data += section_packet(0, pat, packet[3] & 0x0F) + section_packet(0x1001, second_pmt, packet[3] & 0x0F)
        else:
            data += packet
    return with_eit(data)


def hevc_transfer_source(with_sps=True):
    """节目 1（PMT 0x1000）：HEVC 视频 0x0100 兼 PCR，MPEG 音频 0x0101。每个视频 PES 带 SPS（VUI 色彩描述为 HLG）和一个片段。"""
    sps = bytes.fromhex("4201010220000003008000000300000300B4A001E020021C4D8DB59242362AE5525E5CCD42448241000003000100000300323F8B1280")
    pat = psi_section(0x00, 1, struct.pack(">HH", 1, 0xE000 | 0x1000))
    pmt = psi_section(0x02, 1, bytes([0xE1, 0x00, 0xF0, 0x00, 0x24, 0xE1, 0x00, 0xF0, 0x00, 0x03, 0xE1, 0x01, 0xF0, 0x00]))
    out = bytearray(section_packet(0x0000, pat, 0) + section_packet(0x1000, pmt, 0))
    for frame in range(4):
        pcr = 900_000 + frame * 3_600
        payload = bytes([0, 0, 1, 0xE0, 0, 0, 0x80, 0x80, 5]) + bytes([0x21, 0, 1, 0, 1])
        payload += (b"\x00\x00\x01" + sps if with_sps else b"") + bytes([0, 0, 1, 2, 1, 0xAA, 0x80])
        adaptation = bytes([0x10]) + struct.pack(">I", pcr >> 1) + bytes([((pcr & 1) << 7) | 0x7E, 0])
        adaptation += b"\xff" * (188 - 5 - len(adaptation) - len(payload))
        out += bytes([0x47, 0x41, 0x00, 0x30 | frame, len(adaptation)]) + adaptation + payload
        out += pes_packet(0x0101, frame, pcr + 3_600, None, None, 0xC0, 0xAA)
    return bytes(out)


def clock_frames(data):
    """每帧的 (PCR, 视频 PTS, 视频 DTS, 音频 PTS)。"""
    video = [o for o in range(0, len(data), 188) if packet_pid(data, o) == 0x0100 and data[o + 1] & 0x40]
    audio = [o for o in range(0, len(data), 188) if packet_pid(data, o) == 0x0101 and data[o + 1] & 0x40]
    return [(pcr_of(data[v:v + 188]), *pes_timestamps(data, v), pes_timestamps(data, a)[0]) for v, a in zip(video, audio)]


def psi_section(table_id, table_id_extension, body, version=0, *, number=0, last=0, current=True):
    length = 5 + len(body) + 4
    section = (bytes([table_id, 0xB0 | (length >> 8), length & 0xFF]) + struct.pack(">H", table_id_extension) +
               bytes([0xC0 | (version << 1) | int(current), number, last]) + body)
    return section + struct.pack(">I", crc32_mpeg(section))


def section_packet(pid, section, counter):
    packet = bytes([0x47, 0x40 | (pid >> 8), pid & 0xFF, 0x10 | (counter & 15), 0]) + section
    return packet + b"\xFF" * (188 - len(packet))


def delay_video_dts(data, pid=0x100):
    """像桌面端的 DTS 素材一样，把 188 字节 TS 中该 PID 视频 PES 的显式解码时间戳推后半秒；压缩画面不变。"""
    data = bytearray(data)
    for offset in range(0, len(data), 188):
        if packet_pid(data, offset) != pid or not data[offset + 1] & 0x40:
            continue
        _, dts = pes_timestamps(data, offset)
        if dts is not None:
            start = offset + 4 + (1 + data[offset + 4] if data[offset + 3] & 0x20 else 0)
            data[start + 14:start + 19] = pes_stamp(1, dts + 45_000)
    return bytes(data)


def dominant_frequency(path):
    """把第一条音轨解码成单声道 48 kHz，按过零次数估算正弦音的频率（Hz）。"""
    raw = subprocess.run(["ffmpeg", "-v", "error", "-i", str(path), "-map", "0:a:0", "-ac", "1", "-ar", "48000",
                          "-f", "s16le", "-"], capture_output=True, check=True, timeout=60).stdout
    samples = struct.unpack(f"<{len(raw) // 2}h", raw[:len(raw) // 2 * 2])
    crossings = sum(1 for a, b in zip(samples, samples[1:]) if (a < 0) != (b < 0))
    return crossings / 2 / (len(samples) / 48000)


def pes_stamp(prefix, value):
    return bytes([(prefix << 4) | (((value >> 30) & 7) << 1) | 1, (value >> 22) & 0xFF,
                  (((value >> 15) & 0x7F) << 1) | 1, (value >> 7) & 0xFF, ((value & 0x7F) << 1) | 1])


def pes_packet(pid, counter, pts, dts, pcr, stream_id, fill):
    header = bytes([0, 0, 1, stream_id, 0, 0, 0x80, 0xC0 if dts is not None else 0x80, 10 if dts is not None else 5])
    header += pes_stamp(3 if dts is not None else 2, pts) + (pes_stamp(1, dts) if dts is not None else b"")
    if pcr is not None:
        adaptation = bytes([0x10]) + struct.pack(">I", pcr >> 1) + bytes([((pcr & 1) << 7) | 0x7E, 0])
        prefix = bytes([0x47, 0x40 | (pid >> 8), pid & 0xFF, 0x30 | (counter & 15), len(adaptation)]) + adaptation
    else:
        prefix = bytes([0x47, 0x40 | (pid >> 8), pid & 0xFF, 0x10 | (counter & 15)])
    packet = prefix + header
    return packet + bytes([fill]) * (188 - len(packet))


def pcr_of(packet):
    if packet[3] & 0x20 and packet[4] >= 7 and packet[5] & 0x10:
        return (packet[6] << 25) | (packet[7] << 17) | (packet[8] << 9) | (packet[9] << 1) | (packet[10] >> 7)
    return None


def with_eit(data):
    """每 400 个包后为两个节目各插入一个不含事件的 EIT 当前/后续 section（table_id 0x4E，transport_stream_id 取自 PAT）。"""
    ts_id = struct.unpack(">H", psi_sections(data, 0x0000)[0][3:5])[0]
    out = bytearray()
    counter = 0
    for index, offset in enumerate(range(0, len(data), 188)):
        out += data[offset:offset + 188]
        if index % 400 == 0:
            for service in (1, 2):
                body = struct.pack(">HH", ts_id, 1) + bytes([0x00, 0x4E])
                out += section_packet(0x0012, psi_section(0x4E, service, body), counter)
                counter += 1
    return bytes(out)


def psi_sections(data, pid):
    """某 PID 上以 PUSI 开始、装在一个包内的 section。"""
    result = []
    for offset in range(0, len(data), 188):
        packet = data[offset:offset + 188]
        if packet_pid(data, offset) == pid and packet[1] & 0x40 and packet[3] & 0x10:
            start = 4 + (1 + packet[4] if packet[3] & 0x20 else 0)
            section = packet[start + 1 + packet[start]:]
            result.append(section[:3 + (((section[1] & 0x0F) << 8) | section[2])])
    return result


def sdt_services(section):
    """SDT 各服务的 (EIT_schedule_flag, EIT_present_following_flag, 其后的状态字段与描述符)。"""
    services = {}
    end = 3 + (((section[1] & 0x0F) << 8) | section[2]) - 4
    index = 11
    while index + 5 <= end:
        length = ((section[index + 3] & 0x0F) << 8) | section[index + 4]
        flags = section[index + 2]
        services[(section[index] << 8) | section[index + 1]] = (
            bool(flags & 0x02), bool(flags & 0x01), section[index + 3:index + 5 + length])
        index += 5 + length
    return services


def pids_of(data):
    return [packet_pid(data, offset) for offset in range(0, len(data), 188)]


def pat_programs(data):
    section = psi_sections(data, 0x0000)[0]
    end = 3 + (((section[1] & 0x0F) << 8) | section[2]) - 4
    return [((section[i] << 8) | section[i + 1], ((section[i + 2] & 0x1F) << 8) | section[i + 3]) for i in range(8, end, 4)]


def pmt_streams(data, pid):
    """PMT 的 (PCR PID, [(stream_type, PID)])。"""
    section = psi_sections(data, pid)[0]
    end = 3 + (((section[1] & 0x0F) << 8) | section[2]) - 4
    index = 12 + (((section[10] & 0x0F) << 8) | section[11])
    streams = []
    while index < end:
        streams.append((section[index], ((section[index + 1] & 0x1F) << 8) | section[index + 2]))
        index += 5 + (((section[index + 3] & 0x0F) << 8) | section[index + 4])
    return ((section[8] & 0x1F) << 8) | section[9], streams


def crc32_mpeg(data):
    crc = 0xFFFFFFFF
    for value in data:
        crc ^= value << 24
        for _ in range(8):
            crc = (crc << 1 ^ 0x04C11DB7 if crc & 0x80000000 else crc << 1) & 0xFFFFFFFF
    return crc


if __name__ == "__main__":
    unittest.main()
