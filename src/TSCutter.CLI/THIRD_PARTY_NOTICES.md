# 第三方声明 / Third-party notices

TSCutter 命令行工具（`tscutter`）以 GPL v3 发布。本声明与上游许可原文在发布打包时由独立脚本合并为一个 `THIRD_PARTY_NOTICES.txt`，随命令行发布包提供；各许可原文位于该文件下方。

The TSCutter command-line tool (`tscutter`) is distributed under GPL v3. This notice and original upstream license texts are combined into a single THIRD_PARTY_NOTICES.txt by a standalone script during release packaging and included with the command-line package. Original license texts follow below.

## 主要项目 / Main projects

具体版本见 `TSCutter.CLI.csproj` 与 `TSCutter.FFmpeg.csproj`。

Versions are specified in `TSCutter.CLI.csproj` and `TSCutter.FFmpeg.csproj`.

| 项目 / Project | 许可 / License |
| --- | --- |
| [.NET Runtime](https://github.com/dotnet/runtime) | MIT |
| [System.CommandLine](https://github.com/dotnet/command-line-api) | MIT |
| [FFmpeg.AutoGen.Abstractions](https://github.com/Ruslan-B/FFmpeg.AutoGen) | MIT |
| [x264](https://code.videolan.org/videolan/x264) | GPL-2.0-or-later |
| [x265 4.3](https://github.com/Multicorewareinc/x265/tree/4.3) | GPL-2.0-or-later |
| [libvpx 1.17.0](https://chromium.googlesource.com/webm/libvpx) | BSD-3-Clause + patent grant |
| [libaom 3.15.3](https://aomedia.googlesource.com/aom/) | BSD-2-Clause + patent license |
| [Opus 1.6.1](https://opus-codec.org/) | BSD-3-Clause |
| [SVT-AV1 4.3.0](https://gitlab.com/AOMediaCodec/SVT-AV1) | BSD-3-Clause-Clear + patent license |
| [dav1d 1.5.5](https://code.videolan.org/videolan/dav1d) | BSD-2-Clause |
| [LAME 4.1](https://lame.sourceforge.io/) | LGPL-2.0-or-later |
| [uavs3d](https://github.com/uavs3/uavs3d) | BSD-3-Clause |
| [davs2-10bit](https://github.com/xatabhk/davs2-10bit) | GPL-2.0-or-later |
| [zlib 1.3.2](https://zlib.net/) | Zlib |
| [NVIDIA codec headers 12.1.14.1](https://github.com/FFmpeg/nv-codec-headers) | MIT |
| [AMD AMF headers 1.5.3](https://github.com/GPUOpen-LibrariesAndSDKs/AMF) | MIT |
| [Intel libvpl 2.18.0](https://github.com/intel/libvpl) | MIT |
| [libass 0.17.4](https://github.com/libass/libass/tree/0.17.4) | ISC |
| [libbluray 1.5.0](https://code.videolan.org/videolan/libbluray) | LGPL-2.1-or-later |
| [libdvdread 7.1.1](https://code.videolan.org/videolan/libdvdread) | GPL-2.0-or-later |
| [libdvdnav 7.0.0](https://code.videolan.org/videolan/libdvdnav) | GPL-2.0-or-later |
| [libdvdcss 1.6.0](https://code.videolan.org/videolan/libdvdcss) | GPL-2.0-or-later |
| [libudfread 1.2.0](https://code.videolan.org/videolan/libudfread) | LGPL-2.1-or-later |

FFmpeg 来自 [FFmpegSharedLibraries](https://github.com/nilaoda/FFmpegSharedLibraries)（GPL v3）的静态 SDK，直接链入可执行文件，不附带单独的运行库文件。本清单不展开各项目内部的依赖。

FFmpeg comes from the static SDK of FFmpegSharedLibraries (GPL v3) and is linked into the executable; no separate runtime files are shipped. Internal dependencies are not listed individually.

字幕处理静态合入 avfilter，包含 libass 0.17.4、FreeType 2.13.3、HarfBuzz 10.2.0、FriBidi 1.0.16、libunibreak 6.1；Linux 版还包含 Fontconfig 2.16.0 和 Expat 2.6.4。光盘镜像输入使用静态合入 avformat 的 libbluray、libdvdread、libdvdnav、libdvdcss 和 libudfread；DVD 的 CSS 保护由 libdvdcss 处理，暂不支持蓝光 AACS／BD+，不捆绑 libaacs / libbdplus。软件编解码依赖 x264、x265、libvpx、libaom、SVT-AV1、dav1d、Opus、LAME、uavs3d、davs2-10bit 和 zlib 静态合入 avcodec；Windows x64 版的硬件编解码接口使用 NVIDIA、AMD 的头文件和 Intel libvpl，显卡驱动由系统提供，发布包不附带。源代码、版本及构建配置见 [FFmpegSharedLibraries](https://github.com/nilaoda/FFmpegSharedLibraries)；上游许可原文及专利授权随本声明附带。libdvdread、libdvdnav 和 libdvdcss 为 GPL-2.0-or-later，与本项目 GPL-3.0 兼容。

Subtitle processing is linked statically into avfilter and includes libass 0.17.4, FreeType 2.13.3, HarfBuzz 10.2.0, FriBidi 1.0.16 and libunibreak 6.1; the Linux build also includes Fontconfig 2.16.0 and Expat 2.6.4. Disc image input uses libbluray, libdvdread, libdvdnav, libdvdcss and libudfread statically embedded in avformat; DVD CSS is handled by libdvdcss, protected Blu-ray input remains unsupported, and no libaacs or libbdplus is bundled. Software codec dependencies x264, x265, libvpx, libaom, SVT-AV1, dav1d, Opus, LAME, uavs3d, davs2-10bit and zlib are statically linked into avcodec. Hardware codec interfaces in the Windows x64 build use the NVIDIA and AMD headers and Intel libvpl; GPU drivers come from the system and are not included. Sources, versions and build configuration are documented in FFmpegSharedLibraries; original upstream license texts and patent grants are included with this notice. libdvdread, libdvdnav and libdvdcss are GPL-2.0-or-later, which is compatible with this project's GPL-3.0.

Linux 版是全静态可执行文件，另外链入 musl libc 与 OpenSSL 3：musl 的许可随 .NET 运行时的第三方声明附带，OpenSSL 的许可原文随本声明附带。

The Linux build is a fully static executable that also links musl libc and OpenSSL 3. The musl license is part of the .NET runtime third-party notices, and the OpenSSL license text is included with this notice.

## 参考代码 / Adapted code

- **FFmpeg.AutoGen**：`TSCutter.FFmpeg/Interop/NativeMethods*.cs` 的接口签名参考其[生成绑定](https://github.com/Ruslan-B/FFmpeg.AutoGen/tree/7ec3390be7216bd1f8482b824f90c27cb601cd89)，改为 `LibraryImport` 与原生指针。/ NativeMethods signatures are adapted from the generated bindings to use LibraryImport and native pointers.
