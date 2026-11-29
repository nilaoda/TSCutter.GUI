#!/bin/sh
set -eu

if [ "$#" -lt 1 ] || [ "$#" -gt 2 ]; then
    echo "Usage: tools/musl-static/build.sh <linux-musl-x64|linux-musl-arm64> [sdk-root]" >&2
    exit 2
fi

rid=$1
sdk_root=${2:-.build/musl-static/$rid}
case "$rid" in
    linux-musl-x64)
        machine=x86_64
        ffmpeg_archive=ffmpeg-runtime-linux-musl-x64-gpl-static-9.0.2.zip
        graphics_archive=avalonia-native-linux-musl-x64-all.zip
        ;;
    linux-musl-arm64)
        machine=aarch64
        ffmpeg_archive=ffmpeg-runtime-linux-musl-arm64-gpl-static-9.0.2.zip
        graphics_archive=avalonia-native-linux-musl-arm64-all.zip
        ;;
    *)
        echo "Unsupported musl target: $rid" >&2
        exit 2
        ;;
esac

repo_root=$(CDPATH= cd "$(dirname "$0")/../.." && pwd)
cd "$repo_root"

[ "$(uname -m)" = "$machine" ] || { echo "$rid requires native $machine; found $(uname -m)" >&2; exit 1; }
case "$(gcc -dumpmachine)" in
    *-linux-musl) ;;
    *) echo "A musl-targeting GCC is required; found $(gcc -dumpmachine)" >&2; exit 1 ;;
esac
expected_dotnet_version=${DOTNET_SDK_VERSION:-11.0.100}
[ "$(dotnet --version)" = "$expected_dotnet_version" ] || { echo "Expected .NET SDK $expected_dotnet_version" >&2; exit 1; }
libc_archive=$(gcc -print-file-name=libc.a)
[ -f "$libc_archive" ] || { echo "The musl compiler did not provide libc.a: $libc_archive" >&2; exit 1; }
for archive in libbz2.a libpng16.a libz.a libbrotlidec.a libbrotlicommon.a libssl.a libcrypto.a; do
    [ -f "/usr/lib/$archive" ] || { echo "Missing musl static dependency: /usr/lib/$archive" >&2; exit 1; }
done

sdk_root=$(mkdir -p "$sdk_root" && CDPATH= cd "$sdk_root" && pwd)
ffmpeg_root=$sdk_root/ffmpeg-static
graphics_root=$sdk_root/graphics-static
ffmpeg_url=${FFMPEG_RUNTIME_URL:-https://github.com/nilaoda/FFmpegSharedLibraries/releases/download/20261128/$ffmpeg_archive}
graphics_url=${GRAPHICS_SDK_URL:-https://github.com/nilaoda/AvaloniaNativeLibraries/releases/download/avalonia-11.3.23-20261128/$graphics_archive}

cat /etc/tscutter-musl-toolchain.txt

mkdir -p "$ffmpeg_root" "$graphics_root"
curl --fail --location --retry 5 --retry-delay 3 "$ffmpeg_url" -o "$sdk_root/$ffmpeg_archive"
curl --fail --location --retry 5 --retry-delay 3 "$graphics_url" -o "$sdk_root/$graphics_archive"
unzip -oq "$sdk_root/$ffmpeg_archive" -d "$ffmpeg_root"
unzip -oq "$sdk_root/$graphics_archive" -d "$graphics_root"

grep -F "Target architecture: $rid" "$ffmpeg_root/manifest.txt"
grep -F 'musl-1.2.5' "$ffmpeg_root/manifest.txt"
python3 - "$graphics_root/manifest.json" "$rid" <<'PYTHON'
import json
import sys

with open(sys.argv[1], encoding="utf-8") as source:
    manifest = json.load(source)
if manifest["rid"] != sys.argv[2]:
    raise SystemExit(f"Native graphics SDK RID mismatch: {manifest['rid']}")
PYTHON

python3 -m unittest discover -s tools/ffmpeg-static -p 'test_*.py'
python3 -m unittest discover -s tools/graphics-static -p 'test_*.py'
python3 tools/ffmpeg-static/prepare.py --sdk "$ffmpeg_root" --output "$sdk_root/ffmpeg-static-support"
python3 tools/graphics-static/prepare.py --rid "$rid" --sdk "$graphics_root" \
    --output "$sdk_root/graphics-static-support" --ffmpeg-sdk "$ffmpeg_root" --system-lib-dir /usr/lib

dotnet publish src/TSCutter.GUI -r "$rid" -c Release -o artifact \
    -p:PublishProfile=Static -p:StaticSdkRoot="$sdk_root" \
    -p:FFmpegStaticRoot="$ffmpeg_root" \
    -p:FFmpegStaticSupportRoot="$sdk_root/ffmpeg-static-support" \
    -p:NativeGraphicsStaticRoot="$graphics_root" \
    -p:NativeGraphicsSupportRoot="$sdk_root/graphics-static-support"

test ! -e artifact/libtscutter_audio.so
python3 tools/musl-static/verify.py --executable artifact/TSCutterGUI --rid "$rid" --sdk "$ffmpeg_root"
{
    printf 'RID: %s\n' "$rid"
    printf 'Link mode: static PIE\n'
    printf 'Minimum CPU ISA: %s\n' "$(if [ "$rid" = linux-musl-x64 ]; then echo x86-64-v2; else echo ARMv8-A; fi)"
    printf 'C runtime archive: %s\n' "$libc_archive"
    sha256sum "$libc_archive"
    printf 'FFmpeg SDK SHA-256: '
    sha256sum "$sdk_root/$ffmpeg_archive"
    printf 'Avalonia SDK SHA-256: '
    sha256sum "$sdk_root/$graphics_archive"
    cat /etc/tscutter-musl-toolchain.txt
} > "$sdk_root/MUSL_BUILD_MANIFEST.txt"
