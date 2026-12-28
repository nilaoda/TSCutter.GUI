#!/usr/bin/env python3
"""生成 AVI 集成测试素材，输出目录已被 Git 忽略。

每帧顶部 16 行用 16 个亮/暗块编码帧序号，与 frameaccurate 组相同。
"""
import argparse
import json
from pathlib import Path
import struct
import subprocess

FRAME_NUMBER = ("geq=lum='if(lt(Y,16),16+219*mod(floor(N/pow(2,floor(X/16))),2),lum(X,Y))'"
                ":cb='cb(X,Y)':cr='cr(X,Y)'")
VOP = b"\0\0\1\xb6"
USER_DATA = b"\0\0\1\xb2"
# 打包格式的占位画面：不含图像数据的 P-VOP，时间增量按 25 fps 占 5 位。
PLACEHOLDER = VOP + b"\x50\x4f"


def chunks(data, start, end):
    """逐个给出 RIFF 块的标识与内容；LIST 块的内容以列表类型开头。"""
    while start + 8 <= end:
        name, size = data[start:start + 4], struct.unpack_from("<I", data, start + 4)[0]
        yield name, data[start + 8:start + 8 + size]
        start += 8 + size + (size & 1)


def chunk(name, data):
    return name + struct.pack("<I", len(data)) + data + b"\0" * (len(data) & 1)


def rewrite(source, target, change):
    """用 change 改写全部画面，数据块的顺序不变，重建索引。"""
    data = source.read_bytes()
    header, movie = b"", []
    for name, body in chunks(data, 12, len(data)):
        if name != b"LIST":
            continue
        if body[:4] == b"hdrl":
            for inner, content in chunks(body, 4, len(body)):
                if inner == b"LIST" and content[:4] == b"strl":
                    # 只保留流头与格式；OpenDML 索引记录的是原文件的位置。
                    kept = b"".join(chunk(key, value) for key, value in chunks(content, 4, len(content))
                                    if key in (b"strh", b"strf"))
                    header += chunk(b"LIST", b"strl" + kept)
                elif inner == b"avih":
                    header += chunk(inner, content)
        elif body[:4] == b"movi":
            movie += [(key, value) for key, value in chunks(body, 4, len(body)) if key in (b"00dc", b"01wb")]

    output, entries, position = b"", b"", 4
    remaining = iter(change([value for key, value in movie if key == b"00dc"]))
    for name, body in movie:
        body = next(remaining) if name == b"00dc" else body
        key = name == b"01wb" or picture_type(body) == 0
        entries += name + struct.pack("<III", 0x10 if key else 0, position, len(body))
        block = chunk(name, body)
        output += block
        position += len(block)
    content = b"AVI " + chunk(b"LIST", b"hdrl" + header) + chunk(b"LIST", b"movi" + output) + chunk(b"idx1", entries)
    target.write_bytes(chunk(b"RIFF", content))


def pack_b_frames(pictures):
    """把 P 帧与随后的 B 帧放进同一个数据块，再用占位画面补足块数，与 DivX 5 的打包格式相同。"""
    packed = []
    index = 0
    while index < len(pictures):
        end = index + 1
        while end < len(pictures) and is_b_frame(pictures[end]):
            end += 1
        reference = mark_packed(pictures[index])
        if end == index + 1:
            packed.append(reference)
        else:
            packed += [reference + pictures[index + 1], *pictures[index + 2:end], PLACEHOLDER]
        index = end
    return packed


def remove_layer_control(picture):
    """去掉序列头中可省略的控制参数，其中的 low_delay 说明是否使用 B 帧；早期的 DivX 不写这一项。"""
    start = picture.find(b"\0\0\1\x20")
    if start < 0:
        return picture
    start += 4
    end = picture.find(b"\0\0\1", start)
    bits = "".join(f"{value:08b}" for value in picture[start:end])
    position = 9
    position += 8 if bits[position] == "1" else 1
    position += 20 if bits[position:position + 4] == "1111" else 4
    if bits[position] == "0":
        return picture
    # 色度格式两位、low_delay 一位，之后可带 79 位缓冲参数。
    following = position + 4
    following += 80 if bits[following] == "1" else 1
    # 末尾以 0 和若干个 1 补齐字节，移位后重新补齐。
    bits = (bits[:position] + "0" + bits[following:]).rstrip("1")
    bits += "1" * (-len(bits) % 8)
    return picture[:start] + int(bits, 2).to_bytes(len(bits) // 8, "big") + picture[end:]


def picture_type(picture):
    start = picture.find(VOP)
    return picture[start + 4] >> 6 if start >= 0 else -1


def is_b_frame(picture):
    return picture_type(picture) == 2


def mark_packed(picture):
    """关键帧前的编码器标识改为 DivX，末尾的 p 表示打包。"""
    start = picture.find(USER_DATA)
    if start < 0:
        return picture
    end = picture.find(b"\0\0\1", start + 4)
    return picture[:start] + USER_DATA + b"DivX503b1393p\0" + picture[end:]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", nargs="?", type=Path,
                        default=Path(__file__).resolve().parents[1] / "artifacts/test-media/avi")
    parser.add_argument("--ffmpeg", default="ffmpeg")
    args = parser.parse_args()
    root = args.directory.resolve()
    root.mkdir(parents=True, exist_ok=True)
    manifest = root / "manifest.json"
    manifest.unlink(missing_ok=True)

    def generate(name, *video_options):
        subprocess.run([str(value) for value in (
            args.ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25:duration=8",
            "-f", "lavfi", "-i", "aevalsrc=0.4*sin(2*PI*(200+100*t)*t):s=48000:d=8",
            "-vf", f"format=yuv420p,{FRAME_NUMBER}", *video_options, "-c:a", "mp2", "-b:a", "128k", root / name)], check=True)

    h264 = ("-c:v", "libx264", "-preset", "veryfast", "-crf", 23, "-g", 25, "-keyint_min", 25, "-sc_threshold", 0)
    # H.264 的数据包都没有显示时间：无 B 帧、分级 B 帧、开放 GOP（前导画面显示在关键帧之前）。
    generate("h264-no-b.avi", *h264, "-bf", 0)
    generate("h264.avi", *h264, "-bf", 3)
    generate("h264-open.avi", *h264, "-bf", 3, "-x264-params", "open-gop=1")
    # HEVC 同样没有显示时间，默认带有互相参考的 B 帧。
    generate("hevc.avi", "-c:v", "libx265", "-preset", "veryfast", "-crf", 28, "-vtag", "HEVC",
             "-x265-params", "log-level=error:keyint=25:min-keyint=25:scenecut=0:open-gop=0")
    # MPEG-4 与 MPEG-2 只有参考帧没有显示时间；默认的 GOP 在关键帧之后带有前导 B 帧。
    mpeg4 = ("-c:v", "mpeg4", "-g", 25, "-sc_threshold", 1000000000, "-q:v", 3)
    generate("xvid.avi", *mpeg4, "-vtag", "XVID")
    generate("divx.avi", *mpeg4, "-vtag", "DX50", "-bf", 2)
    generate("mpeg2.avi", "-c:v", "mpeg2video", "-g", 25, "-bf", 2, "-sc_threshold", 1000000000, "-q:v", 3)
    # 没有合适的输出格式，只能预览。
    generate("wmv2.avi", "-c:v", "wmv2", "-g", 25, "-q:v", 3)
    # 打包格式：DivX 的关键帧之后不带前导 B 帧，用闭合 GOP 生成。
    generate("divx-closed.avi", *mpeg4, "-vtag", "DX50", "-bf", 2, "-flags", "+cgop")
    rewrite(root / "divx-closed.avi", root / "divx-packed.avi", pack_b_frames)
    # 文件头不说明是否使用 B 帧。
    rewrite(root / "divx-closed.avi", root / "divx-unmarked.avi", lambda pictures: [*map(remove_layer_control, pictures)])
    (root / "divx-closed.avi").unlink()
    manifest.write_text(json.dumps({"formatVersion": 1}, indent=2) + "\n", encoding="utf-8")
    print(root)


if __name__ == "__main__":
    main()
