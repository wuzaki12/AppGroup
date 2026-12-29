# AppGroup Fusion

AppGroup Fusion is a Windows 11 group launcher that combines:

- [AppGroup](https://github.com/iandiv/AppGroup) (MIT): grouped application
  shortcuts with pinned taskbar/desktop group icons and popup grids.
- A forked [RBTray](https://github.com/benbuck/rbtray) sidecar
  (GPL-2.0-or-later): right-click the title-bar caption buttons (or use the
  Shift/top-band fallback) to hide a window into the system tray, with
  hidden-window recovery and tray-icon deduplication.
- The bundled HoverOpen extension: hover a group icon to open it immediately,
  with a dynamic desktop hit-test after icons move.

Current release line: **v2.1.7** (right-side taskbar group-strip rework from
external review R20).

## Highlights

- Group popup opens on hover or click; low-delay hover skips slide animations.
- Default generated group-name-on-color icons; user-selected icons still win.
- Right-click caption buttons minimize most apps to the tray; hidden windows can
  be restored from the tray menu, including 32-bit and elevated targets where
  the host is running.
- Optional right-aligned taskbar group strip (off by default): shows AppGroup
  groups in the free gap left of the primary system tray, packs from the right,
  supports click/hover open, drag preview/reorder, compact chooser, fullscreen
  and auto-hide hiding. It is an overlay, not a native taskbar partition; it
  does not automatically unpin or restore left-side group shortcuts.
- Settings, group data and extension data stay beside the app in `config/`.

## Repository layout

- `upstream/AppGroup/` - WinUI 3 host and bundled extension projects.
- `upstream/RightGravityStrip/` - optional .NET Framework 4.7.2 x64 strip helper.
- `upstream/rbtray/` - forked RBTray C++ tray sidecar.
- `installer/` - Inno Setup script and per-user PowerShell installer.
- `tests/` - structural checks and synthetic .NET/C++ probes.
- `tools/build_windows.py` - full Windows build driver (helper, host, RBTray,
  portable ZIP, Inno installer, checksums).
- `docs/` - implementation notes and decision log.
- `licenses/` - MIT/GPL notices and third-party attribution.

## Build (Windows x64)

Requirements: Visual Studio 2022 C++ build tools (`v143`), .NET 8 SDK, Inno
Setup 6, Python 3.11+.

From an x64 Native Tools command prompt:

```powershell
python tools/build_windows.py --stage D:\AF217 --toolset v143 --iscc "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
```

The build requires a fresh short ASCII stage directory outside this repository.
It copies only source inputs, builds the helper and all extensions, publishes
the self-contained host, builds RBTray x64/x86, verifies portable payload
entries and creates the installer, portable ZIP and SHA-256 manifests under the
stage's `dist/` directory.

Quick source checks:

```powershell
python tests/strip/verify_strip.py
python tests/popup/check_popup.py
python tests/settings/check.py
python tests/tray/check_tray.py
python tests/release/check_package.py
```

## Runtime notes

- Data directory default: `config/` next to `AppGroup.exe`.
- The strip helper is `native/rightstrip/RightGravityStrip.exe` plus
  `RightGravityStrip.exe.config`. It launches as `--owner ... normal|safe` and
  reuses the same executable as a short-lived `--uia-worker` MTA scanner.
- The right strip is experimental and disabled by default
  (`EnableRightGravityStrip=false`). It supports a primary horizontal top or
  bottom taskbar with a visible tray; auto-hide, vertical and secondary
  taskbars hide it. It cannot reserve taskbar space.
- Existing left-side pinned group shortcuts are left untouched; no automatic
  unpin/migration/restore is performed. Keep backups if removing pins manually.
- HoverOpen is packaged as extension version 2.1.4 and is embedded at build
  time; do not mix binaries from different host/helper/extension versions.

## Licenses

AppGroup is MIT. The RBTray fork is GPL-2.0-or-later. See
`licenses/THIRD_PARTY_NOTICES.md` and the license texts under `licenses/`.
Redistributions that include RBTray-derived binaries must include the
corresponding source and preserve the GPL notices.
