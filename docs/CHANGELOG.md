# AppGroup Fusion 2.1.7

Right-side group strip engineering rework (external review R20) plus Windows
verification.

- **2027-01-01 hotfix — Explorer/Notepad caption flicker.** The U-04-R2 caption
  probe called UIA `ElementFromPoint` at all three caption-button points every
  1.2 s even while the foreground window was unchanged, repeatedly putting
  XAML title-bar buttons into their hover state. Probe once per foreground
  window/geometry change (with at most three short startup retries), then keep
  the shared hit-test cache fresh with a timestamp-only heartbeat that never
  calls UIA again. Right-click interception and the 3 s reader validation are
  unchanged.
- **2026-12-31 R22 fix — arrow click blink.** Clicking the tray overflow arrow
  makes Explorer raise `Shell_TrayWnd` above the topmost strip, leaving the
  three group pills covered for up to one 200 ms health tick. Re-assert the
  strip's topmost z-order immediately from Explorer foreground/reorder
  WinEvents (`ShellEvents.Activity` → `QueueZRepair` → `RepairZOrder`) and
  re-check every 16 ms for 480 ms so an Explorer raise that completes just
  after the event is also caught, only when the taskbar itself is the sole
  occluder; also bypass the 800 ms z-repair throttle when the taskbar is
  above. Unrelated occluders and the overflow flyout still follow the normal
  yield policy. The repair burst is armed only by Explorer foreground/reorder
  events, never by AppGroup popup or other app foreground changes, so hover
  reveal and its animations are not disturbed.
- **Deployment note.** Never force-kill `AppGroup.exe` for an update: it leaves
  `config/Extension/.running`, so the next launch starts in extension safe mode
  and disables HoverOpen (hover-to-open). Update the helper while AppGroup is
  running (rename/copy the helper exe and let the bounded watchdog relaunch it)
  or exit AppGroup from its tray menu first.
- **2026-12-31 R21 fix — startup, focus toggle and tray health.** Exempt Explorer
  desktop `WorkerW`, secondary taskbars and DWM-cloaked foreground windows from
  full-screen blocking, scope `QUNS_BUSY` to actual primary-monitor full-screen
  processes, and recognize live XAML taskbar peers (`ExperienceToggleButton` /
  `SearchBoxButton`) so boot on a clean unpinned taskbar and toggling or
  minimizing `AppGroup` no longer hide and restore the strip. Preserve scan age
  across leftward `Rebase`, rebase `SameLayout` scan completions across 1-icon
  tray oscillation, keep `_gapGrace` clear of expanding tray bounds, keep strip
  clicks reachable during oscillation, flush `WS_EX_TOOLWINDOW` with
  `SWP_FRAMECHANGED`, raise `RightStripService` readiness to 15 s with a bounded
  crash-only watchdog (respecting clean user Exit code 0), and route elevated
  `TrayMinimizeService` health pings to `_H64`/`_H32`.
- **2026-12-30 hotfix — strip flicker.** Explorer alternates the tray's left edge
  by one icon slot when a notification icon animates; the old monitor cleared
  its cached gap and disposed/recreated the strip window on every shift. Keep
  the last valid measurement through anchor-only changes, keep the same window
  through a three-second transient gap loss, and hold rightward moves for 30 s
  while following leftward tray expansion immediately.
- **2026-12-30 hotfix — overflow and hover.** The hidden-icons overflow flyout
  can report full-screen shell bounds and an Overflow UIA name; ignore both and
  skip Overflow UIA obstacles so clicking the chevron no longer drops the strip.
  Leftward tray expansion now uses a conservative immediate geometry so the
  strip cannot cover the chevron while re-measuring. Right-strip hover opens its
  group grid immediately again (the forced 500 ms dwell is gone; the configured
  10 ms HoverOpen delay applies) and keeps a 750 ms crossing grace. The group
  popup window is marked `WS_EX_TOOLWINDOW`, so showing it no longer adds a
  transient AppGroup button on the left side of the taskbar. The AppGroup
  system-tray icon stays enabled.
- **Reliable measurement.** UIA scans run in a reusable windowless MTA helper
  process with a 1200 ms deadline, 1500 ms validity, single-flight and backoff.
  Geometry binds bar, tray, Explorer PID, bounds, anchor and DPI.
- **Smarter z-order.** Event hints plus sampled hit checks replace unconditional
  200 ms topmost writes; the strip yields to menus and unrelated windows.
- **One hover owner.** The strip and menus carry the `AppGroup.RightStrip.v1`
  property; HoverOpen short-circuits before UIA. Strip opens use the group grid
  without forced foreground, direct-folder launch or automatic pin-icon writes.
- **Drag preview.** Drag state previews insertion, commits only on valid release
  and successful order persistence, and cancels on capture loss/foreground change.
- **Lifecycle and data.** Serialized helper transitions with per-session Ready/Stop
  events; byte-verified config/order reads; validated order writes; icon metadata
  refresh; scaled insets and high-contrast colors.
- **Limits unchanged.** No native taskbar partition or reserved gap. Existing
  left-side pins are not automatically unpinned or restored (R5 remains open).
  The option stays off by default and the helper remains a separate x64 process.

## 2.1.6

Right-gravity strip topmost z-order fix.

- **Keep above the taskbar.** `Shell_TrayWnd` is also a topmost window, and Explorer raises it whenever the taskbar/tray is clicked. The strip previously called `SetWindowPos(HWND_TOPMOST)` only once, so it could slip behind the taskbar and appear intermittently or disappear. The 200 ms placement tick now re-asserts topmost z-order with `SWP_NOACTIVATE` while keeping the same measured gap rectangles.

## 2.1.5

Right-gravity strip visibility fix.

- **Visible overlay.** The strip is no longer reparented as a child window under `Shell_TrayWnd`; on Windows 11 that handle reported visible yet stayed covered by the taskbar's XAML composition bridge. It is now a borderless topmost `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` popup positioned over the same right-side gap left of the system tray. Hover, click, drag reorder, collapse, full-screen hiding and Explorer-restart cleanup are unchanged.

## 2.1.4

Tray dedup fix for the title-bar right-click minimize-to-tray feature. The bundled HoverOpen extension retains version 2.1.3.

- **One tray icon per app.** A hidden window no longer gets a second host icon when the application already has a native tray icon, including multi-process apps such as Steam (`steamwebhelper.exe` window + `steam.exe` tray icon). Detection now follows same-install-tree related processes, prioritizes tray-like window classes, scans common plus wider UID ranges within a bounded 160 ms budget, and no longer skips browsers unconditionally.
- **Multiple windows of one app.** Additional hidden windows of the same PID share the existing host icon; clicking it restores all hidden windows of that app. When the icon's owner window is restored first, the single icon is handed to the remaining hidden window.
- **Shadow stability.** Shadow records are not promoted to a duplicate icon on Explorer restart or while either AppGroup's tray menu or the application's own live tray icon still exists.

See Tray.md, Popup.md, Strip.md and Settings.md for trade-offs and outstanding tests.

## 2.1.2

Windows validation candidate based on the supplied 2.1.1 tree. The bundled HoverOpen extension retains version 2.1.3. Historical decisions remain in DECISIONS_AND_PROGRESS.md.

- **Tray.** Validate published caption snapshots before using them. Use a live icon check and retain recovery records while a restore is pending. Query all four host types with bounded waits. Remove the global post-message hook. Limit restart attempts and make the hidden-window menu an actual submenu.
- **Groups.** Bind each group's layout before loading items. Validate drag identity and membership, preserve metadata, stage generated artwork and queue popup shortcut updates. Keep the generated name tile and custom icon choices.
- **Response.** Capture the hover policy on entry. Move both window slides to the dispatcher, invalidate late work and verify pointer departure for non-activating hover opens. Warm the cache independently of the displayed group. Add opt-in per-session CSV timing.
- **Strip.** Keep this experiment disabled by default. Link clicks and eligible hovers to the real popup and hide on uncertain geometry. Use the installed desktop framework for the optional helper.
- **Settings.** Wrap the four sections and improve keyboard and scrolling access. Serialize edits, retain unknown keys, save before applying changes and surface failures. Fill resource keys across seven locales.
- **Distribution.** Add portable checks, isolated .NET probes, a Windows build driver and source and output checksums. Keep data outside release payloads. Avoid image-wide process termination during upgrades. Remove a stray failed historical build log from the source snapshot.

See Tray.md, Popup.md, Strip.md and Settings.md for trade-offs and outstanding tests.
