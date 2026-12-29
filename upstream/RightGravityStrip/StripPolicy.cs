#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AppGroupRightStrip;

internal static class StripPolicy
{
    public static int Pixels(int dip, double scale) => (int)Math.Round(dip * scale);

    public static int Width(int groups, int available, double scale, out bool collapsed)
    {
        collapsed = false;
        if (!(scale >= 1 && scale <= 5)) return 0;
        int compact = Pixels(48, scale);
        if (groups <= 0 || available < compact) return 0;
        long full = (long)groups * (Pixels(44, scale) + Pixels(4, scale)) + Pixels(4, scale);
        collapsed = full > available;
        return collapsed ? compact : (int)full;
    }

    public static bool CanSend(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name!.Length <= 255 && name == name.Trim() &&
        !name.EndsWith(".", StringComparison.Ordinal) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        name.IndexOfAny("<>:\\\"/?*".ToCharArray()) < 0 && !name.Any(c => c < 32) &&
        WellFormed(name) && !DeviceName(name) &&
        name.IndexOf('|') < 0 && name.IndexOf('\0') < 0;

    private static bool DeviceName(string name)
    {
        string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789\u00B9\u00B2\u00B3".IndexOf(stem[3]) >= 0;
    }

    private static bool WellFormed(string name)
    {
        for (int i = 0; i < name.Length; ++i)
        {
            if (!char.IsSurrogate(name[i])) continue;
            if (!char.IsSurrogatePair(name, i)) return false;
            i++;
        }
        return true;
    }

    public static string Message(string name, Point at) =>
        string.Format(CultureInfo.InvariantCulture, "{0}|{1},{2}", name, at.X, at.Y);

    // A popup opens by name. Omit ambiguous groups and never resurrect deleted entries from the order file.
    public static List<string> Ordered(IEnumerable<string> configured, IEnumerable<string> saved)
    {
        var names = configured.Where(CanSend).GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
                              .Where(g => g.Count() == 1).Select(g => g.First()).ToList();
        var canonical = names.ToDictionary(x => x, StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>(names.Count);
        foreach (var item in saved.Concat(names))
            if (item != null && canonical.TryGetValue(item, out var actual))
            {
                ordered.Add(actual);
                canonical.Remove(actual);
            }
        return ordered;
    }
}

