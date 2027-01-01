#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace AppGroup {
    /// <summary>
    /// U-04-R2 Opt-1: background out-of-process UIA probe for borderless windows. It only records the
    /// semantic caption-button rectangles (minimize/maximize/restore/close) for the current foreground window;
    /// the hook DLL performs the actual hit test and never loads UIA inside injected processes.
    /// </summary>
    internal static class CaptionButtonWatcher {
        private const int UIA_BoundingRectanglePropertyId = 30001;
        private const int UIA_ProcessIdPropertyId = 30002;
        private const int UIA_ControlTypePropertyId = 30003;
        private const int UIA_NamePropertyId = 30005;
        private const int UIA_AutomationIdPropertyId = 30011;
        private const int UIA_ButtonControlTypeId = 50000;

        private static Thread? _thread;
        private static CancellationTokenSource? _cts;
        private static bool _requested;
        private static readonly object Gate = new();

        public static void Start() {
            lock (Gate) {
                _requested = true;
                if (_thread != null) return;
                _cts = new CancellationTokenSource();
                var owner = _cts;
                _thread = new Thread(() => {
                    try { Run(owner.Token); }
                    finally {
                        lock (Gate) {
                            _thread = null;
                            _cts = null;
                            bool restart = _requested && owner.IsCancellationRequested;
                            owner.Dispose();
                            if (restart) Start();
                        }
                    }
                }) { IsBackground = true, Name = "CaptionUiaProbe" };
                _thread.SetApartmentState(ApartmentState.MTA);
                _thread.Start();
            }
        }

        public static void Stop() {
            lock (Gate) {
                // A provider may still be inside COM. Its worker owns disposal and cannot
                // publish after cancellation, even after the setting is re-enabled.
                _requested = false;
                _cts?.Cancel();
            }
            TrayMinimizeService.ClearCaptionRects();
        }

        private static void Run(CancellationToken ct) {
            int coHr = unchecked((int)0x800401F0);
            try { coHr = CoInitializeEx(IntPtr.Zero, 0); } catch { }
            IUIAutomation? uia = null;
            IntPtr lastHwnd = IntPtr.Zero;
            RECT lastRect = default;
            uint lastDpi = 0;
            long created = 0, nextProbe = 0, lastHeartbeat = 0;
            int probeAttempts = 0;
            try {
                while (!ct.IsCancellationRequested) {
                    try {
                        if (!TrayMinimizeService.IsUiaCaptionProbeActive) {
                            if (lastHwnd != IntPtr.Zero) {
                                TrayMinimizeService.ClearCaptionRects(ct);
                                lastHwnd = IntPtr.Zero;
                                lastRect = default;
                                lastDpi = 0;
                                nextProbe = 0;
                                lastHeartbeat = 0;
                                probeAttempts = 0;
                            }
                            ct.WaitHandle.WaitOne(250);
                            continue;
                        }
                        IntPtr hwnd = GetForegroundWindow();
                        long now = Environment.TickCount64;
                        if (hwnd != IntPtr.Zero && hwnd != GetShellWindow() && hwnd != GetDesktopWindow()) {
                            bool rectOk = GetWindowRect(hwnd, out RECT rc);
                            uint dpi = rectOk ? GetDpiForWindow(hwnd) : 0;
                            bool changed = hwnd != lastHwnd || !rectOk || !SameRect(rc, lastRect) || dpi != lastDpi;
                            if (changed) {
                                TrayMinimizeService.ClearCaptionRects(ct);
                                lastHwnd = hwnd;
                                lastRect = rc;
                                lastDpi = dpi;
                                nextProbe = now;
                                lastHeartbeat = 0;
                                probeAttempts = 0;
                            }
                            // Probe only when the foreground window/geometry changes, with at most
                            // three short retries for a newly opened window. The old 1.2 s periodic
                            // ElementFromPoint probe made XAML title bars (Explorer, Notepad) flash
                            // even though the pointer was not on the caption buttons.
                            if (probeAttempts < 3 && now >= nextProbe) {
                                if (uia != null && now - created >= 60000) {
                                    try { Marshal.FinalReleaseComObject(uia); } catch { }
                                    uia = null;
                                }
                                if (uia == null) {
                                    uia = (IUIAutomation)new CUIAutomation();
                                    created = now;
                                }
                                var rects = Probe(uia, hwnd);
                                if (ct.IsCancellationRequested) return;
                                bool stable = rectOk && hwnd == GetForegroundWindow() && GetWindowRect(hwnd, out var after) &&
                                    SameRect(rc, after) && GetDpiForWindow(hwnd) == dpi && Environment.TickCount64 - now < 1200;
                                ++probeAttempts;
                                if (stable && rects.Count > 0) {
                                    TrayMinimizeService.PublishCaptionRects(hwnd, rects, ct, now);
                                    lastHeartbeat = now;
                                    nextProbe = long.MaxValue;
                                }
                                else {
                                    TrayMinimizeService.ClearCaptionRects(ct);
                                    lastHeartbeat = 0;
                                    nextProbe = probeAttempts >= 3 ? long.MaxValue : now + 400L * probeAttempts;
                                }
                            }
                            else if (lastHeartbeat != 0 && now - lastHeartbeat >= 1000) {
                                // Keep the hit-test cache fresh without calling UIA again.
                                TrayMinimizeService.TouchCaptionRects(hwnd, ct);
                                lastHeartbeat = now;
                            }
                        }
                        else if (lastHwnd != IntPtr.Zero) {
                            TrayMinimizeService.ClearCaptionRects(ct);
                            lastHwnd = IntPtr.Zero;
                            lastRect = default;
                            lastDpi = 0;
                            nextProbe = 0;
                            lastHeartbeat = 0;
                            probeAttempts = 0;
                        }
                    }
                    catch {
                        TrayMinimizeService.ClearCaptionRects(ct);
                        if (uia != null) { try { Marshal.FinalReleaseComObject(uia); } catch { } uia = null; }
                        lastHeartbeat = 0;
                        if (probeAttempts < 3) {
                            ++probeAttempts;
                            nextProbe = probeAttempts >= 3 ? long.MaxValue : Environment.TickCount64 + 400L * probeAttempts;
                        }
                    }
                    ct.WaitHandle.WaitOne(250);
                }
            }
            finally {
                if (uia != null) { try { Marshal.FinalReleaseComObject(uia); } catch { } }
                if (coHr == 0 || coHr == 1) { try { CoUninitialize(); } catch { } }
            }
        }

        private static bool SameRect(RECT a, RECT b) =>
            a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;
        private static List<TrayMinimizeService.CaptionRect> Probe(IUIAutomation uia, IntPtr hwnd) {
            var result = new List<TrayMinimizeService.CaptionRect>();
            if (!GetWindowRect(hwnd, out RECT rc)) return result;
            int width = rc.Right - rc.Left, height = rc.Bottom - rc.Top;
            if (width < 200 || height < 100) return result;
            GetWindowThreadProcessId(hwnd, out uint targetPid);
            if (targetPid == 0) return result;
            uint dpi = GetDpiForWindow(hwnd);
            double scale = Math.Max(1.0, dpi / 96.0);
            int topBand = (int)Math.Round(60 * scale);
            int rightBand = (int)Math.Round(180 * scale);
            int y = rc.Top + (int)Math.Round(20 * scale);
            double[] fracs = { 20, 62, 104 };
            var roles = new HashSet<int>();
            foreach (double f in fracs) {
                int x = rc.Right - (int)Math.Round(f * scale);
                if (x <= rc.Left || x >= rc.Right) continue;
                IUIAutomationElement? el = null;
                try {
                    var point = new POINT { X = x, Y = y };
                    if (GetAncestor(WindowFromPoint(point), 2 /* GA_ROOT */) != hwnd) continue;
                    el = uia.ElementFromPoint(point);
                    if (el == null) continue;
                    object? pidObj = el.GetCurrentPropertyValue(UIA_ProcessIdPropertyId);
                    if (pidObj is not int elPid || elPid != (int)targetPid) continue;
                    object? ctObj = el.GetCurrentPropertyValue(UIA_ControlTypePropertyId);
                    if (ctObj is not int controlType || controlType != UIA_ButtonControlTypeId) continue;
                    string name = (el.GetCurrentPropertyValue(UIA_NamePropertyId) as string) ?? "";
                    string autoId = (el.GetCurrentPropertyValue(UIA_AutomationIdPropertyId) as string) ?? "";
                    int role = CaptionRole(name);
                    if (role == 0) role = CaptionRole(autoId);
                    if (role == 0) continue;
                    if (el.GetCurrentPropertyValue(UIA_BoundingRectanglePropertyId) is not double[] r || r.Length != 4) continue;
                    int left = (int)Math.Round(r[0]), top = (int)Math.Round(r[1]);
                    int right = (int)Math.Round(r[0] + r[2]), bottom = (int)Math.Round(r[1] + r[3]);
                    if (right <= left || bottom <= top) continue;
                    if (right > rc.Right + 2 || left < rc.Right - rightBand) continue;
                    if (top < rc.Top - 2 || bottom > rc.Top + topBand) continue;
                    if (x < left || x >= right || y < top || y >= bottom) continue;
                    if (right - left > Math.Round(64 * scale) || bottom - top > Math.Round(48 * scale)) continue;
                    bool dup = false;
                    foreach (var e in result) {
                        if (Math.Abs(e.Left - left) <= 2 && Math.Abs(e.Top - top) <= 2) { dup = true; break; }
                    }
                    if (!dup && roles.Add(role))
                        result.Add(new TrayMinimizeService.CaptionRect(left, top, right, bottom));
                }
                catch { }
                finally { if (el != null) { try { Marshal.ReleaseComObject(el); } catch { } } }
            }
            // A single Close can be a tab or a document-level action.
            if (roles.Count < 2) result.Clear();
            return result;
        }

        private static int CaptionRole(string raw) {
            string s = raw.Trim().ToLowerInvariant();
            return s switch {
                "minimize" or "minimize window" or "minimizebutton" or "最小化" or "最小化按鈕"
                    or "縮到最小" or "最小化窗口" => 1,
                "maximize" or "maximize window" or "maximizebutton" or "最大化" or "最大化按鈕"
                    or "最大化窗口" or "restore" or "restore down" or "restore window" or "restorebutton"
                    or "还原" or "還原" or "向下还原" or "还原窗口" or "向下还原窗口" or "還原視窗" or "向下還原" => 2,
                "close" or "close window" or "closebutton" or "关闭" or "關閉" or "關閉按鈕"
                    or "关闭窗口" or "關閉視窗" => 3,
                _ => 0
            };
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);
        [DllImport("ole32.dll")] private static extern void CoUninitialize();

        [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")] private class CUIAutomation { }
        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation {
            void CompareElements(); void CompareRuntimeIds(); void GetRootElement(); void ElementFromHandle();
            IUIAutomationElement ElementFromPoint(POINT pt);
        }
        [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement {
            void SetFocus(); void GetRuntimeId(); void FindFirst(); void FindAll(); void FindFirstBuildCache(); void FindAllBuildCache(); void BuildUpdatedCache();
            [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int propertyId);
        }
    }
}
