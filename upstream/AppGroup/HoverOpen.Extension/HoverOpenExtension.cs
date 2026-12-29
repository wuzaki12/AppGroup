#nullable enable
using AppGroup.Extensibility;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HoverOpen;

/// <summary>
/// Background extension: opens an AppGroup group when the cursor rests on its pinned taskbar icon, its tray icon,
/// a desktop shortcut, or either taskbar target. A taskbar pin must target a known group and match the button label
/// unambiguously; a desktop shortcut is matched by its exact .lnk label (with the localized shortcut suffix removed).
/// All work is on one background thread so a slow explorer/UI Automation call can never trip the host's UI-thread watchdog.
/// Since v2.1.0 the hover asks the in-process host to open the group directly ("hovergroup" action); it never sends a
/// synthetic click or starts a second AppGroup.exe process.
/// </summary>
public sealed class HoverOpenExtension : IAppGroupExtension, IGroupAware
{
    private const int DefaultDelayMs = 0;   // must match the manifest default of the "delayMs" setting
    private static volatile int _delayMs = DefaultDelayMs;   // set by Configure (UI thread), read by the hover thread
    private static volatile bool _velocityGuard = true;
    // Values of the "target" setting: must match the manifest options.
    private const string TargetPinned = "Taskbar pinned icon";   // manifest default
    private const string TargetTray = "Tray icon";
    private const string TargetBoth = "Both";
    private static volatile string _target = TargetPinned;
    private static volatile string[] _groupNames = Array.Empty<string>();
    private const int IdlePollMs = 45;          // outside the taskbar: low-power polling
    private const int ActiveTaskbarPollMs = 16; // inside the taskbar: 60 Hz sampling
    private const int ActiveDesktopPollMs = 32;
    private const int DesktopRescanMs = 500;    // full label/index rescan while moving on the desktop
    private const int SurfaceNone = 0;
    private const int SurfaceTaskbar = 1;
    private const int SurfaceDesktop = 2;
    private const double MaxHoverSpeedDipPerMs = 2.0;  // DPI-normalized fast pass-through guard for 0 ms mode
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);
    private static double TaskbarDpiScale() {
        IntPtr h = FindWindowW("Shell_TrayWnd", null);
        uint dpi = h == IntPtr.Zero ? 96u : GetDpiForWindow(h);
        return dpi >= 96 ? dpi / 96.0 : 1.0;
    }
    private const int VkShift = 0x10;
    private static readonly bool s_debug = Environment.GetEnvironmentVariable("APPGROUP_HOVER_DEBUG") == "1";

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;

    public event Action<string, string, string>? ActionRequested;

    // The host calls Configure at startup and again whenever a setting is changed on the settings page.
    public void Configure(HostSettings settings)
    {
        _delayMs = Math.Clamp(settings.GetInt("delayMs", DefaultDelayMs), 0, 500);
        _velocityGuard = settings.GetBool("velocityGuard", true);
        _target = settings.GetString("target", TargetPinned) ?? TargetPinned;
    }
    public Task ShowAsync(ShowRequest request) => Task.CompletedTask;   // handles nothing
    public bool ContainsWindow(IntPtr hwnd) => false;
    public bool IsFlyoutOpen => false;

    // The host sends the group list at startup and when re-enabled: that is the "start" signal (idempotent).
    public void GroupsChanged(IReadOnlyList<GroupInfo> groups)
    {
        _groupNames = groups.Select(g => g.Name).ToArray();
        Start();
    }

    // May run on a non-UI thread after a fault, and when disabled/uninstalled/exiting.
    public void CloseAll()
    {
        lock (_gate) { _cts?.Cancel(); _cts = null; }
        DesktopHitTest.Clear();
    }

    private void Start()
    {
        Trace($"start groups={_groupNames.Length} delay={_delayMs} target={_target}");
        lock (_gate)
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            new Thread(() => Run(token)) { IsBackground = true, Name = "HoverOpen" }.Start();
        }
    }

    private void Run(CancellationToken ct)
    {
        IUIAutomation? uia = null;
        var pinsVersion = new int[1];
        using var pinsWatcher = CreatePinsWatcher(pinsVersion);
        int loadedPinsVersion = -1;
        var pins = new TaskbarPins();
        var desktopVersion = new int[1];
        using var desktopWatcher = CreateDesktopWatchers(desktopVersion);
        int loadedDesktopVersion = -1;
        var desktopPins = new DesktopPins();
        var trayNames = Array.Empty<string>();
        int surface = SurfaceNone;
        string? hovered = null;     // pin path or tray key under the cursor
        IUIAutomationElement? hoverButton = null;
        long since = 0;
        int dwell = _delayMs;   // refreshed each time the cursor enters the taskbar
        bool fired = false;
        bool suppress = true;   // cursor may already be on the icon that was just clicked to start AppGroup
        bool rightSeen = false; // a right click happened since the last hover pass
        long lastMoveTick = 0;
        System.Drawing.Point lastPt = default;
        string lastTarget = "";
        bool desktopPrimaryWasDown = false;
        long lastDesktopScanTick = 0;
        int lastDesktopScanX = 0, lastDesktopScanY = 0;
        bool hasDesktopScan = false;
        System.Drawing.Point lastUiaPt = new(int.MinValue, int.MinValue);
        string cachedUiaName = "", cachedUiaCls = "";
        IUIAutomationElement? cachedUiaEl = null;

        while (!ct.WaitHandle.WaitOne(surface == SurfaceTaskbar ? ActiveTaskbarPollMs : surface == SurfaceDesktop ? ActiveDesktopPollMs : IdlePollMs))
        {
            try
            {
                // Fast part (every 16 ms inside the taskbar): a right click cancels the current hover at once.
                if ((PInvoke.GetAsyncKeyState(SecondaryButton) & 0x8001) != 0)
                {
                    rightSeen = true;
                    if (hovered != null) fired = true;
                }

                if (!PInvoke.GetCursorPos(out var pt)) continue;
                long now = Environment.TickCount64;
                string target = _target;

                int newSurface = SurfaceAt(pt, target);
                if (newSurface == SurfaceNone)
                {
                    surface = SurfaceNone;
                    cachedUiaEl = null; // the same coordinates may host a different button on re-entry
                    hovered = null;
                    hoverButton = null;
                    suppress = false;
                    rightSeen = false;
                    desktopPrimaryWasDown = false;
                    continue;
                }

                bool justEnteredDesktop = newSurface != surface && newSurface == SurfaceDesktop;
                if (newSurface != surface)
                {
                    Trace($"enter {(newSurface == SurfaceDesktop ? "desktop" : "taskbar")} pt={pt.X},{pt.Y} groups={_groupNames.Length} pins={pins.HasGroups}");
                    surface = newSurface;
                    lastTarget = target;
                    trayNames = surface == SurfaceTaskbar && (target == TargetTray || target == TargetBoth) ? _groupNames : Array.Empty<string>();
                    dwell = _delayMs;
                    hovered = null;
                    hoverButton = null;
                    suppress = false;
                    rightSeen = false;
                    // First taskbar touch: let the host wake its popup page while we resolve the pin.
                    if (surface == SurfaceTaskbar) ActionRequested?.Invoke("prewarm", "", "");
                }
                else if (target != lastTarget)
                {
                    lastTarget = target;
                    trayNames = surface == SurfaceTaskbar && (target == TargetTray || target == TargetBoth) ? _groupNames : Array.Empty<string>();
                    hovered = null;
                    hoverButton = null;
                }

                bool primaryDown = (PInvoke.GetAsyncKeyState(PrimaryButton) & 0x8000) != 0;
                bool releasedOnDesktop = surface == SurfaceDesktop && desktopPrimaryWasDown && !primaryDown;
                desktopPrimaryWasDown = surface == SurfaceDesktop && primaryDown;

                if (surface == SurfaceTaskbar) {
                    // Refresh the in-memory pin snapshot only when the watcher saw a change (never per hover).
                    int version = Volatile.Read(ref pinsVersion[0]);
                    if (target != TargetTray && loadedPinsVersion != version && hovered == null)
                    {
                        pins = LoadPins(_groupNames);
                        loadedPinsVersion = version;
                    }
                    if (target == TargetTray)
                    {
                        pins = new TaskbarPins();
                        loadedPinsVersion = version;
                    }
                    if (!pins.HasGroups && trayNames.Length == 0) continue;
                }
                else {
                    // Desktop shortcuts follow the taskbar-pinned target (not Tray-only mode).
                    if (target == TargetTray) continue;
                    int version = Volatile.Read(ref desktopVersion[0]);
                    bool rebuild = justEnteredDesktop || releasedOnDesktop;
                    if (loadedDesktopVersion != version && hovered == null)
                    {
                        desktopPins = LoadDesktopPins(_groupNames);
                        loadedDesktopVersion = version;
                        rebuild = true;
                    }
                    if (!rebuild && now - lastDesktopScanTick >= DesktopRescanMs
                        && (!hasDesktopScan || pt.X != lastDesktopScanX || pt.Y != lastDesktopScanY))
                        rebuild = true;
                    if (rebuild)
                    {
                        DesktopHitTest.Rebuild(desktopPins);
                        lastDesktopScanTick = now;
                        lastDesktopScanX = pt.X;
                        lastDesktopScanY = pt.Y;
                        hasDesktopScan = true;
                    }
                    if (!desktopPins.HasGroups) continue;
                }

                bool isDesktop = surface == SurfaceDesktop;
                string? desktopGroup = isDesktop ? DesktopHitTest.GroupAt(pt.X, pt.Y) : null;
                string name = "";
                string cls = "";
                IUIAutomationElement? element = null;
                bool isTray = false;
                if (!isDesktop) {
                    uia ??= CreateUia();
                    if (pt == lastUiaPt && cachedUiaEl != null) {
                        name = cachedUiaName; cls = cachedUiaCls; element = cachedUiaEl;
                    } else {
                        (name, cls, element) = NameAt(uia, pt);
                        lastUiaPt = pt; cachedUiaName = name; cachedUiaCls = cls; cachedUiaEl = element;
                    }
                    isTray = cls.StartsWith("SystemTray", StringComparison.OrdinalIgnoreCase)
                             || cls == "ToolbarWindow32"
                             || OverTrayFlyout(pt);
                }
                bool needsButtonCheck = surface == SurfaceTaskbar && !isTray;

                string? path = isTray ? MatchTray(trayNames, name)
                              : isDesktop ? (desktopGroup == null ? null : "desktop:" + desktopGroup)
                              : pins.Match(name);

                // Releasing the button (click or dropping a dragged desktop icon) must not open
                // a group immediately; leave this icon before hover can fire again.
                if (releasedOnDesktop && path != null)
                {
                    hovered = path;
                    hoverButton = null;
                    since = now;
                    lastMoveTick = now;
                    lastPt = pt;
                    fired = true;
                    suppress = rightSeen = false;
                    continue;
                }
                if (path != hovered && path != null) Trace($"match path={path} name={name} cls={cls} isTray={isTray}");

                if (path == null) suppress = false;    // off any pin, later hovers fire normally

                if (path != hovered)
                {
                    double entrySpeedDip = 0;
                    if (lastMoveTick > 0 && now > lastMoveTick) {
                        double dx0 = pt.X - lastPt.X, dy0 = pt.Y - lastPt.Y;
                        entrySpeedDip = (Math.Sqrt(dx0 * dx0 + dy0 * dy0) / (now - lastMoveTick)) / TaskbarDpiScale();
                    }
                    hovered = path;
                    hoverButton = path != null && needsButtonCheck ? element : null;
                    since = now;
                    lastMoveTick = now;
                    lastPt = pt;
                    fired = suppress || rightSeen;
                    suppress = rightSeen = false;
                    // In 0ms mode, if the cursor is already settled below the DPI-normalized speed limit, fire immediately on Frame 0!
                    if (path == null || dwell > 0 || (_velocityGuard && entrySpeedDip > MaxHoverSpeedDipPerMs))
                        continue;
                }

                if (path == null)
                {
                    lastMoveTick = now;
                    lastPt = pt;
                    continue;
                }

                // A real click on the icon (manual open) counts as this hover being handled.
                int primary = PInvoke.GetAsyncKeyState(PrimaryButton);
                if (primary < 0) fired = true;

                // A right click (jump list / context menu) cancels the hover until the cursor leaves the icon.
                if (rightSeen) fired = true;
                rightSeen = false;

                // Shift is reserved for the tray-minimize gesture and must not accidentally open a group.
                if ((PInvoke.GetAsyncKeyState(VkShift) & 0x8000) != 0) fired = true;

                // 0 ms mode: stay in Candidate while the cursor is flinging faster than 1.8 px/ms.
                if (!fired && _delayMs == 0 && _velocityGuard)
                {
                    long dt = now - lastMoveTick;
                    if (dt > 0)
                    {
                        double dx = pt.X - lastPt.X;
                        double dy = pt.Y - lastPt.Y;
                        double speedDip = (Math.Sqrt(dx * dx + dy * dy) / dt) / TaskbarDpiScale();
                        lastMoveTick = now;
                        lastPt = pt;
                        if (speedDip > MaxHoverSpeedDipPerMs)
                        {
                            since = now;   // reset the dwell; once the cursor stops, the next frame fires
                            continue;
                        }
                    }
                }
                else
                {
                    lastMoveTick = now;
                    lastPt = pt;
                }

                // Fires once per hover: the cursor has to leave the icon before it can fire again.
                if (!fired && now - since >= dwell)
                {
                    fired = true;
                    if (needsButtonCheck && (hoverButton == null || element == null || !uia!.CompareElements(hoverButton, element))) continue;
                    if ((PInvoke.GetAsyncKeyState(SecondaryButton) & 0x8001) != 0) continue;

                    string? groupName = isTray ? path.Substring("tray:".Length)
                                        : isDesktop ? desktopGroup
                                        : pins.GroupNameForPath(path);
                    if (string.IsNullOrEmpty(groupName)) continue;

                    int cx = pt.X, cy = pt.Y;
                    if (surface == SurfaceTaskbar && !isTray && hoverButton != null)
                    {
                        var r = hoverButton.CurrentBoundingRectangle;
                        if (r.right > r.left && r.bottom > r.top)
                        {
                            cx = (r.left + r.right) / 2;
                            cy = (r.top + r.bottom) / 2;
                        }
                    }

                    // UIA and shortcut resolution may have yielded to a new strip, a drag, or cancellation.
                    if (ct.IsCancellationRequested || !PInvoke.GetCursorPos(out var latest) ||
                        (surface == SurfaceTaskbar && (latest != pt || !OverTaskbar(latest) ||
                            (PInvoke.GetAsyncKeyState(PrimaryButton) & 0x8000) != 0 ||
                            (PInvoke.GetAsyncKeyState(SecondaryButton) & 0x8000) != 0)) ||
                        (surface == SurfaceDesktop && StripAt(latest)))
                    {
                        hovered = null;
                        hoverButton = cachedUiaEl = null;
                        continue;
                    }
                    if (ActionRequested != null)
                    {
                        // The host opens the group in-process. No SendInput, no second AppGroup.exe.
                        Trace($"fire group={groupName} at={cx},{cy}");
                        ActionRequested("hovergroup", groupName, $"{cx},{cy}");
                    }
                    else
                    {
                        // Compatibility fallback for an older host that does not consume ActionRequested.
                        int fallbackPrimary = PInvoke.GetAsyncKeyState(PrimaryButton);
                        if (fallbackPrimary >= 0 && (isTray || (fallbackPrimary & 1) == 0)) ClickAtCursor();
                    }
                }
            }
            catch (Exception ex)
            {
                if (hoverButton != null) fired = true;
                Trace($"error {ex.GetType().Name}: {ex.Message}");
                Debug.WriteLine($"HoverOpen: {ex.Message}");
            }
        }
    }

    private static void Trace(string message)
    {
        if (!s_debug) return;
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "hoveropen_debug.log"), $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}"); }
        catch { }
    }

    // GetAsyncKeyState and SendInput both work on physical buttons, so follow the "swap primary and
    // secondary buttons" setting ourselves. Read on each use: it can change while we are running.
    private static bool ButtonsSwapped => PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_SWAPBUTTON) != 0;
    private static int PrimaryButton => ButtonsSwapped ? 0x02 : 0x01;     // VK_RBUTTON : VK_LBUTTON
    private static int SecondaryButton => ButtonsSwapped ? 0x01 : 0x02;

    // Only used when an older host does not consume the hovergroup action.
    private static void ClickAtCursor()
    {
        bool swapped = ButtonsSwapped;
        var down = new INPUT { type = INPUT_TYPE.INPUT_MOUSE };
        down.Anonymous.mi.dwFlags = swapped ? MOUSE_EVENT_FLAGS.MOUSEEVENTF_RIGHTDOWN : MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTDOWN;
        var up = down;
        up.Anonymous.mi.dwFlags = swapped ? MOUSE_EVENT_FLAGS.MOUSEEVENTF_RIGHTUP : MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTUP;
        PInvoke.SendInput(new[] { down, up }, Marshal.SizeOf<INPUT>());
    }

    private static IUIAutomation CreateUia()
    {
        PInvoke.CoCreateInstance<IUIAutomation>(typeof(CUIAutomation).GUID, null, CLSCTX.CLSCTX_INPROC_SERVER, out var uia).ThrowOnFailure();
        return uia;
    }

    // Name of the UI Automation element under the cursor. A pinned button is named after its shortcut
    // ("Work"), a running one adds a suffix ("Work - 1 running window").
    private static (string Name, string Class, IUIAutomationElement? Element) NameAt(IUIAutomation uia, System.Drawing.Point pt)
    {
        var el = uia.ElementFromPoint(pt);
        var walker = uia.RawViewWalker;
        string cls = "";
        try {
            for (int i = 0; i < 4 && el != null; i++)
            {
                if (cls.Length == 0)
                {
                    var cb = el.CurrentClassName;
                    try { cls = cb.ToString() ?? ""; } finally { PInvoke.SysFreeString(cb); }
                }
                var bstr = el.CurrentName;
                string name;
                try { name = bstr.ToString() ?? ""; }
                finally { PInvoke.SysFreeString(bstr); }
                if (name.Length > 0) return (name, cls, el);
                var parent = walker.GetParentElement(el);
                Marshal.ReleaseComObject(el);
                el = parent;
            }
            if (el != null) Marshal.ReleaseComObject(el);
            return ("", cls, null);
        }
        finally {
            if (walker != null) Marshal.ReleaseComObject(walker);
        }
    }

    // A tray icon is named after its tooltip. Only an exact group name counts.
    private static string? MatchTray(string[] names, string name)
    {
        foreach (var n in names)
            if (name.Equals(n, StringComparison.OrdinalIgnoreCase))
                return "tray:" + n;
        return null;
    }

    private static int SurfaceAt(System.Drawing.Point pt, string target)
    {
        if (OverTaskbar(pt)) return SurfaceTaskbar;
        if (OverDesktop(pt) && !string.Equals(target, TargetTray, StringComparison.OrdinalIgnoreCase))
            return SurfaceDesktop;
        return SurfaceNone;
    }

    // True only when the topmost window under the cursor is the desktop icon list itself
    // (Progman/SHELLDLL_DefView/SysListView32 on the primary desktop, or a WorkerW host
    // that owns SHELLDLL_DefView). Covered desktops return false so a background window
    // never triggers desktop hover.
    private static bool OverDesktop(System.Drawing.Point pt)
    {
        var hit = PInvoke.WindowFromPoint(pt);
        if (hit.IsNull) return false;
        var root = PInvoke.GetAncestor(hit, GET_ANCESTOR_FLAGS.GA_ROOT);
        if (root.IsNull) return false;
        if (root == PInvoke.FindWindow("Progman", null)) return true;
        return !PInvoke.FindWindowEx(root, HWND.Null, "SHELLDLL_DefView", null).IsNull;
    }

    private static IEnumerable<string> DesktopFolders()
    {
        string user = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrEmpty(user)) yield return user;
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.IsNullOrEmpty(common) && !string.Equals(user, common, StringComparison.OrdinalIgnoreCase))
            yield return common;
    }

    private sealed class WatcherSet : IDisposable
    {
        private readonly List<FileSystemWatcher> _watchers;
        public WatcherSet(List<FileSystemWatcher> watchers) => _watchers = watchers;
        public void Dispose()
        {
            foreach (var w in _watchers) { try { w.Dispose(); } catch { } }
        }
    }

    private static IDisposable? CreateDesktopWatchers(int[] version)
    {
        var watchers = new List<FileSystemWatcher>();
        foreach (string dir in DesktopFolders()) {
            try {
                if (!Directory.Exists(dir)) continue;
                var watcher = new FileSystemWatcher(dir, "*.lnk") {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                void Mark(object? sender, FileSystemEventArgs e) => Interlocked.Increment(ref version[0]);
                watcher.Created += Mark;
                watcher.Deleted += Mark;
                watcher.Changed += Mark;
                watcher.Renamed += (sender, e) => Interlocked.Increment(ref version[0]);
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
            }
            catch (Exception ex) { Debug.WriteLine($"HoverOpen desktop watcher: {ex.Message}"); }
        }
        return watchers.Count == 0 ? null : new WatcherSet(watchers);
    }

    // Read desktop group shortcuts from the per-user and public desktop folders.
    // Only called on entering the desktop after a change; never on every hover frame.
    private static DesktopPins LoadDesktopPins(string[] groupNames)
    {
        var pins = new DesktopPins();
        dynamic? shell = null;
        foreach (string dir in DesktopFolders()) {
            if (!Directory.Exists(dir)) continue;
            string[] files;
            try { files = Directory.GetFiles(dir, "*.lnk"); }
            catch (Exception ex) { Debug.WriteLine($"HoverOpen desktop: {ex.Message}"); continue; }
            foreach (string file in files) {
                try {
                    shell ??= Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                    dynamic link = shell.CreateShortcut(file);
                    string target = link.TargetPath ?? "";
                    string args = link.Arguments ?? "";
                    pins.Add(file, target, args, groupNames);
                }
                catch (Exception ex) { Debug.WriteLine($"HoverOpen desktop shortcut {file}: {ex.Message}"); }
            }
        }
        return pins;
    }

    // True when the topmost window under the cursor is the hidden-icons (^) flyout.
    private static bool OverTrayFlyout(System.Drawing.Point pt)
    {
        var root = PInvoke.GetAncestor(PInvoke.WindowFromPoint(pt), GET_ANCESTOR_FLAGS.GA_ROOT);
        return !root.IsNull &&
               (root == PInvoke.FindWindow("TopLevelWindowForOverflowXamlIsland", null) ||   // Windows 11
                root == PInvoke.FindWindow("NotifyIconOverflowWindow", null));              // Windows 10
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetPropW(HWND hwnd, string key);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(HWND hwnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(HWND hwnd, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(HWND hwnd, out uint pid);

    private static bool StripAt(System.Drawing.Point pt)
    {
        var hit = PInvoke.WindowFromPoint(pt);
        if (hit.IsNull) return false;
        if (GetPropW(hit, "AppGroup.RightStrip.v1") == (IntPtr)1) return true;
        // ShowInTaskbar=false may create a hidden owner above the marked WinForms root.
        var root = PInvoke.GetAncestor(hit, GET_ANCESTOR_FLAGS.GA_ROOT);
        if (!root.IsNull && IsStripRoot(root)) return true;
        var owner = PInvoke.GetAncestor(hit, GET_ANCESTOR_FLAGS.GA_ROOTOWNER);
        return !owner.IsNull && owner != root && IsStripRoot(owner);
    }

    private static bool IsStripRoot(HWND root)
    {
        if (GetPropW(root, "AppGroup.RightStrip.v1") == (IntPtr)1) return true;
        // Compatibility with an independently running older strip. Never ask our own UI thread for text.
        if (GetWindowThreadProcessId(root, out uint pid) == 0 || pid == (uint)Environment.ProcessId) return false;
        var buffer = new System.Text.StringBuilder(96);
        if (GetClassNameW(root, buffer, buffer.Capacity) <= 0 ||
            !buffer.ToString().StartsWith("WindowsForms10.", StringComparison.Ordinal)) return false;
        buffer.Clear();
        return GetWindowTextW(root, buffer, buffer.Capacity) > 0 && buffer.ToString() == "AppGroupRightStrip";
    }

    // Cheap pre-check so UI Automation is only called while the cursor is over a taskbar or the tray flyout.
    private static bool OverTaskbar(System.Drawing.Point pt)
    {
        // Enumerate each class from HWND.Null. Z order relative to the primary is not stable.
        foreach (string cls in TaskbarClasses)
        {
            var h = HWND.Null;
            while (!(h = PInvoke.FindWindowEx(HWND.Null, h, cls, null)).IsNull)
            {
                if (PInvoke.GetWindowRect(h, out var r) && pt.X >= r.left && pt.X < r.right && pt.Y >= r.top && pt.Y < r.bottom)
                    return !StripAt(pt);
            }
        }
        return _target != TargetPinned && OverTrayFlyout(pt) && !StripAt(pt);
    }

    private static readonly string[] TaskbarClasses = { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    private static string PinnedDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    private static FileSystemWatcher? CreatePinsWatcher(int[] version)
    {
        try
        {
            string dir = PinnedDirectory;
            if (!Directory.Exists(dir)) return null;
            var watcher = new FileSystemWatcher(dir, "*.lnk") {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            void Mark(object? sender, FileSystemEventArgs e) => Interlocked.Increment(ref version[0]);
            watcher.Created += Mark;
            watcher.Deleted += Mark;
            watcher.Changed += Mark;
            watcher.Renamed += (sender, e) => Interlocked.Increment(ref version[0]);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"HoverOpen pins watcher: {ex.Message}");
            return null;
        }
    }

    // Keep other pins too: their names can rule out a click on an unrelated app.
    // Only called on startup and after a pinned-shortcut change, never on the hover path.
    private static TaskbarPins LoadPins(string[] groupNames)
    {
        var pins = new TaskbarPins();
        string dir = PinnedDirectory;
        if (!Directory.Exists(dir)) return pins;

        string[] files;
        try { files = Directory.GetFiles(dir, "*.lnk"); }
        catch (Exception ex) { Debug.WriteLine($"HoverOpen pins: {ex.Message}"); return pins; }

        dynamic? shell = null;
        foreach (var file in files)
        {
            try
            {
                shell ??= Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                dynamic link = shell.CreateShortcut(file);
                string target = link.TargetPath ?? "";
                string args = (link.Arguments ?? "").Trim();
                pins.Add(file, target, args, groupNames);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"HoverOpen pin {file}: {ex.Message}");
                pins.Add(file, "", "", groupNames);   // unreadable shortcut can still veto a click
            }
        }
        return pins;
    }
}
