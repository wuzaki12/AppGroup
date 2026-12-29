using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HoverOpen;

// Snapshot of desktop shortcuts that launch an AppGroup group. Desktop labels come from
// the .lnk filename, so an exact label match is sufficient (unlike taskbar buttons, which
// Explorer may shorten). Several shortcuts for the same group are allowed.
internal sealed class DesktopPins
{
    private readonly List<(string Label, string Group, string Path)> _groups = new();
    public bool HasGroups => _groups.Count != 0;

    public void Add(string file, string target, string args, string[] groupNames)
    {
        string group = args.Trim();
        if (group.Length >= 2 && group[0] == '"' && group[^1] == '"')
            group = group[1..^1].Trim();
        if (!Path.GetFileName(target).Equals("AppGroup.exe", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(group) || group.Equals("--silent", StringComparison.OrdinalIgnoreCase)
            || !groupNames.Contains(group, StringComparer.OrdinalIgnoreCase))
            return;

        string label = Path.GetFileNameWithoutExtension(file);
        if (label.Length > 0) _groups.Add((label, group, file));
    }

    public string? Match(string label)
    {
        if (!HasGroups || string.IsNullOrWhiteSpace(label)) return null;
        string wanted = Clean(label);
        string? found = null;
        foreach (var item in _groups)
        {
            if (!string.Equals(Clean(item.Label), wanted, StringComparison.OrdinalIgnoreCase)) continue;
            if (found != null && !string.Equals(found, item.Group, StringComparison.OrdinalIgnoreCase)) return null; // ambiguous
            found = item.Group;
        }
        return found;
    }

    public string? GroupNameForPath(string path)
    {
        foreach (var item in _groups)
            if (string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)) return item.Group;
        return null;
    }

    // Explorer adds this suffix in some accessibility/display contexts; normalize it away on both sides.
    private static string Clean(string text)
    {
        string value = text.Normalize().Trim();
        foreach (string suffix in new[] { " - 快捷方式", " - Shortcut" })
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return value[..^suffix.Length].TrimEnd();
        return value;
    }
}
