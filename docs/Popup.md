# Popup identity, response and measurement

## Which request owns the popup

The root gate discards superseded waiters. A new request waits for an in-progress close and abandons opening if cleanup has still not finished. The group name and icon are reset together. The activation path defers to the explicit load. Startup warms the bank using a local group snapshot. It no longer sets a visible group's filter or replaces the active groups. Group sort, columns and labels are selected before the rows bind.

A hover with the HoverOpen source and an effective delay from 0 through 30 ms skips the window entrance, content entrance and both window exits. This decision survives changes to settings while the popup is open. Clicks and hotkeys retain their normal policies. Taskbar slides now run on the dispatcher. A generation check cancels older window moves and prevents a worker waiting for the UI while holding a lock. A non-activating hover popup observes pointer departure at 125 ms intervals. Two successive outside observations allow a short crossing from the icon. Focus inside the chain or a child focus timer takes over dismissal. Test slow movement and multiple monitors at high DPI.

## Data and image changes

A drag from the active grid supplies the group ID, name and exact item paths. The writer rejects changed membership, duplicates and alphabetical groups. Reordering deep-copies the actual item objects. A temporary sibling and a .bak copy protect the previous group JSON when replacing an existing file. The home view also checks IDs and membership. A generated grid is drawn to new files. Its owner, content and order are checked again before replacing matching managed artwork. PNG and ICO are separate moves. An I/O failure can leave the pair out of sync. Popup shortcut jobs run in order, while external changes and editor operations can still race them.

Renaming saves the group before updating the matching taskbar link. An old group folder without detected JSON references may move to `GroupBackups/<unique-id>/<old-name>` in the active data directory. This check cannot find all external references. Keep independent copies of pins, external shortcuts, group artwork and settings. Test renames on copies. A rollback may need the folder and links as well as the previous JSON.

A single background STA resolves shortcut data with explicit COM cleanup. The metadata cache checks length and write time. The decoded icon bank checks file stamps and uses two generations. A concurrent invalidation prevents a late load from repopulating the bank. Equal timestamps and lengths are an imperfect detector for external edits. A shell provider may still block the worker. Two independent 100 ms waits cover metadata and path probes. Slow providers can temporarily leave basic names or launch paths in place of richer folder or subgroup behavior. Only unresolved items in the first two rows gate content reveal, with an 80 ms fallback to placeholders. These waits do not bound total launch time.

## Passive timing protocol

No session data from a running candidate was available. There are no measured popup percentiles in this handoff.

1. In a disposable Windows session reserved for an approved integration run, set the process environment variable `APPGROUP_PERF_LOG=1` before AppGroup initializes. Keep naturally occurring sessions separate. Do not target a running personal instance. No script here moves the cursor or opens a live popup.
2. Record the build, group size, DPI, delay, animation choices and cold or warm startup separately. Use matched sessions for comparisons. Include delay values 0, 30 and 40 ms, clicks, rapid group changes and both cache states. Keep a count of attempts, canceled opens and visible failures.
3. After the run, read one completed file from `%TEMP%\appgroup_perf_<guid>.csv` at a time. From the source root, supply the actual file path to the parser.

```powershell
py -3.12 tools\summarize_perf.py $SessionCsv
```

The logger uses a monotonic clock. Total time starts before waiting on the open gate and ends after both the show call and the content reveal decision. That excludes pointer detection, dwell, compositor presentation and animation completion. A canceled or failed open may have no row. The parser groups rows by source, switch and synchronous hit coverage, reports sample size, nearest-rank p50 and p95 and counts expired icon waits. A warm row means all items hit synchronously. A miss may involve just one item. The CSV intentionally omits paths and group names. The optional write itself may affect subsequent requests. Disable the variable for ordinary use.

The parser test uses synthetic rows only. The .NET probe links the production policy, ordering and timing files and can inspect a published assembly without running it. Neither probe establishes desktop latency.
