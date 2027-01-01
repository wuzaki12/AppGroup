#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace AppGroupRightStrip;

internal sealed class RightGravityStripFormV2 : Form
{
    private readonly PopupLink _link;
    private readonly StripData _data;
    private List<string> Groups => _data.Names;
    private readonly Timer _dwell = new();
    private readonly Timer _zBurst = new() { Interval = 16 };
    private readonly ToolTip _tip = new();
    private readonly ContextMenuStrip _menu = new();
    private ContextMenuStrip? _chooser;
    private readonly Gesture _gesture = new();
    private readonly Stopwatch _sinceZ = new(), _moveClock = Stopwatch.StartNew();
    private TaskbarGap? _gap;
    private Rectangle _lastPlaced;
    private int _hoverIndex = -1;
    private bool _collapsedMode, _dark, _contrast, _rightArmed, _marked, _closing;
    private bool _zRepairQueued, _repairing;
    private int _zBurstTicks;
    private double _scale = 1;
    private int _placementAnchor, _pendingAnchor;
    private readonly Stopwatch _pendingAnchorSince = new();
    private IntPtr _pressForeground;
    private Point _previous;
    private long _lastMove = -1;
    private static readonly uint SelfPid = CurrentPid();
    private static uint CurrentPid() { using var self = Process.GetCurrentProcess(); return (uint)self.Id; }
    private bool MenuOpen => _menu.Visible || _chooser?.Visible == true;

    public RightGravityStripFormV2(PopupLink link, StripData data, string reset, string exit)
    {
        _link = link;
        _data = data;
        Text = "AppGroupRightStrip";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        MarkMenu(_menu);
        _menu.Items.Add(reset, null, (_, _) =>
        {
            CancelInput();
            if (!_data.ResetOrder()) StripTrace.State("reset-failed");
            Invalidate();
        });
        _menu.Items.Add(exit, null, (_, _) => Application.ExitThread());
        _dwell.Tick += (_, _) => OpenHovered();
        _zBurst.Tick += (_, _) =>
        {
            RepairZOrder();
            if (++_zBurstTicks >= 30) _zBurst.Stop();
        };
    }

    // GA_ROOTOWNER can be a hidden WinForms owner. Mark the menu itself
    // so HoverOpen will not scan native icons behind an open chooser.
    private static void MarkMenu(ContextMenuStrip menu)
    {
        IntPtr hwnd = IntPtr.Zero;
        void Mark()
        {
            hwnd = menu.Handle;
            Win32.SetPropW(hwnd, Win32.Marker, new IntPtr(1));
        }
        menu.HandleCreated += (_, _) => Mark();
        menu.HandleDestroyed += (_, _) =>
        {
            if (hwnd != IntPtr.Zero) Win32.RemovePropW(hwnd, Win32.Marker);
            hwnd = IntPtr.Zero;
        };
        if (menu.IsHandleCreated) Mark();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOPMOST;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation => true;
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _marked = Win32.SetPropW(Handle, Win32.Marker, new IntPtr(1));
        _lastPlaced = Rectangle.Empty;
    }
    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_marked) Win32.RemovePropW(Handle, Win32.Marker);
        _marked = false;
        base.OnHandleDestroyed(e);
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Win32.WM_MOUSEACTIVATE) { m.Result = (IntPtr)Win32.MA_NOACTIVATE; return; }
        if (!_closing && (m.Msg == 0x001F /* WM_CANCELMODE */ || m.Msg == 0x02E0 /* WM_DPICHANGED */ ||
            m.Msg == 0x007E /* WM_DISPLAYCHANGE */))
        {
            CancelInput();
            if (m.Msg != 0x001F)
            {
                _gap = null;
                _placementAnchor = _pendingAnchor = 0;
                _pendingAnchorSince.Reset();
            }
        }
        base.WndProc(ref m);
    }

    public bool Attached(IntPtr bar) => !IsDisposed && IsHandleCreated && _marked && Win32.IsWindow(Handle) &&
        Win32.IsWindow(bar) && (_gap == null || _gap.Bar == bar);

    public bool TryAttachToTaskbar(IntPtr bar)
    {
        if (bar == IntPtr.Zero || !Win32.IsWindow(bar)) return false;
        _ = Handle;
        return Attached(bar);
    }

    private bool Placed(Rectangle target) => Win32.IsWindowVisible(Handle) &&
        Win32.GetWindowRect(Handle, out var r) && r.Left == target.Left && r.Top == target.Top &&
        r.Width == target.Width && r.Height == target.Height;

    // True only when the taskbar itself currently sits above the strip. Other
    // occluders (menus, full-screen apps, the overflow flyout) must still go
    // through AttachAndSync's normal yield policy.
    private bool TaskbarAbove(Rectangle target, IntPtr bar)
    {
        if (bar == IntPtr.Zero) return false;
        bool above = false;
        int y = target.Top + target.Height / 2;
        foreach (int x in new[] { target.Left + 2, target.Left + target.Width / 2, target.Right - 3 })
        {
            var top = Win32.WindowFromPoint(new Win32.POINT { X = x, Y = y });
            if (top == IntPtr.Zero || top == Handle) continue;
            if (Win32.GetWindowThreadProcessId(top, out uint topPid) != 0 && topPid == SelfPid) continue;
            var root = Win32.GetAncestor(top, 2 /* GA_ROOT */);
            if (top == bar || root == bar) { above = true; continue; }
            return false;
        }
        return above;
    }

    public void QueueZRepair()
    {
        if (IsDisposed || !IsHandleCreated) return;
        // Explorer can finish raising the taskbar just after the WinEvent.
        // Check now and for a few frames so the raise never leaves the strip
        // behind the taskbar until the next 200 ms health tick.
        _zBurstTicks = 0;
        if (!_zBurst.Enabled) _zBurst.Start();
        // WINEVENT_OUTOFCONTEXT delivers on the thread that installed the hook
        // (our UI thread). Repair synchronously there so the taskbar's raise
        // never paints over the strip for a frame. Only marshal if a future
        // caller invokes this from another thread.
        if (!InvokeRequired)
        {
            RepairZOrder();
            return;
        }
        if (_zRepairQueued) return;
        _zRepairQueued = true;
        try
        {
            BeginInvoke((Action)(() =>
            {
                _zRepairQueued = false;
                RepairZOrder();
            }));
        }
        catch (InvalidOperationException) { _zRepairQueued = false; }
    }

    private void RepairZOrder()
    {
        if (_repairing) return;
        _repairing = true;
        try { RepairZOrderCore(); }
        finally { _repairing = false; }
    }

    private void RepairZOrderCore()
    {
        if (IsDisposed || !IsHandleCreated || !Win32.IsWindowVisible(Handle) ||
            _lastPlaced == Rectangle.Empty || MenuOpen) return;
        if (_gap == null || !TaskbarAbove(_lastPlaced, _gap.Bar)) return;
        if (!Win32.SetWindowPos(Handle, new IntPtr(Win32.HWND_TOPMOST), 0, 0, 0, 0,
                Win32.SWP_NOACTIVATE | Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_SHOWWINDOW)) return;
        _sinceZ.Restart();
        StripTrace.State("z-event-repair");
    }

    // Sample both ends and center. Do not raise across a menu or an unrelated window.
    private bool MayRaise(Rectangle target, IntPtr bar, out bool obscured)
    {
        obscured = false;
        int y = target.Top + target.Height / 2;
        foreach (int x in new[] { target.Left + 2, target.Left + target.Width / 2, target.Right - 3 })
        {
            var top = Win32.WindowFromPoint(new Win32.POINT { X = x, Y = y });
            if (top == Handle) continue;
            if (!MenuOpen && top != IntPtr.Zero &&
                Win32.GetWindowThreadProcessId(top, out uint topPid) != 0 && topPid == SelfPid)
                continue;
            var root = top == IntPtr.Zero ? IntPtr.Zero : Win32.GetAncestor(top, 2 /* GA_ROOT */);
            if (top != bar && root != bar)
            {
                if (root != IntPtr.Zero && TaskbarGap.IsOverflowFlyout(root)) continue;
                return false;
            }
            obscured = true;
        }
        return true;
    }

    public bool AttachAndSync(TaskbarGap gap, bool hint)
    {
        if (!Attached(gap.Bar) || !gap.Fresh) return false;
        // The tray can alternate its left edge by one icon while a notification
        // animates in or out. Keep the strip left of that oscillation instead of
        // moving it right on every short-lived tray change. If the tray expands
        // (anchor moves left), follow immediately so the strip never overlaps it.
        if (_placementAnchor == 0) _placementAnchor = gap.Anchor;
        if (gap.Anchor < _placementAnchor)
        {
            _placementAnchor = gap.Anchor;
            _pendingAnchor = 0;
            _pendingAnchorSince.Reset();
        }
        else if (gap.Anchor > _placementAnchor)
        {
            if (_pendingAnchor != gap.Anchor)
            {
                _pendingAnchor = gap.Anchor;
                _pendingAnchorSince.Restart();
            }
            else if (_pendingAnchorSince.ElapsedMilliseconds >= 30000)
            {
                _placementAnchor = gap.Anchor;
                _pendingAnchor = 0;
                _pendingAnchorSince.Reset();
            }
        }
        else if (_pendingAnchor != 0)
        {
            _pendingAnchor = 0;
            _pendingAnchorSince.Reset();
        }
        int available = gap.Available - Math.Max(0, gap.Anchor - _placementAnchor);
        int width = StripPolicy.Width(Groups.Count, available, gap.Scale, out bool compact);
        if (width <= 0 && gap.Anchor > _placementAnchor)
        {
            _placementAnchor = gap.Anchor;
            _pendingAnchor = 0;
            _pendingAnchorSince.Reset();
            available = gap.Available;
            width = StripPolicy.Width(Groups.Count, available, gap.Scale, out compact);
        }
        if (width <= 0) return false;
        int height = Math.Min(StripPolicy.Pixels(40, gap.Scale), gap.Bounds.Height - StripPolicy.Pixels(8, gap.Scale));
        var target = new Rectangle(_placementAnchor - width, gap.Bounds.Top + (gap.Bounds.Height - height) / 2, width, height);
        bool changed = _gap == null || !gap.SameLayout(_gap) || target != _lastPlaced || compact != _collapsedMode || !Placed(target);
        _gap = gap;
        // A background no-activate form may never receive an outside button-up.
        if ((_gesture.Start >= 0 || _rightArmed) &&
            SurfacePolicy.LostPress(Capture, Win32.GetAsyncKeyState(0x1B) < 0,
                _pressForeground != Win32.GetForegroundWindow(), !target.Contains(MousePosition),
                Win32.GetAsyncKeyState(1) < 0, Win32.GetAsyncKeyState(2) < 0)) CancelInput();
        if (changed)
        {
            CancelInput();
            if (_menu.Visible) _menu.Close();
            if (_chooser?.Visible == true) _chooser.Close();
            _collapsedMode = compact;
            _scale = gap.Scale;
        }
        if (changed || _dark != _data.Dark || _contrast != SystemInformation.HighContrast)
        {
            _dark = _data.Dark;
            _contrast = SystemInformation.HighContrast;
            BackColor = _contrast ? SystemColors.Window : _dark ? Color.FromArgb(30, 32, 38) : Color.FromArgb(241, 243, 247);
            Invalidate();
        }
        if (!changed && (MenuOpen || (!hint && _sinceZ.IsRunning && _sinceZ.ElapsedMilliseconds < 800 &&
            !TaskbarAbove(target, gap.Bar)))) return true;
        _sinceZ.Restart();
        bool clear = MayRaise(target, gap.Bar, out bool obscured);
        Placement decision = SurfacePolicy.Decide(changed, clear, obscured);
        if (decision == Placement.Defer)
        {
            // Keep an existing correctly placed strip behind an occluder. A new or moved
            // strip must not be shown at a guessed position or remain at its old one.
            if (_lastPlaced == Rectangle.Empty || target != _lastPlaced || compact != _collapsedMode ||
                !Win32.IsWindowVisible(Handle))
            {
                Win32.ShowWindow(Handle, 0);
                _lastPlaced = Rectangle.Empty;
            }
            StripTrace.State("yield-occluder");
            return true;
        }
        if (decision == Placement.Keep) return true;
        uint flags = Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW |
                     (changed ? Win32.SWP_FRAMECHANGED : 0);
        if (!gap.Fresh || !Win32.SetWindowPos(Handle, new IntPtr(Win32.HWND_TOPMOST), target.X, target.Y, width, height, flags))
            return false;
        _lastPlaced = target;
        StripTrace.State(changed ? (compact ? "compact" : "placed") : "z-repair");
        return Attached(gap.Bar) && Placed(target);
    }

    private Rectangle GetPillRect(int index)
    {
        int pad = StripPolicy.Pixels(4, _scale), inset = StripPolicy.Pixels(2, _scale);
        if (_collapsedMode) return Rectangle.Inflate(ClientRectangle, -inset, -inset);
        int width = StripPolicy.Pixels(44, _scale);
        int right = ClientSize.Width - pad - ((Groups.Count - 1 - index) * (width + pad));
        return new Rectangle(right - width, inset, width, ClientSize.Height - 2 * inset);
    }

    private int HitTestIndex(Point pt)
    {
        if (!ClientRectangle.Contains(pt) || Groups.Count == 0) return -1;
        if (_collapsedMode) return 0;
        for (int i = 0; i < Groups.Count; i++)
            if (GetPillRect(i).Contains(pt)) return i;
        return -1;
    }

    private bool Current() => !_closing && _gap is { Fresh: true } &&
        TaskbarGap.Geometry(out _) is { } live && _gap.SameLayout(live) && _lastPlaced.Right <= live.Anchor &&
        Attached(_gap.Bar) && Placed(_lastPlaced) && _data.IsCurrent;

    private void Open(string group, int index, bool click)
    {
        if (!Current() || !Groups.Contains(group)) return;
        var r = GetPillRect(index);
        Point center = PointToScreen(new Point(r.Left + r.Width / 2, r.Top + r.Height / 2));
        _link.Open(group, center, click, Handle);
    }

    private void OpenHovered()
    {
        _dwell.Stop();
        int index = _hoverIndex;
        if (_collapsedMode || _gesture.Start >= 0 || MouseButtons != MouseButtons.None ||
            MenuOpen || _data.HoverDelay < 0 || index < 0 || index >= Groups.Count ||
            (ModifierKeys & Keys.Shift) != 0) return;
        Point screen = MousePosition;
        if (Win32.WindowFromPoint(new Win32.POINT { X = screen.X, Y = screen.Y }) != Handle ||
            HitTestIndex(PointToClient(screen)) != index) return;
        Open(Groups[index], index, false);
    }

    private void ShowChooser()
    {
        ResetHover();
        _chooser?.Dispose();
        _chooser = new ContextMenuStrip();
        MarkMenu(_chooser);
        foreach (string name in Groups)
            _chooser.Items.Add(name.Replace("&", "&&"), null, (_, _) => Open(name, 0, true));
        _chooser.Show(this, new Point(ClientSize.Width, 0), ToolStripDropDownDirection.AboveLeft);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        bool chord = _gesture.Start >= 0 || _rightArmed || MouseButtons != e.Button;
        CancelInput();
        if (chord || MenuOpen) return;
        _pressForeground = Win32.GetForegroundWindow();
        if (e.Button == MouseButtons.Right) { _rightArmed = true; return; }
        if (e.Button != MouseButtons.Left) return;
        int hit = HitTestIndex(e.Location);
        if (hit < 0) return;
        _gesture.Begin(hit, e.Location);
        Capture = true;
        if (!Capture) CancelInput();
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_gesture.Start >= 0)
        {
            if (!Capture || e.Button != MouseButtons.Left || Win32.GetAsyncKeyState(0x1B) < 0)
            { CancelInput(); return; }
            _gesture.Move(e.Location, Groups.Count, _collapsedMode, _scale);
            if (_gesture.Dragging) Invalidate();
            return;
        }
        if (e.Button != MouseButtons.None || MenuOpen || _rightArmed) { ResetHover(); return; }
        int hit = HitTestIndex(e.Location);
        long now = _moveClock.ElapsedMilliseconds;
        double dx = e.X - _previous.X, dy = e.Y - _previous.Y;
        bool fast = _data.HoverDelay == 0 && _data.VelocityGuard && _lastMove >= 0 &&
            Math.Sqrt(dx * dx + dy * dy) > 2 * _scale * Math.Max(1L, now - _lastMove);
        _previous = e.Location;
        _lastMove = now;
        if (hit == _hoverIndex)
        {
            if (fast && _dwell.Enabled) { _dwell.Stop(); _dwell.Start(); }
            return;
        }
        _hoverIndex = hit;
        _dwell.Stop();
        _tip.SetToolTip(this, hit < 0 ? string.Empty : _collapsedMode ? Groups.Count.ToString() : Groups[hit]);
        if (hit >= 0 && !_collapsedMode && _data.HoverDelay >= 0)
        {
            _dwell.Interval = Math.Max(fast ? 32 : 16, _data.HoverDelay);
            _dwell.Start();
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_pressForeground != Win32.GetForegroundWindow()) { CancelInput(); return; }
        if (e.Button == MouseButtons.Right && _rightArmed)
        {
            _rightArmed = false;
            if (ClientRectangle.Contains(e.Location) && Current()) _menu.Show(this, e.Location);
            return;
        }
        if (e.Button != MouseButtons.Left || _gesture.Start < 0) return;
        int hit = HitTestIndex(e.Location);
        var action = _gesture.Release(e.Location, hit, ClientRectangle.Contains(e.Location),
            _collapsedMode, Groups.Count, _scale);
        var proposed = action == ReleaseAction.Commit ? _gesture.Preview(Groups) : null;
        _gesture.Cancel();
        _hoverIndex = hit;
        if (Capture) Capture = false;
        Invalidate();
        if (Win32.GetAsyncKeyState(0x1B) < 0 || action == ReleaseAction.Cancel || !Current()) return;
        if (proposed != null && !_data.CommitOrder(proposed)) StripTrace.State("save-failed");
        if (action != ReleaseAction.Open) return;
        if (_collapsedMode) ShowChooser();
        else Open(Groups[hit], hit, true);
    }

    public void ResetHover()
    {
        _dwell.Stop();
        _lastMove = _hoverIndex = -1;
        _tip.SetToolTip(this, string.Empty);
        Invalidate();
    }

    public bool KeepClearOfTray(TaskbarGap? surface)
    {
        if (surface == null) return true;
        if (!Attached(surface.Bar) || _gap == null || !surface.SameLayout(_gap)) return false;
        if (_lastPlaced == Rectangle.Empty || _lastPlaced.Right <= surface.Anchor)
        {
            RepairZOrder();
            return true;
        }
        int avail = _gap.Available - Math.Max(0, _gap.Anchor - surface.Anchor);
        int width = StripPolicy.Width(Groups.Count, avail, surface.Scale, out bool compact);
        if (width <= 0) return false;
        _placementAnchor = surface.Anchor;
        _pendingAnchor = 0;
        _pendingAnchorSince.Reset();
        int height = Math.Min(StripPolicy.Pixels(40, surface.Scale), surface.Bounds.Height - StripPolicy.Pixels(8, surface.Scale));
        var target = new Rectangle(surface.Anchor - width, surface.Bounds.Top + (surface.Bounds.Height - height) / 2, width, height);
        bool clear = MayRaise(target, surface.Bar, out _);
        if (!clear)
        {
            Win32.ShowWindow(Handle, 0);
            _lastPlaced = Rectangle.Empty;
            return true;
        }
        uint flags = Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW | (compact != _collapsedMode ? Win32.SWP_FRAMECHANGED : 0);
        if (!Win32.SetWindowPos(Handle, new IntPtr(Win32.HWND_TOPMOST), target.X, target.Y, width, height, flags))
            return false;
        _collapsedMode = compact;
        _lastPlaced = target;
        Invalidate();
        return Placed(target);
    }

    public void CloseMenusAndResetInput()
    {
        CancelInput();
        if (_menu.Visible) _menu.Close();
        if (_chooser?.Visible == true) _chooser.Close();
        Invalidate();
    }

    private void CancelInput()
    {
        bool wasPressed = _gesture.Start >= 0 || _rightArmed;
        _gesture.Cancel();
        _rightArmed = false;
        ResetHover();
        if (wasPressed && Capture) Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!_closing && !Capture && (_gesture.Start >= 0 || _rightArmed)) CancelInput();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_closing) ResetHover();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Groups.Count == 0 || ClientSize.Height < 5) return;
        using var font = new Font("Segoe UI Semibold", (float)(11 * _scale), GraphicsUnit.Pixel);
        using var normal = new SolidBrush(_contrast ? SystemColors.Window : _dark ? Color.FromArgb(52, 56, 68) : Color.White);
        using var active = new SolidBrush(_contrast ? SystemColors.Highlight : _dark ? Color.FromArgb(78, 96, 150) : Color.FromArgb(210, 226, 255));
        void Draw(Rectangle r, string name, bool selected)
        {
            e.Graphics.FillRectangle(selected ? active : normal, r);
            if (!_collapsedMode && _data.IconFor(name) is Bitmap icon)
            {
                int size = Math.Min(StripPolicy.Pixels(30, _scale), Math.Min(r.Width, r.Height));
                e.Graphics.DrawImage(icon, r.X + (r.Width - size) / 2, r.Y + (r.Height - size) / 2, size, size);
            }
            else
            {
                var color = _contrast ? (selected ? SystemColors.HighlightText : SystemColors.WindowText) :
                    _dark ? Color.White : Color.FromArgb(23, 35, 51);
                TextRenderer.DrawText(e.Graphics, name, font, r, color, TextFormatFlags.NoPrefix |
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
        }
        if (_collapsedMode) { Draw(GetPillRect(0), $"\u00AB {Groups.Count}", _hoverIndex == 0); return; }
        var display = _gesture.Dragging ? _gesture.Preview(Groups) : Groups;
        for (int i = 0; i < display.Count; i++)
        {
            if (_gesture.Dragging && i == _gesture.Slot) continue;
            Draw(GetPillRect(i), display[i], i == _hoverIndex || (!_gesture.Dragging && i == _gesture.Start));
        }
        if (_gesture.Dragging && _gesture.Start >= 0 && _gesture.Start < Groups.Count)
        {
            var ghost = GetPillRect(_gesture.Slot);
            e.Graphics.DrawRectangle(SystemPens.Highlight, ghost);
            ghost.X = Math.Max(0, Math.Min(ClientSize.Width - ghost.Width, _gesture.Last.X - ghost.Width / 2));
            Draw(ghost, Groups[_gesture.Start], true);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closing)
        {
            _closing = true;
            CancelInput();
            _dwell.Dispose();
            _zBurst.Dispose();
            _tip.Dispose();
            _menu.Dispose();
            _chooser?.Dispose();
        }
        base.Dispose(disposing);
    }
}
