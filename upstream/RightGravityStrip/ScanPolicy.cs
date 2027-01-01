#nullable enable
using System;
using System.Globalization;

namespace AppGroupRightStrip;

// A result can only lease the same Explorer surface sampled at request start.
internal static class ScanPolicy
{
    public const int DeadlineMs = 1200, MaxAgeMs = 1500, IntervalMs = 800;
    public static bool Eligible(long age, bool sameSurface, int available) =>
        sameSurface && age >= 0 && age <= MaxAgeMs && available > 0;
    public static int Backoff(int failures) => 1000 << Math.Max(0, Math.Min(3, failures - 1));
    public static bool Due(long sinceStart, bool dirty, long lastLatency = 0)
    {
        long budget = Math.Max(400, MaxAgeMs - lastLatency - 250);
        return sinceStart >= (dirty ? 400 : Math.Min(IntervalMs, budget));
    }

    // Reply contains no names, window titles or paths. Unknown results fail closed.
    public static string Decode(string? line, string key, int span, out int available, out int count)
    {
        available = count = 0;
        if (string.IsNullOrEmpty(line) || line!.Length > 512) return "worker-io";
        var p = line.Split('|');
        if (p.Length == 2 && p[0] == "hide" && p[1].Length > 0 && p[1].Length < 48 &&
            System.Text.RegularExpressions.Regex.IsMatch(p[1], @"\A[a-z0-9-]+\z")) return p[1];
        if (p.Length != 4 || p[0] != "ok") return "bad-reply";
        if (p[1] != key) return "surface-changed";
        if (!int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out int a) || a > span ||
            !int.TryParse(p[3], NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n <= 0)
            return "bad-reply";
        count = n;
        available = a;
        return a == 0 ? "no-room" : "ok";
    }
}

// UIA is a heuristic. Require a real application peer, but respect every other
// qualifying control as an obstacle too, including CheckBox, Edit and ListItem.
internal sealed class ButtonBoundary
{
    private readonly int _left, _top, _bottom, _anchor;
    private int _right;
    private bool _appSeen;
    private string? _reject;
    public int Count { get; private set; }

    public ButtonBoundary(int left, int top, int bottom, int anchor)
    {
        _left = _right = left;
        _top = top;
        _bottom = bottom;
        _anchor = anchor;
    }

    public void Observe(string? cls, double left, double top, double right, double bottom)
    {
        if ((cls ?? "").IndexOf("Overflow", StringComparison.OrdinalIgnoreCase) >= 0) return;
        if (!(left < right && top < bottom) || left < int.MinValue || right > int.MaxValue ||
            top < int.MinValue || bottom > int.MaxValue)
        {
            _reject = "invalid-bounds";
            return;
        }
        if (left >= _anchor || bottom <= _top || top >= _bottom || right <= _left) return;
        if (cls == "Taskbar.TaskListButtonAutomationPeer" ||
            cls == "Taskbar.ExperienceToggleButtonAutomationPeer" ||
            cls == "Taskbar.SearchBoxButtonAutomationPeer") _appSeen = true;
        Count++;
        _right = Math.Max(_right, (int)Math.Ceiling(right));
    }

    public string Finish(double scale, out int available)
    {
        available = 0;
        if (_reject != null) return _reject;
        if (!_appSeen) return "no-app-peer";
        long span = (long)_anchor - _right - StripPolicy.Pixels(52, scale);
        if (span <= 0 || span > int.MaxValue) return "no-room";
        available = (int)span;
        return "ok";
    }
}
