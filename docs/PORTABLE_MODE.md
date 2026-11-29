# Portable mode

[Back to docs](README.md) · [简体中文](PORTABLE_MODE_CN.md)

The app runs in normal mode by default, keeping its data in the user profile.
Release ZIPs never contain a `TSCutter.GUI.portable` marker, so a fresh install
is normal. Portable mode is a simple file-based choice: with the app closed,
create an empty `TSCutter.GUI.portable` file beside the executable. No in-app
controls are involved.

## Layout

Windows and Linux:

```text
TSCutter.GUI/
  TSCutterGUI.exe        # TSCutterGUI on Linux
  THIRD_PARTY_NOTICES.txt
  TSCutter.GUI.portable  # you create this empty file
  data/                  # created on next launch
```

macOS — both the marker and `data` go beside the `.app` bundle, never inside it:

```text
TSCutter.GUI/
  TSCutter.GUI.app/
  TSCutter.GUI.portable  # you create this empty file
  data/                  # created on next launch
```

## How it works

On the next launch the marker makes the app use the sibling `data` folder for all
persistent data. If `data` does not exist, the app creates it with default
contents; if it already exists, its contents are used as-is. Nothing is copied
in from, or out to, the user profile, and no bookkeeping files are written.

| Data | Portable path |
| --- | --- |
| Settings and recent items | `data/config.json` |
| Remote-editing accounts and settings | `data/remote-editing.json` |
| Saved frames | `data/saved-frames.json` |
| Crash recovery files | `data/Recovery/` |
| Update lock and result | `data/update.lock`, `data/UpdateResult.txt` |

Newly created portable data is private: owner-only permissions (`0700`/`0600`)
on Unix and a protected ACL for the current user (plus SYSTEM and Administrators)
on Windows, because it can contain remote-account password hashes.

## Switching back

Delete `TSCutter.GUI.portable` while the app is closed. The next launch uses
profile storage again. The `data` folder is left untouched; copy any files you
want to keep into the profile yourself if you wish.

## Unusable data folder

The install folder must be writable. If `data` cannot be created or used — for
example it is read-only or a symlink/junction — the app shows a clear startup
error and stops. It never silently writes to the user profile instead.

## Updates

In-place updates replace only packaged files, so the marker, the `data` folder,
the selected mode and all existing data are preserved. On macOS only the `.app`
bundle is replaced; the sibling `data` folder is untouched. The Windows update
helper receives its storage directory from the parent process, so update lock
and result files stay with that installation.
