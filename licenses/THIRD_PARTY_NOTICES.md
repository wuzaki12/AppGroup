# AppGroup Fusion 2.1.7 — Third-party notices

This package combines two independently licensed open-source projects.

## AppGroup (MIT)

- Source: https://github.com/iandiv/AppGroup
- Fork target: https://github.com/wuzaki12/AppGroup
- Baseline: `4c441bded24e921f6a36ae21483abf79a4dd0e6c`
- License: MIT — see `LICENSE-AppGroup-MIT.txt`
- Modifications for the Fusion build: rebranding to `wuzaki12`, update source
  moved to the fork, sponsor/Ko-fi entry points removed, HoverOpen 2.1.3,
  MemoryIconBank, ShowOnTray removal, RBTray sidecar integration.

## RBTray (GPL-2.0-or-later)

- Source: https://github.com/benbuck/rbtray
- Fork target: https://github.com/wuzaki12/rbtray
- Baseline: `c458a72b30c2b2d9b2733a64d991c3b698faa3f6`
- License: GNU GPL v2 or later — see `LICENSE-RBTray-GPL2.txt`
- Modifications for the Fusion build: AppGroup-only host classes and shared
  memory flags, window placement preservation, modal-dialog guards, named-pipe
  IPC, `--exit` and `--restore-all-and-exit` switches.

RBTray-derived binaries (`native\AppGroupTrayHost64.exe`,
`native\AppGroupTrayHost32.exe`, `native\RBHook64.dll`,
`native\RBHook32.dll`) are distributed under GPL-2.0-or-later. The corresponding
source ships in `licenses/rbtray-source.zip` with each binary distribution.
Keep it available under the same license when redistributing this build. AppGroup itself remains MIT.

## Other components

WinUI 3 / Windows App SDK, .NET runtime and NuGet dependencies retain their own
licenses as listed by their packages.
