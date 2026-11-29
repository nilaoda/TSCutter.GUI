#!/usr/bin/env python3
"""Verify a musl NativeAOT publish and exercise its runtime paths."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import tempfile
import time
import urllib.request
import wave

MACHINES = {
    "linux-musl-x64": "Advanced Micro Devices X86-64",
    "linux-musl-arm64": "AArch64",
}
LOCALES = {
    "en-US": ("en_US.UTF-8", "Show controls"),
    "zh-CN": ("zh_CN.UTF-8", "显示控制面板"),
    "zh-TW": ("zh_TW.UTF-8", "顯示控制面板"),
}


def checked(command, **kwargs):
    return subprocess.check_output(command, text=True, **kwargs)


def check_elf(executable, rid):
    header = checked(["readelf", "-h", executable])
    if not re.search(r"Type:\s+DYN\b", header):
        raise RuntimeError("The musl publish is not a position-independent executable")
    if MACHINES[rid] not in header:
        raise RuntimeError(f"Unexpected ELF architecture for {rid}")
    program_headers = checked(["readelf", "-l", executable])
    has_interpreter = " INTERP " in program_headers or "Requesting program interpreter" in program_headers
    dependencies = checked(["readelf", "-d", executable])
    has_dependencies = "(NEEDED)" in dependencies
    if has_interpreter or has_dependencies:
        raise RuntimeError("The static executable contains dynamic loader dependencies")


def make_sample(path):
    with wave.open(str(path), "wb") as output:
        output.setparams((1, 2, 48000, 0, "NONE", "not compressed"))
        output.writeframes(b"\0\0" * 4800)


def stop_process_group(process):
    try:
        os.killpg(process.pid, signal.SIGTERM)
    except ProcessLookupError:
        pass
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        pass
    finally:
        # 跟踪器退出后，仍需清理同组中没有响应终止信号的应用进程。
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        process.wait(timeout=10)


def run_traced(executable, trace, arguments, environment, expected):
    with subprocess.Popen(["strace", "-f", "-qq", "-e", "trace=open,openat,openat2", "-o", str(trace),
                           str(executable), *map(str, arguments)], env=environment,
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                          start_new_session=True) as process:
        try:
            stdout, stderr = process.communicate(timeout=180)
            if process.returncode:
                raise subprocess.CalledProcessError(process.returncode, process.args, stdout, stderr)
        finally:
            stop_process_group(process)
    output = stdout + stderr
    if expected not in output:
        raise RuntimeError(f"Runtime smoke test did not report {expected!r}: {output}")
    accesses = trace.read_text(encoding="utf-8", errors="replace")
    dynamic_attempts = [line for line in accesses.splitlines() if re.search(r"\.so(?:\.[0-9]+)*", line)]
    if dynamic_attempts:
        raise RuntimeError("Runtime attempted to access a shared library or native plugin:\n" +
                           "\n".join(dynamic_attempts[:20]))
    font_data = sorted(set(re.findall(r'"([^"\n]+\.(?:ttf|otf|ttc))"', accesses, re.IGNORECASE)))
    configs = sorted(set(re.findall(r'"([^"\n]*/etc/fonts/[^"\n]+)"', accesses)))
    if expected == "Static graphics runtime verified." and (not font_data or not configs):
        raise RuntimeError("Static font rendering did not read both Fontconfig configuration and font data")
    print("Runtime font data: " + (", ".join(font_data[:3]) if font_data else "not used"))
    print("Runtime Fontconfig files: " + (", ".join(configs[:3]) if configs else "not used"))


def run_web_ui(executable, trace, environment, root, language, expected_translation):
    input_dir, output_dir = root / "input", root / "output"
    input_dir.mkdir(parents=True, exist_ok=True)
    output_dir.mkdir(parents=True, exist_ok=True)
    log_path = trace.with_suffix(".webui.log")
    trace_command = ["strace", "-f", "-qq", "-e", "trace=open,openat,openat2", "-o", str(trace),
                     str(executable), "--web-ui", "0", str(input_dir), str(output_dir)]
    with log_path.open("w+b") as log:
        process = subprocess.Popen(trace_command, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                                   env=environment | {"TSCUTTER_WEB_STACK_DIAGNOSTICS": "1"}, cwd=root,
                                   start_new_session=True)
        try:
            deadline = time.monotonic() + 30
            while True:
                text = log_path.read_text(encoding="utf-8", errors="replace")
                match = re.search(r"Web UI: (http://127\.0\.0\.1:[0-9]+/)", text)
                if match:
                    url = match.group(1)
                    break
                if process.poll() is not None:
                    raise RuntimeError("Headless WebUI exited before it started:\n" + text)
                if time.monotonic() >= deadline:
                    raise RuntimeError("Headless WebUI did not start:\n" + text)
                time.sleep(0.2)
            if not re.search(r"Web UI stack probe at startup: thread=\d+; threadPool=False; sufficient=True", text):
                raise RuntimeError("WebUI thread did not report sufficient stack:\n" + text)
            with urllib.request.urlopen(url + "startup-locale", timeout=10) as response:
                startup_locale = response.read().decode("utf-8")
            if startup_locale != language:
                raise RuntimeError(f"Invariant globalization selected {startup_locale!r}, expected {language!r}")
            with urllib.request.urlopen(url + "locales/" + language + ".json", timeout=10) as response:
                locale = json.load(response)
            if locale.get("showControls") != expected_translation:
                raise RuntimeError(f"The {language} WebUI translation is missing or incorrect")
            print(f"WebUI initialized with LANG={environment['LANG']} and served {language} translations")
        finally:
            stop_process_group(process)
    accesses = trace.read_text(encoding="utf-8", errors="replace")
    dynamic_attempts = [line for line in accesses.splitlines() if re.search(r"\.so(?:\.[0-9]+)*", line)]
    if dynamic_attempts:
        raise RuntimeError("Headless WebUI attempted to access a shared library or native plugin:\n" +
                           "\n".join(dynamic_attempts[:20]))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--executable", type=Path, required=True)
    parser.add_argument("--rid", choices=MACHINES, required=True)
    parser.add_argument("--sdk", type=Path, required=True)
    args = parser.parse_args()
    executable, sdk = args.executable.resolve(), args.sdk.resolve()
    if not executable.is_file() or not (sdk / "lib/libavcodec.a").is_file():
        parser.error("The executable and matching FFmpeg SDK are required")
    check_elf(executable, args.rid)
    dynamic_files = [path for path in executable.parent.rglob("*") if path.is_file()
                     and (".so" in path.name or path.suffix in (".dylib", ".dll"))]
    if dynamic_files:
        raise RuntimeError(f"The musl package contains dynamic libraries: {dynamic_files}")

    environment = os.environ.copy()
    for name in ("TSCUTTER_FFMPEG_ROOT", "FFMPEG_ROOT", "TSCUTTER_FFMPEG_BRIDGE", "LD_LIBRARY_PATH",
                 "LD_PRELOAD", "DYLD_LIBRARY_PATH", "DYLD_FALLBACK_LIBRARY_PATH", "HTTP_PROXY", "HTTPS_PROXY",
                 "http_proxy", "https_proxy"):
        environment.pop(name, None)
    environment["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin"

    with tempfile.TemporaryDirectory(prefix="tscutter-musl-verify-") as directory:
        root = Path(directory)
        isolated = root / "app" / executable.name
        shutil.copytree(executable.parent, isolated.parent, ignore=shutil.ignore_patterns("*.dbg", "*.pdb"))
        sample = root / "sample.wav"
        make_sample(sample)
        run_traced(isolated, root / "ffmpeg.strace", ["--verify-static-ffmpeg", sample], environment,
                   "FFmpeg static runtime verified.")
        run_traced(isolated, root / "graphics.strace", ["--verify-static-graphics"], environment,
                   "Static graphics runtime verified.")
        run_traced(isolated, root / "musl-runtime.strace", ["--verify-static-musl-runtime"], environment,
                   "Musl runtime and invariant globalization verified")
        for index, (language, (locale, translation)) in enumerate(LOCALES.items()):
            locale_environment = environment | {
                "LANG": locale,
                "LC_ALL": "C.UTF-8",
                "TSCUTTER_WEB_CONFIG": '{"AutoDetectLanguage":true}'
            }
            run_web_ui(isolated, root / f"webui-{index}.strace", locale_environment, root / f"webui-{index}",
                       language, translation)
        empty_fontconfig = root / "empty-fontconfig"
        empty_fontconfig.mkdir()
        language, (locale, translation) = "en-US", LOCALES["en-US"]
        empty_fontconfig_environment = environment | {
            "LANG": locale,
            "LC_ALL": "C.UTF-8",
            "FONTCONFIG_FILE": str(empty_fontconfig / "fonts.conf"),
            "FONTCONFIG_PATH": str(empty_fontconfig),
            "TSCUTTER_WEB_CONFIG": '{"AutoDetectLanguage":true}'
        }
        run_web_ui(isolated, root / "webui-empty-fontconfig.strace", empty_fontconfig_environment,
                   root / "webui-empty-fontconfig", language, translation)
        print("Headless WebUI started without a system Fontconfig configuration.")
    print(f"Verified static PIE, FFmpeg, graphics, and multilingual headless WebUI for {args.rid}.")


if __name__ == "__main__":
    main()
