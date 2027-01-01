#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using JsonMap = System.Collections.Generic.Dictionary<string, object>;

namespace AppGroupRightStrip;

// The controller owns this model on the UI thread. A drag operates on a copy of Names.
internal sealed class StripData : IDisposable
{
    private const int MaxGroupsBytes = 16 * 1024 * 1024, MaxOrderBytes = 1024 * 1024;
    private const int MaxIconBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly object WriteGate = new();
    private readonly string _root, _groupsPath, _orderPath, _hoverDir;
    private readonly bool _safeMode;
    private readonly JavaScriptSerializer _json = new() { MaxJsonLength = MaxGroupsBytes, RecursionLimit = 64 };
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Size, DateTime Time, DateTime Created, Bitmap? Image)> _icons =
        new(StringComparer.Ordinal);
    private readonly byte[] _buffer = new byte[16384];
    private byte[]? _groups, _order;
    private bool _badOrder, _oversizedOrder;
    private readonly Stopwatch _ioGrace = new();
    private List<string> _configured = new();
    public List<string> Names { get; private set; } = new();
    public bool Dark { get; private set; }
    public int HoverDelay { get; private set; } = -1;
    public bool VelocityGuard { get; private set; } = true;

    public StripData(string root, bool safeMode)
    {
        _root = Path.GetFullPath(root);
        _safeMode = safeMode;
        _groupsPath = Path.Combine(_root, "appgroups.json");
        _orderPath = Path.Combine(_root, "right_strip_order.json");
        _hoverDir = Path.Combine(_root, "Extension", "HoverOpen");
    }

    private static FileStream OpenRead(string path, FileShare share = FileShare.Read | FileShare.Delete)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Expected a regular file");
        return new FileStream(path, FileMode.Open, FileAccess.Read, share);
    }

    private static byte[] ReadBytes(FileStream stream, int limit)
    {
        long length = stream.Length;
        if (length > limit) throw new InvalidDataException();
        using var reader = new BinaryReader(stream, Utf8, true);
        int size = checked((int)length);
        var data = reader.ReadBytes(size);
        if (data.Length != size || stream.ReadByte() != -1) throw new IOException();
        return data;
    }

    // Reuse the buffer on every poll. A size/mtime pair cannot detect an atomic same-stamp replacement.
    private bool Matches(FileStream file, byte[] previous)
    {
        if (file.Length != previous.Length) return false;
        for (int at = 0; at < previous.Length;)
        {
            int read = file.Read(_buffer, 0, Math.Min(_buffer.Length, previous.Length - at));
            if (read <= 0) return false;
            for (int i = 0; i < read; ++i)
                if (_buffer[i] != previous[at++]) return false;
        }
        return file.ReadByte() == -1;
    }

    private bool OrderMatches()
    {
        try
        {
            using var file = OpenRead(_orderPath);
            return _oversizedOrder ? file.Length > MaxOrderBytes : _order != null && Matches(file, _order);
        }
        catch (FileNotFoundException) { return _order == null && !_oversizedOrder; }
    }

    public bool IsCurrent
    {
        get
        {
            if (_groups == null) return false;
            try
            {
                using var file = OpenRead(_groupsPath);
                bool ok = Matches(file, _groups) && OrderMatches();
                _ioGrace.Reset();
                return ok;
            }
            catch (FileNotFoundException) { _ioGrace.Reset(); return false; }
            catch (DirectoryNotFoundException) { _ioGrace.Reset(); return false; }
            catch (IOException)
            {
                if (!_ioGrace.IsRunning) _ioGrace.Restart();
                return _ioGrace.ElapsedMilliseconds < 2000;
            }
            catch { _ioGrace.Reset(); return false; }
        }
    }

    private static string Decode(byte[] raw)
    {
        int start = raw.Length >= 3 && raw[0] == 0xef && raw[1] == 0xbb && raw[2] == 0xbf ? 3 : 0;
        return Utf8.GetString(raw, start, raw.Length - start);
    }

    private JsonMap ReadMap(byte[] raw)
    {
        string json = Decode(raw).Trim();
        if (json.Length < 2 || json[0] != '{' || json[json.Length - 1] != '}') throw new InvalidDataException();
        return _json.DeserializeObject(json) as JsonMap ?? throw new InvalidDataException();
    }

    private JsonMap ReadSettings(string path)
    {
        using var file = OpenRead(path);
        return ReadMap(ReadBytes(file, MaxOrderBytes));
    }

    private static bool LightSystem()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch { return false; }
    }

    public void ReadOptions()
    {
        HoverDelay = -1;
        VelocityGuard = true;
        try
        {
            var settings = ReadSettings(Path.Combine(_root, "settings.json"));
            settings.TryGetValue("AppTheme", out var theme);
            Dark = (theme as string) switch { "Dark" => true, "Light" => false, _ => !LightSystem() };
            if (_safeMode || !File.Exists(Path.Combine(_hoverDir, "HoverOpen.Extension.json"))) return;
            JsonMap hover;
            try { hover = ReadSettings(Path.Combine(_hoverDir, "settings.json")); }
            catch (FileNotFoundException) { hover = new JsonMap(); }
            if (hover.TryGetValue("enabled", out var enabled) && enabled is not true) return;
            if (hover.TryGetValue("target", out var target) && target is not ("Taskbar pinned icon" or "Both")) return;
            if (hover.TryGetValue("velocityGuard", out var guard))
            {
                if (guard is not bool value) return;
                VelocityGuard = value;
            }
            if (hover.TryGetValue("delayMs", out var delay) && delay is not int) return;
            HoverDelay = delay is int ms ? Math.Min(500, Math.Max(0, ms)) : 0;
        }
        catch { /* A partial settings write disables hover until the next refresh. */ }
    }

    // JavaScriptSerializer accepts some non-JSON extensions such as single-quoted strings.
    // Do not silently take ownership of that file. Allow only a JSON array of quoted names.
    private static bool IsStringArray(string json)
    {
        int at = 0;
        bool Take(char expected)
        {
            while (at < json.Length && " \t\r\n".IndexOf(json[at]) >= 0) ++at;
            if (at >= json.Length || json[at] != expected) return false;
            ++at;
            return true;
        }
        if (!Take('[')) return false;
        if (!Take(']'))
        {
            do
            {
                if (!Take('"')) return false;
                while (at < json.Length && json[at] != '"')
                {
                    char c = json[at++];
                    if (c < 32) return false;
                    if (c != '\\') continue;
                    if (at == json.Length || "\"\\/bfnrtu".IndexOf(json[at]) < 0) return false;
                    if (json[at++] == 'u')
                        for (int i = 0; i < 4; ++i)
                            if (at == json.Length || !Uri.IsHexDigit(json[at++])) return false;
                }
                if (!Take('"')) return false;
            } while (Take(','));
            if (!Take(']')) return false;
        }
        while (at < json.Length && " \t\r\n".IndexOf(json[at]) >= 0) ++at;
        return at == json.Length;
    }

    private List<string> ReadOrder()
    {
        _badOrder = _oversizedOrder = false;
        _order = null;
        try
        {
            using var file = OpenRead(_orderPath);
            if (file.Length > MaxOrderBytes)
            {
                _oversizedOrder = true;
                return new();
            }
            _order = ReadBytes(file, MaxOrderBytes);
        }
        catch (FileNotFoundException) { return new(); }
        try
        {
            // DeserializeObject avoids conversion of arbitrary JSON values to strings.
            string json = Decode(_order);
            if (!IsStringArray(json) || _json.DeserializeObject(json) is not System.Collections.IList values)
                throw new InvalidDataException();
            var names = new List<string>(values.Count);
            foreach (var value in values)
            {
                if (value is not string name || !StripPolicy.CanSend(name)) throw new InvalidDataException();
                names.Add(name);
            }
            return names;
        }
        catch
        {
            _badOrder = true;
            return new();
        }
    }

    public void Reload()
    {
        var prevGroups = _groups;
        var prevNames = Names;
        var prevConfigured = _configured;
        var prevFiles = new Dictionary<string, string>(_files, StringComparer.Ordinal);
        _groups = null;
        Names = new();
        _files.Clear();
        try
        {
            byte[] bytes;
            using (var file = OpenRead(_groupsPath)) bytes = ReadBytes(file, MaxGroupsBytes);
            DisposeIcons();
            var groups = ReadMap(bytes);
            var configured = new List<string>();
            foreach (var kv in groups.Where(x => int.TryParse(x.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                                     .OrderBy(x => int.Parse(x.Key, CultureInfo.InvariantCulture))
                                     .ThenBy(x => x.Key, StringComparer.Ordinal))
            {
                if (kv.Value is not JsonMap row || !row.TryGetValue("groupName", out var raw) ||
                    raw is not string name || !StripPolicy.CanSend(name)) continue;
                configured.Add(name);
                if (row.TryGetValue("groupIcon", out var icon) && icon is string path) _files[name] = path;
            }

            var saved = ReadOrder();
            _configured = StripPolicy.Ordered(configured, Array.Empty<string>());
            var names = StripPolicy.Ordered(_configured, saved);
            _groups = bytes;
            if (IsCurrent)
            {
                _ioGrace.Reset();
                Names = names;
            }
            else _groups = null;
        }
        catch (IOException) when (prevGroups != null && prevNames.Count > 0 &&
            (!_ioGrace.IsRunning || _ioGrace.ElapsedMilliseconds < 2000))
        {
            if (!_ioGrace.IsRunning) _ioGrace.Restart();
            _groups = prevGroups;
            Names = prevNames;
            _configured = prevConfigured;
            foreach (var kv in prevFiles) _files[kv.Key] = kv.Value;
        }
        catch
        {
            _ioGrace.Reset();
            DisposeIcons();
            _groups = null;
        } // Hide stale pills and retry on the next controller poll.
    }

    private (long Size, DateTime Time, DateTime Created) IconStamp(string name, string path)
    {
        try
        {
            string dir = Path.Combine(_root, "Groups", name) + Path.DirectorySeparatorChar;
            if (!Path.IsPathRooted(path) || !path.StartsWith(dir, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase) ||
                path.IndexOf(':', dir.Length) >= 0 ||
                !Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase)) return default;

            // Include the nested Groups/<name>/<name>/ grid folder, but skip links and junctions.
            var file = new FileInfo(path);
            var folder = file.Directory;
            for (int depth = 0; ; depth++)
            {
                if (folder == null || depth > 32 || (folder.Attributes & FileAttributes.ReparsePoint) != 0) return default;
                if (string.Equals(folder.FullName.TrimEnd(Path.DirectorySeparatorChar),
                                  _root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) break;
                folder = folder.Parent;
            }
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                file.Length <= 0 || file.Length > MaxIconBytes) return default;
            return (file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
        catch { return default; }
    }

    public Bitmap? IconFor(string name)
    {
        if (_icons.TryGetValue(name, out var cached)) return cached.Image;
        if (!_files.TryGetValue(name, out var path)) return null;
        var stamp = IconStamp(name, path);
        Bitmap? icon = null;
        if (stamp.Size > 0)
        {
            try
            {
                using var file = OpenRead(path);
                using var memory = new MemoryStream(ReadBytes(file, MaxIconBytes), false);
                using var source = new Icon(memory, 64, 64);
                icon = source.ToBitmap();
            }
            catch (IOException) { stamp = default; } // retry transient sharing failures
            catch { /* Invalid artwork uses the label until the file changes. */ }
        }
        _icons[name] = (stamp.Size, stamp.Time, stamp.Created, icon);
        return icon;
    }

    public bool RefreshIcons()
    {
        bool changed = false;
        foreach (var name in _icons.Keys.ToArray())
        {
            var old = _icons[name];
            if (IconStamp(name, _files[name]) == (old.Size, old.Time, old.Created)) continue;
            old.Image?.Dispose();
            _icons.Remove(name);
            changed = true;
        }
        return changed;
    }

    public bool CommitOrder(List<string> proposed) => WriteOrder(proposed, reset: false);
    public bool ResetOrder() => WriteOrder(_configured, reset: true);

    private bool WriteOrder(List<string> proposed, bool reset)
    {
        if (_groups == null || _oversizedOrder || (_badOrder && !reset) ||
            proposed == null || proposed.Count == 0 || proposed.Count != _configured.Count) return false;
        var next = new List<string>(proposed);
        var remaining = new HashSet<string>(_configured, StringComparer.Ordinal);
        if (next.Any(s => !remaining.Remove(s)) || remaining.Count != 0) return false;

        lock (WriteGate)
        {
            string temp = _orderPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool created = false;
            try
            {
                var bytes = Utf8.GetBytes(_json.Serialize(next));
                if (bytes.Length > MaxOrderBytes) return false;
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(true);
                }
                // Keep the config read handle across publication. Recheck the old order immediately
                // before replacing it. Windows has no atomic compare-and-replace for unrelated writers.
                using var file = OpenRead(_groupsPath, FileShare.Read);
                if (!Matches(file, _groups) || !OrderMatches()) return false;
                if (_order == null) File.Move(temp, _orderPath);
                else File.Replace(temp, _orderPath, _badOrder ? temp + ".bak" : null);
                created = false;
                _order = bytes;
                _badOrder = false;
                Names = next;
                return true;
            }
            catch { return false; }
            finally { if (created) try { File.Delete(temp); } catch { } }
        }
    }

    private void DisposeIcons()
    {
        foreach (var icon in _icons.Values) icon.Image?.Dispose();
        _icons.Clear();
    }

    public void Dispose() => DisposeIcons();
}
