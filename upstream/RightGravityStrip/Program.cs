// Experimental primary taskbar strip. All shell and UIA calls stay out of the AppGroup UI thread.
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Timer = System.Windows.Forms.Timer;
using System.Windows.Forms;

namespace AppGroupRightStrip;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--test-logic") return SelfTest.Logic();
        // WinForms startup is skipped by the windowless MTA scanner. Request the
        // same coordinate context before any HWND or Shell API in both processes.
        Win32.SetProcessDpiAwarenessContext(new IntPtr(-4));
        if (args.Length == 2 && args[0] == "--uia-worker" &&
            int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parent) && parent > 0)
        {
            int result = 1;
            var worker = new Thread(() => result = ProbeClient.Serve(parent, TaskbarGap.Scan));
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            worker.Join();
            return result;
        }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length == 1 && args[0] == "--self-test") return SelfTest.RunReadOnly();
        if (args.Length != 7 || args[0] != "--owner" ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
            !long.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long hwnd) ||
            pid <= 0 || hwnd == 0 || (args[6] != "safe" && args[6] != "normal") ||
            !Path.IsPathRooted(args[3])) return 2;

        using var mutex = new System.Threading.Mutex(false, @"Local\AppGroupRightStripExe");
        try { if (!mutex.WaitOne(1500)) return 3; }
        catch (System.Threading.AbandonedMutexException) { /* Previous helper ended. */ }
        try
        {
            using var owner = Process.GetProcessById(pid);
            var link = new PopupLink(owner, new IntPtr(hwnd));
            if (!link.Alive) return 2;
            var session = Environment.GetEnvironmentVariable("APPGROUP_STRIP_SESSION");
            if (session != null && !Guid.TryParseExact(session, "N", out _)) return 2;
            using var ready = session == null ? null : EventWaitHandle.OpenExisting(@"Local\AppGroup.RightStrip.Ready." + session);
            using var stop = session == null ? null : EventWaitHandle.OpenExisting(@"Local\AppGroup.RightStrip.Stop." + session);
            using var data = new StripData(args[3], args[6] == "safe");
            using var controller = new StripHostController(link, data, args[4], args[5], stop);
            ready?.Set();
            Application.Run();
            return 0;
        }
        catch (Exception ex) { Debug.WriteLine(ex); return 1; }
        finally { mutex.ReleaseMutex(); }
    }
}

internal sealed class PopupLink
{
    private readonly Process _owner;
    private readonly IntPtr _popup;

    public PopupLink(Process owner, IntPtr popup) { _owner = owner; _popup = popup; }

    public bool Alive => !_owner.HasExited && Win32.GetWindowThreadProcessId(_popup, out var pid) != 0 &&
        pid == (uint)_owner.Id;

    public bool Open(string name, Point at, bool click, IntPtr sender)
    {
        if (!Alive || !StripPolicy.CanSend(name)) return false;
        string text = StripPolicy.Message(name, at);
        var message = new Win32.CopyData
        {
            Id = new IntPtr(click ? 100 : 101),
            Size = checked((text.Length + 1) * 2),
            Data = Marshal.StringToHGlobalUni(text)
        };
        try
        {
            // Match PopupWindow.SubclassProc. A hung AppGroup must not stall Explorer or a drag indefinitely.
            const uint AbortIfHung = 0x0002, ErrorOnExit = 0x0020;
            bool accepted = Win32.SendMessageTimeout(_popup, 0x004A, sender, ref message,
                AbortIfHung | ErrorOnExit, 120, out var reply) != IntPtr.Zero && reply != IntPtr.Zero;
            StripTrace.State(accepted ? (click ? "click-queued" : "hover-queued") : "send-failed");
            return accepted;
        }
        finally { Marshal.FreeHGlobal(message.Data); }
    }
}

internal static class Win32
{
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int HWND_TOPMOST = -1;
    public const string Marker = "AppGroup.RightStrip.v1";
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] public static extern bool SetPropW(IntPtr h, string key, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] public static extern IntPtr RemovePropW(IntPtr h, string key);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] private static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);
    public static bool PerMonitor() => AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), new IntPtr(-4));
    public const int GW_CHILD = 5;
    public const int GW_HWNDNEXT = 2;
    public const int WM_MOUSEACTIVATE = 0x0021;
    public const int MA_NOACTIVATE = 3;

    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;

    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const uint ABM_GETSTATE = 0x00000004;
    public const int ABS_AUTOHIDE = 0x0000001;
    public const uint DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public const uint DWMWA_CLOAKED = 14;
    public enum QUERY_USER_NOTIFICATION_STATE
    {
        QUNS_NOT_PRESENT = 1,
        QUNS_BUSY = 2,
        QUNS_RUNNING_D3D_FULL_SCREEN = 3,
        QUNS_PRESENTATION_MODE = 4,
        QUNS_ACCEPTS_NOTIFICATIONS = 5,
        QUNS_QUIET_TIME = 6,
        QUNS_APP = 7
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT : IEquatable<RECT>
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public bool Equals(RECT o) => Left == o.Left && Top == o.Top && Right == o.Right && Bottom == o.Bottom;
        public override string ToString() => $"[{Left},{Top}..{Right},{Bottom}] ({Width}x{Height})";
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string? cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, int uCmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hWnd, int gaFlags);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);
    [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("shell32.dll")] public static extern int SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE state);
    [DllImport("shell32.dll")] public static extern IntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attr, out RECT pvAttr, int cbAttr);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attr, out int pvAttr, int cbAttr);
    public static bool IsCloaked(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT pt);

    [StructLayout(LayoutKind.Sequential)]
    public struct CopyData
    {
        public IntPtr Id;
        public int Size;
        public IntPtr Data;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    public static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr sender, ref CopyData data,
        uint flags, uint timeoutMs, out IntPtr result);

    public static IntPtr FindChildRobust(IntPtr parent, string className)
    {
        IntPtr found = FindWindowEx(parent, IntPtr.Zero, className, null);
        if (found != IntPtr.Zero) return found;
        var sb = new StringBuilder(128);
        int remaining = 256;
        for (IntPtr h = GetWindow(parent, GW_CHILD); h != IntPtr.Zero && remaining-- > 0; h = GetWindow(h, GW_HWNDNEXT))
        {
            sb.Clear();
            if (GetClassName(h, sb, sb.Capacity) > 0 && sb.ToString() == className)
                return h;
        }
        return IntPtr.Zero;
    }

    public static bool IsAutoHideEnabled()
    {
        var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
        return ((int)SHAppBarMessage(ABM_GETSTATE, ref abd) & ABS_AUTOHIDE) != 0;
    }

}

internal static class SelfTest
{
    // Pure arithmetic, order and wire format only. No shell, windows or user files.
    public static int Logic()
    {
        bool pass = Marshal.SizeOf<Win32.CopyData>() == 24 &&
            StripPolicy.Message("A&B", new Point(-123, 45)) == "A&B|-123,45" &&
            !StripPolicy.CanSend("A|1,2") && !StripPolicy.CanSend("A\0B") &&
            StripPolicy.Ordered(new[] { "A", "B", "a", "C" }, new[] { "C", "C", "Gone" })
                .SequenceEqual(new[] { "C", "B" });
        foreach (double scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
        {
            int compact = StripPolicy.Pixels(48, scale);
            int full = 3 * StripPolicy.Pixels(44, scale) + 4 * StripPolicy.Pixels(4, scale);
            pass &= StripPolicy.Width(3, full, scale, out bool collapsed) == full && !collapsed;
            pass &= StripPolicy.Width(3, full - 1, scale, out collapsed) == compact && collapsed;
            pass &= StripPolicy.Width(1, compact - 1, scale, out _) == 0;
            pass &= StripPolicy.Width(0, full, scale, out _) == 0;
        }
        var gesture = new Gesture();
        gesture.Begin(0, new Point(10, 10));
        pass &= gesture.Release(new Point(70, 10), 1, true, false, 2, 1) == ReleaseAction.Commit;
        gesture.Cancel();
        pass &= gesture.Release(new Point(10, 10), 0, true, false, 2, 1) == ReleaseAction.Cancel;
        pass &= ScanPolicy.Decode("ok|abc|185|3", "abc", 190, out int free, out _) == "ok" && free == 185;
        pass &= ScanPolicy.Decode("ok|old|185|3", "abc", 190, out _, out _) == "surface-changed";
        Console.WriteLine(pass ? "PASS: strip layout, ordering and popup protocol" : "FAIL: strip logic");
        return pass ? 0 : 1;
    }

    public static int RunReadOnly()
    {
        var gap = TaskbarGap.Geometry(out string reason);
        if (gap == null)
        {
            Console.WriteLine($"HIDDEN stage=preflight reason={reason} perMonitor={Win32.PerMonitor()}");
            return 2;
        }
        using var client = new ProbeClient(Application.ExecutablePath);
        if (!client.Begin()) { Console.WriteLine("HIDDEN stage=worker reason=start"); return 2; }
        string? line;
        while (!client.Take(out line)) Thread.Sleep(10);
        string status = gap.Accept(line);
        string result = status == "ok" ? "CANDIDATE" : "HIDDEN";
        int width = StripPolicy.Width(3, gap.Available, gap.Scale, out bool compact);
        Console.WriteLine(FormattableString.Invariant(
            $"{result} stage=probe reason={status} ms={client.ElapsedMs} age={gap.Age} dpi={Math.Round(gap.Scale*96)} anchor={gap.Anchor} gap={gap.Available} controls={gap.Controls} width3={width} compact3={compact}"));
        return status == "ok" ? 0 : 2;
    }
}

internal sealed class StripHostController : IDisposable
{
    private readonly PopupLink _link;
    private readonly StripData _data;
    private readonly string _reset, _exit;
    private readonly EventWaitHandle? _stop;
    private readonly ShellEvents _events = new();
    private readonly GapMonitor _monitor = new();
    private readonly Timer _healthTimer = new() { Interval = 200 };
    private readonly Stopwatch _settingsAge = new();
    private readonly Stopwatch _placementFailure = new();
    private readonly Stopwatch _gapGrace = new();
    private RightGravityStripFormV2? _strip;
    private bool _inTick;

    // Explorer briefly changes the tray geometry while icons animate or overflow.
    // Keep the same top-level window visible through one scan cycle instead of
    // disposing it and creating a new HWND (the visible flicker).
    private static bool TransientGapLoss(string reason) => reason is
        "surface-changed" or "expired" or "deadline" or "no-room" or "below-compact" or
        "overflow" or "worker-start" or "worker-io" or "worker-error" or "bad-reply" or
        "uia-error" or "peer-gone" or "empty-bounds" or "invalid-bounds" or
        "no-app-peer" or "foreground-transition" or "foreground-bounds" or
        "shell-busy" or "notification-query" or "tray-bounds" or "bar-bounds";

    public StripHostController(PopupLink link, StripData data, string reset, string exit, EventWaitHandle? stop)
    {
        _stop = stop;
        _link = link;
        _data = data;
        _reset = reset;
        _exit = exit;
        _events.Activity = () => _strip?.QueueZRepair();
        _healthTimer.Tick += Tick;
        _healthTimer.Start();
    }

    private void Tick(object? sender, EventArgs args)
    {
        if (_inTick) return;
        _inTick = true;
        try
        {
            if (_stop?.WaitOne(0) == true || !_link.Alive) { DropStrip(); Application.ExitThread(); return; }
            if (!_settingsAge.IsRunning || _settingsAge.ElapsedMilliseconds >= 1000)
            {
                _settingsAge.Restart();
                int previous = _data.HoverDelay;
                bool guard = _data.VelocityGuard;
                _data.ReadOptions();
                if (previous != _data.HoverDelay || guard != _data.VelocityGuard) _strip?.ResetHover();
                if (!_data.IsCurrent)
                {
                    var previousNames = _data.Names.ToArray();
                    _data.Reload();
                    if (_data.Names.Count == 0) DropStrip();
                    else if (!previousNames.SequenceEqual(_data.Names)) _strip?.CloseMenusAndResetInput();
                    else _strip?.Invalidate();
                }
                else if (_data.RefreshIcons()) _strip?.Invalidate();
            }
            if (_placementFailure.IsRunning && _placementFailure.ElapsedMilliseconds < 3000) return;
            if (_data.Names.Count == 0) { _monitor.Clear(); _events.Bind(null); DropStrip(); return; }
            bool hint = _events.Consume();
            var gap = _monitor.Poll(hint);
            _events.Bind(gap);
            if (gap == null || StripPolicy.Width(_data.Names.Count, gap.Available, gap.Scale, out _) == 0)
            {
                if (_strip != null && TransientGapLoss(_monitor.LastReason) &&
                    _strip.KeepClearOfTray(_monitor.CurrentSurface))
                {
                    if (!_gapGrace.IsRunning) _gapGrace.Restart();
                    if (_gapGrace.ElapsedMilliseconds < 3000) return;
                }
                _gapGrace.Reset();
                DropStrip();
                return;
            }
            _gapGrace.Reset();
            if (_strip == null || !_strip.Attached(gap.Bar))
            {
                DropStrip();
                _strip = new RightGravityStripFormV2(_link, _data, _reset, _exit);
                if (!_strip.TryAttachToTaskbar(gap.Bar)) { PlacementFailed(); return; }
            }
            if (!_strip.AttachAndSync(gap, hint))
            {
                if (!gap.Fresh && _strip.KeepClearOfTray(_monitor.CurrentSurface))
                {
                    if (!_gapGrace.IsRunning) _gapGrace.Restart();
                    if (_gapGrace.ElapsedMilliseconds < 3000) return;
                    _gapGrace.Reset();
                    DropStrip();
                    return;
                }
                PlacementFailed();
            }
        }
        catch (Exception ex) { Debug.WriteLine(ex); PlacementFailed(); }
        finally { _inTick = false; }
    }

    private void PlacementFailed()
    {
        StripTrace.State("placement-failed");
        _monitor.Clear();
        _placementFailure.Restart();
        DropStrip();
    }

    private void DropStrip()
    {
        var old = _strip;
        _strip = null;
        old?.Dispose();
    }

    public void Dispose()
    {
        _healthTimer.Dispose();
        _events.Dispose();
        _monitor.Dispose();
        DropStrip();
    }
}

