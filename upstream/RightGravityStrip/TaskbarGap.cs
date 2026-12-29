#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
    public long Age => _age.ElapsedMilliseconds;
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
        if (fg == Bar || fg == Win32.GetShellWindow() || fg == Win32.FindWindow("Progman", null)) return "ok";
        if (Win32.DwmGetWindowAttribute(fg, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out var rect,
            Marshal.SizeOf<Win32.RECT>()) != 0 && !Win32.GetWindowRect(fg, out rect)) return "foreground-bounds";
        return rect.Left <= screen.Left && rect.Top <= screen.Top &&
            rect.Right >= screen.Right && rect.Bottom >= screen.Bottom ? "fullscreen" : "ok";
    }

    private static string ShellReason()
    {
        if (Win32.IsAutoHideEnabled()) return "auto-hide";
        if (Win32.SHQueryUserNotificationState(out var state) != 0) return "notification-query";
        return state switch
        {
            Win32.QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY => "shell-busy",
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
        reason = ShellReason();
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
                    var rect = info.BoundingRectangle;
                    if (rect.IsEmpty)
                    {
                        if (item.GetCachedPropertyValue(AutomationElement.BoundingRectangleProperty, true) == AutomationElement.NotSupported ||
                            info.ClassName == "Taskbar.TaskListButtonAutomationPeer" ||
                            (info.ClassName ?? "").IndexOf("Overflow", StringComparison.OrdinalIgnoreCase) >= 0)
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
        if (!gap.Matches(Geometry(out reason))) return "hide|" + (reason == "ok" ? "surface-changed" : reason);
        reason = ShellReason();
        if (reason != "ok") return "hide|" + reason;
        return FormattableString.Invariant($"ok|{gap.Key}|{available}|{edge.Count}");
    }

    public string Accept(string? line)
    {
        string status = ScanPolicy.Decode(line, Key, Anchor - Bounds.Left, out int width, out int count);
        if (status != "ok") return status;
        if (Age > ScanPolicy.MaxAgeMs) return "expired";
        if (!Matches(Geometry(out string reason))) return reason == "ok" ? "surface-changed" : reason;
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
        bool crowded = reason is "no-room" or "below-compact" or "overflow" or "auto-hide" or "surface-changed";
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
            StripTrace.State("hide-" + reason);
            return null;
        }
        if (!current.Matches(_surface))
        {
            Clear();
            _surface = current;
            // The first startup is immediate. A moving tray must settle before
            // further launches, even if foreground or geometry briefly vanished.
            if (_startFloor > 0) _nextTry = _clock.ElapsedMilliseconds + 350;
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
                StripTrace.State("available", _client.ElapsedMs, candidate.Available, candidate.Controls);
            }
            else Failed(result);
        }

        if (_last != null && !_last.Fresh) { _last = null; StripTrace.State("expired"); }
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
