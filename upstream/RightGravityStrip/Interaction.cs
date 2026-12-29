#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;

namespace AppGroupRightStrip;

internal enum ReleaseAction { Cancel, Open, Commit }

// Only the preview moves during capture. The in-memory order is published after durable commit.
internal sealed class Gesture
{
    public int Start { get; private set; } = -1;
    public int Slot { get; private set; } = -1;
    public bool Dragging { get; private set; }
    public Point Last { get; private set; }
    private Point _down;

    public void Begin(int hit, Point down)
    {
        Start = Slot = hit;
        Last = _down = down;
        Dragging = false;
    }

    public void Move(Point pt, int count, bool compact, double scale)
    {
        if (Start < 0) return;
        Last = pt;
        int distance = StripPolicy.Pixels(4, scale);
        Dragging |= Math.Abs((long)pt.X - _down.X) >= distance || Math.Abs((long)pt.Y - _down.Y) >= distance;
        if (!Dragging || compact || count <= 0) return;
        int pad = StripPolicy.Pixels(4, scale), pitch = StripPolicy.Pixels(44, scale) + pad;
        Slot = (int)Math.Max(0L, Math.Min(count - 1L, ((long)pt.X - pad / 2) / pitch));
    }

    // Release includes the final pointer delta, even if no WM_MOUSEMOVE arrived.
    public ReleaseAction Release(Point point, int hit, bool inside, bool compact, int count, double scale)
    {
        Move(point, count, compact, scale);
        if (Start < 0 || Start >= count || !inside) return ReleaseAction.Cancel;
        if (Dragging) return !compact && Slot != Start ? ReleaseAction.Commit : ReleaseAction.Cancel;
        return hit == Start ? ReleaseAction.Open : ReleaseAction.Cancel;
    }

    public List<string> Preview(List<string> source)
    {
        var result = new List<string>(source);
        if (Dragging && Start >= 0 && Start < source.Count && Slot >= 0 && Slot < source.Count)
        {
            result.RemoveAt(Start);
            result.Insert(Slot, source[Start]);
        }
        return result;
    }

    public void Cancel() => Begin(-1, Point.Empty);
}

internal enum Placement { Keep, Defer, Raise }
internal static class SurfacePolicy
{
    public static bool LostPress(bool capture, bool escape, bool changedForeground, bool outside,
        bool physicalLeft, bool physicalRight) =>
        !capture || escape || changedForeground || (outside && !physicalLeft && !physicalRight);

    public static Placement Decide(bool changed, bool onlyBarOrStrip, bool barAbove)
    {
        if (!onlyBarOrStrip) return changed ? Placement.Defer : Placement.Keep;
        return changed || barAbove ? Placement.Raise : Placement.Keep;
    }
}
