using AppGroup.Extensibility;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using WinRT.Interop;
using WinUIEx;
using File = System.IO.File;

namespace AppGroup {
    public class PathData {
        public string Tooltip { get; set; }
        public string Args { get; set; }
        public string Icon { get; set; }
    }

    public class GroupData {
        public required string GroupIcon { get; set; }
        public required string GroupName { get; set; }
        public bool GroupHeader { get; set; }
        public int GroupCol { get; set; }
        public int GroupId { get; set; }
        public bool ShowLabels { get; set; } = false;
        public int LabelSize { get; set; } = 12;
        public string LabelPosition { get; set; } = "Bottom";
        public string HeaderPosition { get; set; } = "Top";
        public string Layout { get; set; } = "Default";
        public bool OpenDirectly { get; set; } = true;
        public bool ShowTooltips { get; set; } = true;
        public bool ShowEditButton { get; set; } = true;

        public bool ShowOnTray { get; set; } = false;
        public string SortMode { get; set; } = "Manual";
        public string IconSize { get; set; } = "Normal";
        public Dictionary<string, PathData> Path { get; set; }
    }

    public class PopupItem : INotifyPropertyChanged {
        public string Path { get; set; }
        public string Name { get; set; }
        public string ToolTip { get; set; }
        // What the hover tooltip shows. null = no tooltip (group option "Tooltips" off). ToolTip itself stays: labels and "Copy name" use it.
        public string TipText { get; set; }
        public string Args { get; set; }
        public string IconPath { get; set; }
        public string CustomIconPath { get; set; }

        private BitmapImage _icon;
        public BitmapImage Icon {
            get => _icon;
            set {
                if (_icon != value) {
                    _icon = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
                }
            }
        }
        public event PropertyChangedEventHandler PropertyChanged;
        public bool IsSubgroup { get; set; }
        public string SubgroupName { get; set; }

        public bool IsFolder { get; set; }
        public string FolderPath { get; set; }

        private Brush? _badgeBrush;
        public Brush? BadgeBrush => _badgeBrush;
        public Visibility BadgeVisibility => _badgeBrush == null ? Visibility.Collapsed : Visibility.Visible;
        internal void SetBadge(Brush? b) {
            if (ReferenceEquals(_badgeBrush, b)) return;
            _badgeBrush = b;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeBrush)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeVisibility)));
        }

        // Second slot: round badge on the icon's top-right corner (ItemBadge.Shape = "dot"), e.g. notifications.
        private Brush? _dotBrush;
        public Brush? DotBrush => _dotBrush;
        public Visibility DotVisibility => _dotBrush == null ? Visibility.Collapsed : Visibility.Visible;
        internal void SetDotBadge(Brush? b) {
            if (ReferenceEquals(_dotBrush, b)) return;
            _dotBrush = b;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DotBrush)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DotVisibility)));
        }
        // True while an extension popup (nested group / folder) opened from this item is showing: the item keeps its highlight.
        private bool _subOpen;
        public bool SubOpen {
            get => _subOpen;
            set {
                if (_subOpen == value) return;
                _subOpen = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SubOpen)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HotVisibility)));
            }
        }
        private bool _menuOpen;
        public bool MenuOpen {
            get => _menuOpen;
            set {
                if (_menuOpen == value) return;
                _menuOpen = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MenuOpen)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HotVisibility)));
            }
        }
        public Visibility HotVisibility => _subOpen || _menuOpen ? Visibility.Visible : Visibility.Collapsed;

    }

    public sealed partial class PopupWindow : Window {
        // Set per group by ApplyIconSize (Small / Normal / Large)
        private int BUTTON_SIZE = 40;
        private int BUTTON_SIZE_WITH_LABEL = 56;
        private int BUTTON_HEIGHT_HORIZONTAL_LABEL = 40;
        private int BUTTON_WIDTH_HORIZONTAL_LABEL = 180;
        private int ICON_SIZE = 24;
        private string _iconSizeName = "Normal";
        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }
        // Returns true when the size changed, so the item templates must be rebuilt
        private bool ApplyIconSize(string name) {
            name = string.IsNullOrEmpty(name) ? "Normal" : name;
            if (name == _iconSizeName) return false;
            var m = IconMetrics.For(name);
            BUTTON_SIZE = m.Button;
            BUTTON_SIZE_WITH_LABEL = m.ButtonLabel;
            BUTTON_HEIGHT_HORIZONTAL_LABEL = m.HeightH;
            BUTTON_WIDTH_HORIZONTAL_LABEL = m.WidthH;
            ICON_SIZE = m.Icon;
            _iconSizeName = name;
            return true;
        }
        private const int BUTTON_MARGIN = 4;
        private const int DEFAULT_LABEL_SIZE = 12;
        private const string DEFAULT_LABEL_POSITION = "Bottom";
        private bool _hasBeenLoaded = false;

        private IntPtr _hwnd;
        private IntPtr _oldWndProc;
        private NativeMethods.WndProcDelegate _newWndProc;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly WindowHelper _windowHelper;
        private ObservableCollection<PopupItem> PopupItems = new ObservableCollection<PopupItem>();
        private Dictionary<string, GroupData> _groups;
        private GridView _gridView;
        private PopupItem _clickedItem;
        private int _groupId;
        internal string _groupFilter = null;
        private NativeMethods.POINT? _receivedCursorPos;
        private bool _anyGroupDisplayed;
        private DataTemplate _itemTemplate;
        private DataTemplate _itemTemplateWithLabel;
        private DataTemplate _itemTemplateHorizontalLabel;
        // Bar under the icon (default ItemBadge shape), e.g. a running indicator.
        private const string BadgeDot = @"<Border Width=""6"" Height=""3"" CornerRadius=""1.5"" VerticalAlignment=""Bottom"" HorizontalAlignment=""Center""
    Margin=""0,0,0,1"" IsHitTestVisible=""False"" Visibility=""{Binding BadgeVisibility}"" Background=""{Binding BadgeBrush}""/>";
        // Round badge on the icon's top-right corner (ItemBadge.Shape = "dot"), as in 1.6.0.
        private static string NotifDotXaml(string margin) =>
            $@"<Ellipse Width=""9"" Height=""9"" Fill=""{{Binding DotBrush}}"" Stroke=""#B0000000"" StrokeThickness=""1""
                     HorizontalAlignment=""Right"" VerticalAlignment=""Top"" Margin=""{margin}""
                     IsHitTestVisible=""False"" Visibility=""{{Binding DotVisibility}}"" />";
        private const string HotBg = @"<Border Visibility=""{Binding HotVisibility}"" CornerRadius=""5"" Margin=""-4"" Background=""{ThemeResource SubtleFillColorSecondaryBrush}"" IsHitTestVisible=""False""/>";
        private ItemsPanelTemplate _panelTemplate;
        private ItemsPanelTemplate _panelTemplateWithLabel;
        private ItemsPanelTemplate _panelTemplateHorizontalLabel;
        private const string ClickTarget = "popup.item.click";
        private string _sortMode = "Manual";
        private bool _showLabels = false;
        private bool _showTooltips = true;
        private int _labelSize = DEFAULT_LABEL_SIZE;
        private string _labelPosition = DEFAULT_LABEL_POSITION;
        private int _currentColumns = 1;

        private string iconGroup;
        private static readonly object TaskbarQueueGate = new();
        private static Task _taskbarTail = Task.CompletedTask;
        private int _taskbarIconGeneration;   // UI thread writes; icon jobs read with Volatile.Read
        private static string _cachedAppFolderPath;
        private static string _cachedLastOpenPath;
        private UISettings _uiSettings;
        private bool _isUISettingsSubscribed = false;


        private CancellationTokenSource _iconLoadCts = new CancellationTokenSource();
        private readonly List<Task> _backgroundTasks = new List<Task>();

        private bool useFileMode = false;
        private NativeMethods.SubclassProc _subclassProc;
        private const int SUBCLASS_ID = 1;
        private readonly Dictionary<string, PopupWindow> _openSubPopups = new Dictionary<string, PopupWindow>();
        private PopupWindow _parentPopup = null;
        private Storyboard _entranceStoryboard;
        private bool _entranceStarted = false;
        private bool _wasLaunchedFromTaskbar = false;
        private readonly SemaphoreSlim _loadConfigGate = new SemaphoreSlim(1, 1);
        // Set while a hover action is activating the window and loading its config explicitly.
        // The activation event fires during ForceForegroundWindow and would otherwise start a
        // second LoadConfiguration for the same open.
        private bool _suppressActivationLoad;
        private bool _isFlyoutOpen = false;
        private bool _isClosing = false;
        // One decision for the lifetime of the accepted open, including all exit paths.
        private bool IsFastHoverReveal { get; set; }
        private bool _stripPresentation; // strip opens must leave native shortcut artwork alone
        private NativeMethods.POINT? _openAnchor;
        private TaskCompletionSource<bool> _closeTcs;
        private readonly CancellationTokenSource _windowCts = new CancellationTokenSource();
        private static readonly SemaphoreSlim _iconLoadSemaphore = new SemaphoreSlim(6, 6);
        private static BitmapImage _placeholderIcon;

        private static NativeMethods.POINT _lastClickPos;
        private static IntPtr _mouseHookHandle;
        private static NativeMethods.LowLevelMouseProc _mouseHookProc;
        private static Thread _mouseHookThread;

        private static bool _isPopupCurrentlyOpen = false;
        private static int _openSeq;
        private int _slideSeq;
        private static DateTime _lastHiddenAt = DateTime.MinValue;
        private const int SLIDE_EXTRA_OFFSET = 60;
        private bool _cardLayoutActive;
        private static bool _extActionsHooked;
        private static DateTime _lastClickAt = DateTime.MinValue;
        public PopupWindow(string groupFilter = null) {
            InitializeComponent();
            _unfollowDirection = Loc.FollowDirection(MainGrid);

            StartMouseHook();
            _groupFilter = groupFilter;
            this.Title = "Popup Window";

            _windowHelper = new WindowHelper(this);
            _windowHelper.SetSystemBackdrop(WindowHelper.BackdropType.AcrylicBase);
            _windowHelper.IsMaximizable = false;
            _windowHelper.IsMinimizable = false;
            _windowHelper.IsResizable = true;
            _windowHelper.HasBorder = true;
            _windowHelper.HasTitleBar = false;
            _windowHelper.IsAlwaysOnTop = true;


            NativeMethods.PositionWindowOffScreen(this.GetWindowHandle());
            var initial = GetOffscreenSize();
            this.AppWindow.Resize(initial);
            this.Hide();
            int disableTransitions = 1;
            NativeMethods.DwmSetWindowAttribute(this.GetWindowHandle(),
                NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTransitions, sizeof(int));
            InitializeTemplates();
            SetWindowIcon();

            if (!useFileMode) {
                _hwnd = WindowNative.GetWindowHandle(this);
                SubclassWindow();
            }

            //try { this.AppWindow.IsShownInSwitchers = false; } catch (NotImplementedException) { }
            this.Activated += Window_Activated;
            MainGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnAnyPointerPressed), true);
            HookExtensionActions();
        }
        private void HookExtensionActions() {
            if (_extActionsHooked) return;
            _extActionsHooked = true;
            ExtensionManager.ActionRequested += (extId, action, a, b) =>
       DispatcherQueue.TryEnqueue(() => HandleExtensionAction(extId, action, a, b));
        }

        private bool _switchersHidden;
        private void HideFromSwitchers() {
            if (_switchersHidden) return;
            try { this.AppWindow.IsShownInSwitchers = false; _switchersHidden = true; }   // PopupWindow: this.AppWindow.IsShownInSwitchers
            catch (NotImplementedException ex) { System.Diagnostics.Debug.WriteLine($"IsShownInSwitchers: {ex.Message}"); }   // tried again on the next activation
        }
        private void HandleExtensionAction(string extId, string action, string a, string b) {
            BuildConstants.TracePopup($"action ext={extId} action={action} a={a} b={b}");
            if (action == "close") {
                var host = RootHost ?? this;
                host.DispatcherQueue.TryEnqueue(() => host.CloseAllPopups());
                return;
            }
            if (action == "opengroup" || action == "clickgroup") {
                NativeMethods.POINT? at = null;
                var p = b?.Split(',');
                if (p is { Length: 2 } && int.TryParse(p[0].Trim(), out int x) && int.TryParse(p[1].Trim(), out int y))
                    at = new NativeMethods.POINT { X = x, Y = y };
                _ = OpenGroupAtAsync(a, at, fromClick: action == "clickgroup", source: extId);
                return;
            }
            if (action == "hovergroup") {
                if (RightStripService.CursorOverStrip()) return; // stale native pin candidate
                NativeMethods.POINT? at = null;
                var p = b?.Split(',');
                if (p is { Length: 2 } && int.TryParse(p[0].Trim(), out int x) && int.TryParse(p[1].Trim(), out int y))
                    at = new NativeMethods.POINT { X = x, Y = y };
                _ = OpenGroupAtAsync(a, at, fromClick: false, source: "HoverOpen");
                return;
            }
            if (action == "prewarm") {
                if (!_prewarming) _ = WarmMetadataAsync();
                return;
            }
            OnNestedAction(action, a, b);
        }

        private bool _prewarming;
        private async Task WarmMetadataAsync() {
            _prewarming = true;
            try {
                var groups = await Task.Run(() => GroupModelCache.GetOrLoadGroups(JsonConfigHelper.GetDefaultConfigPath(), JsonOptions));
                if (groups == null) return;
                foreach (var group in groups.Values) {
                    if (_disposed || _isPopupCurrentlyOpen) break;
                    if (group.Path != null) await GroupModelCache.WarmPathsAsync(group.Path.Keys);
                }
            }
            catch (Exception ex) { Debug.WriteLine($"Metadata preload: {ex.Message}"); }
            finally { _prewarming = false; }
        }

        internal async Task PreloadLastGroupAsync(string preferredGroup) {
            try {
                // No writes to _groups or _groupFilter. An open may have won during the startup delay.
                var groups = await Task.Run(() => GroupModelCache.GetOrLoadGroups(JsonConfigHelper.GetDefaultConfigPath(), JsonOptions));
                if (groups == null) return;
                foreach (var group in groups.Values.OrderByDescending(g =>
                             string.Equals(g.GroupName, preferredGroup, StringComparison.OrdinalIgnoreCase))) {
                    if (_disposed) return;
                    if (group.Path == null) continue;
                    await GroupModelCache.WarmPathsAsync(group.Path.Keys);
                    foreach (var kv in group.Path) {
                        if (_disposed) return;
                        await WarmIconAsync(kv.Key, kv.Value?.Icon);
                    }
                }
            }
            catch (Exception ex) { Debug.WriteLine($"Icon preload: {ex.Message}"); }
        }

        private async Task WarmIconAsync(string path, string? customIconPath) {
            try {
                string? iconPath = await Task.Run(async () => {
                    if (!string.IsNullOrWhiteSpace(customIconPath) && File.Exists(customIconPath)) return customIconPath;
                    if (Directory.Exists(path) || ShellPlaces.IsPlace(path)) return await IconCache.GetFolderIconPathAsync(path);
                    if (Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase))
                        return await IconHelper.GetUrlFileIconAsync(path);
                    return await IconCache.GetIconPathAsync(path);
                });
                if (!_disposed && !string.IsNullOrEmpty(iconPath))
                    await MemoryIconBank.GetOrLoadAsync(iconPath, ICON_SIZE * 2);
            }
            catch (Exception ex) {
                Debug.WriteLine($"WarmIconAsync {path}: {ex.Message}");
            }
        }
        // Windows holds every mouse event until the thread that installed a low-level hook has handled it,
        // so the hook gets its own thread: a busy UI thread must not make the mouse stutter.
        private static void StartMouseHook() {
            if (_mouseHookThread != null) return;
            _mouseHookThread = new Thread(() => {
                _mouseHookProc = MouseHookCallback;
                _mouseHookHandle = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WH_MOUSE_LL,
                    _mouseHookProc,
                    NativeMethods.GetModuleHandle(null),
                    0);
                if (_mouseHookHandle == IntPtr.Zero) {
                    Debug.WriteLine($"Mouse hook failed: {Marshal.GetLastWin32Error()}");
                    return;
                }
                // The callback is delivered through this message loop; it runs until the process exits.
                while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            }) { IsBackground = true, Name = "MouseHook", Priority = ThreadPriority.AboveNormal };
            _mouseHookThread.Start();
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct HookThreadMessage {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public NativeMethods.POINT pt;
        }
        [DllImport("user32.dll", EntryPoint = "GetMessageW")]
        private static extern int GetMessage(out HookThreadMessage msg, IntPtr hWnd, uint min, uint max);

        private static IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam) {
            if (nCode >= 0 && wParam == (IntPtr)NativeMethods.WM_LBUTTONDOWN) {
                var hook = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                _lastClickPos = hook.pt;
                _lastClickAt = DateTime.Now;
            }
            return NativeMethods.CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
        }
        // Reserve only a small hidden surface. InitializeWindow sizes to content before showing.
        private static SizeInt32 GetOffscreenSize() => new SizeInt32(64, 64);

        private void AnimateWindowSlideUp(IntPtr hWnd, NativeMethods.POINT? cursorOverride) {
            // Both slides belong to the window dispatcher. A worker must never hold a
            // lock across SetWindowPos while the owning thread is trying to cancel it.
            int slideSeq = ++_slideSeq;
            NativeMethods.SetWindowPos(hWnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

            NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT rect);
            int finalX = rect.left;
            int finalY = rect.top;
            int windowWidth = rect.right - rect.left;
            int windowHeight = rect.bottom - rect.top;

            NativeMethods.POINT cursor = cursorOverride.HasValue
                ? cursorOverride.Value
                : (NativeMethods.GetCursorPos(out var p) ? p : default);

            IntPtr monitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };
            NativeMethods.GetMonitorInfo(monitor, ref mi);

            bool workEqualsMonitor =
                mi.rcWork.top == mi.rcMonitor.top && mi.rcWork.bottom == mi.rcMonitor.bottom &&
                mi.rcWork.left == mi.rcMonitor.left && mi.rcWork.right == mi.rcMonitor.right;

            int startX = finalX;
            int startY = finalY;

            if (!workEqualsMonitor) {
                if (mi.rcWork.left > mi.rcMonitor.left) startX = finalX - windowWidth;
                else if (mi.rcWork.right < mi.rcMonitor.right) startX = finalX + windowWidth;
                else if (mi.rcWork.top > mi.rcMonitor.top) startY = finalY - windowHeight;
                else startY = finalY + windowHeight + SLIDE_EXTRA_OFFSET;
            }
            else {
                startY = finalY + windowHeight + SLIDE_EXTRA_OFFSET;
            }

            NativeMethods.SetWindowPos(hWnd, IntPtr.Zero, startX, startY, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            NativeMethods.ShowWindow(hWnd, NativeMethods.SW_SHOWNOACTIVATE);
            Debug.WriteLine($"[Slide] topmost={IsTopmost(hWnd)} isForeground={NativeMethods.GetForegroundWindow() == hWnd}");

            int intervalMs = GetRefreshIntervalMs(hWnd);
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(intervalMs);
            long start = Stopwatch.GetTimestamp();
            timer.Tick += (_, _) => {
                if (_windowCts.IsCancellationRequested || slideSeq != _slideSeq) {
                    timer.Stop();
                    return;
                }
                double t = Math.Min(1.0, Stopwatch.GetElapsedTime(start).TotalMilliseconds / 200.0);
                double ease = t >= 1 ? 1.0 : 1 - Math.Pow(2, -10 * t);
                int currentX = (int)Math.Round(startX + (finalX - startX) * ease);
                int currentY = (int)Math.Round(startY + (finalY - startY) * ease);
                if (t >= 1) timer.Stop();
                NativeMethods.SetWindowPos(hWnd, t >= 1 ? NativeMethods.HWND_TOPMOST : IntPtr.Zero,
                    currentX, currentY, 0, 0, NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
                    (t >= 1 ? 0u : NativeMethods.SWP_NOZORDER));
            };
            timer.Start();
        }

        private static BitmapImage GetOrCreatePlaceholder() {
            if (_placeholderIcon != null) return _placeholderIcon;

            _placeholderIcon = new BitmapImage();
            return _placeholderIcon;
        }

        private void AnimateWindowSlideDown(IntPtr hWnd, Action onComplete) {
            Trace("slide-down-start");

            int sequence = ++_slideSeq;
            NativeMethods.SetWindowPos(hWnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

            NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT rect);
            int startX = rect.left;
            int startY = rect.top;
            int windowWidth = rect.right - rect.left;
            int windowHeight = rect.bottom - rect.top;

            NativeMethods.GetCursorPos(out NativeMethods.POINT cursor);
            IntPtr monitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };
            NativeMethods.GetMonitorInfo(monitor, ref mi);

            bool workEqualsMonitor =
                mi.rcWork.top == mi.rcMonitor.top && mi.rcWork.bottom == mi.rcMonitor.bottom &&
                mi.rcWork.left == mi.rcMonitor.left && mi.rcWork.right == mi.rcMonitor.right;

            int endX = startX, endY = startY;
            if (!workEqualsMonitor) {
                if (mi.rcWork.left > mi.rcMonitor.left) endX = startX - windowWidth;
                else if (mi.rcWork.right < mi.rcMonitor.right) endX = startX + windowWidth;
                else if (mi.rcWork.top > mi.rcMonitor.top) endY = startY - windowHeight;
                else endY = startY + windowHeight + SLIDE_EXTRA_OFFSET;
            }
            else {
                endY = startY + windowHeight + SLIDE_EXTRA_OFFSET;
            }

            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(GetRefreshIntervalMs(hWnd));
            long start = Stopwatch.GetTimestamp();
            timer.Tick += (_, _) => {
                if (_windowCts.IsCancellationRequested || sequence != _slideSeq) {
                    timer.Stop();
                    onComplete?.Invoke();
                    return;
                }
                double t = Math.Min(1.0, Stopwatch.GetElapsedTime(start).TotalMilliseconds / 150.0);
                double ease = 1 - Math.Sqrt(1 - t * t);
                int currentX = (int)(startX + (endX - startX) * ease);
                int currentY = (int)(startY + (endY - startY) * ease);
                NativeMethods.SetWindowPos(hWnd, IntPtr.Zero, currentX, currentY, 0, 0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
                if (t >= 1) {
                    timer.Stop();
                    onComplete?.Invoke();
                }
            };
            timer.Start();
        }

        private DispatcherQueueTimer? _badgeTimer;
        private static readonly Dictionary<string, Brush> _badgeBrushes = new(StringComparer.OrdinalIgnoreCase);
        private const string BadgeTarget = "popup.item";

        private void StartBadgeRefresh() {
            if (!ExtensionManager.HasDecorators(BadgeTarget)) return;
            RefreshBadges();
            if (_badgeTimer == null) {
                _badgeTimer = DispatcherQueue.CreateTimer();
                _badgeTimer.Interval = TimeSpan.FromSeconds(2);
                _badgeTimer.Tick += (_, _) => {
                    if (_windowCts.IsCancellationRequested) { _badgeTimer?.Stop(); return; }
                    if (!this.AppWindow.IsVisible) return;                      // hidden: skip, do not poll
                    if (!ExtensionManager.HasDecorators(BadgeTarget)) {         // disabled meanwhile: clear and stop
                        foreach (var i in PopupItems) { i.SetBadge(null); i.SetDotBadge(null); }
                        _badgeTimer?.Stop(); return;
                    }
                    RefreshBadges();
                };
            }
            if (!_badgeTimer.IsRunning) _badgeTimer.Start();
        }

        private void RefreshBadges() {
            try {
                var items = PopupItems.ToList();
                if (items.Count == 0) return;
                var infos = items.Select(i => new ItemInfo(i.Path, i.Args, i.Name, i.IsFolder,
                    i.IsSubgroup, i.SubgroupName, _groupFilter)).ToList();
                var badges = ExtensionManager.GetItemBadges(BadgeTarget, infos);
                bool dark = (Content as FrameworkElement)?.ActualTheme != ElementTheme.Light;
                for (int i = 0; i < items.Count; i++) {
                    items[i].SetBadge(badges.Bar[i] is { } b ? BrushFor(b.Color, dark) : null);
                    items[i].SetDotBadge(badges.Dot[i] is { } d ? BrushFor(d.Color, dark) : null);
                }

            }
            catch (Exception ex) { Debug.WriteLine($"Badges: {ex.Message}"); }
        }

        private static Brush BrushFor(string color, bool dark) {
            bool auto = color.Equals("auto", StringComparison.OrdinalIgnoreCase);
            string key = auto ? (dark ? "auto-dark" : "auto-light") : color;
            if (_badgeBrushes.TryGetValue(key, out var cached)) return cached;
            Windows.UI.Color c;
            if (auto)
                c = dark ? Windows.UI.Color.FromArgb(255, 154, 154, 154) : Windows.UI.Color.FromArgb(255, 95, 95, 95);
            else if (color.Equals("accent", StringComparison.OrdinalIgnoreCase))
                c = new Windows.UI.ViewManagement.UISettings().GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
            else {
                var h = color.TrimStart('#');
                if (h.Length == 6) h = "FF" + h;
                c = h.Length == 8 && uint.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out var v)
                    ? Windows.UI.Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v)
                    : Windows.UI.Color.FromArgb(255, 128, 128, 128);
            }
            return _badgeBrushes[key] = new SolidColorBrush(c);
        }
        private int GetRefreshIntervalMs(IntPtr hWnd) {
            try {
                IntPtr monitor = NativeMethods.MonitorFromWindow(hWnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
                NativeMethods.MONITORINFOEX monitorInfo = new NativeMethods.MONITORINFOEX();
                monitorInfo.cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFOEX));
                NativeMethods.GetMonitorInfo(monitor, ref monitorInfo);
                NativeMethods.DEVMODE devMode = new NativeMethods.DEVMODE();
                devMode.dmSize = (short)Marshal.SizeOf(typeof(NativeMethods.DEVMODE));
                if (NativeMethods.EnumDisplaySettings(monitorInfo.szDevice, -1, ref devMode)) {
                    int refreshRate = (int)devMode.dmDisplayFrequency;
                    if (refreshRate > 1) return Math.Max(1, 1000 / refreshRate);
                }
            }
            catch { }
            return 16;
        }

        private void UiSettings_ColorValuesChanged(UISettings sender, object args) {
            DispatcherQueue.TryEnqueue(() => UpdateMainGridBackground(sender));
        }

        private bool IsAlreadyOpenInChain(string groupName) {
            foreach (var sub in _openSubPopups.Values) {
                if (sub._groupFilter?.Equals(groupName, StringComparison.OrdinalIgnoreCase) == true) return true;
                if (sub.IsAlreadyOpenInChain(groupName)) return true;
            }
            return false;
        }

        private void SubclassWindow() {
            try {
                _subclassProc = new NativeMethods.SubclassProc(SubclassProc);
                bool success = NativeMethods.SetWindowSubclass(_hwnd, _subclassProc, SUBCLASS_ID, IntPtr.Zero);
                Debug.WriteLine(success ? "Window subclassed successfully" : $"Failed to subclass window. Error: {Marshal.GetLastWin32Error()}");
            }
            catch (Exception ex) {
                Debug.WriteLine($"Failed to subclass window: {ex.Message}");
            }
        }

        private static bool TryParseOpen(string? raw, bool strip, out string group, out NativeMethods.POINT? point) {
            group = "";
            point = null;
            if (string.IsNullOrEmpty(raw) || raw[^1] != '\0') return false;
            raw = raw[..^1];
            if (raw.Contains('\0')) return false;
            var parts = raw.Split('|');
            if (parts.Length > 2 || string.IsNullOrWhiteSpace(parts[0])) return false;
            group = parts[0];
            if (strip && (parts.Length != 2 || group.Length > 255 || group.Trim() != group ||
                group.EndsWith(".", StringComparison.Ordinal) || RightStripService.Request.DeviceName(group) || group.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                group.IndexOfAny("<>:\\\"/?*".ToCharArray()) >= 0 || group.Any(c => c < 32))) return false;
            if (strip) {
                for (int i = 0; i < group.Length; ++i) {
                    if (!char.IsSurrogate(group[i])) continue;
                    if (!char.IsSurrogatePair(group, i)) return false;
                    ++i;
                }
            }
            if (parts.Length == 2) {
                var coords = parts[1].Split(',');
                var culture = strip ? System.Globalization.CultureInfo.InvariantCulture : System.Globalization.CultureInfo.CurrentCulture;
                const System.Globalization.NumberStyles style = System.Globalization.NumberStyles.Integer;
                if (coords.Length != 2 || !int.TryParse(coords[0], style, culture, out int x) ||
                    !int.TryParse(coords[1], style, culture, out int y)) return false;
                point = new NativeMethods.POINT { X = x, Y = y };
            }
            return true;
        }

        private IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData) {
            if (msg == 0x0047 /* WM_WINDOWPOSCHANGED */) {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                if (wp.x < 100 && wp.y < 100 && this.AppWindow.IsVisible)
                    Debug.WriteLine($"[WP] {DateTime.Now:ss.fff} x={wp.x} y={wp.y} {wp.cx}x{wp.cy} flags=0x{wp.flags:X} group={_groupFilter} items={PopupItems.Count}\n{Environment.StackTrace}");
            }
            else if (msg == 0x0018 /* WM_SHOWWINDOW */ && wParam != IntPtr.Zero)
                Debug.WriteLine($"[SHOW] {DateTime.Now:ss.fff} group={_groupFilter} items={PopupItems.Count}\n{Environment.StackTrace}");
            if (msg == NativeMethods.WM_COPYDATA) {
                try {
                    if (lParam == IntPtr.Zero || !RightStripService.ClassifySender(wParam, out bool strip))
                        return IntPtr.Zero;
                    var cds = Marshal.PtrToStructure<NativeMethods.COPYDATASTRUCT>(lParam);
                    bool click = cds.dwData == (IntPtr)100;
                    if (!click && cds.dwData != (IntPtr)101) return IntPtr.Zero;
                    if (cds.lpData == IntPtr.Zero || cds.cbData < 4 || cds.cbData > 8192 || (cds.cbData & 1) != 0)
                        return IntPtr.Zero;
                    string? raw = Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2);
                    if (!TryParseOpen(raw, strip, out string group, out var point)) return IntPtr.Zero;
                    var request = strip ? new RightStripService.Request(wParam, point!.Value, click) : null;
                    // Copy all values before returning. Acceptance means queued, never shown or executed.
                    return DispatcherQueue.TryEnqueue(async () => {
                        try {
                            if (_disposed || (request != null && !request.Current())) return;
                            await OpenGroupRequestAsync(group, point, click, click ? "pinned" : "HoverOpen", request);
                        }
                        catch (Exception ex) { Debug.WriteLine($"Popup open failed: {ex.GetType().Name}"); }
                    }) ? (IntPtr)1 : IntPtr.Zero;
                }
                catch (Exception ex) {
                    Debug.WriteLine($"Error in WM_COPYDATA handler: {ex.Message}");
                    return IntPtr.Zero;
                }
            }
            return NativeMethods.DefSubclassProc(hWnd, msg, wParam, lParam);
        }

        private void Trace(string tag) {
            NativeMethods.GetWindowRect(this.GetWindowHandle(), out var r);
            Debug.WriteLine($"[T {DateTime.Now:ss.fff}] {tag} | inst={GetHashCode()} group={_groupFilter} vis={AppWindow.IsVisible} " +
                $"rect={r.left},{r.top} {r.right - r.left}x{r.bottom - r.top} open={_isPopupCurrentlyOpen} closing={_isClosing} loaded={_isLoaded} items={PopupItems.Count}");
        }
        private static readonly SemaphoreSlim _openGate = new(1, 1);

        private int _openRequest;   // bumped on every request; only the newest waiting one runs

        internal Task OpenGroupAtAsync(string groupName, NativeMethods.POINT? at, bool fromClick, string source = "pinned") =>
            OpenGroupRequestAsync(groupName, at, fromClick, source, null);

        private async Task OpenGroupRequestAsync(string groupName, NativeMethods.POINT? at, bool fromClick, string source,
            RightStripService.Request? strip) {
            if (strip == null && !fromClick && source == "HoverOpen" && RightStripService.CursorOverStrip()) return;
            var trace = PopupPerfTelemetry.Start(source, fromClick, _isPopupCurrentlyOpen &&
                !string.Equals(groupName, _groupFilter, StringComparison.OrdinalIgnoreCase));
            int request = Interlocked.Increment(ref _openRequest);
            await _openGate.WaitAsync();
            bool held = true;
            void Release() { if (held) { held = false; _openGate.Release(); } }
            try {
                if (request != Volatile.Read(ref _openRequest)) return;   // a newer press came in while waiting
                if (strip == null && !fromClick && source == "HoverOpen" && RightStripService.CursorOverStrip()) return;
                bool StillCurrent() => request == Volatile.Read(ref _openRequest) && strip!.Current();
                if (strip != null && !StillCurrent()) return;
                trace?.MarkGate();
                await OpenGroupAtCoreAsync(groupName, at, fromClick, source, Release, trace, strip != null ? StillCurrent : null);
            }
            finally { Release(); }
        }
        private async Task OpenGroupAtCoreAsync(string groupName, NativeMethods.POINT? at, bool fromClick, string source, Action releaseGate,
            PopupPerfTelemetry.TraceSession? trace, Func<bool>? stripCurrent) {
            Trace("open-enter " + groupName);
            BuildConstants.TracePopup($"open-core enter group={groupName} at={(at.HasValue ? at.Value.X + "," + at.Value.Y : "null")} fromClick={fromClick} source={source} filter={_groupFilter} open={_isPopupCurrentlyOpen} closing={_isClosing}");
            if (_parentPopup == null) RootHost = this;
            bool sameGroupAsCurrent = string.Equals(_groupFilter, groupName, StringComparison.OrdinalIgnoreCase);
            // same place on screen = same anchor (a pinned click and a hotkey aimed at that icon match; the tray does not)
            var newPt = at ?? _lastClickPos;
            bool sameSource = _openAnchor.HasValue &&
                Math.Abs((long)_openAnchor.Value.X - newPt.X) < 60 && Math.Abs((long)_openAnchor.Value.Y - newPt.Y) < 60;
            bool isStrip = stripCurrent != null;
            bool isHoverAction = isStrip ? !fromClick : PopupPolicy.IsHover(source, fromClick);

            // same group, same source, hotkey/extension press: toggle closed
            if (!fromClick && !isHoverAction && sameGroupAsCurrent && _isPopupCurrentlyOpen && !_isClosing) {
                CloseAllPopups();
                return;
            }
            // A hover request is idempotent: the same group already open stays open (no toggle, no reload).
            if (isHoverAction && sameGroupAsCurrent && _isPopupCurrentlyOpen && !_isClosing && (!isStrip || sameSource)) return;
            BuildConstants.TracePopup($"open-core passed-toggle sameGroup={sameGroupAsCurrent} sameSource={sameSource} open={_isPopupCurrentlyOpen} closing={_isClosing}");

            bool closedByThisClick = !isStrip && fromClick && sameSource && _lastClickAt != DateTime.MinValue
                && _lastHiddenAt >= _lastClickAt - TimeSpan.FromMilliseconds(50);
            bool hoverWhileClosing = isHoverAction && _isClosing;
            if (sameGroupAsCurrent && sameSource && !hoverWhileClosing && (_isPopupCurrentlyOpen || _isClosing || closedByThisClick)) return;

            // different group or different source while open: close the old one first
            if ((!sameGroupAsCurrent || !sameSource) && _isPopupCurrentlyOpen && !_isClosing) {
                bool extensionOpen = _folderOpening || _extItem != null || (!AppWindow.IsVisible && ExtensionManager.HasWindow);
                CloseAllPopups();
                // _closeTcs only tracks this window. An extension window (folder popup) slides down on its own (150 ms).
                if (extensionOpen) await Task.Delay(200);
            }

            // A close may already be running (a toggle or an earlier hotkey). Its slide-down timer would hide and park
            // the window after the new popup starts opening, so wait until it has finished.
            var closing = _closeTcs?.Task;
            if (closing != null && !closing.IsCompleted) await Task.WhenAny(closing, Task.Delay(500));
            Trace("after-close-wait");
            for (int i = 0; i < 30 && _isClosing; i++) await Task.Delay(20);

            if (_isClosing || closing is { IsCompleted: false } || _disposed || stripCurrent?.Invoke() == false) return;
            _groupFilter = groupName;
            _stripPresentation = isStrip;
            iconGroup = null;   // never pair a new group name with the previous group's icon
            IsFastHoverReveal = isHoverAction && PopupPolicy.SkipSlides(source, fromClick,
                ExtensionManager.GetIntSetting("HoverOpen", "delayMs", 0));
            Program.QueueLastGroup(groupName);
            // Pinned-icon click: no point was sent, so snap the raw click to the center of the group's taskbar button
            if (fromClick && at == null && _parentPopup == null && IsPointOnTaskbar(_lastClickPos)) {
                var click = _lastClickPos;
                at = await Task.Run(() => {
                    try {
                        return TaskbarButtonLocator.TryFind(groupName, click.X, click.Y, out int sx, out int sy)
                            ? new NativeMethods.POINT { X = sx, Y = sy }
                            : (NativeMethods.POINT?)null;
                    }
                    catch { return (NativeMethods.POINT?)null; }
                });
            }
            _receivedCursorPos = at ?? _lastClickPos;
            _openAnchor = at ?? _lastClickPos;
            int seq = ++_openSeq;
            BuildConstants.TracePopup($"open-core before-load seq={seq} anchor={_openAnchor?.X},{_openAnchor?.Y}");

            // Click and hover both explicitly load. Synchronous activation must not enqueue a second load.
            _suppressActivationLoad = true;
            try {
                if (!isHoverAction && !isStrip) {
                    var tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
                    if (tray != IntPtr.Zero) NativeMethods.ForceForegroundWindow(tray);
                    await Task.Delay(30);
                    NativeMethods.ForceForegroundWindow(this.GetWindowHandle());
                }
                await LoadConfiguration(trace, stripCurrent);
                _isLoaded = _isPopupCurrentlyOpen && !_isClosing;
                _hasBeenLoaded |= _isLoaded;
            }
            finally { _suppressActivationLoad = false; }
            if (_parentPopup == null && _isPopupCurrentlyOpen && !_isClosing) ScheduleTaskbarGrayscale();

            releaseGate?.Invoke();   // the open is done; the focus check below must not block the next press

            if (isHoverAction || isStrip) {
                WatchHoverDismissal(seq, isStrip && fromClick);
                return;
            }
            await Task.Delay(250);
            if (seq == _openSeq && !_disposed && _parentPopup == null && _isPopupCurrentlyOpen && !_isClosing &&
                !_folderOpening && !_isFlyoutOpen && !ExtensionManager.IsFlyoutOpen &&
                !IsAnywhereInChain(NativeMethods.GetForegroundWindow()))
                CloseAllPopups();
        }

        // A non-activating popup might never receive Deactivated. Keep observing until
        // focus moves into our chain or a child takes ownership of the focus timer.
        private void WatchHoverDismissal(int seq, bool stripClick) {
            if (_parentPopup != null || !_isPopupCurrentlyOpen || _disposed) return;
            long opened = Environment.TickCount64;
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(125);
            bool outside = false;
            timer.Tick += (_, _) => {
                if (seq != _openSeq || _disposed || !_isPopupCurrentlyOpen || _isClosing ||
                    _focusTimer != null || IsAnywhereInChain(NativeMethods.GetForegroundWindow())) {
                    timer.Stop();
                    return;
                }
                // A chooser selection may start away from both the strip and its newly opened grid.
                if ((stripClick && Environment.TickCount64 - opened < 650) ||
                    _folderOpening || _isFlyoutOpen || ExtensionManager.IsFlyoutOpen ||
                    !NativeMethods.GetCursorPos(out var cursor) ||
                    !NativeMethods.GetWindowRect(this.GetWindowHandle(), out var bounds)) {
                    outside = false;
                    return;
                }
                bool onPopup = cursor.X >= bounds.left && cursor.X < bounds.right &&
                    cursor.Y >= bounds.top && cursor.Y < bounds.bottom;
                bool onAnchor = _openAnchor.HasValue &&
                    Math.Abs((long)cursor.X - _openAnchor.Value.X) <= 48 &&
                    Math.Abs((long)cursor.Y - _openAnchor.Value.Y) <= 48;
                // Allow a short crossing between the icon and the popup.
                if (onPopup || onAnchor) outside = false;
                else if (!outside) outside = true;
                else {
                    timer.Stop();
                    CloseAllPopups();
                }
            };
            timer.Start();
        }

        private static bool IsPointOnTaskbar(NativeMethods.POINT p) {
            foreach (var cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" }) {
                IntPtr h = IntPtr.Zero;
                while ((h = NativeMethods.FindWindowEx(IntPtr.Zero, h, cls, null)) != IntPtr.Zero)
                    if (NativeMethods.GetWindowRect(h, out var r) &&
                        p.X >= r.left && p.X < r.right && p.Y >= r.top && p.Y < r.bottom)
                        return true;
            }
            return false;
        }
        private void UpdateMainGridBackground(UISettings uiSettings) {
            var settings = SettingsHelper.GetCurrentSettings();
            string popupTheme = settings?.PopupTheme ?? "WindowsMode";

            // Accent color only applies to WindowsMode (it's a Windows/taskbar-level setting)
            if (popupTheme == "WindowsMode"
       && settings.PopupAccentBackground
       && IsAccentColorOnStartTaskbarEnabled()) {
                if (Content is FrameworkElement rootElement)
                    rootElement.RequestedTheme = ElementTheme.Dark;
                ApplyCardBrush(ElementTheme.Dark);
                string accentResourceKey = "SystemAccentColorDark2";
                if (Application.Current.Resources.TryGetValue(accentResourceKey, out object accentColor)) {
                    MainGrid.Background = new Microsoft.UI.Xaml.Media.AcrylicBrush {
                        TintColor = (Windows.UI.Color)accentColor,
                        TintOpacity = 0.8,
                        FallbackColor = (Windows.UI.Color)accentColor
                    };
                }
                return;
            }

            MainGrid.Background = null;

            ElementTheme resolvedTheme = popupTheme switch {
                "Light" => ElementTheme.Light,
                "Dark" => ElementTheme.Dark,
                "AppMode" => ResolveAppModeTheme(),
                _ => ResolveWindowsModeTheme()
            };

            if (Content is FrameworkElement root)
                root.RequestedTheme = resolvedTheme;
            ApplyCardBrush(resolvedTheme);
        }

        private ElementTheme ResolveWindowsModeTheme() {
            // Follows Windows mode (taskbar/start menu) — SystemUsesLightTheme
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key != null) {
                object value = key.GetValue("SystemUsesLightTheme");
                bool isLight = value != null && (int)value == 1;
                return isLight ? ElementTheme.Light : ElementTheme.Dark;
            }
            return ElementTheme.Default;
        }

        private ElementTheme ResolveAppModeTheme() {
            // Follows app mode (programs) — AppsUseLightTheme
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key != null) {
                object value = key.GetValue("AppsUseLightTheme");
                bool isLight = value != null && (int)value == 1;
                return isLight ? ElementTheme.Light : ElementTheme.Dark;
            }
            return ElementTheme.Default;
        }

        private bool IsAccentColorOnStartTaskbarEnabled() {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key != null) {
                object value = key.GetValue("ColorPrevalence");
                if (value != null && (int)value == 1) return true;
            }
            return false;
        }

        private void InitializeTemplates() {
            int iconPad = (BUTTON_SIZE - ICON_SIZE) / 2;

            _itemTemplate = (DataTemplate)XamlReader.Load(
                $@"<DataTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
    xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">
    <Grid VerticalAlignment=""Center"" HorizontalAlignment=""Center"" UseLayoutRounding=""True""
          Width=""{BUTTON_SIZE}"" Height=""{BUTTON_SIZE}""
 Background=""Transparent""
          ToolTipService.ToolTip=""{{Binding TipText}}"">
{HotBg}
        <Image Source=""{{Binding Icon}}"" Width=""{ICON_SIZE}"" Height=""{ICON_SIZE}""
             Stretch=""Uniform"" VerticalAlignment=""Center"" HorizontalAlignment=""Center"" Margin=""{iconPad}"" />
  {BadgeDot}
    {NotifDotXaml("0,5,5,0")} 
</Grid>
</DataTemplate>");
            int EFFECTIVE_BUTTON_WIDTH = BUTTON_SIZE + (BUTTON_MARGIN * 2);
            _panelTemplate = (ItemsPanelTemplate)XamlReader.Load(
                $@"<ItemsPanelTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
                xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">
                <ItemsWrapGrid Orientation=""Horizontal""
                              ItemWidth=""{EFFECTIVE_BUTTON_WIDTH}"" ItemHeight=""{EFFECTIVE_BUTTON_WIDTH}""
                              HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
            </ItemsPanelTemplate>");
        }


        private PopupItem _extItem;   // the item whose extension popup is open
        private PopupItem _extClosedItem;      // the item whose extension popup was just closed
        private DateTime _extClosedAt = DateTime.MinValue;
        private void SetExtItem(PopupItem item) {
            if (item == null && _extItem != null) { _extClosedItem = _extItem; _extClosedAt = DateTime.Now; }
            if (_extItem != null) _extItem.SubOpen = false;
            _extItem = item;
            if (item != null) item.SubOpen = true;
        }

        // True when the click that is being handled is the one that just closed this item's popup: it must not reopen it.
        private bool ClosedByThisClick(PopupItem item) {
            if (item == null || !ReferenceEquals(item, _extClosedItem) || _lastClickAt == DateTime.MinValue) return false;
            bool yes = (_extClosedAt - _lastClickAt).TotalMilliseconds > -50 && (DateTime.Now - _extClosedAt).TotalMilliseconds < 3000;
            _extClosedItem = null;
            return yes;
        }

        // Any press inside this window closes the open extension popup (same as NestedGroups).
        private void OnAnyPointerPressed(object sender, PointerRoutedEventArgs e) {
            if (_extItem == null) return;
            ExtensionManager.CloseAll();
            SetExtItem(null);
        }
        private void CreateLabelTemplates(int fontSize) {
            int EFFECTIVE_BUTTON_WIDTH_WITH_LABEL = BUTTON_SIZE_WITH_LABEL + (BUTTON_MARGIN * 2);
            _itemTemplateWithLabel = (DataTemplate)XamlReader.Load(
                $@"<DataTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
    xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">
<Grid VerticalAlignment=""Center"" HorizontalAlignment=""Center""
      Width=""{BUTTON_SIZE_WITH_LABEL}"" Height=""{BUTTON_SIZE_WITH_LABEL}""
      Background=""Transparent"" ToolTipService.ToolTip=""{{Binding TipText}}"">
    {HotBg}
    <StackPanel VerticalAlignment=""Center"" HorizontalAlignment=""Center""
                Width=""{BUTTON_SIZE_WITH_LABEL}"" Height=""{BUTTON_SIZE_WITH_LABEL}"">
        <Image Source=""{{Binding Icon}}"" Width=""{ICON_SIZE}"" Height=""{ICON_SIZE}""
               Stretch=""Uniform"" HorizontalAlignment=""Center"" Margin=""4,6,4,2"" />
        <TextBlock Text=""{{Binding ToolTip}}"" FontSize=""{fontSize}""
                   TextTrimming=""CharacterEllipsis"" TextAlignment=""Center""
                   HorizontalAlignment=""Center"" MaxWidth=""{BUTTON_SIZE_WITH_LABEL - 4}"" Opacity=""0.9"" />
    </StackPanel>
    {BadgeDot}
    {NotifDotXaml("0,3,13,0")}
</Grid>
</DataTemplate>");

            _panelTemplateWithLabel = (ItemsPanelTemplate)XamlReader.Load(
                $@"<ItemsPanelTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
                xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">
                <ItemsWrapGrid Orientation=""Horizontal""
                              ItemWidth=""{EFFECTIVE_BUTTON_WIDTH_WITH_LABEL}""
                              ItemHeight=""{EFFECTIVE_BUTTON_WIDTH_WITH_LABEL}""
                              HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
            </ItemsPanelTemplate>");
            int EFFECTIVE_BUTTON_HEIGHT_HORIZONTAL = BUTTON_HEIGHT_HORIZONTAL_LABEL + (BUTTON_MARGIN * 2);
            _itemTemplateHorizontalLabel = (DataTemplate)XamlReader.Load(
                $@"<DataTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">
<Grid Width=""{BUTTON_WIDTH_HORIZONTAL_LABEL}"" Height=""{BUTTON_HEIGHT_HORIZONTAL_LABEL}""
      Background=""Transparent"" ToolTipService.ToolTip=""{{Binding TipText}}"">
    {HotBg}
    <StackPanel Orientation=""Horizontal"" VerticalAlignment=""Center"" HorizontalAlignment=""Left"">
        <Grid Height=""{BUTTON_HEIGHT_HORIZONTAL_LABEL}"">
            <Image Source=""{{Binding Icon}}"" Width=""{ICON_SIZE}"" Height=""{ICON_SIZE}""
                   Stretch=""Uniform"" VerticalAlignment=""Center"" Margin=""8,0,8,0"" />
            {BadgeDot}
    {NotifDotXaml("0,5,5,0")}
        </Grid>
        <TextBlock Text=""{{Binding ToolTip}}"" FontSize=""{fontSize}""
                   TextTrimming=""CharacterEllipsis"" VerticalAlignment=""Center""
                   Margin=""5,0,0,0""
                   MaxWidth=""{BUTTON_WIDTH_HORIZONTAL_LABEL - ICON_SIZE - 12 - 6}"" Opacity=""0.9"" />
    </StackPanel>
</Grid>
</DataTemplate>");

            _panelTemplateHorizontalLabel = (ItemsPanelTemplate)XamlReader.Load(
                $@"<ItemsPanelTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
                xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">
                <ItemsWrapGrid Orientation=""Horizontal""
                              ItemWidth=""{BUTTON_WIDTH_HORIZONTAL_LABEL + (BUTTON_MARGIN * 2)}""
                              ItemHeight=""{EFFECTIVE_BUTTON_HEIGHT_HORIZONTAL}""
                              HorizontalAlignment=""Left"" VerticalAlignment=""Center""/>
            </ItemsPanelTemplate>");
        }

        private DateTime _lastConfigLoad = DateTime.MinValue;
        private DateTime _lastDirectOpenAt = DateTime.MinValue;
        private string _lastDirectGroup;

        private async Task LoadConfiguration(PopupPerfTelemetry.TraceSession? trace = null, Func<bool>? stripCurrent = null) {

            // Serialize concurrent callers (hover action + Window_Activated) instead of dropping one.
            await _loadConfigGate.WaitAsync();
            try {
                string configPath = JsonConfigHelper.GetDefaultConfigPath();
                _groups = await Task.Run(() => GroupModelCache.GetOrLoadGroups(configPath, JsonOptions));
                if (_disposed || _isClosing || stripCurrent?.Invoke() == false) return;
                trace?.MarkConfig();

                if (_groups != null) {
                    if (_parentPopup == null && !string.IsNullOrEmpty(_groupFilter)) {
                        var single = _groups.FirstOrDefault(g =>
                            g.Value.GroupName.Equals(_groupFilter, StringComparison.OrdinalIgnoreCase)).Value;
                        // The extension that handles folders decides whether this group opens a folder directly (IGroupOpenHandler).
                        if (single == null) return; // a renamed/deleted group must never show stale content
                        // A strip opens a grid. Direct folder handling can launch Explorer or activate an extension.
                        if (stripCurrent != null && _groups.Values.Count(g =>
                            string.Equals(g.GroupName, _groupFilter, StringComparison.OrdinalIgnoreCase)) != 1) return;
                        string? folder = stripCurrent == null ? ExtensionManager.DirectTarget(single.GroupName) : null;
                        if (folder != null) {
                            // LoadConfiguration can run twice for one open (WM_COPYDATA + Activated). Only that case is a duplicate:
                            // the same group, still open, within a second. A different group, or a reopen after a close, must go through.
                            bool duplicate = _isPopupCurrentlyOpen
                                && string.Equals(_lastDirectGroup, single.GroupName, StringComparison.OrdinalIgnoreCase)
                                && (DateTime.Now - _lastDirectOpenAt).TotalMilliseconds <= 1000;
                            if (!duplicate) {
                                _lastDirectOpenAt = DateTime.Now;
                                _lastDirectGroup = single.GroupName;
                                if (ExtensionManager.CanHandle("folder")) {
                                    _wasLaunchedFromTaskbar = false;
                                    _isPopupCurrentlyOpen = true;
                                    var at = _receivedCursorPos ?? _lastClickPos;
                                    _receivedCursorPos = null;
                                    OpenFolderPopup(folder, at, single);
                                }
                                else {
                                    TryLaunchApp(folder, "");
                                }
                            }
                            return;
                        }
                    }
                    await InitializeWindow(trace, stripCurrent);
                }
            }
            catch (Exception ex) {
                Debug.WriteLine($"Error loading configuration: {ex.Message}");
            }
            finally {
                _loadConfigGate.Release();
            }
        }

        private async Task CreateDynamicContent(PopupPerfTelemetry.TraceSession? trace) {
            StopEntranceStoryboard();
            UnsubscribeGridViewHandlers();
            PopupItems.Clear();
            GridPanel.Children.Clear();
            HeaderText.Text = "";
            _anyGroupDisplayed = false;
            GridPanel.RenderTransform = null;
            GridPanel.Opacity = 0;
            _iconLoadCts.Cancel();
            _iconLoadCts = new CancellationTokenSource();

            // Fix: snapshot _groups locally. The field can be nulled by a concurrent
            // deactivation/cleanup (queued via DispatcherQueue) while this loop is
            // suspended at the `await LoadGridItems` below, during rapid open/close.
            var groupsSnapshot = _groups;
            if (groupsSnapshot == null) return;

            foreach (var group in groupsSnapshot) {
                if (_groupFilter != null && !group.Value.GroupName.Equals(_groupFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                _anyGroupDisplayed = true;

                if (group.Value.GroupHeader) {
                    Header.Visibility = Visibility.Visible;
                    HeaderText.Text = group.Value.GroupName;
                    ScrollView.Margin = new Thickness(0, 0, 0, 5);
                }
                else {
                    Header.Visibility = Visibility.Collapsed;
                    ScrollView.Margin = new Thickness(0, 5, 0, 5);
                }

                // Hidden, not collapsed: it keeps its space, so the header (and the popup height) stays the same.
                HeaderEditButton.Opacity = group.Value.ShowEditButton ? 1 : 0;
                HeaderEditButton.IsHitTestVisible = group.Value.ShowEditButton;
                HeaderEditButton.IsTabStop = group.Value.ShowEditButton;
                _showTooltips = group.Value.ShowTooltips;

                bool useHorizontalLabels = _showLabels && _labelPosition == "Right";
                DataTemplate selectedItemTemplate;
                ItemsPanelTemplate selectedPanelTemplate;

                if (useHorizontalLabels) {
                    selectedItemTemplate = _itemTemplateHorizontalLabel;
                    selectedPanelTemplate = _panelTemplateHorizontalLabel;
                }
                else if (_showLabels) {
                    selectedItemTemplate = _itemTemplateWithLabel;
                    selectedPanelTemplate = _panelTemplateWithLabel;
                }
                else {
                    selectedItemTemplate = _itemTemplate;
                    selectedPanelTemplate = _panelTemplate;
                }

                _gridView = new GridView {
                    SelectionMode = ListViewSelectionMode.None,
                    IsItemClickEnabled = true,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    CanDragItems = true,
                    CanReorderItems = _sortMode != "Alphabetical",   // changed from: true
                    AllowDrop = true,
                    ItemTemplate = selectedItemTemplate,
                    ItemsPanel = selectedPanelTemplate,
                    ItemContainerStyle = GetGridItemStyle(),
                };
                _gridView.ItemContainerTransitions = null;
                _gridView.Transitions = null;

                _gridView.RightTapped += GridView_RightTapped;
                _gridView.DragItemsCompleted += GridView_DragItemsCompleted;
                _gridView.ItemClick += GridView_ItemClick;

                var currentGridView = _gridView;
                await LoadGridItems(group.Value.Path, trace);
                if (currentGridView == null || !ReferenceEquals(_gridView, currentGridView)) return;

                currentGridView.ItemsSource = PopupItems;
                GridPanel.Children.Add(currentGridView);
                _gridView = currentGridView;

                if (!_anyGroupDisplayed) {
                    GridPanel.Children.Add(new TextBlock {
                        Text = Loc.T("PopupNoGroupMatch", _groupFilter),
                        Margin = new Thickness(10),
                        TextWrapping = TextWrapping.Wrap,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextAlignment = TextAlignment.Center
                    });
                    this.AppWindow.Resize(new SizeInt32(250, 120));
                }
            }
            StartBadgeRefresh();
        }


        private void UnsubscribeGridViewHandlers() {
            if (_gridView != null) {
                _gridView.RightTapped -= GridView_RightTapped;
                _gridView.DragItemsCompleted -= GridView_DragItemsCompleted;
                _gridView.ItemClick -= GridView_ItemClick;
            }
        }

        private async Task InitializeWindow(PopupPerfTelemetry.TraceSession? trace, Func<bool>? stripCurrent) {
            iconGroup = null;
            var settings = SettingsHelper.GetCurrentSettings();
            int maxPathItems = 1;
            int maxColumns = 1;
            bool groupHeader = false;
            string headerPosition = "top";
            string layout = "Default";
            _showLabels = false;
            _labelSize = DEFAULT_LABEL_SIZE;
            _labelPosition = DEFAULT_LABEL_POSITION;
            _currentColumns = 1;
            var filteredGroup = _groups.FirstOrDefault(g =>
                string.Equals(g.Value.GroupName, _groupFilter, StringComparison.OrdinalIgnoreCase));
            bool foundGroup = !string.IsNullOrEmpty(_groupFilter) && filteredGroup.Key != null;
            if (!foundGroup && !string.IsNullOrEmpty(_groupFilter)) return;

            if (foundGroup) {
                maxPathItems = filteredGroup.Value.Path.Count;
                maxColumns = Math.Max(1, filteredGroup.Value.GroupCol);
                groupHeader = filteredGroup.Value.GroupHeader;
                iconGroup = filteredGroup.Value.GroupIcon;
                _showLabels = filteredGroup.Value.ShowLabels;
                _labelSize = filteredGroup.Value.LabelSize > 0 ? filteredGroup.Value.LabelSize : DEFAULT_LABEL_SIZE;
                _labelPosition = filteredGroup.Value.LabelPosition ?? DEFAULT_LABEL_POSITION;
                _currentColumns = maxColumns;
                headerPosition = filteredGroup.Value.HeaderPosition ?? "Top";
                layout = filteredGroup.Value.Layout ?? "Default";
                _sortMode = filteredGroup.Value.SortMode ?? "Manual";
                if (ApplyIconSize(filteredGroup.Value.IconSize)) InitializeTemplates();
                if (_showLabels) CreateLabelTemplates(_labelSize);
                if (!int.TryParse(filteredGroup.Key, out _groupId))
                    Debug.WriteLine($"Error: Group key '{filteredGroup.Key}' is not a valid integer ID");
            }
            else {
                if (ApplyIconSize("Normal")) InitializeTemplates();
                foreach (var group in _groups.Values) {
                    maxPathItems = Math.Max(maxPathItems, group.Path.Count);
                    maxColumns = Math.Max(maxColumns, group.GroupCol);
                }
                _currentColumns = maxColumns;
            }

            // Create templates, sort mode and leading-row threshold from THIS group, then bind.
            _isCardLayout = layout == "Card";
            await CreateDynamicContent(trace);
            if (_disposed || _isClosing || !_anyGroupDisplayed || _iconLoadCts.IsCancellationRequested ||
                stripCurrent?.Invoke() == false) return;
            var presentation = _iconLoadCts.Token;
            ApplyGroupLayout(headerPosition, layout, groupHeader);
            bool useHorizontalLabels = _showLabels && _labelPosition == "Right";
            int buttonWidth = useHorizontalLabels ? BUTTON_WIDTH_HORIZONTAL_LABEL
                : _showLabels ? BUTTON_SIZE_WITH_LABEL : BUTTON_SIZE;
            int buttonHeight = useHorizontalLabels ? BUTTON_HEIGHT_HORIZONTAL_LABEL
                : _showLabels ? BUTTON_SIZE_WITH_LABEL : BUTTON_SIZE;

            int numberOfRows = (int)Math.Ceiling((double)maxPathItems / maxColumns);
            int dynamicWidth = maxColumns * (buttonWidth + BUTTON_MARGIN * 2);
            if (groupHeader && maxColumns < 2 && !useHorizontalLabels)
                dynamicWidth = 2 * (buttonWidth + BUTTON_MARGIN * 2);
            if (useHorizontalLabels)
                dynamicWidth = Math.Max(dynamicWidth, BUTTON_WIDTH_HORIZONTAL_LABEL + (BUTTON_MARGIN * 2));

            int dynamicHeight = numberOfRows * (buttonHeight + BUTTON_MARGIN * 2);
            NativeMethods.POINT? dpiTargetPoint = _parentPopup != null
        ? _lastClickPos
        : (_receivedCursorPos ?? (NativeMethods.GetCursorPos(out var liveCursor) ? liveCursor : (NativeMethods.POINT?)null));

            var displayInfo = GetDisplayInformation(dpiTargetPoint);
            float scaleFactor = displayInfo.Item1 > 0 ? displayInfo.Item1 : 1f;

            int scaledWidth = (int)(dynamicWidth * scaleFactor);
            int scaledHeight = (int)(dynamicHeight * scaleFactor);
            if (groupHeader) scaledHeight += (int)(40 * scaleFactor);

            int finalWidth = scaledWidth + (int)(30 * scaleFactor);
            int finalHeight = scaledHeight + (int)(20 * scaleFactor);
            if (layout == "Card" && groupHeader) finalHeight += (int)(15 * scaleFactor);
            int screenHeight = (int)DisplayArea.Primary.WorkArea.Height;
            if (dpiTargetPoint.HasValue) {
                var target = NativeMethods.MonitorFromPoint(dpiTargetPoint.Value, NativeMethods.MONITOR_DEFAULTTONEAREST);
                var info = new NativeMethods.MONITORINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                if (NativeMethods.GetMonitorInfo(target, ref info)) {
                    screenHeight = info.rcWork.bottom - info.rcWork.top;
                    finalWidth = Math.Min(finalWidth, Math.Max(1, info.rcWork.right - info.rcWork.left));
                }
            }
            finalHeight = Math.Min(finalHeight, Math.Max(1, screenHeight - 30));

            NativeMethods.PositionWindowOffScreen(this.GetWindowHandle());
            _windowHelper.SetSize(finalWidth, finalHeight);
            MainGrid.UpdateLayout(); // force XAML layout pass synchronously


            var compositor = ElementCompositionPreview.GetElementVisual(MainGrid).Compositor;
            await compositor.RequestCommitAsync();
            if (_disposed || _isClosing || presentation.IsCancellationRequested || stripCurrent?.Invoke() == false) return;
            trace?.MarkLayout();
            NativeMethods.PositionWindowOffScreen(this.GetWindowHandle());
            if (dpiTargetPoint.HasValue)
                NativeMethods.MoveWindowToMonitorOf(this.GetWindowHandle(), dpiTargetPoint.Value);
            Trace("after-move-monitor");
            _windowHelper.SetSize(finalWidth, finalHeight);
            _windowHelper.IsAlwaysOnTop = true;
            Trace("before-show");
            if (_parentPopup == null) _isPopupCurrentlyOpen = true;
            //  Debug.WriteLine($"[Init] pos={(_receivedCursorPos.HasValue ? $"{_receivedCursorPos.Value.X},{_receivedCursorPos.Value.Y}" : "null")} fromTaskbar={IsLaunchedFromTaskbar(_receivedCursorPos)} autoHide={NativeMethods.IsTaskbarAutoHide()}");
            if (_parentPopup != null) {
                PositionSubPopupNearParent();
                MainGrid.UpdateLayout();
                NativeMethods.ShowWindow(this.GetWindowHandle(), NativeMethods.SW_SHOWNOACTIVATE);

            }
            else if (IsLaunchedFromTaskbar(_receivedCursorPos)) {
                _wasLaunchedFromTaskbar = true;

                //NativeMethods.PositionWindowOffScreenBelow(this.GetWindowHandle());
                MainGrid.UpdateLayout();

                _windowHelper.SetSize(finalWidth, finalHeight);
                NativeMethods.PositionWindowAboveTaskbar(this.GetWindowHandle(), show: false, cursorOverride: _receivedCursorPos);

                if (settings.EnableWindowSlideAnimation && !IsFastHoverReveal) {
                    AnimateWindowSlideUp(this.GetWindowHandle(), _receivedCursorPos);
                }
                else {
                    NativeMethods.ShowWindow(this.GetWindowHandle(), NativeMethods.SW_SHOWNOACTIVATE);
                }
            }
            else {
                _wasLaunchedFromTaskbar = false;
                NativeMethods.PositionWindowAboveTaskbar(this.GetWindowHandle(), show: false, cursorOverride: _receivedCursorPos);
                NativeMethods.ShowWindow(this.GetWindowHandle(), NativeMethods.SW_SHOWNOACTIVATE);
            }
            trace?.MarkShow();
        }
        private void HideAndResetSize() {
            Trace("hide-reset");
            ++_slideSeq;
            StopEntranceStoryboard();
            this.Hide();
            var offscreen = GetOffscreenSize();
            _windowHelper.SetSize(offscreen.Width, offscreen.Height);
            NativeMethods.PositionWindowOffScreen(this.GetWindowHandle());
            ClearContent();
        }

        private void ClearContent() {
            UnsubscribeGridViewHandlers();
            _iconLoadCts.Cancel();
            _iconLoadCts = new CancellationTokenSource();
            PopupItems.Clear();
            GridPanel.Children.Clear();
            GridPanel.Opacity = 0;
            Header.Visibility = Visibility.Collapsed;
            HeaderText.Text = "";
            _anyGroupDisplayed = false;
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);
        private static bool IsTopmost(IntPtr h) => (GetWindowLongW(h, -20) & 0x8) != 0;
        private void TriggerContentAnimation() {
            GridPanel.Opacity = 1;
            NativeMethods.GetCursorPos(out NativeMethods.POINT cursor);
            IntPtr monitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };
            NativeMethods.GetMonitorInfo(monitor, ref mi);

            bool workEqualsMonitor =
                mi.rcWork.top == mi.rcMonitor.top && mi.rcWork.bottom == mi.rcMonitor.bottom &&
                mi.rcWork.left == mi.rcMonitor.left && mi.rcWork.right == mi.rcMonitor.right;

            bool slideOnX = false;

            double slideFrom = 40;

            if (_parentPopup != null) {
                if (!workEqualsMonitor) {
                    if (mi.rcWork.left > mi.rcMonitor.left) { slideOnX = true; slideFrom = -40; }
                    else if (mi.rcWork.right < mi.rcMonitor.right) { slideOnX = true; slideFrom = 40; }
                    else if (mi.rcWork.top > mi.rcMonitor.top) { slideOnX = false; slideFrom = -40; }
                    else { slideOnX = false; slideFrom = 40; }
                }
                else { slideOnX = false; slideFrom = 40; }
            }
            else {
                bool fromTaskbar = IsLaunchedFromTaskbar();
                if (!fromTaskbar) { slideOnX = false; slideFrom = 40; }
                else if (!workEqualsMonitor) {
                    if (mi.rcWork.left > mi.rcMonitor.left) { slideOnX = true; slideFrom = -40; }
                    else if (mi.rcWork.right < mi.rcMonitor.right) { slideOnX = true; slideFrom = 40; }
                    else if (mi.rcWork.top > mi.rcMonitor.top) { slideOnX = false; slideFrom = -40; }
                    else { slideOnX = false; slideFrom = 40; }
                }
            }

            var transform = new Microsoft.UI.Xaml.Media.TranslateTransform {
                X = slideOnX ? slideFrom : 0,
                Y = slideOnX ? 0.5 : slideFrom
            };
            GridPanel.RenderTransform = transform;

            var sb = new Storyboard();
            var slideAnim = new DoubleAnimation {
                From = slideFrom,
                To = slideOnX ? 0 : 0.5,
                Duration = new Duration(TimeSpan.FromMilliseconds(350)),
                EasingFunction = new CircleEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(slideAnim, transform);
            Storyboard.SetTargetProperty(slideAnim, slideOnX ? "X" : "Y");

            var fadeAnim = new DoubleAnimation {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(150))
            };
            Storyboard.SetTarget(fadeAnim, GridPanel);
            Storyboard.SetTargetProperty(fadeAnim, "Opacity");

            sb.Children.Add(slideAnim);
            sb.Children.Add(fadeAnim);
            _entranceStoryboard = sb;
            _entranceStarted = true;
            sb.Completed += (s, e) => {
                if (ReferenceEquals(_entranceStoryboard, sb)) GridPanel.RenderTransform = null;
            };

            sb.Begin();
        }
        private void StopEntranceStoryboard() {

            if (_entranceStarted && _entranceStoryboard != null) {
                try { _entranceStoryboard.Stop(); } catch { }
                _entranceStoryboard = null;
                _entranceStarted = false;
            }
        }

        private void PositionSubPopupNearParent() {
            try {
                if (!NativeMethods.GetWindowRect(this.GetWindowHandle(), out NativeMethods.RECT wr)) return;
                int subWidth = wr.right - wr.left;
                int subHeight = wr.bottom - wr.top;

                // Use last click position instead of live cursor
                NativeMethods.POINT cursor = _lastClickPos;

                IntPtr monitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST);
                var mi = new NativeMethods.MONITORINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                NativeMethods.GetMonitorInfo(monitor, ref mi);

                bool workEqualsMonitor =
                    mi.rcWork.top == mi.rcMonitor.top && mi.rcWork.bottom == mi.rcMonitor.bottom &&
                    mi.rcWork.left == mi.rcMonitor.left && mi.rcWork.right == mi.rcMonitor.right;

                bool taskbarOnTop = !workEqualsMonitor && mi.rcWork.top > mi.rcMonitor.top;
                bool taskbarOnLeft = !workEqualsMonitor && mi.rcWork.left > mi.rcMonitor.left;
                bool taskbarOnRight = !workEqualsMonitor && mi.rcWork.right < mi.rcMonitor.right;

                int x, y;
                if (taskbarOnLeft) {
                    x = cursor.X + 10;
                    if (x + subWidth > mi.rcWork.right) x = cursor.X - subWidth - 10;
                    y = cursor.Y - subHeight / 2;
                }
                else if (taskbarOnRight) {
                    x = cursor.X - subWidth - 10;
                    if (x < mi.rcWork.left) x = cursor.X + 10;
                    y = cursor.Y - subHeight / 2;
                }
                else if (taskbarOnTop) {
                    x = cursor.X - subWidth / 2;
                    y = cursor.Y + 10;
                    if (y + subHeight > mi.rcWork.bottom) y = mi.rcWork.bottom - subHeight;
                }
                else {
                    x = cursor.X - subWidth / 2;
                    y = cursor.Y - subHeight - 10;
                    if (y < mi.rcWork.top) y = mi.rcWork.top;
                }

                x = Math.Max(mi.rcWork.left, Math.Min(x, mi.rcWork.right - subWidth));
                y = Math.Max(mi.rcWork.top, Math.Min(y, mi.rcWork.bottom - subHeight));

                NativeMethods.SetWindowPos(this.GetWindowHandle(), IntPtr.Zero, x, y, 0, 0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }
            catch (Exception ex) {
                Debug.WriteLine($"PositionSubPopupNearParent error: {ex.Message}");
            }
        }

        private void SetWindowIcon() {
            try {
                IntPtr hWnd = WindowNative.GetWindowHandle(this);
                var iconPath = Path.Combine(AppContext.BaseDirectory, "AppGroup.ico");
                if (File.Exists(iconPath)) {
                    IntPtr hIcon = NativeMethods.LoadIcon(iconPath);
                    if (hIcon != IntPtr.Zero) {
                        NativeMethods.SendMessage(hWnd, NativeMethods.WM_SETICON, NativeMethods.ICON_SMALL, hIcon);
                        NativeMethods.SendMessage(hWnd, NativeMethods.WM_SETICON, NativeMethods.ICON_BIG, hIcon);
                    }
                }
            }
            catch (Exception ex) {
                Debug.WriteLine($"Failed to set window icon: {ex.Message}");
            }
        }

        private static readonly SemaphoreSlim ReorderGate = new(1, 1);

        private static async Task SaveOrderAsync(string id, string groupName, IReadOnlyList<string> paths) {
            await ReorderGate.WaitAsync();
            try {
                string configPath = JsonConfigHelper.GetDefaultConfigPath();
                var root = JsonNode.Parse(JsonConfigHelper.ReadJsonFromFile(configPath))!.AsObject();
                if (!GroupOrder.TryApply(root, id, groupName, paths)) throw new InvalidOperationException(groupName);
                // Commit the captured order before generating artwork. A failed preview cannot undo a reorder.
                JsonConfigHelper.CommitGroups(configPath, root);
                var group = root[id]!.AsObject();
                string icon = group["groupIcon"]?.GetValue<string>() ?? "";
                int size = GroupOrder.GridSize(icon);
                if (size == 0 || paths.Count == 0 || groupName is "." or ".." ||
                    groupName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;

                var items = paths.Take(size * size).Select(p => {
                    var item = group["path"]![p];
                    return new ExeFileModel {
                        FileName = Path.GetFileNameWithoutExtension(p), FilePath = p,
                        Tooltip = item?["tooltip"]?.GetValue<string>() ?? "",
                        Args = item?["args"]?.GetValue<string>() ?? "",
                        Icon = "", IconPath = item?["icon"]?.GetValue<string>() ?? ""
                    };
                }).ToList();

                // Never rewrite custom external icons. Reorders update only the editor's own grid pair.
                string stem = groupName + (size == 3 ? "_grid3" : "_grid");
                string folder = Path.Combine(AppPaths.BaseDataPath, "Groups", groupName, groupName);
                if (!string.Equals(Path.Combine(folder, stem + ".ico"), icon, StringComparison.OrdinalIgnoreCase) ||
                    !Directory.Exists(folder)) return;
                string tmp = Path.Combine(folder, Guid.NewGuid().ToString("N"));
                string png = tmp + ".png", ico = tmp + ".ico";
                try {
                    await Task.Run(() => new IconHelper().RenderGridAsync(items, size, png, ico));
                    var latest = JsonNode.Parse(JsonConfigHelper.ReadJsonFromFile(configPath))!.AsObject();
                    if (latest[id] is not JsonObject current || !JsonNode.DeepEquals(group, current) ||
                        current["path"] is not JsonObject currentPaths ||
                        !currentPaths.Select(kv => kv.Key).SequenceEqual(paths)) return;
                    string finalPng = Path.ChangeExtension(icon, ".png");
                    File.Move(png, finalPng, true);
                    File.Move(ico, icon, true);
                    MemoryIconBank.Invalidate(finalPng);
                    MemoryIconBank.Invalidate(icon);
                }
                finally {
                    try { File.Delete(png); File.Delete(ico); } catch (IOException) { }
                }
                await RunQueuedTaskbarIconJobAsync(() => TaskbarManager.UpdateTaskbarShortcutIcon(groupName, icon));
                TaskbarManager.TryRefreshTaskbarWithoutRestartAsync();
            }
            finally { ReorderGate.Release(); }
        }

        private void ApplyCardBrush(ElementTheme theme) {
            if (!_cardLayoutActive) return;

            bool isDark = theme == ElementTheme.Dark ||
                (theme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Dark);

            // CardBackgroundFillColorDefault: Light=#B3FFFFFF, Dark=#0DFFFFFF
            ScrollView.Background = new SolidColorBrush(isDark
                ? Windows.UI.Color.FromArgb(13, 255, 255, 255)
                : Windows.UI.Color.FromArgb(179, 255, 255, 255));

            // CardStrokeColorDefault: Light=#0F000000, Dark=#19000000
            ScrollView.BorderBrush = new SolidColorBrush(isDark
                ? Windows.UI.Color.FromArgb(25, 0, 0, 0)
                : Windows.UI.Color.FromArgb(15, 0, 0, 0));
        }
        private void ApplyGroupLayout(string headerPosition, string layout, bool groupHeader = false) {
            if (!groupHeader) layout = "Default";

            _cardLayoutActive = layout == "Card";
            if (_cardLayoutActive) {
                ApplyCardBrush((Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default);
                ScrollView.BorderThickness = new Thickness(0, 0, 0, 1);
            }
            else {
                ScrollView.Background = null;
                ScrollView.BorderBrush = null;
                ScrollView.BorderThickness = new Thickness(0);
            }

            var headerParent = Header.Parent as FrameworkElement;
            if (headerPosition == "Top") {
                Grid.SetRow(ScrollView, 1);
                if (headerParent != null) Grid.SetRow(headerParent, 0);
                //Header.Background = new SolidColorBrush(Microsoft.UI.Colors.Red);
                MainGrid.RowDefinitions[0].Height = GridLength.Auto;
                MainGrid.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
                MainGrid.Margin = groupHeader ? new Thickness(0, 0, -1, -5) : new Thickness(0, -10, -1, -10);
                Header.Margin = layout == "Card" ? new Thickness(15, 5, 5, 5) : new Thickness(10, 5, 5, -5);
                HeaderEditButton.Padding = layout == "Card" ? new Thickness(10) : new Thickness(7);
                GridPanel.Padding = groupHeader ? new Thickness(0) : new Thickness(0, 10, 0, 15);
                GridPanel.Margin = layout == "Card" ? new Thickness(0, 0, -5, -15) : new Thickness(0, -5, -5, -25);
            }
            else {
                Grid.SetRow(ScrollView, 0);
                //Header.Background = new SolidColorBrush(Microsoft.UI.Colors.Blue);
                if (headerParent != null) Grid.SetRow(headerParent, 1);
                MainGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                MainGrid.RowDefinitions[1].Height = GridLength.Auto;
                MainGrid.Margin = groupHeader ? new Thickness(0, 0, -1, 0) : new Thickness(0, -10, -1, -10);
                Header.Margin = layout == "Card" ? new Thickness(15, 1, 5, 5) : new Thickness(10, -5, 5, 5);
                HeaderEditButton.Padding = layout == "Card" ? new Thickness(10) : new Thickness(7);
                GridPanel.Padding = new Thickness(0);
                GridPanel.Margin = layout == "Card" ? new Thickness(0, 0, -5, -15) : new Thickness(0, 0, -5, -15);
            }
        }


        private async void GridView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) {
            try {
                if (!ReferenceEquals(sender, _gridView) || _groups == null || _isClosing || _disposed ||
                    string.IsNullOrEmpty(_groupFilter) || _sortMode == "Alphabetical") return;
                var match = _groups.FirstOrDefault(g => g.Value.GroupName.Equals(_groupFilter, StringComparison.OrdinalIgnoreCase));
                if (match.Key == null) return;
                await SaveOrderAsync(match.Key, match.Value.GroupName, PopupItems.Select(i => i.Path).ToArray());
            }
            catch (Exception ex) {
                Debug.WriteLine($"Error in GridView_DragItemsCompleted: {ex.Message}");
                ShowErrorDialog(Loc.T("PopupSaveOrderFailed", ex.Message));
            }
        }

        private async Task LoadGridItems(Dictionary<string, PathData> pathsWithProperties, PopupPerfTelemetry.TraceSession? trace) {
            var loadToken = _iconLoadCts.Token;
            bool folderSupport = ExtensionManager.CanHandle("folder");
            bool showTips = _showTooltips;
            bool alphabetical = _sortMode == "Alphabetical";
            // A slow shell provider must not keep the global open gate indefinitely.
            Task metadata = GroupModelCache.WarmPathsAsync(pathsWithProperties.Keys);
            if (!metadata.IsCompleted) await Task.WhenAny(metadata, Task.Delay(PopupPolicy.MetadataBudgetMs, loadToken));
            if (loadToken.IsCancellationRequested) return;
            trace?.MarkLnk();

            // Keep all filesystem probes off the dispatcher, including the fast-path PNG lookup.
            List<(PopupItem Item, string? Png, long Stamp)> PrepareRows(bool probeFiles) {
                var result = new List<(PopupItem Item, string? Png, long Stamp)>();
                foreach (var pair in pathsWithProperties) {
                    if (loadToken.IsCancellationRequested) break;
                    string path = pair.Key;
                    var properties = pair.Value;
                    GroupModelCache.LnkMeta? meta = null;
                    if (metadata.IsCompletedSuccessfully && GroupModelCache.TryGetCachedMeta(path, out var hit))
                        meta = hit;
                    string tooltip = !string.IsNullOrEmpty(properties.Tooltip) ? properties.Tooltip
                        : meta?.DisplayName ?? Path.GetFileNameWithoutExtension(path);
                    bool folder = probeFiles && folderSupport && (Directory.Exists(path) || ShellPlaces.IsPlace(path));
                    string? custom = string.IsNullOrWhiteSpace(properties.Icon) ? null : properties.Icon;
                    var item = new PopupItem {
                        Path = path, Name = Path.GetFileNameWithoutExtension(path), ToolTip = tooltip,
                        TipText = showTips ? tooltip : null, Args = properties.Args ?? "",
                        IconPath = custom, CustomIconPath = custom,
                        IsFolder = folder, FolderPath = folder ? path : null,
                        IsSubgroup = !folder && meta?.IsSubgroup == true, SubgroupName = meta?.SubgroupName
                    };
                    string? png = probeFiles ? custom : null;
                    try {
                        if (probeFiles && png == null && !folder && IconCache.TryGetCachedPath(path, out string cached)) png = cached;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    result.Add((item, png, png == null ? -1 : MemoryIconBank.ReadStamp(png)));
                }
                return alphabetical ? result.OrderBy(r => r.Item.ToolTip, StringComparer.OrdinalIgnoreCase).ToList() : result;
            }
            var lookup = Task.Run(() => PrepareRows(true));
            await Task.WhenAny(lookup, Task.Delay(PopupPolicy.MetadataBudgetMs, loadToken));
            if (loadToken.IsCancellationRequested || _disposed) return;
            // Degraded mode retains launch paths. Reopening can pick up metadata that completed late.
            var rows = lookup.IsCompletedSuccessfully ? lookup.Result : PrepareRows(false);
            if (lookup.IsFaulted) Debug.WriteLine(lookup.Exception);

            int leading = PopupPolicy.LeadingItems(rows.Count, _currentColumns);
            var cold = new List<(PopupItem Item, bool Leading)>();
            var placeholder = GetOrCreatePlaceholder();
            for (int i = 0; i < rows.Count; i++) {
                var (item, png, stamp) = rows[i];
                var hit = png == null ? null : MemoryIconBank.TryGetFast(png, ICON_SIZE * 2, stamp);
                item.Icon = hit ?? placeholder;
                if (hit == null) cold.Add((item, i < leading));
                PopupItems.Add(item);
            }

            trace?.MarkIconSync(rows.Count, rows.Count - cold.Count);
            // Only the leading misses gate reveal. A hanging source leaves a placeholder, never a blank panel.
            var firstRows = new List<Task>();
            var dispatcher = DispatcherQueue;
            foreach (var row in cold) {
                var pending = Task.Run(() => LoadIconAsync(row.Item, row.Item.Path, loadToken, dispatcher));
                if (row.Leading) firstRows.Add(pending);
            }
            _ = RevealAsync();

            async Task RevealAsync() {
                try {
                    bool expired = false;
                    if (firstRows.Count != 0) {
                        var ready = Task.WhenAll(firstRows);
                        await Task.WhenAny(ready, Task.Delay(PopupPolicy.RevealBudgetMs, loadToken));
                        expired = !ready.IsCompleted;
                    }
                    if (loadToken.IsCancellationRequested || _disposed) return;
                    if (rows.Count != 0 && SettingsHelper.GetCurrentSettings().EnableContentSlideAnimation && !IsFastHoverReveal)
                        TriggerContentAnimation();
                    else GridPanel.Opacity = 1;
                    trace?.MarkContentReady(expired);
                }
                catch (Exception ex) {
                    Debug.WriteLine($"Reveal: {ex.Message}");
                    if (!loadToken.IsCancellationRequested && !_disposed) GridPanel.Opacity = 1;
                }
            }
        }

        private async Task LoadIconAsync(PopupItem item, string path, CancellationToken token, DispatcherQueue dispatcher) {
            try { await _iconLoadSemaphore.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try {
                if (token.IsCancellationRequested) return;

                // Resolve icon file path (background thread work)
                string iconPath;
                string customIcon = string.IsNullOrWhiteSpace(item.CustomIconPath) ? null : item.CustomIconPath;
                if (customIcon != null && File.Exists(customIcon)) {
                    iconPath = customIcon;
                }
                else if (item.IsFolder) {
                    iconPath = await IconCache.GetFolderIconPathAsync(item.FolderPath).ConfigureAwait(false);
                }
                else {
                    iconPath = Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase)
                        ? await IconHelper.GetUrlFileIconAsync(path).ConfigureAwait(false)
                        : await IconCache.GetIconPathAsync(path).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested) return;
                if (string.IsNullOrEmpty(iconPath) || !File.Exists(iconPath)) return;

                // Await actual BitmapImage decode & assignment via TCS (fixes async-void priority inversion race).
                var assignTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!dispatcher.TryEnqueue(async () => {
                    try {
                        if (!token.IsCancellationRequested) {
                            var bmp = await MemoryIconBank.GetOrLoadAsync(iconPath, ICON_SIZE * 2);
                            if (!token.IsCancellationRequested && bmp != null)
                                item.Icon = bmp;
                        }
                    }
                    catch (Exception ex) {
                        Debug.WriteLine($"BitmapImage decode error for {path}: {ex.Message}");
                    }
                    finally {
                        assignTcs.TrySetResult(true);
                    }
                })) {
                    assignTcs.TrySetResult(false);
                }
                await assignTcs.Task.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { /* expected on close */ }
            catch (Exception ex) {
                Debug.WriteLine($"Error loading icon for {path}: {ex.Message}");
            }
            finally {
                _iconLoadSemaphore.Release();
            }
        }


        private System.Threading.Timer _focusTimer = null;
        private DateTime _lastSubPopupOpenTime = DateTime.MinValue;

        //private void OpenSubPopup(string groupName) {
        //    var clickPos = _lastClickPos;
        //    if (_openSubPopups.TryGetValue(groupName, out var existing)) {
        //        NativeMethods.PositionWindowOffScreen(existing.GetWindowHandle());
        //        existing.Hide();
        //        existing._openSubPopups.Clear();
        //        existing._isLoaded = false;
        //        existing._parentPopup = null;
        //        _openSubPopups.Remove(groupName);
        //    }

        //    var subPopup = new PopupWindow(groupName);

        //    subPopup._parentPopup = this;
        //    subPopup._receivedCursorPos = clickPos;
        //    _openSubPopups[groupName] = subPopup;

        //    int disableTransitions = 1;
        //    NativeMethods.DwmSetWindowAttribute(subPopup.GetWindowHandle(),
        //        NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED,
        //        ref disableTransitions, sizeof(int));

        //    UpdateLastOpenTime();

        //    var root = this;
        //    while (root._parentPopup != null) root = root._parentPopup;
        //    root._focusTimer?.Dispose();
        //    root._focusTimer = null;
        //    root.StartFocusTimer();

        //    subPopup.Activate();
        //}
        private async void OpenSubPopup(string groupName) {
            var clickPos = _lastClickPos;

            if (_openSubPopups.TryGetValue(groupName, out var existing)) {
                existing.DisposeSubPopup();
                _openSubPopups.Remove(groupName);
            }

            var subPopup = new PopupWindow(groupName);
            subPopup._parentPopup = this;
            subPopup._receivedCursorPos = clickPos;
            _openSubPopups[groupName] = subPopup;

            NativeMethods.PositionWindowOffScreen(subPopup.GetWindowHandle());



            var settings = await SettingsHelper.LoadSettingsAsync();
            if (subPopup._disposed) return;   // closed while the settings were loading
            if (!settings.EnableWindowSlideAnimation || !_wasLaunchedFromTaskbar) {
                int disableTransitions = 1;
                NativeMethods.DwmSetWindowAttribute(subPopup.GetWindowHandle(),
                    NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED,
                    ref disableTransitions, sizeof(int));
            }




            UpdateLastOpenTime();

            var root = this;
            while (root._parentPopup != null) root = root._parentPopup;
            root._focusTimer?.Dispose();
            root._focusTimer = null;
            root.StartFocusTimer();

            // Pre-load config, then activate
            subPopup.DispatcherQueue.TryEnqueue(async () => {
                try {
                    if (subPopup._disposed) return;
                    await subPopup.LoadConfigurationForSubPopup();
                    if (!subPopup._disposed) subPopup.Activate();
                }
                catch (Exception ex) { Debug.WriteLine($"Sub-popup open failed: {ex.Message}"); }
            });
        }
        internal async Task LoadConfigurationForSubPopup() {
            _isLoaded = true;
            _hasBeenLoaded = true;
            await LoadConfiguration();
        }
        private void UpdateLastOpenTime() {
            _lastSubPopupOpenTime = DateTime.Now;
            _parentPopup?.UpdateLastOpenTime();
        }

        private bool IsLaunchedFromTaskbar(NativeMethods.POINT? cursorOverride = null) {
            NativeMethods.POINT cursor;
            if (cursorOverride.HasValue)
                cursor = cursorOverride.Value;
            else if (!NativeMethods.GetCursorPos(out cursor))
                return false;

            IntPtr monitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            NativeMethods.GetMonitorInfo(monitor, ref mi);

            bool workEqualsMonitor =
                mi.rcWork.top == mi.rcMonitor.top && mi.rcWork.bottom == mi.rcMonitor.bottom &&
                mi.rcWork.left == mi.rcMonitor.left && mi.rcWork.right == mi.rcMonitor.right;

            if (workEqualsMonitor) return NativeMethods.IsTaskbarAutoHide();

            int taskbarThickness = 60;

            if (mi.rcWork.bottom < mi.rcMonitor.bottom) {
                int taskbarTop = mi.rcWork.bottom;
                int taskbarBottom = mi.rcMonitor.bottom;
                return cursor.Y >= taskbarTop && cursor.Y <= taskbarBottom;
            }

            if (mi.rcWork.top > mi.rcMonitor.top) return cursor.Y < mi.rcWork.top + taskbarThickness;
            if (mi.rcWork.left > mi.rcMonitor.left) return cursor.X < mi.rcWork.left + taskbarThickness;
            if (mi.rcWork.right < mi.rcMonitor.right) return cursor.X > mi.rcWork.right - taskbarThickness;
            return false;
        }

        private void StartFocusTimer() {
            if (_parentPopup != null) { _parentPopup.StartFocusTimer(); return; }

            var old = Interlocked.Exchange(ref _focusTimer, null);
            old?.Dispose();

            var windowCts = _windowCts; // capture so callback doesn't touch disposed object
            System.Threading.Timer newTimer = null;
            int queued = 0;
            var dispatcher = DispatcherQueue;
            newTimer = new System.Threading.Timer(_ => {
                if (windowCts.IsCancellationRequested || Interlocked.Exchange(ref queued, 1) != 0) return;
                // The popup chain and XAML window handles are owned by the dispatcher.
                if (!dispatcher.TryEnqueue(() => {
                    try {
                        if (windowCts.IsCancellationRequested || !ReferenceEquals(_focusTimer, newTimer) ||
                            _folderOpening || ExtensionManager.IsFlyoutOpen ||
                            (DateTime.Now - _lastSubPopupOpenTime).TotalMilliseconds < 400) return;
                        if (!IsAnywhereInChain(NativeMethods.GetForegroundWindow())) CloseAllPopups();
                        else if (ExtensionManager.HasWindow) ExtensionManager.Tick();
                    }
                    finally { Interlocked.Exchange(ref queued, 0); }
                })) newTimer?.Dispose();
            }, null, 50, 50);

            Interlocked.Exchange(ref _focusTimer, newTimer);
        }
        private bool IsAnywhereInChain(IntPtr hwnd) {
            if (this.GetWindowHandle() == hwnd) return true;
            if (ExtensionManager.ContainsWindow(hwnd)) return true;
            foreach (var sub in _openSubPopups.Values)
                if (sub.IsAnywhereInChain(hwnd)) return true;
            return false;
        }

        private readonly Action _unfollowDirection;
        private bool _disposed;

        // Sub-popups only: the root popup is reused, a sub-popup is created per open and must be closed.
        private void DisposeSubPopup() {
            if (_disposed) return;
            _disposed = true;

            foreach (var child in _openSubPopups.Values.ToList()) child.DisposeSubPopup();
            _openSubPopups.Clear();

            _windowCts.Cancel();
            _badgeTimer?.Stop();
            StopEntranceStoryboard();
            CleanupUISettings();
            Activated -= Window_Activated;

            NativeMethods.PositionWindowOffScreen(this.GetWindowHandle());
            this.Hide();
            ClearContent();
            _parentPopup = null;

            // Deferred: this can run inside one of this window's own event handlers
            DispatcherQueue.TryEnqueue(() => {
                try {
                    _unfollowDirection();
                    if (_subclassProc != null)
                        NativeMethods.RemoveWindowSubclass(_hwnd, _subclassProc, (IntPtr)SUBCLASS_ID);
                    _windowHelper.Detach();
                    Close();
                }
                catch (Exception ex) { Debug.WriteLine($"Sub-popup close failed: {ex.Message}"); }
            });
        }

        private void CloseAllChildrenRecursive(Dictionary<string, PopupWindow> subs) {
            SetExtItem(null);
            ExtensionManager.CloseAll();
            foreach (var sub in subs.Values.ToList()) {
                CloseAllChildrenRecursive(sub._openSubPopups);
                sub.DisposeSubPopup();
            }
        }

        private void StopFocusTimer() {
            if (_parentPopup != null) { _parentPopup.StopFocusTimer(); return; }
            var t = Interlocked.Exchange(ref _focusTimer, null);
            t?.Dispose();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref NativeMethods.POINT p);

        // Screen rectangle (physical pixels) of an item's cell in this popup; empty when it can't be found.
        private RectInt32 GetItemScreenRect(PopupItem item) {
            try {
                if (item == null || _gridView == null) return default;
                if (_gridView.ContainerFromItem(item) is not FrameworkElement fe || fe.XamlRoot == null) return default;
                var tl = fe.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
                double s = fe.XamlRoot.RasterizationScale;
                var origin = new NativeMethods.POINT();                       // client area origin on screen
                if (!ClientToScreen(this.GetWindowHandle(), ref origin)) return default;
                return new RectInt32(origin.X + (int)Math.Round(tl.X * s), origin.Y + (int)Math.Round(tl.Y * s),
                                     (int)Math.Round(fe.ActualWidth * s), (int)Math.Round(fe.ActualHeight * s));
            }
            catch { return default; }
        }
        private async void OpenNestedGroup(PopupItem item) {
            var click = _lastClickPos;
            if (!ExtensionManager.CanHandle("group")) {
                CloseAllPopups();
                TryLaunchApp(item.Path, item.Args);
                return;
            }
            var theme = (Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default;

            SetExtItem(item);                                   // NEW: keep this item highlighted
            UpdateLastOpenTime();
            StopFocusTimer();
            StartFocusTimer();

            string json = await BuildNestedPayloadAsync(item.SubgroupName);
            bool shown = await ExtensionManager.ShowAsync(new ShowRequest {
                Kind = "group",
                Json = json,
                Target = item.SubgroupName,
                X = click.X,
                Y = click.Y,
                Anchor = GetItemScreenRect(item)          // NEW: the clicked icon, so the popup opens above it
            }, theme);

            if (!shown) {
                SetExtItem(null);                               // NEW
                CloseAllPopups();
                TryLaunchApp(item.Path, item.Args);
                return;
            }

            if (!_isPopupCurrentlyOpen) { ExtensionManager.CloseAll(); SetExtItem(null); }   // CHANGED
            else UpdateLastOpenTime();
        }
        private void OnNestedAction(string action, string path, string args) {
            switch (action) {
                case "launch": CloseAllPopups(); TryLaunchApp(path, args); break;   // left click
                case "open": TryLaunchApp(path, args); break;                       // menu
                case "admin": TryRunAsAdmin(path, args); break;
                case "location": OpenFileLocation(path); break;
                case "folder": OpenFolderPopup(path); break;
                case "edit": {
                        try {
                            int id = JsonConfigHelper.FindKeyByGroupName(path);   // reads groups.json, works with the popup closed
                            new EditGroupHelper("Edit Group", id).Activate();
                        }
                        catch (Exception ex) { Debug.WriteLine($"edit '{path}': {ex.Message}"); }
                        break;
                    }
                case "launchall": _ = JsonConfigHelper.LaunchAll(path); break;
                case "reorder": _ = SaveNestedOrderAsync(path, args.Split('\n', StringSplitOptions.RemoveEmptyEntries)); break;
            }
        }

        private string GetNestedAccent() {
            var s = SettingsHelper.GetCurrentSettings();
            if ((s?.PopupTheme ?? "WindowsMode") == "WindowsMode" && s != null && s.PopupAccentBackground &&
                IsAccentColorOnStartTaskbarEnabled() &&
                Application.Current.Resources.TryGetValue("SystemAccentColorDark2", out object o) && o is Windows.UI.Color c)
                return $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
            return null;
        }

        private static async Task<string> ResolveNestedIconAsync(string kind, string target, string path, string custom) {
            await _iconLoadSemaphore.WaitAsync();
            try {
                if (!string.IsNullOrWhiteSpace(custom) && File.Exists(custom)) return custom;
                if (kind == "folder") return await IconCache.GetFolderIconPathAsync(target);
                return Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase)
                    ? await IconHelper.GetUrlFileIconAsync(path)
                    : await IconCache.GetIconPathAsync(path);
            }
            catch { return null; }
            finally { _iconLoadSemaphore.Release(); }
        }

        // One JSON with the opened group plus every group reachable from it (visited-set = cycle safe).
        private async Task<string> BuildNestedPayloadAsync(string rootName) {
            string configPath = JsonConfigHelper.GetDefaultConfigPath();
            var nestedGroups = await Task.Run(() => JsonSerializer.Deserialize<Dictionary<string, GroupData>>(
                JsonConfigHelper.ReadJsonFromFile(configPath), JsonOptions));
            var settings = await SettingsHelper.LoadSettingsAsync();
            bool folderSupport = ExtensionManager.CanHandle("folder");

            var built = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            queue.Enqueue(rootName);

            while (queue.Count > 0) {
                string name = queue.Dequeue();
                if (built.ContainsKey(name)) continue;
                var group = nestedGroups?.Values.FirstOrDefault(g => g.GroupName.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (group == null) continue;

                var rows = new List<(string FilePath, PathData Data, string Kind, string Target, string Tooltip)>();
                if (group.Path == null) continue;
                Task nestedMeta = GroupModelCache.WarmPathsAsync(group.Path.Keys);
                if (!nestedMeta.IsCompleted) await Task.WhenAny(nestedMeta, Task.Delay(PopupPolicy.MetadataBudgetMs));
                foreach (var kv in group.Path ?? new Dictionary<string, PathData>()) {
                    string kind = "app", target = kv.Key;
                    if (folderSupport && (Directory.Exists(kv.Key) || ShellPlaces.IsPlace(kv.Key))) kind = "folder";
                    GroupModelCache.LnkMeta? meta = null;
                    if (nestedMeta.IsCompletedSuccessfully && GroupModelCache.TryGetCachedMeta(kv.Key, out var found))
                        meta = found;
                    if (kind != "folder" && meta?.IsSubgroup == true) {
                        kind = "group";
                        target = meta.SubgroupName;
                        queue.Enqueue(target);
                    }
                    string tip = !string.IsNullOrEmpty(kv.Value.Tooltip) ? kv.Value.Tooltip :
                        meta?.DisplayName ?? Path.GetFileNameWithoutExtension(kv.Key);
                    rows.Add((kv.Key, kv.Value, kind, target, tip));
                }
                if (group.SortMode == "Alphabetical")
                    rows = rows.OrderBy(r => r.Tooltip, StringComparer.OrdinalIgnoreCase).ToList();

                var items = await Task.WhenAll(rows.Select(async r => new {
                    path = r.FilePath,
                    tooltip = r.Tooltip,
                    args = r.Data.Args ?? "",
                    kind = r.Kind,
                    target = r.Target,
                    iconPath = await ResolveNestedIconAsync(r.Kind, r.Target, r.FilePath, r.Data.Icon)
                }));

                built[group.GroupName] = new {
                    name = group.GroupName,
                    showHeader = group.GroupHeader,
                    columns = group.GroupCol,
                    showLabels = group.ShowLabels,
                    labelSize = group.LabelSize > 0 ? group.LabelSize : DEFAULT_LABEL_SIZE,
                    labelPosition = group.LabelPosition ?? DEFAULT_LABEL_POSITION,
                    headerPosition = group.HeaderPosition ?? "Top",
                    layout = group.Layout ?? "Default",
                    iconSize = group.IconSize ?? "Normal",
                    canReorder = group.SortMode != "Alphabetical",
                    items
                };
            }

            return JsonSerializer.Serialize(new {
                groups = built,
                root = _groupFilter,                 // the main group this chain was opened from
                contentSlide = settings.EnableContentSlideAnimation,
                launchAll = settings.EnableLaunchAll,
                accent = GetNestedAccent(),
                main = new { iconSize = _iconSizeName, showLabels = _showLabels, labelSize = _labelSize, labelPosition = _labelPosition }
            });
        }
        private static Style _gridItemStyle;
        private static Style GetGridItemStyle() {
            if (_gridItemStyle != null) return _gridItemStyle;
            var style = new Style(typeof(GridViewItem));
            if (Application.Current.Resources.TryGetValue("DefaultGridViewItemStyle", out object o) && o is Style basedOn)
                style.BasedOn = basedOn;
            style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0.0));
            style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0.0));
            return _gridItemStyle = style;
        }

        private async Task SaveNestedOrderAsync(string groupName, string[] orderedPaths) {
            try {
                var match = _groups?.FirstOrDefault(g => g.Value.GroupName.Equals(groupName, StringComparison.OrdinalIgnoreCase));
                if (match?.Key == null) return;
                await SaveOrderAsync(match.Value.Key, match.Value.Value.GroupName, orderedPaths.ToArray());
            }
            catch (Exception ex) {
                Debug.WriteLine($"SaveNestedOrderAsync: {ex.Message}");
                ShowErrorDialog(Loc.T("PopupSaveOrderFailed", ex.Message));
            }
        }
        private void GridView_ItemClick(object sender, ItemClickEventArgs e) {
            if (e.ClickedItem is PopupItem popupItem) {
                if ((popupItem.IsSubgroup || popupItem.IsFolder) && ClosedByThisClick(popupItem)) return;
                if (popupItem.IsSubgroup && ExtensionManager.CanHandle("group")) {
                    OpenNestedGroup(popupItem);
                }
                else if (popupItem.IsFolder) {
                    OpenFolderPopup(popupItem.FolderPath, from: popupItem);
                }
                else {
                    var root = this;
                    while (root._parentPopup != null) root = root._parentPopup;

                    string capturedPath = popupItem.Path;
                    string capturedArgs = popupItem.Args;
                    var info = new ItemInfo(popupItem.Path, popupItem.Args, popupItem.Name, popupItem.IsFolder,
                        popupItem.IsSubgroup, popupItem.SubgroupName, _groupFilter);

                    root.DispatcherQueue.TryEnqueue(() => {
                        root.CloseAllPopups();
                        bool handled = ExtensionManager.TryHandleItemClick(ClickTarget, info);
                        Debug.WriteLine($"ItemClick '{info.Path}' handled={handled}");
                        if (!handled)
                            TryLaunchApp(capturedPath, capturedArgs);
                    });

                    if (_parentPopup != null) this.Hide();
                }
            }
        }

        private static PopupWindow RootHost;
        private static bool _folderOpening;
        // Appearance the folder extension can follow ("Follow main popup"): the group opened directly, else the popup chain's root.
        private static string BuildAppearanceJson(PopupWindow root, GroupData group) {
            // Not opened directly: the group the root popup shows (all of its customization), if there is one
            if (group == null && root._groups != null && !string.IsNullOrEmpty(root._groupFilter))
                group = root._groups.Values.FirstOrDefault(g => g.GroupName.Equals(root._groupFilter, StringComparison.OrdinalIgnoreCase));

            var main = group != null
                ? new {
                    iconSize = group.IconSize ?? "Normal",
                    showLabels = group.ShowLabels,
                    labelSize = group.LabelSize > 0 ? group.LabelSize : DEFAULT_LABEL_SIZE,
                    labelPosition = group.LabelPosition ?? DEFAULT_LABEL_POSITION,
                    columns = group.GroupCol,
                    showHeader = group.GroupHeader,
                    headerPosition = group.HeaderPosition ?? "Top",
                    layout = group.Layout ?? "Default"
                }
                : new {
                    iconSize = root._iconSizeName,
                    showLabels = root._showLabels,
                    labelSize = root._labelSize,
                    labelPosition = root._labelPosition,
                    columns = root._currentColumns,
                    showHeader = false,
                    headerPosition = "Top",
                    layout = "Default"
                };
            return JsonSerializer.Serialize(new { main, root = group?.GroupName });   // root: the main group this chain was opened from (null on Home)
        }

        private async void OpenFolderPopup(string path, NativeMethods.POINT? at = null, GroupData group = null, PopupItem from = null) {
            var root = this;
            while (root._parentPopup != null) root = root._parentPopup;
            RootHost = root;

            if (!ExtensionManager.CanHandle("folder")) {
                if (at.HasValue) _isPopupCurrentlyOpen = false;
                TryLaunchApp(path, "");
                return;
            }
            var theme = (root.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default;
            string json = BuildAppearanceJson(root, group);

            RectInt32 anchor; PointInt32 cur;
            if (at.HasValue) {
                anchor = new RectInt32(at.Value.X, at.Value.Y, 1, 1);
                cur = new PointInt32(at.Value.X, at.Value.Y);
            }
            else {
                var itemRect = GetItemScreenRect(from);   // same anchor OpenNestedGroup uses
                if (itemRect.Width > 0 && itemRect.Height > 0) {
                    anchor = itemRect;
                }
                else {
                    NativeMethods.GetWindowRect(this.GetWindowHandle(), out var r);
                    anchor = new RectInt32(r.left, r.top, r.right - r.left, r.bottom - r.top);
                }
                cur = new PointInt32(_lastClickPos.X, _lastClickPos.Y);
            }

            if (from != null) SetExtItem(from);

            _folderOpening = true;
            try {
                UpdateLastOpenTime();
                root.StopFocusTimer();
                root.StartFocusTimer();

                bool shown = at.HasValue
                    ? await ExtensionManager.ShowAsync(new ShowRequest {
                        Kind = "folder",
                        Json = json,
                        Target = path,
                        X = at.Value.X,
                        Y = at.Value.Y,
                        Place = h => NativeMethods.PositionWindowAboveTaskbar(h, show: false, cursorOverride: at)
                    }, theme)
                    : await ExtensionManager.ShowAsync(new ShowRequest {
                        Kind = "folder",
                        Json = json,
                        Target = path,
                        Anchor = anchor,
                        X = cur.X,
                        Y = cur.Y
                    }, theme);

                if (!shown) {
                    SetExtItem(null);
                    if (at.HasValue) _isPopupCurrentlyOpen = false;
                    TryLaunchApp(path, "");
                    return;
                }

                if (!_isPopupCurrentlyOpen) { ExtensionManager.CloseAll(); SetExtItem(null); }
                else UpdateLastOpenTime();
            }
            finally {
                _folderOpening = false;
            }
        }
        internal void CloseAllPopups() {
            if (_disposed || _isClosing || _closeTcs?.Task.IsCompleted == false) return;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _closeTcs = completion;
            var dispatcher = DispatcherQueue;

            void Finish() {
                try { if (!_disposed && ReferenceEquals(completion, _closeTcs)) HideAndResetSize(); }
                catch (Exception ex) { Debug.WriteLine($"Popup cleanup: {ex.Message}"); }
                finally { completion.TrySetResult(true); }
            }
            try {
                SetExtItem(null);
                ScheduleTaskbarRestoreForCurrent();
                StopFocusTimer();
                _isLoaded = false;
                _isPopupCurrentlyOpen = false;
                _lastHiddenAt = DateTime.Now;
                CloseAllChildrenRecursive(_openSubPopups);
                _openSubPopups.Clear();
                var settings = SettingsHelper.GetCurrentSettings();
                if (_wasLaunchedFromTaskbar && settings.EnableWindowSlideAnimation && !IsFastHoverReveal) {
                    AnimateWindowSlideDown(this.GetWindowHandle(), () => {
                        if (!dispatcher.TryEnqueue(Finish)) completion.TrySetResult(false);
                    });
                }
                else Finish();
            }
            catch (Exception ex) {
                Debug.WriteLine($"Close popup: {ex.Message}");
                Finish();
            }
        }
        //private void GridView_ItemClick(object sender, ItemClickEventArgs e) {
        //    if (e.ClickedItem is PopupItem popupItem) {
        //        if (popupItem.IsSubgroup) {
        //            OpenSubPopup(popupItem.SubgroupName);
        //        }

        //        else {
        //            var root = this;
        //            while (root._parentPopup != null) root = root._parentPopup;

        //            string capturedPath = popupItem.Path;
        //            string capturedArgs = popupItem.Args;

        //            root.DispatcherQueue.TryEnqueue(async () => {
        //                root.StopFocusTimer();
        //                CloseAllChildrenRecursive(root._openSubPopups);
        //                root._openSubPopups.Clear();
        //                root._isLoaded = false;
        //                _isPopupCurrentlyOpen = false;
        //                _lastHiddenAt = DateTime.Now;
        //                var settings = await SettingsHelper.LoadSettingsAsync();
        //                if (root._wasLaunchedFromTaskbar && settings.EnableWindowSlideAnimation) {
        //                    root.AnimateWindowSlideDown(root.GetWindowHandle(), () => {
        //                        root.DispatcherQueue.TryEnqueue(() => {
        //                            root.HideAndResetSize();
        //                            NativeMethods.PositionWindowOffScreen(root.GetWindowHandle());
        //                        });
        //                    });
        //                }
        //                else {
        //                    root.Hide();
        //                    NativeMethods.PositionWindowOffScreen(root.GetWindowHandle());
        //                }

        //                TryLaunchApp(capturedPath, capturedArgs);
        //            });

        //            if (_parentPopup != null) this.Hide();
        //        }
        //    }
        //}

        private async void GridView_RightTapped(object sender, RightTappedRoutedEventArgs e) {
            var item = (e.OriginalSource as FrameworkElement)?.DataContext as PopupItem;
            if (item != null) await ShowItemMenuAsync(item, e);

        }

        private bool _isLoaded = false;
        private bool _isCardLayout;


        private async void Window_Activated(object sender, WindowActivatedEventArgs e) {
            if (e.WindowActivationState == WindowActivationState.Deactivated) {
                Trace("deactivated");
                if (_parentPopup != null) return;
                if (_focusTimer != null) return;
                if (_isClosing || _closeTcs?.Task.IsCompleted == false) return;
                if (!this.AppWindow.IsVisible) return;
                _isClosing = true;
                ++_slideSeq;
                string closingGroup = _groupFilter;
                ScheduleTaskbarRestoreForCurrent();

                bool wasLoaded = _isLoaded;
                if (!_isFlyoutOpen)
                    _isLoaded = false;
                CleanupUISettings();

                if (_hasBeenLoaded && !string.IsNullOrEmpty(closingGroup) && wasLoaded) {
                    var settings = await SettingsHelper.LoadSettingsAsync();

                    void DoCleanup() {

                        StopEntranceStoryboard();
                        _wasLaunchedFromTaskbar = false;
                        this.Hide();
                        var offscreen = GetOffscreenSize();
                        _windowHelper.IsAlwaysOnTop = false;

                        _windowHelper.SetSize(offscreen.Width, offscreen.Height);
                        NativeMethods.PositionWindowOffScreen(this.GetWindowHandle());



                        if (_parentPopup == null) {
                            _isPopupCurrentlyOpen = false;
                            _lastHiddenAt = DateTime.Now;
                        }
                        try {
                            UnsubscribeGridViewHandlers();
                            _iconLoadCts.Cancel();

                            foreach (var item in PopupItems) {
                                if (item.Icon != null) {
                                    // Icons may be shared BitmapImage instances owned by MemoryIconBank.
                                    // Never clear UriSource here: doing so clears the decoded source for every
                                    // later popup that reuses the cached bitmap (popup turns blank after the
                                    // first close). Just drop this item's reference.
                                    item.Icon = null;
                                }
                            }
                            PopupItems.Clear();
                            GridPanel.Children.Clear();
                            Header.Visibility = Visibility.Collapsed;
                            HeaderText.Text = "";
                            _anyGroupDisplayed = false;

                            for (int i = _backgroundTasks.Count - 1; i >= 0; i--) {
                                if (_backgroundTasks[i].IsCompleted) {
                                    _backgroundTasks[i].Dispose();
                                    _backgroundTasks.RemoveAt(i);
                                }
                            }

                            _groups = null;
                            _clickedItem = null;
                            _gridView = null;
                        }
                        catch (Exception ex) {
                            Debug.WriteLine($"UI cleanup error: {ex.Message}");
                        }
                        finally {
                            _isClosing = false;
                        }
                    }

                    this.DispatcherQueue.TryEnqueue(() => {
                        if (_wasLaunchedFromTaskbar && settings.EnableWindowSlideAnimation && !IsFastHoverReveal) {
                            AnimateWindowSlideDown(this.GetWindowHandle(), () => {
                                DispatcherQueue.TryEnqueue(DoCleanup);
                            });
                        }
                        else {
                            DoCleanup();
                        }
                    });

                }
                else {
                    _isClosing = false;
                }
            }
            else if (e.WindowActivationState == WindowActivationState.CodeActivated ||
                     e.WindowActivationState == WindowActivationState.PointerActivated) {
                HideFromSwitchers();
                MainGrid.UpdateLayout();

                if (_isClosing) return;

                if (!_isLoaded && !_isFlyoutOpen && !_suppressActivationLoad) {
                    await LoadConfiguration();
                    _isLoaded = true;
                    _hasBeenLoaded = true;
                }

                if (useFileMode) {
                    if (_cachedAppFolderPath == null) {
                        string appDataPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                        _cachedAppFolderPath = Path.Combine(appDataPath, "AppGroup");
                        _cachedLastOpenPath = Path.Combine(_cachedAppFolderPath, "lastOpen");
                    }
                    try {
                        if (File.Exists(_cachedLastOpenPath)) {
                            string fileGroupFilter = File.ReadAllText(_cachedLastOpenPath).Trim();
                            if (!string.IsNullOrEmpty(fileGroupFilter))
                                _groupFilter = fileGroupFilter;
                        }
                    }
                    catch (Exception ex) {
                        Debug.WriteLine($"Error reading group name from file: {ex.Message}");
                    }
                }

                if (!_isUISettingsSubscribed) {
                    _uiSettings ??= new UISettings();
                    _uiSettings.ColorValuesChanged += UiSettings_ColorValuesChanged;
                    _isUISettingsSubscribed = true;
                }

                UpdateMainGridBackground(_uiSettings);

                if ((_openSubPopups.Count > 0 || ExtensionManager.HasWindow) &&
      (DateTime.Now - _lastSubPopupOpenTime).TotalMilliseconds > 400) {
                    CloseAllChildrenRecursive(_openSubPopups);
                    _openSubPopups.Clear();
                }

                if (_parentPopup == null) ScheduleTaskbarGrayscale();
            }
        }
        private void CleanupUISettings() {
            if (_isUISettingsSubscribed && _uiSettings != null) {
                _uiSettings.ColorValuesChanged -= UiSettings_ColorValuesChanged;
                _isUISettingsSubscribed = false;
            }
        }

        private static Task RunQueuedTaskbarIconJobAsync(Func<Task> job) {
            // Chain jobs in enqueue order. Jobs touch files and shell links only, never WinUI.
            lock (TaskbarQueueGate) {
                _taskbarTail = _taskbarTail.ContinueWith(async previous => {
                    if (previous.IsFaulted) Debug.WriteLine(previous.Exception);
                    await job().ConfigureAwait(false);
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
                return _taskbarTail;
            }
        }

        // Snapshot both the group name and its icon before any await. All shortcut icon writes are
        // queued in UI-event order, so a slow grayscale job can never beat the matching restore job.
        private void ScheduleTaskbarGrayscale() {
            if (_parentPopup != null || _stripPresentation) return;
            int generation = Interlocked.Increment(ref _taskbarIconGeneration);
            string groupName = _groupFilter;
            string groupIcon = iconGroup;
            if (string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(groupIcon)) return;
            _ = RunQueuedTaskbarIconJobAsync(async () => {
                try {
                    if (!SettingsHelper.GetCurrentSettings().UseGrayscaleIcon) return;
                    if (generation != Volatile.Read(ref _taskbarIconGeneration)) return;
                    string original = IconHelper.FindOrigIcon(groupIcon);
                    if (string.IsNullOrEmpty(original) || !File.Exists(original)) return;
                    string bwIcon = await IconHelper.CreateBlackWhiteIconAsync(original);
                    if (string.IsNullOrEmpty(bwIcon) || !File.Exists(bwIcon)) return;
                    if (generation != Volatile.Read(ref _taskbarIconGeneration)) return;
                    await TaskbarManager.WaitForShellMenuClosedAsync(() => generation != Volatile.Read(ref _taskbarIconGeneration));
                    if (generation != Volatile.Read(ref _taskbarIconGeneration)) return;
                    await TaskbarManager.UpdateTaskbarShortcutIcon(groupName, bwIcon);
                }
                catch (Exception ex) {
                    Debug.WriteLine($"Background taskbar update error: {ex.Message}");
                }
            });
        }

        private Task RestoreTaskbarIconAsync(string groupName, string groupIcon, int generation) {
            return RunQueuedTaskbarIconJobAsync(async () => {
                try {
                    if (generation != Volatile.Read(ref _taskbarIconGeneration)) return;
                    string original = File.Exists(groupIcon) ? groupIcon : IconHelper.FindOrigIcon(groupIcon);
                    if (string.IsNullOrEmpty(original) || !File.Exists(original)) return;
                    // Right-clicking a pinned shortcut opens the taskbar jump list. Saving its .lnk
                    // while that menu is open makes Explorer dismiss the menu before "Edit group" can be clicked.
                    await TaskbarManager.WaitForShellMenuClosedAsync(() => generation != Volatile.Read(ref _taskbarIconGeneration));
                    if (generation != Volatile.Read(ref _taskbarIconGeneration)) return;
                    await TaskbarManager.UpdateTaskbarShortcutIcon(groupName, original);
                }
                catch (Exception ex) {
                    Debug.WriteLine($"Background taskbar restore error: {ex.Message}");
                }
            });
        }

        private void ScheduleTaskbarRestoreForCurrent() {
            if (_parentPopup != null || _stripPresentation) return;
            int generation = Interlocked.Increment(ref _taskbarIconGeneration);
            string groupName = _groupFilter;
            string groupIcon = iconGroup;
            if (string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(groupIcon)) return;
            _backgroundTasks.RemoveAll(task => task.IsCompleted);
            _backgroundTasks.Add(RestoreTaskbarIconAsync(groupName, groupIcon, generation));
        }

        private void TryLaunchApp(string path, string args) {
            try {
                AppLauncher.Launch(path, args);
            }
            catch (Exception ex) {
                Debug.WriteLine($"Failed to launch {path}: {ex.Message}");
                ShowErrorDialog(Loc.T("PopupLaunchFailed", path, ex.Message));
            }
        }

        //private void TryRunAsAdmin(string path, string args) {
        //    try {
        //        string workingDirectory = Path.GetDirectoryName(path);

        //        string psArgs = string.IsNullOrEmpty(args)
        //            ? $"-FilePath '{path.Replace("'", "''")}' -Verb RunAs"
        //            : $"-FilePath '{path.Replace("'", "''")}' -ArgumentList '{args.Replace("'", "''")}' -Verb RunAs";

        //        if (!string.IsNullOrEmpty(workingDirectory) && Directory.Exists(workingDirectory))
        //            psArgs += $" -WorkingDirectory '{workingDirectory.Replace("'", "''")}'";

        //        var psi = new System.Diagnostics.ProcessStartInfo {
        //            FileName = "powershell.exe",
        //            Arguments = $"-WindowStyle Hidden -Command \"Start-Process {psArgs}\"",
        //            UseShellExecute = false,
        //            CreateNoWindow = true
        //        };
        //        System.Diagnostics.Process.Start(psi)?.Close();
        //    }
        //    catch (Exception ex) {
        //        Debug.WriteLine($"Failed to run as admin {path}: {ex.Message}");
        //        ShowErrorDialog(Loc.T("PopupRunAdminFailed", path, ex.Message));
        //    }
        //}
        private void TryRunAsAdmin(string path, string args) {
            try {
                string? dir = Path.GetDirectoryName(path);
                var psi = new System.Diagnostics.ProcessStartInfo {
                    FileName = path,
                    Arguments = args,
                    Verb = "runas",
                    UseShellExecute = true,
                    WorkingDirectory = (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) ? dir : null
                };
                System.Diagnostics.Process.Start(psi)?.Close();
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) {
                // User cancelled the UAC prompt, nothing to report
            }
            catch (Exception ex) {
                Debug.WriteLine($"Failed to run as admin {path}: {ex.Message}");
                ShowErrorDialog(Loc.T("PopupRunAdminFailed", path, ex.Message));
            }
        }
        private void OpenFileLocation(string path) {
            try {
                string directory = Path.GetDirectoryName(path);
                if (Directory.Exists(directory))
                    System.Diagnostics.Process.Start("explorer.exe", directory);
                else
                    throw new Exception("Directory does not exist.");
            }
            catch (Exception ex) {
                Debug.WriteLine($"Failed to open file location {path}: {ex.Message}");
                ShowErrorDialog(Loc.T("PopupOpenLocationFailed", path, ex.Message));
            }
        }

        private void ShowErrorDialog(string message) {
            DialogService.ShowError(message);
        }

        //private MenuFlyout CreateItemFlyout() {
        //    MenuFlyout flyout = new MenuFlyout();

        //    var openItem = new MenuFlyoutItem { Text = "Open", Icon = new FontIcon { Glyph = "\ue8a7" } };
        //    openItem.Click += OpenItem_Click;
        //    flyout.Items.Add(openItem);

        //    var runAsAdminItem = new MenuFlyoutItem { Text = "Run as Administrator", Icon = new FontIcon { Glyph = "\uE7EF" } };
        //    runAsAdminItem.Click += RunAsAdminItem_Click;
        //    flyout.Items.Add(runAsAdminItem);

        //    var fileLocationItem = new MenuFlyoutItem { Text = "Open File Location", Icon = new FontIcon { Glyph = "\ued43" } };
        //    fileLocationItem.Click += OpenFileLocation_Click;
        //    flyout.Items.Add(fileLocationItem);

        //    flyout.Items.Add(new MenuFlyoutSeparator());

        //    var editItem = new MenuFlyoutItem { Text = "Edit this Group", Icon = new FontIcon { Glyph = "\ue70f" } };
        //    editItem.Click += EditGroup_Click;
        //    flyout.Items.Add(editItem);

        //    var launchAll = new MenuFlyoutItem { Text = "Launch All", Icon = new FontIcon { Glyph = "\ue8a9" } };
        //    launchAll.Click += launchAllGroup_Click;
        //    flyout.Items.Add(launchAll);

        //    return flyout;
        //}

        private async Task<MenuFlyout> CreateItemFlyoutAsync() {
            MenuFlyout flyout = new MenuFlyout();

            var openItem = new MenuFlyoutItem { Text = "Open", Icon = new FontIcon { Glyph = "\ue8a7" } };
            openItem.Click += OpenItem_Click;
            flyout.Items.Add(openItem);

            var runAsAdminItem = new MenuFlyoutItem { Text = "Run as Administrator", Icon = new FontIcon { Glyph = "\uE7EF" } };
            runAsAdminItem.Click += RunAsAdminItem_Click;
            flyout.Items.Add(runAsAdminItem);

            var fileLocationItem = new MenuFlyoutItem { Text = "Open File Location", Icon = new FontIcon { Glyph = "\ued43" } };
            fileLocationItem.Click += OpenFileLocation_Click;
            flyout.Items.Add(fileLocationItem);

            flyout.Items.Add(new MenuFlyoutSeparator());

            var editItem = new MenuFlyoutItem { Text = "Edit this Group", Icon = new FontIcon { Glyph = "\ue70f" } };
            editItem.Click += EditGroup_Click;
            flyout.Items.Add(editItem);

            var settings = await SettingsHelper.LoadSettingsAsync();
            if (settings.EnableLaunchAll) {
                var launchAll = new MenuFlyoutItem { Text = "Launch All", Icon = new FontIcon { Glyph = "\ue8a9" } };
                launchAll.Click += launchAllGroup_Click;
                flyout.Items.Add(launchAll);
            }

            return flyout;
        }
        private async void launchAllGroup_Click(object sender, RoutedEventArgs e) {
            if (!string.IsNullOrEmpty(_groupFilter)) {
                var matchingGroup = _groups?.Values.FirstOrDefault(g =>
                    g.GroupName.Equals(_groupFilter, StringComparison.OrdinalIgnoreCase));
                if (matchingGroup != null)
                    await JsonConfigHelper.LaunchAll(matchingGroup.GroupName);
            }
        }

        private void EditGroup_Click(object sender, RoutedEventArgs e) {
            EditGroupHelper editGroup = new EditGroupHelper("Edit Group", _groupId);
            editGroup.Activate();
        }

        private void OpenItem_Click(object sender, RoutedEventArgs e) {
            if (_clickedItem != null) TryLaunchApp(_clickedItem.Path, _clickedItem.Args);
        }

        private void RunAsAdminItem_Click(object sender, RoutedEventArgs e) {
            if (_clickedItem != null) TryRunAsAdmin(_clickedItem.Path, _clickedItem.Args);
        }

        private void OpenFileLocation_Click(object sender, RoutedEventArgs e) {
            if (_clickedItem != null) OpenFileLocation(_clickedItem.Path);
        }

        private string GetDisplayName(string filePath) {
            if (string.IsNullOrEmpty(filePath)) return "Unknown";
            string extension = Path.GetExtension(filePath).ToLower();
            if (string.IsNullOrEmpty(extension)) return Path.GetFileName(filePath);
            if (extension == ".exe") {
                try {
                    var versionInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(filePath);
                    if (!string.IsNullOrEmpty(versionInfo.FileDescription)) return versionInfo.FileDescription;
                }
                catch { }
            }
            return Path.GetFileNameWithoutExtension(filePath);
        }



        private Tuple<float, int, int> GetDisplayInformation(NativeMethods.POINT? targetPoint = null) {
            IntPtr monitor = targetPoint.HasValue
                ? NativeMethods.MonitorFromPoint(targetPoint.Value, NativeMethods.MONITOR_DEFAULTTONEAREST)
                : NativeMethods.MonitorFromWindow(WindowNative.GetWindowHandle(this), NativeMethods.MONITOR_DEFAULTTONEAREST);

            NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _);
            float scaleFactor = dpiX / 96f;

            var monitorInfo = new NativeMethods.MONITORINFOEX { cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFOEX)) };
            NativeMethods.GetMonitorInfo(monitor, ref monitorInfo);
            int screenWidth = monitorInfo.rcMonitor.right - monitorInfo.rcMonitor.left;
            int screenHeight = monitorInfo.rcMonitor.bottom - monitorInfo.rcMonitor.top;
            return new Tuple<float, int, int>(scaleFactor, screenWidth, screenHeight);
        }
    }
}