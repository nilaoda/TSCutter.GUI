#!/usr/bin/env python3
"""Generate release notices independently of the application build (standard library only)."""

import argparse
import json
import os
from pathlib import Path
import shutil
import tempfile


ROOT = Path(__file__).resolve().parents[1]
SEPARATOR = "============================================================"

# 命令行包只附带实际链入可执行文件的许可：从仓库根目录的许可汇总中按标题挑选。
# FreeType、FriBidi、libbluray 和 libudfread 的段落在汇总中引用 SkiaSharp 一节的全文，命令行包改用 TSCutter.CLI 中的完整段落。
CLI_SECTIONS = [
    "FFmpeg.AutoGen.LICENSE.txt",
    "FFmpegSharedLibraries: libass",
    "FFmpegSharedLibraries: HarfBuzz",
    "FFmpegSharedLibraries: libunibreak",
    "libdvdread 7.1.1, libdvdnav 7.0.0 and libdvdcss 1.6.0",
    "x264/COPYING; x265 4.3/COPYING",
    "libvpx 1.17.0/LICENSE",
    "libvpx 1.17.0/PATENTS",
    "libaom 3.15.3/LICENSE",
    "libaom 3.15.3/PATENTS",
    "Opus 1.6.1/COPYING",
    "libaom 3.15.3; SVT-AV1 4.3.0/third_party/fastfeat/LICENSE",
    "libaom 3.15.3; SVT-AV1 4.3.0: vector",
    "SVT-AV1 4.3.0/LICENSE.md",
    "SVT-AV1 4.3.0/LICENSE-BSD2.md",
    "SVT-AV1 4.3.0/PATENTS.md",
    "dav1d 1.5.5/COPYING",
    "LAME 4.1",
    "uavs3d/COPYING",
    "davs2-10bit/COPYING",
    "zlib 1.3.2/LICENSE",
]
# 硬件编解码接口；全静态的 Linux 版不含硬件编解码，不附带。
CLI_HARDWARE_SECTIONS = [
    "NVIDIA codec headers 12.1.14.1",
    "AMD AMF headers 1.5.3/LICENSE.txt",
    "Intel libvpl 2.18.0/LICENSE",
]
# Linux 版另外静态链入 Fontconfig、Expat 和 OpenSSL；musl 的许可在 .NET 运行时的第三方声明中。
CLI_LINUX_SECTIONS = [
    "FFmpegSharedLibraries: Fontconfig",
    "FFmpegSharedLibraries: Expat",
]
CLI_LINUX_MUSL_SECTIONS = ["OpenSSL 3/LICENSE.txt"]


def runtime_pack_directories(metadata_file, aspnetcore=True):
    # 使用 ResolveFrameworkReferences 提供的实际发布包版本。
    metadata = json.loads(metadata_file.read_text(encoding="utf-8-sig"))
    resolved = metadata["Items"]["ResolvedRuntimePack"]
    # 自包含发布时 SDK 也会列出未引用框架的运行库包；命令行不引用 ASP.NET Core，只取 .NET 运行库。
    frameworks = [("Microsoft.NETCore.App", "dotnet")] + ([("Microsoft.AspNetCore.App", "aspnetcore")] if aspnetcore else [])
    for name, title in frameworks:
        packs = [pack for pack in resolved if pack.get("FrameworkName") == name]
        if not packs and name == "Microsoft.AspNetCore.App":
            continue
        if len(packs) != 1 or not packs[0].get("PackageDirectory"):
            raise ValueError(f"Expected exactly one resolved {name} runtime pack")
        yield title, Path(packs[0]["PackageDirectory"])


def read_sections(path):
    """按“分隔线、标题、分隔线”拆分许可汇总，返回标题到正文的映射；正文保留原换行，去掉首尾空行。"""
    with path.open(encoding="utf-8-sig", newline="") as reader:
        lines = reader.read().splitlines(keepends=True)
    starts = [index for index in range(len(lines) - 2)
              if lines[index].rstrip("\r\n") == SEPARATOR and lines[index + 2].rstrip("\r\n") == SEPARATOR]
    sections = {}
    for position, start in enumerate(starts):
        end = starts[position + 1] if position + 1 < len(starts) else len(lines)
        body = lines[start + 3:end]
        while body and not body[0].strip():
            body.pop(0)
        while body and not body[-1].strip():
            body.pop()
        title = lines[start + 1].rstrip("\r\n")
        if title in sections:
            raise ValueError(f"Duplicate license section in {path}: {title}")
        sections[title] = "".join(body)
    return sections


def pick_sections(path, titles):
    sections = read_sections(path)
    missing = [title for title in titles if title not in sections]
    if missing:
        raise ValueError(f"Missing license sections in {path}: {', '.join(missing)}")
    return [(title, sections[title]) for title in titles]


def cli_notices(repository, linux):
    sections = pick_sections(repository / "THIRD_PARTY_LICENSES.txt",
                             CLI_SECTIONS + (CLI_LINUX_SECTIONS if linux else CLI_HARDWARE_SECTIONS))
    if linux:
        sections += pick_sections(repository / "tools/musl-static/THIRD_PARTY_LICENSES.txt", CLI_LINUX_MUSL_SECTIONS)
    # 命令行自带的段落全部附带。
    sections += read_sections(repository / "src/TSCutter.CLI/THIRD_PARTY_LICENSES.txt").items()
    return sections


def generate_notices(repository, output, runtime_packs=None, product="gui"):
    """生成发布包的声明：product 为 gui、cli（Windows 与 macOS 命令行包）或 cli-linux（全静态 Linux 命令行包）。"""
    if product not in ("gui", "cli", "cli-linux"):
        raise ValueError(f"Unknown product: {product}")
    if product == "gui":
        summary = repository / "THIRD_PARTY_NOTICES.md"
        sections = []
        notices = [
            ("Third-party licenses", repository / "THIRD_PARTY_LICENSES.txt"),
            ("TSCutter.GUI / FFmpegSharedLibraries — GPL v3", repository / "LICENSE"),
        ]
    else:
        summary = repository / "src/TSCutter.CLI/THIRD_PARTY_NOTICES.md"
        sections = cli_notices(repository, product == "cli-linux")
        notices = [("TSCutter.CLI / FFmpegSharedLibraries — GPL v3", repository / "LICENSE")]

    if runtime_packs is not None:
        for title, runtime in runtime_pack_directories(runtime_packs, aspnetcore=product == "gui"):
            notices.extend([
                # ASP.NET Core uses LICENSE.txt; .NET uses LICENSE.TXT. Linux is case-sensitive.
                (f"{title}/LICENSE.txt", runtime / ("LICENSE.txt" if title == "aspnetcore" else "LICENSE.TXT")),
                (f"{title}/THIRD-PARTY-NOTICES.txt", runtime / "THIRD-PARTY-NOTICES.TXT"),
            ])

    for path in [summary, *(path for _, path in notices)]:
        if not path.is_file():
            raise FileNotFoundError(f"Missing notice input: {path}")
        if path.resolve() == output.resolve():
            raise ValueError(f"Output must not overwrite a notice input: {path}")

    # Preserve upstream line endings, strip input BOMs, and write UTF-8 without BOM.
    # Replace only after success so a missing/unreadable input cannot truncate an existing file.
    output.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n",
                                         dir=output.parent, delete=False) as writer:
            temporary = Path(writer.name)

            def copy(path):
                with path.open(encoding="utf-8-sig", newline="") as reader:
                    shutil.copyfileobj(reader, writer, length=4096)

            copy(summary)
            for title, text in sections:
                writer.write(f"\n\n{SEPARATOR}\n{title}\n{SEPARATOR}\n\n")
                writer.write(text)
            for title, path in notices:
                writer.write(f"\n\n{SEPARATOR}\n{title}\n{SEPARATOR}\n\n")
                copy(path)
        temporary.chmod(0o644)
        os.replace(temporary, output)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True,
                        help="Destination THIRD_PARTY_NOTICES.txt in the package directory")
    parser.add_argument("--runtime-packs", type=Path,
                        help="MSBuild ResolvedRuntimePack JSON; required for self-contained releases")
    parser.add_argument("--product", choices=["gui", "cli", "cli-linux"], default="gui",
                        help="Desktop package, command-line package, or fully static Linux command-line package")
    args = parser.parse_args()
    try:
        generate_notices(ROOT, args.output, args.runtime_packs, args.product)
    except (OSError, ValueError, KeyError) as error:
        parser.exit(1, f"Cannot generate third-party notices: {error}\n")
    print(f"Generated {args.output}")


if __name__ == "__main__":
    main()
