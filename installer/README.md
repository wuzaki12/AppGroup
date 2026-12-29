# AppGroup Fusion 2.1.7 installation notes

This release includes the R20 right-side group-strip rework and was built and installed on Windows x64 for validation. Keep a known-good backup before upgrading. Use a disposable Windows profile or VM for manual acceptance. The application and both host and hook pairs form one versioned set. Mixing old and new components can leave recovery unavailable.

## Before changing an installation

1. Use Restore all and check that each hidden window is visible, including elevated and 32-bit windows. A successful reply from one helper does not establish that every window returned.
2. Exit AppGroup normally and wait for all associated helpers to finish. If a process is still recovering windows, resolve that first. Both installer paths are intended to stop the upgrade when a target process is still active or its path cannot be checked.
3. Keep an independent copy of the previous installation, the entire active data directory and any desktop and taskbar shortcuts. The portable default is the config directory beside AppGroup.exe. Also check the alternate local application data directory if portable mode is disabled. Preserve the original absolute path when restoring pins.
4. Verify the candidate hashes against the build record. Use a new folder for the first test. A running copy in the same desktop session may receive commands intended for the test copy.

## Distribution options

The source build entry point is `tools/build_windows.py` at the source root. It produces the following outputs under the selected stage's dist directory on a successful Windows build.

- `AppGroup-Fusion-2.1.7-win-x64.zip` contains the portable folder. Extract the entire folder to a writable location. The optional strip needs .NET Framework 4.7.2 or later and the adjacent executable configuration file.
- `AppGroup-Setup-v2.1.7-x64.exe` is the Inno Setup installer. During an upgrade it tries to park old hooks with a .old suffix, then remove them on success or restore missing hooks on failure. Inspect the setup log if a locked DLL or a previous backup prevents completion. Resolve any previous backup before retrying. Do not delete a file still in use.
- `Install-AppGroupFusion.ps1` is a separate per-user option. From a freshly extracted portable folder, use the following command in PowerShell to install without launching the app. Keep the source outside the target. Use the matching uninstaller for the method selected.

```powershell
.\Install-AppGroupFusion.ps1 -SourceDir $PWD.Path -Silent
```

The script defaults to `%LOCALAPPDATA%\Programs\AppGroupFusion`. The optional `-DesktopShortcut` creates a launcher. The separate `-ElevatedTrayHost` option requests an elevated logon task for the 64-bit helper and requires authorization. An existing task pointing elsewhere is retained. The default install does not request this task. A helper needs a live controller. Re-enabling after shutdown may require restarting the authorized elevated helper.

PowerShell uninstall uses its own file list and preserves config. Older installations without the list need their original uninstall procedure. File copying is not transactional. After a failed installation, keep the log, stop using the mixed directory and restore the complete previous version and its matching saved data with all instances closed. Keep a separate copy of any recent edits first.

## Source and licenses

Keep the licenses directory, including the corresponding RBTray source ZIP, with a binary distribution. AppGroup uses MIT. The RBTray fork uses GPL-2.0-or-later. The source handoff includes the full fork and both notices.
