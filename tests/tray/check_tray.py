"""Source consistency checks. No live UI, IPC, hooks or processes."""
import re
from pathlib import Path

root = Path(__file__).resolve().parents[2] / "upstream"
app = root / "AppGroup" / "AppGroup"
svc = (app / "TrayMinimizeService.cs").read_text(encoding="utf-8-sig")
watcher = (app / "CaptionButtonWatcher.cs").read_text(encoding="utf-8-sig")
menu = (app / "SystemTrayManager.cs").read_text(encoding="utf-8-sig")
hook = (root / "rbtray" / "RBHook.cpp").read_text()
host = (root / "rbtray" / "RBTray.cpp").read_text()
native = (root / "rbtray" / "RBTray.h").read_text()

flags = {"Enabled": "ENABLED", "MinButton": "MIN_BTN", "MaxButton": "MAX_BTN",
         "CloseButton": "CLOSE_BTN", "ShiftCaption": "SHIFT_CAPTION",
         "SmartDedup": "SMART_DEDUP", "ShiftTopClient": "SHIFT_TOP_CLIENT",
         "CompatList": "COMPAT_LIST", "UiaCaption": "UIA_CAPTION"}
for cs, cpp in flags.items():
    managed = re.search(r"Flag" + cs + r" = (0x[0-9A-Fa-f]+)", svc)
    native_flag = re.search(r"HOOK_FLAG_" + cpp + r" +(0x[0-9A-Fa-f]+)", native)
    assert managed and native_flag and int(managed[1], 16) == int(native_flag[1], 16)
assert "ModernCompatFlags = FlagShiftTopClient | FlagCompatList | FlagUiaCaption" in svc
assert "DefaultFlags & ~ModernCompatFlags" in svc
print("PASS managed/native flags and modern compatibility mask")

assert "AppGroupTrayHookFlags2_S" in svc and "AppGroupTrayHookFlags2_S" in native
assert "InterlockedCompareExchange(" not in hook and "FILE_MAP_READ" in hook
assert "WH_CALLWNDPROCRET" not in hook
assert "WindowFromPoint(point)" in watcher and "roles.Count < 2" in watcher
assert "StartsWith(" not in watcher and "ct.IsCancellationRequested" in watcher
assert "now - lastProbe >= 1200" not in watcher and watcher.count("Probe(uia, hwnd)") == 1
assert "TouchCaptionRects(hwnd, ct)" in watcher and "public static void TouchCaptionRects" in svc
assert "_captionHwnd != hwnd" in svc
assert "token.IsCancellationRequested" in svc and "_view.Write(4, 2)" in svc
publication = svc.split("private static void WriteCaptionCache", 1)[1]
cursor = 0
for op in ["_view.Write(28, _sequence - 1u)", "Thread.MemoryBarrier()", "_view.Write(24, 0)",
           "32 + i * 16", "_view.Write(8,", "_view.Write(16,", "_view.Write(24, n)",
           "Thread.MemoryBarrier()", "_view.Write(28, _sequence)"]:
    cursor = publication.index(op, cursor) + len(op)
print("PASS two-phase publication order, read-only mapping, caption filters")

for suffix in ("M64", "H64", "M32", "H32"):
    assert f"AppGroupTrayIPC_{{SessionId}}_{suffix}" in svc
    assert f"AppGroupTrayIPC_%lu_{suffix}" in host
assert "GetNamedPipeClientSessionId" in host and "PIPE_REJECT_REMOTE_CLIENTS" in host
assert "FlushFileBuffers(" not in host and "RegistryHasNotifyIconForExe(" not in host
assert "PIPE_TYPE_MESSAGE" in host and "PipeTransmissionMode.Message" in svc
assert "if (shouldExit) {" in host and host.index("if (shouldExit) {") < host.index("    CreateSharedFlags();")
assert "MF_POPUP = 0x0010" in menu and "AppendMenuPtr(_hMenu, MF_POPUP, sub," in menu
assert 'Replace("&", "&&")' in menu and "target.Hwnd, target.Pid" in menu
assert "Task.Delay(120)" in menu and "NativeMethods.DestroyMenu(sub)" in menu
assert "RightStripService" not in svc
assert "_view.Write(96, Environment.ProcessId)" in svc and "_pFlags + 24" in host
assert "WaitForSingleObject(g_controller, 0)" in host and "CancelIoEx(pipe, &op)" in host
assert "g_unregisterHook && !g_hookPaused" in host and "ReconcileTray(false)" in host
assert "1 => 2000, 2 => 5000, _ => 15000" in svc and "_starts.Count >= 3" in svc
assert "IsCurrentProcessElevated()" in svc and "IsElevated ? PipeNameH64 : PipeNameM64" in svc
assert "IsElevated ? PipeNameH32 : PipeNameM32" in svc and "0x00003000" in svc
print("PASS host names, local IPC, menu attachment, escaping, identity and lifetime guards")
assert "IsBrowserProcess" not in host and "GetTickCount64() + 50" not in host
assert "BuildRelatedPids" in host and "IsSameAppTree" in host and "RelatedExecutableStems" in host
assert "HasOwnTrayIconForPid" in host and "RestoreAppWindowsFromTray" in host
assert "if (explorerRestarted) return;" in host and "HasActiveNativeTrayIcon(_items[i].hwnd)" in host
assert 'FindWindowW(L"WinUI3AppGroupTrayWndClass", NULL)' in host
assert 'DefWindowProcW' in (app / "NativeMethods.cs").read_text(encoding="utf-8-sig")
print("PASS cross-process native-icon detection and one-icon-per-app shadow rules")
