#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Collections.Generic;

namespace AppGroupRightStrip;

// Install and dispose on the pumping WinForms thread. Callbacks only set flags.
internal sealed class ShellEvents : IDisposable
{
    private const uint Foreground = 3, Reorder = 0x8004, Location = 0x800B;
    private const uint OutOfContextSkipOwn = 2;
    private delegate void Callback(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
        Callback callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    private readonly Callback _callback;
    private readonly List<IntPtr> _hooks = new();
    private IntPtr _bar, _tray;
    private uint _pid;
    private bool _dirty = true;
    // Raised on the pumping UI thread when the shell may have raised the
    // topmost taskbar above the strip. The controller re-checks z-order now
    // instead of waiting for the next 200 ms health tick.
    public Action? Activity;
    public ShellEvents() => _callback = OnEvent;
    private void OnEvent(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time)
    {
        bool foreground = ev == Foreground;
        if (foreground || hwnd == _bar || hwnd == _tray) _dirty = true;
        // Only shell raises can cover the strip. Do not wake the z-repair burst
        // for AppGroup popup/other app foreground changes (hover/click animations).
        if (ev == Reorder) { Activity?.Invoke(); return; }
        if (!foreground) return;
        var fg = GetForegroundWindow();
        if (fg == _bar || fg == _tray) { Activity?.Invoke(); return; }
        if (fg != IntPtr.Zero && _pid != 0 &&
            GetWindowThreadProcessId(fg, out uint fgPid) != 0 && fgPid == _pid) Activity?.Invoke();
    }
    private void Add(uint ev, uint pid)
    {
        var hook = SetWinEventHook(ev, ev, IntPtr.Zero, _callback, pid, 0, OutOfContextSkipOwn);
        if (hook != IntPtr.Zero) _hooks.Add(hook);
        else StripTrace.State("hook-fallback");
    }
    public void Bind(TaskbarGap? surface)
    {
        if (surface == null) { Unbind(); return; }
        if (surface.Bar == _bar && surface.Tray == _tray && surface.Pid == _pid) return;
        Unbind();
        _bar = surface.Bar;
        _tray = surface.Tray;
        _pid = surface.Pid;
        Add(Foreground, 0);
        Add(Reorder, _pid);
        Add(Location, _pid);
        _dirty = true;
    }
    public bool Consume()
    {
        bool result = _dirty;
        _dirty = false;
        return result;
    }
    private void Unbind()
    {
        foreach (var hook in _hooks) UnhookWinEvent(hook);
        _hooks.Clear();
        _bar = _tray = IntPtr.Zero;
        _pid = 0;
    }
    public void Dispose() { Unbind(); GC.KeepAlive(_callback); }
}

internal static class StripTrace
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("APPGROUP_STRIP_TRACE") == "1";
    private static readonly Dictionary<string, long> Last = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    public static void State(string reason, long ms = 0, int width = 0, int controls = 0)
    {
        if (!Enabled) return;
        long now = Clock.ElapsedMilliseconds;
        if (Last.TryGetValue(reason, out long last) && now - last < 2000) return;
        Last[reason] = now;
        string line = $"RightStrip {DateTime.Now:HH:mm:ss.fff} t={now} state={reason} ms={ms} gap={width} controls={controls}";
        Trace.WriteLine(line);
    }
}
