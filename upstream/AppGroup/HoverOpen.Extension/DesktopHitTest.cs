using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace HoverOpen;

// Reads desktop group icon rectangles straight from Explorer's SysListView32
// (LVM_GETITEMTEXTW / LVM_GETITEMRECT with a small remote buffer). This avoids relying
// on the desktop's UI Automation provider and avoids sending per-frame LVM_HITTEST.
// The label -> item index map is rebuilt on entering the desktop, after a drag/drop and
// periodically; the rectangles for the known group items are re-read as the cursor moves so
// dragging desktop icons to a new grid position takes effect immediately.
internal static class DesktopHitTest
{
    private const uint LVM_GETITEMCOUNT = 0x1000 + 4;
    private const uint LVM_GETITEMRECT = 0x1000 + 14;
    private const uint LVM_GETITEMTEXTW = 0x1000 + 115;
    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint MEM_COMMIT_RESERVE = 0x3000;
    private const uint PAGE_READWRITE = 0x04;
    private const uint MEM_RELEASE = 0x8000;
    private const int BufferBytes = 2048;
    private const int TextBytes = 520;
    private const int TextOffset = 512;

    private static IntPtr _process;
    private static IntPtr _remote;
    private static uint _pid;
    private static IntPtr _listView;
    private static readonly List<Target> _targets = new();
    private static bool _hasLastPoint;
    private static int _lastX, _lastY;
    private static long _lastRefreshTick;
    private const long MinRefreshIntervalMs = 80;
    private static List<(string Group, int Left, int Top, int Right, int Bottom)> _hits = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    private readonly struct Target
    {
        public Target(string group, int index, string label)
        {
            Group = group; Index = index; Label = label;
        }
        public string Group { get; }
        public int Index { get; }
        public string Label { get; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LVITEMW {
        public uint mask; public int iItem; public int iSubItem; public uint state; public uint stateMask;
        public IntPtr pszText; public int cchTextMax; public int iImage; public IntPtr lParam;
        public int iIndent; public int iGroupId; public uint cColumns; public IntPtr puColumns;
        public IntPtr piColFmt; public int iGroup;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr addr, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr addr, IntPtr buffer, UIntPtr size, out UIntPtr read);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr addr, out RECT buffer, UIntPtr size, out UIntPtr read);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr addr, ref LVITEMW value, UIntPtr size, out UIntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr addr, ref RECT value, UIntPtr size, out UIntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr addr, UIntPtr size, uint freeType);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static IntPtr FindDesktopListView()
    {
        var progman = PInvoke.FindWindow("Progman", null);
        var defView = PInvoke.FindWindowEx(progman, HWND.Null, "SHELLDLL_DefView", null);
        if (!defView.IsNull) {
            var list = PInvoke.FindWindowEx(defView, HWND.Null, "SysListView32", null);
            if (!list.IsNull) return list;
        }
        HWND worker = HWND.Null;
        while (!(worker = PInvoke.FindWindowEx(HWND.Null, worker, "WorkerW", null)).IsNull) {
            defView = PInvoke.FindWindowEx(worker, HWND.Null, "SHELLDLL_DefView", null);
            if (defView.IsNull) continue;
            var list = PInvoke.FindWindowEx(defView, HWND.Null, "SysListView32", null);
            if (!list.IsNull) return list;
        }
        return IntPtr.Zero;
    }

    private static IntPtr EnsureRemote(IntPtr listView)
    {
        GetWindowThreadProcessId(listView, out uint pid);
        if (pid == 0) return IntPtr.Zero;
        if (_process != IntPtr.Zero && _pid == pid) return _remote;
        Release();
        _process = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION, false, pid);
        if (_process == IntPtr.Zero) return IntPtr.Zero;
        _remote = VirtualAllocEx(_process, IntPtr.Zero, (UIntPtr)BufferBytes, MEM_COMMIT_RESERVE, PAGE_READWRITE);
        if (_remote == IntPtr.Zero) { CloseHandle(_process); _process = IntPtr.Zero; return IntPtr.Zero; }
        _pid = pid;
        return _remote;
    }

    private static void Release()
    {
        if (_remote != IntPtr.Zero && _process != IntPtr.Zero) VirtualFreeEx(_process, _remote, UIntPtr.Zero, MEM_RELEASE);
        if (_process != IntPtr.Zero) CloseHandle(_process);
        _remote = IntPtr.Zero; _process = IntPtr.Zero; _pid = 0;
    }

    private static string? ReadItemText(IntPtr listView, IntPtr remote, int index)
    {
        var item = new LVITEMW { mask = 1, iItem = index, iSubItem = 0, pszText = remote + TextOffset, cchTextMax = 260 };
        if (!WriteProcessMemory(_process, remote, ref item, (UIntPtr)Marshal.SizeOf<LVITEMW>(), out _)) return null;
        SendMessageW(listView, LVM_GETITEMTEXTW, new IntPtr(index), remote);
        IntPtr text = Marshal.AllocHGlobal(TextBytes);
        try {
            if (!ReadProcessMemory(_process, remote + TextOffset, text, (UIntPtr)TextBytes, out _)) return null;
            return Marshal.PtrToStringUni(text);
        }
        finally { Marshal.FreeHGlobal(text); }
    }

    // Rebuild the few group-icon rectangles from Explorer's desktop list view.
    public static void Rebuild(DesktopPins pins)
    {
        var hits = new List<(string, int, int, int, int)>();
        var targets = new List<Target>();
        _listView = IntPtr.Zero;
        _hasLastPoint = false;
        try {
            if (!pins.HasGroups) { _targets.Clear(); _hits = hits; return; }
            var listView = FindDesktopListView();
            if (listView == IntPtr.Zero) { _targets.Clear(); _hits = hits; return; }
            var remote = EnsureRemote(listView);
            if (remote == IntPtr.Zero) { _targets.Clear(); _hits = hits; return; }
            _listView = listView;

            int count = (int)SendMessageW(listView, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero);
            for (int i = 0; i < count; i++) {
                string? label = ReadItemText(listView, remote, i);
                if (string.IsNullOrEmpty(label)) continue;
                string? group = pins.Match(label);
                if (string.IsNullOrEmpty(group)) continue;
                targets.Add(new Target(group, i, label));

                if (QueryRect(listView, remote, i, out RECT rect))
                    hits.Add((group, rect.left, rect.top, rect.right, rect.bottom));
            }
        }
        catch { hits.Clear(); targets.Clear(); }
        _targets.Clear();
        _targets.AddRange(targets);
        _hits = hits;
    }

    private static bool QueryRect(IntPtr listView, IntPtr remote, int index, out RECT rect)
    {
        rect = new RECT { left = 0 }; // LVIR_BOUNDS
        if (!WriteProcessMemory(_process, remote, ref rect, (UIntPtr)Marshal.SizeOf<RECT>(), out _)) return false;
        SendMessageW(listView, LVM_GETITEMRECT, new IntPtr(index), remote);
        if (!ReadProcessMemory(_process, remote, out rect, (UIntPtr)Marshal.SizeOf<RECT>(), out _)) return false;
        if (rect.right <= rect.left || rect.bottom <= rect.top) return false;
        // Convert SysListView32 client coordinates to virtual-screen coordinates (fixes multi-monitor negative offsets).
        var tl = new POINT { X = rect.left, Y = rect.top };
        var br = new POINT { X = rect.right, Y = rect.bottom };
        if (ClientToScreen(listView, ref tl) && ClientToScreen(listView, ref br)) {
            rect.left = tl.X; rect.top = tl.Y; rect.right = br.X; rect.bottom = br.Y;
        }
        return true;
    }

    // Re-read only the rectangles of the known group items. Explorer can move an icon without
    // changing its item index, so this catches drags without a full label scan.
    private static void RefreshRects()
    {
        var hits = new List<(string, int, int, int, int)>();
        try {
            if (_targets.Count == 0 || _listView == IntPtr.Zero || _remote == IntPtr.Zero || _process == IntPtr.Zero) {
                _hits = hits;
                return;
            }
            if (!IsWindow(_listView)) { _hits = hits; return; }
            int count = (int)SendMessageW(_listView, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero);
            if (count <= 0) { _hits = hits; return; }
            foreach (var target in _targets) {
                if (target.Index < 0 || target.Index >= count) continue;
                // If sorting/auto-arrange changed the item order, do not match the wrong icon.
                string? label = ReadItemText(_listView, _remote, target.Index);
                if (!string.Equals(label, target.Label, StringComparison.Ordinal)) continue;
                if (!QueryRect(_listView, _remote, target.Index, out RECT rect)) continue;
                hits.Add((target.Group, rect.left, rect.top, rect.right, rect.bottom));
            }
        }
        catch { hits.Clear(); }
        _hits = hits;
    }

    // Group name whose desktop icon contains the screen point, or null.
    public static string? GroupAt(int screenX, int screenY)
    {
        if (_targets.Count == 0) return null;
        long now = Environment.TickCount64;
        if ((!_hasLastPoint || screenX != _lastX || screenY != _lastY) && now - _lastRefreshTick >= MinRefreshIntervalMs) {
            RefreshRects();
            _lastRefreshTick = now;
            _lastX = screenX;
            _lastY = screenY;
            _hasLastPoint = true;
        }
        foreach (var hit in _hits)
            if (screenX >= hit.Left && screenX < hit.Right && screenY >= hit.Top && screenY < hit.Bottom)
                return hit.Group;
        return null;
    }

    public static void Clear()
    {
        _targets.Clear();
        _hits = new();
        _listView = IntPtr.Zero;
        _hasLastPoint = false;
        Release();
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);
}
