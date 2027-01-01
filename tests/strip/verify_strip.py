"""Read-only cross-project contract checks. No Windows runtime or desktop interactions."""
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

snapshot = len(sys.argv)==3 and sys.argv[1]=="--snapshot"
if len(sys.argv)!=1 and not snapshot:
    raise SystemExit("Usage: verify_strip.py [--snapshot PATH_TO_MERGED_07_SOURCE]")
source = Path(sys.argv[2]) if snapshot else Path(__file__).resolve().parents[2] / "upstream"
helper = source / "RightGravityStrip"
app = source / "AppGroup_Integration" if snapshot else source / "AppGroup" / "AppGroup"
if snapshot:
    extension = source / "HoverOpen_Extension"
else:
    refs = [p.attrib["Include"].replace(chr(92),"/") for p in ET.parse(app/"AppGroup.csproj").findall(".//ProjectReference")
            if p.attrib.get("Include","").lower().endswith("hoveropen.extension.csproj")]
    if len(refs) != 1: raise SystemExit("FAIL expected exactly one HoverOpen reference")
    extension = (app / refs[0]).resolve().parent


def read(path):
    return path.read_text(encoding="utf-8-sig")


def check(name, result):
    if not result:
        raise SystemExit(f"FAIL {name}")
    print(f"PASS {name}")


project = ET.parse(helper / "RightGravityStrip.csproj")
manifest = ET.parse(helper / "app.manifest")
config = ET.parse(helper / "App.config")
version = "2.1.6" if snapshot else ET.parse(app / "AppGroup.csproj").findtext(".//ReleaseVersion")
if snapshot: print("SNAPSHOT MODE: host project unavailable. Only incoming 2.1.6 version checked.")
check("strip project and embedded identity match expected version",
      project.findtext(".//Version") == version and
      manifest.find("{*}assemblyIdentity").get("version") == version + ".0")
check("x64 helper and PerMonitorV2 desktop runtime config",
      project.findtext(".//TargetFramework") == "net472" and
      project.findtext(".//PlatformTarget") == "x64" and
      config.find(".//supportedRuntime").get("sku").endswith("v4.7.2") and
      config.find(".//add[@key='DpiAwareness']").get("value") == "PerMonitorV2")
launch = read(app / "App.xaml.cs")
service = read(app / "RightStripService.cs")
program = read(helper / "Program.cs")
form = read(helper / "StripForm.cs")
scan = read(helper / "ScanPolicy.cs")
probe = read(helper / "ProbeClient.cs")
store = read(helper / "StripData.cs")
gesture = read(helper / "Interaction.cs")
events = read(helper / "ShellEvents.cs")
ext = read(extension / "HoverOpenExtension.cs")
all_helper = "\n".join(read(p) for p in helper.glob("*.cs"))
gap = read(helper / "TaskbarGap.cs")
policy = read(helper / "StripPolicy.cs")
popup = read(app / "PopupWindow.xaml.cs")
native = read(app / "NativeMethods.cs")
check("default off, launched with the created popup HWND",
      re.search(r'bool EnableRightGravityStrip\s*{[^}]+}\s*=\s*false', read(app / "SettingsHelper.cs")) and
      launch.index('popupWindow = new PopupWindow(') < launch.index('RightStripService.StartIfEnabled(popupWindow.GetWindowHandle())') and
      "GetCurrentSettings().EnableRightGravityStrip" in service)
check("owner PID and arguments, no name-based termination",
      "GetProcessesByName" not in service and service.count("start.ArgumentList.Add(") == 7 and
      "args.Length != 7" in program and "GetWindowThreadProcessId(_popup" in program and
      "!_owner.HasExited" in program and "AppPaths.BaseDataPath" in service)
check("COPYDATASTRUCT field layout shared by host and helper",
      re.search(r"struct CopyData\s*{\s*public IntPtr Id;\s*public int Size;\s*public IntPtr Data;", program) and
      re.search(r"struct COPYDATASTRUCT\s*{\s*public IntPtr dwData;\s*public int cbData;\s*public IntPtr lpData;", native))
check("click and hover IDs route to the host, with bounded Unicode payload",
      "click ? 100 : 101" in program and "SendMessageTimeout(_popup, 0x004A" in program and
      "AbortIfHung = 0x0002, ErrorOnExit = 0x0020" in program and "AbortIfHung | ErrorOnExit, 120," in program and "Marshal.StringToHGlobalUni(text)" in program and
      "Marshal.FreeHGlobal(message.Data)" in program and "WM_COPYDATA = 0x004A" in native and
      all(f"(IntPtr){value}" in popup for value in (100, 101)) and
      'click ? "pinned" : "HoverOpen"' in popup and 'raw.Split(\'|\')' in popup and
      '"{0}|{1},{2}"' in policy and "name.IndexOf('|') < 0" in policy)
check("no pointer automation or speculative floating fallback; topmost overlay only after placement",
      not any(token in all_helper for token in
              ("SetCursorPos", "mouse_event(", "SendInput(", "_strip.Show(", "Win32.SetParent(")) and
      "WS_EX_TOPMOST" in program and "HWND_TOPMOST" in program and
      all(x in form for x in ("TryAttachToTaskbar", "Win32.SetWindowPos(Handle, new IntPtr(Win32.HWND_TOPMOST)",
          "Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW", "changed ? Win32.SWP_FRAMECHANGED : 0",
          "Win32.IsWindow(bar)", "MayRaise(target", "Win32.MA_NOACTIVATE", "ShowWithoutActivation => true")))
check("placement requires a recent measured app-button boundary",
      all(t in gap + scan for t in ("Win32.IsAutoHideEnabled()", "bounds.Width <= bounds.Height",
          "Taskbar.TaskListButtonAutomationPeer", "if (!_appSeen)", "BlockedReason()", "QUNS_BUSY",
          "Fresh: true, Available: > 0", "MaxAgeMs = 1500", "StripPolicy.Pixels(52, scale)", "gap.Matches(Geometry(")))
check("transient tray oscillation keeps the same strip window",
      "SameLayout" in gap and "LastReason" in gap and "TransientGapLoss" in program and
      "_gapGrace.ElapsedMilliseconds < 3000" in program and "_pendingAnchorSince" in form and
      "_placementAnchor" in form)
check("overflow flyout and instant HoverOpen stay reachable",
      "IsOverflowFlyout" in gap and "TopLevelWindowForOverflowXamlIsland" in gap and
      "Rebase(_last.Available - delta" in gap and "Overflow" in scan and
      "Math.Min(500, Math.Max(0, ms))" in store and "Math.Max(500, HoverDelay)" not in store and
      "stripHover ? 6 : 1" in popup)
check("taskbar click z-order loss is repaired on the shell event, not only the 200 ms tick",
      "Activity?.Invoke()" in events and "ev == Reorder" in events and "fgPid == _pid" in events and
      "_events.Activity = () => _strip?.QueueZRepair()" in program and
      all(x in form for x in ("TaskbarAbove", "QueueZRepair", "RepairZOrder", "z-event-repair",
          "_zBurst", "!Win32.IsWindowVisible(Handle)", "++_zBurstTicks >= 30",
          "SWP_NOACTIVATE | Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_SHOWWINDOW",
          "!TaskbarAbove(target, gap.Bar)")) and
      all(x in program for x in ("SWP_NOMOVE = 0x0002", "SWP_NOSIZE = 0x0001")))
check("group popup is excluded from the taskbar",
      "HideFromTaskbar()" in popup and "WS_EX_TOOLWINDOW" in popup and "WS_EX_TOOLWINDOW" in native and
      "WS_EX_APPWINDOW" in popup and "& ~NativeMethods.WS_EX_APPWINDOW" in popup and
      "SWP_FRAMECHANGED" in popup.split("private void HideFromTaskbar()", 1)[1].split("private void HideFromSwitchers()", 1)[0] and
      popup.index("HideFromTaskbar();") < popup.index("NativeMethods.ShowWindow(this.GetWindowHandle(), NativeMethods.SW_SHOWNOACTIVATE)"))
check("desktop WorkerW, clean XAML taskbar, oscillation age/click and boot watchdog stay resilient",
      "IsShellDesktopOrTray" in gap and '"WorkerW"' in gap and "IsCloaked" in gap and
      "HasForegroundProcessFullscreen" in gap and "Taskbar.ExperienceToggleButtonAutomationPeer" in scan and
      "Rebase(_last.Available - delta, _last.Controls, _last.Age)" in gap and
      "KeepClearOfTray" in form and "KeepClearOfTray" in program and
      "_lastPlaced.Right <= live.Anchor" in form and
      "watch.ElapsedMilliseconds >= 15000" in service and "exitCode == 0" in service)
hover = form.split("private void OpenHovered()", 1)[1].split("private void ShowChooser()", 1)[0]
release = form.split("protected override void OnMouseUp(", 1)[1].split("public void ResetHover()", 1)[0]
check("compact chooser requires explicit click and no drag",
      form.count("ShowChooser();") == 1 and "ShowChooser" not in hover and "if (_collapsedMode ||" in hover and
      "e.Button != MouseButtons.Left" in release and "if (Dragging) return !compact" in gesture and
      "return hit == Start ? ReleaseAction.Open" in gesture and
      release.index("if (action != ReleaseAction.Open) return;") < release.index("if (_collapsedMode) ShowChooser();"))
check("only separate order file persists, validated before publication",
      'Path.Combine(_root, "right_strip_order.json")' in store and
      'File.Replace(temp, _orderPath,' in store and 'File.Move(temp, _orderPath)' in store and
      'FileMode.CreateNew' in store and 'if (!Matches(file, _groups) || !OrderMatches()) return false;' in store and
      not any(x in all_helper for x in ('File.WriteAll', 'File.AppendAll', 'File.Delete(_groupsPath', 'File.Delete(_orderPath')))
check("strip marker, stale routing and no forced foreground on strip path",
      all('AppGroup.RightStrip.v1' in x for x in (ext, service, program)) and
      "Win32.SetPropW" in form and "Win32.RemovePropW" in form and "StripAt(pt)" in ext and
      "ClassifySender" in popup and "if (!isHoverAction && !isStrip)" in popup and
      "SWP_SHOWWINDOW : SWP_NOACTIVATE" in native)
check("startup acknowledgement, stop and process-scoped ownership",
      all(x in program and x in service for x in ("APPGROUP_STRIP_SESSION", "AppGroup.RightStrip.Ready.", "AppGroup.RightStrip.Stop.")) and
      "ready?.Set()" in program and "ready.WaitOne(" in service and "_stop?.WaitOne(0)" in program)
check("UIA worker bounded, distinct, single flight and parent watched",
      "ApartmentState.MTA" in program and "child.StandardInput" in probe and "_child.Kill()" in probe and
      "if (Busy) return false;" in probe and "owner.WaitForExit()" in probe and "ScanPolicy.DeadlineMs" in probe and
      "ScanPolicy.Backoff" in gap and "SetWinEventHook" in events and "UnhookWinEvent" in events)
print("Source contracts only. No compilation, shell probe, popup input or latency measurement.")
