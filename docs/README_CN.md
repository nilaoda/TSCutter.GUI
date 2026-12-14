# 文档目录

[English](README.md) | 简体中文 · [返回首页](../README_CN.md)

## 使用文档

- [使用指南](USAGE_CN.md)：剪辑、删除模式、播放、混流与格式限制。
- [命令行工具](CLI_CN.md)：在脚本和批处理中使用 `tscutter`，包括 TS 工具、剪辑、导出工程和混流。
- [主题图集](THEMES_CN.md)：各桌面主题的截图。

## 构建与开发

- [构建与源码结构](../src/README_CN.md)：构建步骤和源码组织方式。
- [测试说明](../src/TSCutter.GUI.Tests/README_CN.md)：合成测试素材、FFmpeg 运行库查找和可选真实素材。
- [发布与测试工具](../tools/README_CN.md)：musl 发布包、图标生成和测试素材脚本。
- [原生音频输出桥](../src/TSCutter.GUI/native/audio/README_CN.md)：编译工具要求和无声构建选项。
- 桌面主题与图标：[桌面主题](../design/themes/README.md)、[原生标题栏行为核对](../design/themes/native-window-behavior.md)、[主题图标](../design/icons/README.md)、[程序图标](../design/icons/app/README.md)。
- [截图素材来源](../img/SOURCES.md)。

## 设计与实现文档

各功能的设计思路、实现细节和已知限制，以及 TS 工具共用的基础概念与设计原则，见[设计文档目录](technical/README.md)。

- 剪辑与导出：[智能剪辑](technical/smart-cut.md)、[远程剪辑](technical/remote-editing.md)、[媒体混流](technical/media-mux.md)。
- TS 工具：[快速检查](technical/ts-quick-check.md)、[包查看器](technical/ts-packet-viewer.md)、[流过滤](technical/ts-stream-filter.md)、[流编辑器](technical/ts-stream-editor.md)、[ES 提取器](technical/ts-es-extractor.md)、[时间轴修复](technical/ts-timeline-repair.md)、[多源修复](technical/ts-multi-source-repair.md)、[二进制合并](technical/ts-binary-merge.md)。
- 音频：[杜比 E 转码](technical/dolby-e-transcode.md)、[多轨合并为 5.1](technical/multitrack-to-5-1.md)。
- 应用（英文）：[就地更新](technical/in-place-update.md)、[GPU 预览呈现](technical/gpu-preview.md)。
