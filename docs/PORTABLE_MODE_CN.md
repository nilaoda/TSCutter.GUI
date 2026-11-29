# 便携模式（Portable mode）

[返回文档列表](README.md) · [English](PORTABLE_MODE.md)

应用默认使用普通模式，数据保存在用户配置目录中。发布 ZIP 不含
`TSCutter.GUI.portable` 标记，解压后默认就是普通模式。便携模式只是一个简单的
文件约定：在应用关闭时，于可执行文件旁创建一个空的 `TSCutter.GUI.portable`
文件即可，无需任何应用内开关或操作。

## 目录结构

Windows / Linux：

```text
TSCutter.GUI/
  TSCutterGUI.exe        # Linux 下为 TSCutterGUI
  THIRD_PARTY_NOTICES.txt
  TSCutter.GUI.portable  # 自行创建的空文件
  data/                  # 下次启动时创建
```

macOS：标记文件和 `data` 都放在 `.app` 包旁边，不在包内：

```text
TSCutter.GUI/
  TSCutter.GUI.app/
  TSCutter.GUI.portable  # 自行创建的空文件
  data/                  # 下次启动时创建
```

## 工作方式

下次启动时，应用检测到标记，所有持久化数据都改用同一级的 `data` 文件夹。若
`data` 不存在，应用会创建它并写入默认内容；若已存在，则原样使用其中内容。
不会从用户配置目录复制数据进来，也不会复制回去，也不会写入其他记录文件。

| 数据 | 便携模式路径 |
| --- | --- |
| 设置与最近项目 | `data/config.json` |
| 远程编辑账号与设置 | `data/remote-editing.json` |
| 保存的帧 | `data/saved-frames.json` |
| 崩溃恢复文件 | `data/Recovery/` |
| 更新锁与更新结果 | `data/update.lock`、`data/UpdateResult.txt` |

新建的便携数据是私有的：Unix 下使用仅所有者可读写权限（`0700`/`0600`），
Windows 下为当前用户（以及 SYSTEM、Administrators）设置受保护 ACL，因为其中
可能包含远程编辑账号的密码哈希。

## 切回普通模式

在应用关闭时删除 `TSCutter.GUI.portable`。下次启动会重新使用用户配置目录。
`data` 文件夹保持原样不动；如需保留其中文件，请自行复制到用户配置目录。

## 数据目录不可用

安装目录必须可写。若 `data` 无法创建或使用（例如只读或为符号链接/junction），
应用会显示明确的启动错误并停止，绝不静默地改用用户配置目录写入。

## 更新

就地更新只替换发布包中的文件，因此标记、`data` 文件夹、所选模式与全部已有
数据都会保留。macOS 更新只替换 `.app` 包，旁边的 `data` 文件夹不受影响。
Windows 更新助手从父进程接收存储目录，保证更新锁与结果文件留在该安装目录中。
