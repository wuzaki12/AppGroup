# Settings and localization in 2.1.2

References below use the files under `upstream/AppGroup/AppGroup/` unless stated otherwise.

## Findings and changes

| Area | Cause and change | Source |
| --- | --- | --- |
| Blank controls | The localization binder looks up the property suffix. Fifteen input controls used bare resource keys, including all four navigation labels and both recovery actions. The seven dictionaries now provide the correct keys. The shorter restore button has a separate label so the tray menu keeps its full caption. | `Loc.Uid.cs:62`, `Languages/en.json:35`, `Languages/en.json:449`, `SettingsPage.xaml:186`, `SettingsPage.xaml:202` |
| Layout | The earlier single horizontal row and 200-DIP text minima could clip translated labels or actions. Navigation wraps with the existing FlowPanel. Navigation, cards and notices share one vertical scroll range. The choice controls and recovery actions have their own row. Each switch, slider, choice and editor points to its localized label for accessibility. | `SettingsPage.xaml:25`, `SettingsPage.xaml:61`, `SettingsPage.xaml:198`, `SettingsPage.xaml:229` |
| Duplicate and overlapping edits | Two handlers were wired in both XAML and C#. Loading again added additional handlers. The constructor binds each control once. A page-wide queue serializes a fresh read, one field edit, persistence and its specific side effect. Only the changed control is disabled while its write is pending. The tray icon and its message window stay on the UI thread. Tray host work and strip launch run off the UI thread. | `SettingsPage.xaml.cs:16`, `SettingsPage.xaml.cs:32`, `SettingsPage.xaml.cs:51`, `SettingsPage.xaml.cs:107`, `SettingsPage.xaml.cs:136` |
| Persistence | The original cached object could change before a failed write and the write error was swallowed. The reader now returns a copy, keeps unknown JSON keys and rejects edits based on unreadable or changed files. Saves use a temporary file beside the destination and replace the old file with one previous version at `settings.json.bak`. A malformed first load keeps both optional services inactive and leaves the file alone. A later read failure keeps the previous working snapshot read-only. | `SettingsHelper.cs:35`, `SettingsHelper.cs:75`, `SettingsHelper.cs:174`, `SettingsHelper.cs:200` |
| Failure feedback | Nonmodal notices cover file errors, startup or helper launch errors, HoverOpen write failures, an oversized compatibility list and no response to a restore request. The strip and startup switches attempt to save the previous setting after an immediate apply failure. A settings save failure also keeps the setup wizard on its last step. | `SettingsPage.xaml.cs:136`, `SettingsPage.xaml.cs:194`, `SettingsPage.xaml.cs:208`, `SettingsPage.xaml.cs:245`, `SetupWindow.cs:230`, `AboutPage.xaml.cs:41` |
| HoverOpen | The extension manager commits typed settings before changing the enable flag or calling Configure. The two extension pages show a write warning and refresh failed edits. Updates to per-group values keep other top-level settings. | `ExtensionManager.cs:752`, `ExtensionManager.cs:872`, `ExtensionManager.cs:907`, `ExtensionManager.cs:1188`, `ExtensionSettingsPage.xaml.cs:213`, `ExtensionsPage.xaml.cs:256` |
| Legacy startup | Migration now adds missing defaults only, backs up a changed HoverOpen file and leaves unrelated tray processes and directories alone. Discovery skips the retired ShowOnTray extension without deleting it. | `MigrationHelper.cs:10`, `ExtensionManager.cs:404` |

## Startup and runtime behavior

Both launch modes await the settings reader before creating services. See `App.xaml.cs:59`, `App.xaml.cs:69`, `App.xaml.cs:84`, `App.xaml.cs:325` and `App.xaml.cs:342`. On a healthy fresh profile, tray minimization and modern compatibility default on and the strip defaults off. Disabling the tray master overrides the saved compatibility preference without erasing it. Standard caption behavior remains when modern support is off. The optional per-EXE list can intentionally override application menus within the stated hot zone. The Restore all action stays available independently of the master toggle and tray icon visibility.

The main settings writer serializes operations inside one process. A file timestamp and length check guards against stale edits from another process. An external writer that preserves both values or races the final rename can still evade that check. Only the immediately previous main settings file is retained. Restore a verified backup while all instances are closed. Keep a separate copy of the current file first. The source does not automatically replace a malformed file or promise a transaction across Windows, the filesystem and sidecar processes.

## Verification

Run from the source root.

```text
python3 tests/settings/check.py
python3 upstream/AppGroup/tools/check_languages.py upstream/AppGroup/AppGroup/Languages
dotnet run --project tests/settings/SettingsProbe.csproj -c Release
```

The first two commands passed on Linux. The structural checker resolved 61 distinct XAML property keys and 23 runtime keys, verified all seven locale dictionaries, checked placeholder parity, and inspected the bindings and both startup paths. The existing validator found 462 of 462 messages in each locale.

The .NET 8 probe is supplied for an SDK-equipped machine. It links the real settings reader, migration and localization classes, overrides only the data path, and opts out of registry synchronization. It uses and removes a private temporary directory. It checks all eight combinations of the three new switches, defaults, malformed and stale input, backups, non-ASCII data, migration, parallel reads, embedded English and six external language files. The Linux session had no .NET SDK. This probe and WinUI compilation remain unexecuted.

## Pending Windows checks

Use a disposable Windows profile with no running AppGroup or tray helpers, a separate short ASCII installation and disposable data. A normal app launch can synchronize the profile's startup entry.

- At 100%, 125%, 150%, 175% and 200%, check restored and maximized windows in all seven languages. Verify tab wrapping, vertical reach, accessible control labels, list expansion, clear action labels, and navigation away and back.
- Check the eight switch combinations under normal and silent launch. Compare persisted values and actual host, watcher and strip state. Test immediate disable and re-enable, including changes in quick succession.
- Check unavailable helpers, a read-only folder, malformed JSON, an overlong compatibility list and an unavailable tray service. Verify failures are visible, unrelated settings remain intact, and a failed restore never reports complete recovery.
- A successful restore response confirms at least one helper answered. Verify every hidden test window separately. A successful launch only means the strip process started. Its visibility depends on taskbar geometry and a supported shell.
