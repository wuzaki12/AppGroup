# Right-side taskbar group strip

Keep this feature off by default. The operating system does not reserve taskbar
space for this overlay. It appears in a measured free gap immediately before the
primary tray and hides or collapses when that evidence is missing or unsafe.

## Changes in 2.1.7 (R20 integration)

- **2026-12-31 R22 arrow-click blink fix.** Explorer raises `Shell_TrayWnd`
  above the topmost strip when the hidden-icons arrow is clicked. Foreground
  and Explorer reorder WinEvents now schedule an immediate z-order check plus
  a 16 ms re-check burst for 480 ms; when only the taskbar covers the strip it
  is re-raised with `HWND_TOPMOST` without moving, resizing or activating it.
  The 200 ms health tick also bypasses its 800 ms z-repair throttle while the
  taskbar is above. Other occluders, including the overflow flyout, keep the
  existing yield policy. The burst is armed only by Explorer foreground or
  reorder events, not by AppGroup popup foreground changes, so hover reveal
  and its animations remain undisturbed.
- **2026-12-31 R21 startup and focus-toggle fix.** Treat Explorer's desktop
  `WorkerW` (`SHELLDLL_DefView`), `Shell_SecondaryTrayWnd` and DWM-cloaked
  windows as non-fullscreen surfaces, and trigger `QUNS_BUSY` hiding only when
  the foreground process actually covers the primary monitor. Accept Windows 11
  XAML taskbar peers (`ExperienceToggleButtonAutomationPeer` /
  `SearchBoxButtonAutomationPeer`) when zero apps are pinned or open, keep scan
  freshness intact across `Rebase`, accept `SameLayout` scans across single-icon
  tray oscillation, shift or drop immediately if the tray expands into the strip
  during `_gapGrace`, flush `PopupWindow` `WS_EX_TOOLWINDOW` via
  `SWP_FRAMECHANGED`, and add a 15 s startup budget plus a bounded crash-only
  watchdog in `RightStripService` (clean exit code 0 stays off).
- **2026-12-30 flicker hotfix.** The tray can oscillate its left edge by one icon
  slot while notification icons animate. `GapMonitor` now treats an anchor-only
  change as a re-measure, not a surface loss: the last valid gap survives until
  the worker returns. The host keeps the same top-level form for up to 3 s of
  transient probe loss instead of disposing it, and the form holds any rightward
  anchor move for 30 s (while adopting leftward expansion immediately). This
  prevents the strip window from disappearing/reappearing every time the tray
  nudges left or right.
- **2026-12-30 overflow/hover fix.** Clicking the hidden-icons chevron opens
  `TopLevelWindowForOverflowXamlIsland`; its shell bounds can look full-screen
  and its UIA descendants include `Overflow` controls. Treat that flyout as a
  shell popup, skip Overflow UIA peers, and publish a conservative leftward
  geometry immediately so the strip never covers the chevron. Hovering a pill
  opens its group grid immediately using the configured HoverOpen delay (10 ms
  here); the 500 ms dwell was removed. A hover-opened grid keeps a 750 ms
  crossing grace. The popup window is created with `WS_EX_TOOLWINDOW` (and
  without `WS_EX_APPWINDOW`), so showing it no longer creates a transient
  AppGroup button on the taskbar's left side. The AppGroup system-tray icon
  stays enabled (`ShowSystemTrayIcon=true`).
- **Architecture and measurement.** The independent no-activate topmost popup stays
  (`WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`). A separate
  `RightGravityStrip.exe --uia-worker` MTA process performs UI Automation scans, so a
  blocked provider cannot block the WinForms UI. The helper binds bar/tray HWNDs,
  Explorer PID, rectangle, anchor and DPI; a result is usable only while its sampled
  surface still matches and its age is within 1500 ms. Probe deadline is 1200 ms with
  single-flight, adaptive renewal and backoff. The old v2.1.6 in-process pending task
  is gone.
- **Z-order.** The 200 ms health timer no longer unconditionally raises the strip
  five times per second. WinEvent hints (foreground and Explorer location/order
  changes) mark work dirty; the form checks whether its rectangle is clear at three
  sample points and only raises when needed. Menus or unrelated windows cause the
  strip to yield rather than fight them.
- **Focus and routing.** The helper marks its form and menus with the
  `AppGroup.RightStrip.v1` window property. `HoverOpen` checks the actual hit window
  and its ancestor chain before running UIA. The host recognizes owned marked
  senders, keeps strip opens on the group-grid path (no forced foreground, no
  automatic direct-folder launch and no automatic pinned-icon grayscale writes),
  and rejects stale hover or duplicate follow-up opens.
- **Drag and click.** Dragging uses a preview/cancel/commit state machine. The item
  follows the pointer inside the strip, the insertion slot is outlined, and the
  order is published only after a valid release and a successful durable write.
  Outside release, lost capture, foreground change, Escape, a second button, mode
  change, reload or disposal cancels.
- **Lifecycle.** `RightStripService` serializes starts/stops, launches the helper
  with per-session Ready/Stop named events, waits for readiness (15 s budget),
  and runs a bounded crash-only watchdog that leaves clean manual exits stopped.
  Stop is graceful first with a bounded owned-child fallback. Only the helper this
  host started is terminated.
- **Data.** Group and order files are compared by bytes, not mtime alone. The order
  file is validated before publication and written through a new adjacent file and
  replace/move. Invalid names, reserved device names, malformed UTF-16 and ambiguous
  case-insensitive duplicates are rejected. Icon cache tracks file metadata
  independently.
- **DPI, theme and text.** Inset sizes scale with DPI, signed multi-monitor
  coordinates are clamped within the selected work area, bottom-taskbar anchors win
  over an unrelated top inset, high-contrast colors are honored, and labels are
  drawn with `TextRenderer` using ellipsis.
- **Pins.** No automatic unpin, migration or restoration is performed. Existing
  group pins remain; the optional `PinRecovery/pin_backup.py` utility in the R20
  review package is a developer inventory/backup tool only. R5 remains open.

## Build and checks

Only the optional helper targets .NET Framework 4.7.2 x64. AppGroup remains a
self-contained .NET 8 x64 app. From the source root on Windows use a fresh output
directory:

```powershell
dotnet build upstream\RightGravityStrip\RightGravityStrip.csproj -c Release -p:Platform=x64 -o .\strip-out
if ($LASTEXITCODE -ne 0) { throw 'Strip build failed' }
& .\strip-out\RightGravityStrip.exe --test-logic
if ($LASTEXITCODE -ne 0) { throw 'Strip logic test failed' }
```

Package `RightGravityStrip.exe` and `RightGravityStrip.exe.config` together in
`native/rightstrip/`. Run the contract check on any platform:

```powershell
python tests\strip\verify_strip.py
```

The helper's read-only diagnostics:

- `--test-logic` checks message layout, ordering, width/collapse boundaries and
  gesture decisions without touching the shell.
- `--self-test` prints `CANDIDATE stage=probe ...` or
  `HIDDEN stage=preflight|probe reason=...`; it creates no strip and moves no
  pointer. A preflight `fullscreen` result is expected whenever a fullscreen window
  owns the foreground.
- The R20 Windows probe can run `--samples 20 --interval 1 --worker-smoke
  --require-visible` against a matching live helper for strict visibility checks.

## Verified on the user machine (v2.1.7, 125% DPI, build 26300)

- Full build passed: 493 portable entries, installer, checksums, helper logic and
  contract checks. Helper is x64 PE.
- After installing v2.1.7 and launching normally: two helper processes
  (`--owner ... normal` and `--uia-worker <pid>`), no safe mode, strip window visible
  at physical rect `(1370,1145)-(1555,1195)` with `0x08010088` extended style and
  marker value `1`, above `Shell_TrayWnd` in enumeration order.
- Independent read-only probe: 20/20 samples `CANDIDATE reason=ok` and 20/20
  `full-match`, zero hidden/errors; p95 helper probe time 222 ms on this run (wall p95 297 ms).

## Outstanding manual acceptance

The following remain manual or environment-specific and were not automated:
real pointer hover/click timing, drag and outside-release feel, compact chooser,
rapid taskbar clicks while Explorer relayouts, Start/Search/Task View/IME overlap,
F11 and borderless fullscreen, Explorer restart, 100-200% DPI and mixed-DPI
multi-monitor, vertical/secondary/auto-hide taskbars, elevated host, and
read-only/portable-copy edge cases. Keep the feature default-off until those are
checked on a disposable desktop.
