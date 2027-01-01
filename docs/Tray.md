# Tray recovery and caption review

This is a Windows validation candidate. The Windows binaries, UI Automation providers, shell and real application matrix have not been exercised in this environment. All line numbers below refer to the revised source. Managed files are in `upstream/AppGroup/AppGroup`, native files in `upstream/rbtray`.

## A1 and A3. Choosing a target

| Path | Change and trade-off | Source |
| --- | --- | --- |
| Native title bar | The minimize, maximize or restore and close buttons still use native hit codes. Shift plus the native caption remains available with modern compatibility off. Ctrl and Alt combinations pass through. A known elevated target needs a matching elevated host. | `RBHook.cpp:120,244-341`, `TrayMinimizeService.cs:32` |
| Plain client right-click | The prior prefix match admitted labels such as Close tab. The probe now requires exact labels or automation IDs for two distinct roles, a button control, target PID, matching root under each sample and a rectangle containing the point. The app checks foreground, geometry and DPI again before publishing. The reader checks foreground and rectangle containment. | `CaptionButtonWatcher.cs:59-200`, `RBHook.cpp:138` |
| Deliberate fallback | Modern mode retains Shift in the top 40 DIP and the optional executable list in the top-right 138 by 34 DIP. Both can overlap application content by design. Leave the list empty for browsers and chat clients unless expressly needed. Saving replaces the file via a temporary sibling and rejects payloads larger than the native 8191-byte UTF-8 capacity. | `RBHook.cpp:162-242,293-336`, `TrayMinimizeService.cs:77` |

Single-button custom windows and unrecognized languages may miss automatic detection. A web application could still expose two matching buttons in the same area. No universal coverage claim is warranted. The worker runs on an MTA thread, but the UIA probe runs only when the foreground window, its rectangle or its DPI changes (with at most three short retries for a newly opened window). It never re-probes on a timer while the window stays unchanged; a timestamp-only heartbeat refreshes the shared cache so the 3 s reader validation still passes without touching the target application. This avoids the 1.2 s title-bar hover flicker reported on Explorer and Notepad. The probe avoids introducing synchronous non-client hit tests into other applications. It recycles its COM client after a minute, and a canceled worker cannot publish or clear a newer snapshot. A stuck provider can delay a later re-enable, with at most one worker in flight. No real-world CPU or latency measurement is available.

## A2. Caption publication

A read-modify-write against a read-only view could fault inside another process. The DLL now reads from a read-only mapping, treats a missing mapping as disabled and validates a local snapshot. The writer serializes changes and publishes odd and even sequence values around the payload with memory barriers. The reader rejects a changed, zero or odd sequence, an old schema, stale or future time, another HWND, an invalid count and points outside the half-open rectangles. A sample older than 1200 ms when probing completes is discarded. Reader expiry remains 3000 ms.

| Offset in bytes | Field |
| --- | --- |
| 0, 4 | Flags and schema version 2 |
| 8, 16 | 64-bit HWND and monotonic sample timestamp |
| 24, 28 | Count and 32-bit sequence |
| 32 through 95 | Four signed rectangles, 16 bytes each |
| 96 | Controller PID outside the caption record in the existing 256-byte mapping |

See `TrayPolicy.h:7-35`, `RBHook.cpp:70-78,138-160` and `TrayMinimizeService.cs:103-182`. Upgrade the app, hosts and DLLs together. Do not combine old and new pipe transports or cache versions. A same-user mapping is not an authenticated channel. The app uses the platform default descriptor if it creates the mapping first.

## A4 and A5. Recovery

- A registry entry can outlive its icon. The host now relies on a live shell probe and checks that AppGroup's own recovery icon exists before allowing a shadow entry. New probe attempts stop after a 50 ms budget, though the time spent inside an individual shell call is outside this budget. GUID-only or unusual icon IDs may yield an extra icon. If the recovery menu disappears, a shadow is promoted to a host icon or a restore is requested. See `RBTray.cpp:149,239-294,369-457`.
- The host establishes a recovery route before posting an asynchronous hide. It validates PID and HWND before restore, retains the record until visibility or destruction is observed and requests an ordered show if a pending hide stalls. The one-second host timer updates cached titles, detects external restores and checks the controller's lifetime. Explorer restart triggers icon recreation. An unavailable shell falls back to restoring the affected window. See `RBTray.cpp:318-458,505-602`.
- The UI issues the four bitness and integrity queries concurrently. Each server handles its own records. The old nested restore broadcasts are gone. The IPC server uses one local message pipe per host, current-user access, a matching session check, 500 ms read and write timeouts and a bounded reply grace period. LIST has a 256 KiB cap per host. The managed client requests the compatible access mask, cancels writes and reads and consumes a whole message. Restore success means an acknowledged request. The aggregate result only reports whether any host answered successfully. Reopen the menu to confirm actual visibility. See `RBTray.cpp:95-126,614-760` and `TrayMinimizeService.cs:279-377`.

A hung target may keep a disabled host alive for recovery with its hooks removed. The design does not persist hidden HWNDs across an abrupt native host crash. A crash, unsupported app or simultaneous reuse of a handle by the same process still requires Windows testing. A failed or late response can omit that host from one menu. Restore all remains available independently.

## A6 and A7. Lifecycle and menu

- A master disable publishes zero, cancels the UIA worker, disposes the watchdog and requests host exit. A host also checks its controller handle and enabled state, removes the hook and hotkey before waiting for restoration, and retries pending restores. A session-local singleton guards each bitness and integrity combination. Running the exit switch with no host no longer launches one. The x86 loader's function-pointer convention now matches the DLL. The global post-message hook has been removed. See `RBTray.cpp:62,505-602,779-875` and `RBHook.cpp:342`.
- Each standard host gets health checks, retry intervals of 2, 5 and 15 seconds and no more than three launch attempts in a rolling minute. A still-running owned process is not relaunched on a missed ping. Diagnostics rotate in `config/tray-health.log` or the active data directory. A separately scheduled elevated host can wait up to 30 seconds for the controller before exiting without enabling hooks. The standard watchdog does not elevate processes or register tasks. A late app launch or disable and re-enable may require the authorized elevated helper to be restarted. See `TrayMinimizeService.cs:184-275`.
- The old submenu was attached as a regular item without the popup flag. The revised menu attaches a real submenu, escapes ampersands, avoids splitting a surrogate pair and includes the PID in single-window restores. Menu lookup runs off the UI thread with a 100 ms collection target and a 120 ms fallback, subject to thread scheduling. Localized labels are read at build time. A tracked menu owns its children until dismissal. See `SystemTrayManager.cs:185-214,250-270,312-359`. The native helper's own legacy context menu remains in English.

## Verification

Run from the source root on a system with a C++14 compiler and Python 3.

```sh
g++ -std=c++14 -Wall -Wextra -pedantic -Werror tests/tray/PolicyTests.cpp -o ../tray-policy-test
../tray-policy-test
python3 tests/tray/check_tray.py
```

Both passed here. The C++ test exercises production policy code and layout on Linux x64. Python checks consistency of source declarations and ordering. Neither exercises the Windows ABI, actual hooks or hidden windows.

The following Windows-only .NET 8 probe is supplied and was not run here. It uses an anonymous memory view, the real managed writer, exact caption labels and a uniquely named local message pipe. It checks canceled publication, a large UTF-8 reply and a stalled peer. It does not launch AppGroup or interact with installed hosts.

```powershell
dotnet run --project tests/tray/TrayProbe.csproj -c Release
```

Before release, use an isolated Windows session with no existing AppGroup or RBTray instances. Verify both native builds and four host combinations where authorized, failed or partial replies, shadow entries, changed titles, restart of Explorer, loss of the main tray icon, disabled startup, repeated toggles, stalled applications and recovery on shutdown. Edge, Explorer, an ordinary Win32 dialog and at least one Electron or chat application remain open acceptance items. No actual cursor movement, screenshots or automated desktop input are required by the supplied tests.
