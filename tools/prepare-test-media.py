#!/usr/bin/env python3
"""准备常用或指定组的合成测试素材；ISO 组需显式指定，三平台使用相同入口。"""
import argparse
from pathlib import Path
import shutil
import subprocess
import sys


GROUPS = {
    "keyframes": "generate-keyframe-test-samples.py",
    "remux": "generate-remux-export-samples.py",
    "subtitles": "generate-subtitle-preview-samples.py",
    "frameaccurate": "generate-frame-accurate-test-samples.py",
    "avi": "generate-avi-test-samples.py",
    "iso": "generate-iso-test-samples.py",
}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--group", nargs="+", choices=GROUPS,
                        default=["keyframes", "remux", "subtitles", "frameaccurate", "avi"])
    parser.add_argument("--output-dir", type=Path,
                        default=Path(__file__).resolve().parents[1] / "artifacts/test-media")
    parser.add_argument("--ffmpeg", default="ffmpeg")
    parser.add_argument("--ffprobe", default="ffprobe")
    parser.add_argument("--font", type=Path, help="可选：字幕附件测试使用的 TTF/OTF 字体")
    args = parser.parse_args()
    for executable in [args.ffmpeg] + ([args.ffprobe] if any(group in args.group for group in ("keyframes", "iso")) else []):
        if shutil.which(executable) is None:
            parser.error(f"找不到 {executable}；请将 FFmpeg CLI 加入 PATH，或使用 --ffmpeg/--ffprobe 指定程序。")
    encoders = subprocess.run([args.ffmpeg, "-hide_banner", "-encoders"], check=True,
                              capture_output=True, text=True, encoding="utf-8").stdout
    required = {"libx264"}
    if any(group in args.group for group in ("keyframes", "remux", "frameaccurate")):
        required.add("libx265")
    if "frameaccurate" in args.group:
        required.update(["ac3", "aac", "mp2", "s302m", "pcm_s24le", "mpeg2video",
                         "libsvtav1", "libaom-av1", "libvpx-vp9", "libopus"])
    if "avi" in args.group:
        required.update(["libx265", "mpeg4", "mpeg2video", "wmv2", "mp2"])
    if "subtitles" in args.group:
        required.add("dvbsub")
    if "iso" in args.group:
        required.update(["mpeg2video", "mp2", "ac3"])
    # 比较编码器名称列，避免把 eac3 或 ac3_fixed 当成 ac3。
    available = {fields[1] for line in encoders.splitlines() if len(fields := line.split()) >= 2}
    missing = sorted(required - available)
    if missing:
        parser.error("FFmpeg CLI 缺少编码器：" + ", ".join(missing))
    scripts = Path(__file__).resolve().parent
    for group in dict.fromkeys(args.group):
        command = [sys.executable, str(scripts / GROUPS[group]), str(args.output_dir.resolve() / group),
                   "--ffmpeg", args.ffmpeg]
        if group in ("keyframes", "iso"):
            command += ["--ffprobe", args.ffprobe]
        if group == "subtitles" and args.font:
            command += ["--font", str(args.font.resolve())]
        print(f"Preparing {group}...", flush=True)
        # 参数逐项传递，不依赖 Bash、PowerShell、盘符或 shell 转义。
        subprocess.run(command, check=True)
    print("Ready. Run: dotnet test src/TSCutter.GUI.Tests -c Debug", flush=True)


if __name__ == "__main__":
    main()
