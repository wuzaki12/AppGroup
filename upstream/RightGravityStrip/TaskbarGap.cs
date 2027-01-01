#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace AppGroupRightStrip;

internal sealed class TaskbarGap
{
    public IntPtr Bar { get; private set; }
    public IntPtr Tray { get; private set; }
    public uint Pid { get; private set; }
    public Win32.RECT Bounds { get; private set; }
    public int Anchor { get; private set; }
    public double Scale { get; private set; }
    public int Available { get; private set; }
    public int Controls { get; private set; }
    private readonly Stopwatch _age = Stopwatch.StartNew();
    private long _inheritedAgeMs;
    public long Age => _inheritedAgeMs + _age.ElapsedMilliseconds;
    public bool Fresh => ScanPolicy.Eligible(Age, true, Available);
    public string Key => FormattableString.Invariant($"{Bar.ToInt64()},{Tray.ToInt64()},{Pid},{Bounds.Left},{Bounds.Top},{Bounds.Right},{Bounds.Bottom},{Anchor},{Math.Round(Scale*96)}");

    // Non-blocking identity and geometry checks also run on the placement thread.
    // The worker alone does shell queries and UIA, which can wait on Explorer.
    public static TaskbarGap? Geometry(out string reason)
    {
        reason = "no-taskbar";
        IntPtr bar = Win32.FindWindow("Shell_TrayWnd", null);
        if (bar == IntPtr.Zero || !Win32.IsWindowVisible(bar) ||
            Win32.GetWindowThreadProcessId(bar, out uint pid) == 0 || pid == 0) return null;
        reason = "bar-bounds";
        if (!Win32.GetWindowRect(bar, out var bounds) || bounds.Width <= bounds.Height) return null;
        reason = "dpi";
        uint dpi = Win32.GetDpiForWindow(bar);
        if (dpi < 96 || dpi > 480 || !Win32.PerMonitor()) return null;
        double scale = dpi / 96.0;
        reason = "short-bar";
        if (bounds.Height < StripPolicy.Pixels(28, scale)) return null;
        reason = "tray-bounds";
        IntPtr tray = Win32.FindChildRobust(bar, "TrayNotifyWnd");
        if (tray == IntPtr.Zero || !Win32.IsWindowVisible(tray) || !Win32.GetWindowRect(tray, out var area) ||
            Win32.GetWindowThreadProcessId(tray, out uint trayPid) == 0 || pid != trayPid ||
            area.Left <= bounds.Left || area.Right > bounds.Right || area.Width <= 0 ||
            area.Top >= bounds.Bottom || area.Bottom <= bounds.Top) return null;
        var gap = new TaskbarGap
        {
            Bar = bar, Tray = tray, Pid = pid, Bounds = bounds, Scale = scale,
            Anchor = area.Left - StripPolicy.Pixels(4, scale)
        };
        reason = gap.BlockedReason();
        return reason == "ok" ? gap : null;
    }

    public bool Matches(TaskbarGap? other) => other != null && Bar == other.Bar &&
        Pid == other.Pid && Tray == other.Tray && Bounds.Equals(other.Bounds) &&
        Anchor == other.Anchor && Scale == other.Scale;

    public bool SameLayout(TaskbarGap? other) => other != null && Bar == other.Bar &&
        Pid == other.Pid && Tray == other.Tray && Bounds.Equals(other.Bounds) && Scale == other.Scale;

    public void Rebase(int available, int controls, long inheritedAgeMs = 0)
    {
        Available = Math.Max(0, available);
        Controls = Math.Max(0, controls);
        _inheritedAgeMs = Math.Max(0, inheritedAgeMs);
    }

    internal static bool IsOverflowFlyout(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        if (Win32.GetClassName(hwnd, sb, sb.Capacity) <= 0) return false;
        string cls = sb.ToString();
        return cls.Equals("TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsShellDesktopOrTray(IntPtr hwnd, IntPtr bar, uint barPid)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (hwnd == bar || hwnd == Win32.GetShellWindow() || hwnd == Win32.FindWindow("Progman", null)) return true;
        if (IsOverflowFlyout(hwnd)) return true;
        var sb = new StringBuilder(128);
        if (Win32.GetClassName(hwnd, sb, sb.Capacity) <= 0) return false;
        string cls = sb.ToString();
        bool sameExplorer = barPid != 0 && Win32.GetWindowThreadProcessId(hwnd, out uint pid) != 0 && pid == barPid;
        if (cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
        {
            if (sameExplorer) return true;
            return Win32.FindChildRobust(hwnd, "SHELLDLL_DefView") != IntPtr.Zero &&
                Win32.GetWindowThreadProcessId(Win32.GetShellWindow(), out uint shellPid) != 0 &&
                Win32.GetWindowThreadProcessId(hwnd, out uint wPid) != 0 && wPid == shellPid;
        }
        return sameExplorer && cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CoversScreen(IntPtr hwnd, Win32.RECT screen)
    {
        Win32.RECT rect;
        if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out rect,
            Marshal.SizeOf<Win32.RECT>()) != 0 && !Win32.GetWindowRect(hwnd, out rect)) return false;
        return rect.Left <= screen.Left && rect.Top <= screen.Top &&
            rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
    }

    private bool HasForegroundProcessFullscreen()
    {
        var info = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        IntPtr monitor = Win32.MonitorFromWindow(Bar, Win32.MONITOR_DEFAULTTONEAREST);
        if (!Win32.GetMonitorInfo(monitor, ref info) || (info.dwFlags & 1) == 0) return false;
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || IsShellDesktopOrTray(fg, Bar, Pid)) return false;
        if (Win32.GetWindowThreadProcessId(fg, out uint fgPid) == 0 || fgPid == 0 || fgPid == Pid) return false;
        var screen = info.rcMonitor;
        IntPtr h = IntPtr.Zero;
        for (int guard = 0; guard < 512 && (h = Win32.FindWindowEx(IntPtr.Zero, h, null, null)) != IntPtr.Zero; guard++)
        {
            if (Win32.GetWindowThreadProcessId(h, out uint hPid) == 0 || hPid != fgPid) continue;
            if (!Win32.IsWindowVisible(h) || Win32.IsCloaked(h) || IsShellDesktopOrTray(h, Bar, Pid)) continue;
            if (CoversScreen(h, screen)) return true;
        }
        return false;
    }

    private string BlockedReason()
    {
        var info = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        IntPtr monitor = Win32.MonitorFromWindow(Bar, Win32.MONITOR_DEFAULTTONEAREST);
        if (!Win32.GetMonitorInfo(monitor, ref info) || (info.dwFlags & 1) == 0) return "monitor";
        var screen = info.rcMonitor;
        if (Bounds.Top < screen.Top || Bounds.Bottom > screen.Bottom ||
            Bounds.Left < screen.Left || Bounds.Right > screen.Right ||
            (Bounds.Bottom != screen.Bottom && Bounds.Top != screen.Top)) return "off-edge";
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return "foreground-transition";
        // Desktop WorkerW, Progman, taskbars, and the tray overflow flyout can report
        // full-screen bounds without being a full-screen application.
        if (IsShellDesktopOrTray(fg, Bar, Pid)) return "ok";
        if (!Win32.IsWindowVisible(fg) || Win32.IsCloaked(fg)) return "ok";
        Win32.RECT rect;
        if (Win32.DwmGetWindowAttribute(fg, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out rect,
            Marshal.SizeOf<Win32.RECT>()) != 0 && !Win32.GetWindowRect(fg, out rect)) return "foreground-bounds";
        return rect.Left <= screen.Left && rect.Top <= screen.Top &&
            rect.Right >= screen.Right && rect.Bottom >= screen.Bottom ? "fullscreen" : "ok";
    }

    private string ShellReason()
    {
        if (Win32.IsAutoHideEnabled()) return "auto-hide";
        if (Win32.SHQueryUserNotificationState(out var state) != 0) return "notification-query";
        return state switch
        {
            Win32.QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY => HasForegroundProcessFullscreen() ? "shell-busy" : "ok",
            Win32.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN => "d3d-fullscreen",
            Win32.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE => "presentation",
            Win32.QUERY_USER_NOTIFICATION_STATE.QUNS_NOT_PRESENT => "session-unavailable",
            _ => "ok"
        };
    }

    // Invoked exclusively on the windowless MTA in the same-exe probe process.
    public static string Scan()
    {
        var gap = Geometry(out string reason);
        if (gap == null) return "hide|" + reason;
        reason = gap.ShellReason();
        if (reason != "ok") return "hide|" + reason;
        var b = gap.Bounds;
        var edge = new ButtonBoundary(b.Left, b.Top, b.Bottom, gap.Anchor);
        try
        {
            var root = AutomationElement.FromHandle(gap.Bar);
            var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.None };
            cache.Add(AutomationElement.ClassNameProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            using (cache.Activate())
            {
                var controls = root.FindAll(TreeScope.Descendants, new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.SplitButton)));
                foreach (AutomationElement item in controls)
                {
                    var info = item.Cached;
                    if (info.IsOffscreen) continue;
                    if ((info.ClassName ?? "").IndexOf("Overflow", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    var rect = info.BoundingRectangle;
                    if (rect.IsEmpty)
                    {
                        if (item.GetCachedPropertyValue(AutomationElement.BoundingRectangleProperty, true) == AutomationElement.NotSupported ||
                            info.ClassName == "Taskbar.TaskListButtonAutomationPeer")
                            return "hide|empty-bounds";
                        continue;
                    }
                    edge.Observe(info.ClassName, rect.Left, rect.Top, rect.Right, rect.Bottom);
                }
            }
        }
        catch (ElementNotAvailableException) { return "hide|peer-gone"; }
        catch { return "hide|uia-error"; }
        reason = edge.Finish(gap.Scale, out int available);
        if (reason != "ok") return "hide|" + reason;
        if (!gap.Matches(Geometry(out reason)))
        {
            var after = Geometry(out reason);
            if (after == null || !gap.SameLayout(after)) return "hide|" + (reason == "ok" ? "surface-changed" : reason);
            if (after.Anchor < gap.Anchor)
            {
                available -= gap.Anchor - after.Anchor;
                if (available <= 0) return "hide|no-room";
            }
        }
        reason = gap.ShellReason();
        if (reason != "ok") return "hide|" + reason;
        return FormattableString.Invariant($"ok|{gap.Key}|{available}|{edge.Count}");
    }

    public string Accept(string? line)
    {
        string status = ScanPolicy.Decode(line, Key, Anchor - Bounds.Left, out int width, out int count);
        if (status != "ok") return status;
        if (Age > ScanPolicy.MaxAgeMs) return "expired";
        var live = Geometry(out string reason);
        if (live == null || !SameLayout(live)) return reason == "ok" ? "surface-changed" : reason;
        if (live.Anchor < Anchor)
        {
            width -= Anchor - live.Anchor;
            Anchor = live.Anchor;
        }
        Available = width;
        Controls = count;
        return width < StripPolicy.Pixels(48, Scale) ? "below-compact" : "ok";
    }
}

internal sealed class GapMonitor : IDisposable
{
    private readonly ProbeClient _client = new(System.Windows.Forms.Application.ExecutablePath);
    private TaskbarGap? _pending, _last, _surface;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _failures;
    private long _nextTry, _startFloor, _lastLatency;
    private bool _dirty;
    public string LastReason { get; private set; } = "";
    public TaskbarGap? CurrentSurface => _surface;

    public void Clear()
    {
        if (_pending != null) _client.Abort();
        _last = _pending = _surface = null;
        _dirty = false;
        _nextTry = _failures = 0;
        _lastLatency = 0;
    }

    private void Failed(string reason)
    {
        _last = null;
        LastReason = reason;
        bool crowded = reason is "no-room" or "below-compact" or "overflow" or "auto-hide" or "surface-changed" or
            "no-app-peer" or "empty-bounds" or "peer-gone" or "foreground-transition" or "foreground-bounds" or
            "shell-busy" or "expired";
        _failures = crowded ? 0 : Math.Min(4, _failures + 1);
        _nextTry = _clock.ElapsedMilliseconds + (crowded ? ScanPolicy.IntervalMs : ScanPolicy.Backoff(_failures));
        StripTrace.State("hide-" + reason, _client.ElapsedMs);
    }

    public TaskbarGap? Poll(bool refresh)
    {
        var current = TaskbarGap.Geometry(out string reason);
        if (current == null)
        {
            Clear();
            LastReason = reason;
            StripTrace.State("hide-" + reason);
            return null;
        }
        if (!current.Matches(_surface))
        {
            // A tray icon appearing or disappearing changes only Anchor. Keep the
            // last valid result alive while the worker re-measures, so a one-icon
            // oscillation cannot make the strip disappear between scans.
            bool sameLayout = current.SameLayout(_surface);
            if (!sameLayout) Clear();
            _surface = current;
            LastReason = "surface-changed";
            if (_last != null && current.Anchor < _last.Anchor)
            {
                // Tray expanded to the left. Move left immediately with a
                // conservative width so the strip never covers the overflow
                // arrow while the worker re-measures.
                int delta = _last.Anchor - current.Anchor;
                current.Rebase(_last.Available - delta, _last.Controls, _last.Age);
                _last = current;
                _lastLatency = 0;
            }
            // The first startup is immediate. Full layout changes settle 350 ms;
            // anchor-only tray oscillation already obeys the 400 ms _startFloor.
            if (!sameLayout && _startFloor > 0) _nextTry = _clock.ElapsedMilliseconds + 350;
        }
        _dirty |= refresh;

        if (_pending != null && _client.Take(out var line))
        {
            var candidate = _pending;
            _pending = null;
            string result = candidate.Accept(line);
            if (result == "ok")
            {
                _last = candidate;
                _lastLatency = candidate.Age;
                _failures = 0;
                LastReason = "";
                StripTrace.State("available", _client.ElapsedMs, candidate.Available, candidate.Controls);
            }
            else Failed(result);
        }

        if (_last != null && !_last.Fresh) { _last = null; LastReason = "expired"; StripTrace.State("expired"); }
        if (_pending == null && _clock.ElapsedMilliseconds >= Math.Max(_nextTry, _startFloor) &&
            (_last == null || ScanPolicy.Due(_last.Age, _dirty, _lastLatency)))
        {
            // Survives Clear() so animated tray bounds cannot spawn five processes per second.
            _startFloor = _clock.ElapsedMilliseconds + 400;
            if (_client.Begin()) { _pending = current; _dirty = false; }
            else Failed("worker-start");
        }
        return _last is { Fresh: true, Available: > 0 } ? _last : null;
    }

    public void Dispose() => _client.Dispose();
}
