#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IWshRuntimeLibrary;
using File = System.IO.File;

namespace AppGroup {
    /// <summary>
    /// Eliminates per-open disk reads of appgroups.json and UI-thread WshShell COM instantiations.
    /// Caches deserialized group dictionary by (LastWriteTimeUtc.Ticks, Length) and resolves .lnk
    /// subgroup comments + EXE FileDescription on a single reusable background STA worker with
    /// deterministic Marshal.FinalReleaseComObject cleanup.
    /// </summary>
    internal static class GroupModelCache {
        public sealed record LnkMeta(bool IsSubgroup, string SubgroupName, string DisplayName, long StampTicks, long Length);

        private static readonly object ConfigGate = new();
        private static string? _configPath;
        private static long _configTicks = -1;
        private static long _configLength = -1;
        private static Dictionary<string, GroupData>? _cachedGroups;

        private static readonly ConcurrentDictionary<string, LnkMeta> MetaCache =
            new(StringComparer.OrdinalIgnoreCase);

        public static Dictionary<string, GroupData>? GetOrLoadGroups(
            string configPath, JsonSerializerOptions options) {
            try {
                // All readers are off the UI thread. Invalidation cannot be overtaken by an older parse.
                lock (ConfigGate) {
                    var fi = new FileInfo(configPath);
                    if (!fi.Exists) return null;
                    long ticks = fi.LastWriteTimeUtc.Ticks;
                    long len = fi.Length;
                    if (_cachedGroups != null && _configTicks == ticks && _configLength == len &&
                        string.Equals(_configPath, fi.FullName, StringComparison.OrdinalIgnoreCase))
                        return _cachedGroups;
                    string json = JsonConfigHelper.ReadJsonFromFile(configPath);
                    var parsed = JsonSerializer.Deserialize<Dictionary<string, GroupData>>(json, options);
                    _cachedGroups = parsed;
                    _configPath = fi.FullName;
                    _configTicks = ticks;
                    _configLength = len;
                    return parsed;
                }
            }
            catch (Exception ex) {
                Debug.WriteLine($"GroupModelCache.GetOrLoadGroups: {ex.Message}");
                return null;
            }
        }

        public static void InvalidateConfig() {
            lock (ConfigGate) {
                _cachedGroups = null;
                _configTicks = -1;
                _configLength = -1;
            }
        }

        public static bool TryGetCachedMeta(string path, out LnkMeta meta) {
            if (MetaCache.TryGetValue(path, out var existing)) {
                meta = existing;
                return true;
            }
            meta = null!;
            return false;
        }

        // One background STA for the process. A burst of prewarm requests shares outstanding
        // lookups by path. No COM object crosses an apartment or survives an idle batch.
        private sealed record Lookup(string Path, TaskCompletionSource<bool> Completion);
        private static readonly BlockingCollection<Lookup> Jobs = new();
        private static readonly ConcurrentDictionary<string, Lookup> Pending = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Lazy<Thread> Worker = new(() => {
            var thread = new Thread(Consume) { IsBackground = true, Name = "GroupModelCacheSTA" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return thread;
        });

        public static Task WarmPathsAsync(IEnumerable<string> paths) {
            var tasks = new List<Task>();
            foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase)) {
                if (string.IsNullOrWhiteSpace(path) ||
                    !(path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                      path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) continue;
                _ = Worker.Value;
                var job = new Lookup(path, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                var active = Pending.GetOrAdd(path, job);
                if (ReferenceEquals(active, job)) Jobs.Add(job);
                tasks.Add(active.Completion.Task);
            }
            return Task.WhenAll(tasks);
        }

        private static void Release(object? value) {
            try {
                if (value != null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
            }
            catch (Exception ex) { Debug.WriteLine($"GroupModelCache release: {ex.Message}"); }
        }

        private static void Consume() {
            while (true) {
                IWshShell? shell = null;
                var job = Jobs.Take();
                try {
                    do {
                        try { ResolveOne(job.Path, ref shell); }
                        catch (Exception ex) {
                            MetaCache.TryRemove(job.Path, out _);
                            Debug.WriteLine($"GroupModelCache lookup: {ex.Message}");
                        }
                        finally {
                            Pending.TryRemove(job.Path, out _);
                            job.Completion.TrySetResult(true);
                        }
                    } while (Jobs.TryTake(out job));
                }
                finally { Release(shell); }
            }
        }

        private static void ResolveOne(string path, ref IWshShell? shell) {
            var fi = new FileInfo(path);
            if (!fi.Exists) {
                MetaCache.TryRemove(path, out _);
                return;
            }
            long ticks = fi.LastWriteTimeUtc.Ticks, len = fi.Length;
            if (MetaCache.TryGetValue(path, out var hit) && hit.StampTicks == ticks && hit.Length == len)
                return;
            MetaCache.TryRemove(path, out _);

            bool isSub = false;
            string subName = "";
            string display = Path.GetFileNameWithoutExtension(path);

            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) {
                IWshShortcut? sc = null;
                try {
                    shell ??= new WshShell();
                    sc = (IWshShortcut)shell.CreateShortcut(path);
                    string comment = sc.Description ?? "";
                    if (comment.EndsWith("- AppGroup Shortcut", StringComparison.OrdinalIgnoreCase)) {
                        isSub = true;
                        subName = comment[..^"- AppGroup Shortcut".Length].Trim();
                    }
                }
                catch (Exception ex) {
                    Debug.WriteLine($"GroupModelCache .lnk '{path}': {ex.Message}");
                    Release(shell);
                    shell = null;
                    return;   // allow the next open to retry a transient COM failure
                }
                finally { Release(sc); }
            }
            else if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) {
                try {
                    var vi = FileVersionInfo.GetVersionInfo(path);
                    if (!string.IsNullOrWhiteSpace(vi.FileDescription))
                        display = vi.FileDescription;
                }
                catch { }
            }

            MetaCache[path] = new LnkMeta(isSub, subName, display, ticks, len);
        }
    }
}
