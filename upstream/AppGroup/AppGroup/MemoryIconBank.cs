#nullable enable
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Windows.Storage.Streams;

namespace AppGroup {
    /// <summary>
    /// A small in-memory bank of decoded group icons (decoded once at a common size and shared by every group).
    /// BitmapImage instances are created on the UI thread; the caller must invoke GetOrLoadAsync from the UI thread.
    /// </summary>
    internal static class MemoryIconBank {
        private const int DefaultDecodePx = 64;   // 2x the largest built-in icon size (32)
        private sealed record Entry(BitmapImage Bitmap, int DecodePx, long StampUtcTicks);
        private const int GenerationCap = 450;   // two-generation smooth eviction (avoids 800-item cliff Clear)
        private static Dictionary<string, Entry> _hot = new(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, Entry> _cold = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object _gate = new();
        private static long _generation;

        public static void Clear() {
            lock (_gate) {
                ++_generation;
                _hot.Clear();
                _cold.Clear();
            }
        }

        private static void Promote(string path, Entry e) {
            if (_hot.Count >= GenerationCap && !_hot.ContainsKey(path)) {
                _cold = _hot;
                _hot = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            }
            _cold.Remove(path);
            _hot[path] = e;
        }

        /// <summary>Zero-syscall fast path for UI-thread reveal: avoids 2x kernel File.Exists/GetLastWriteTimeUtc per item.</summary>
        public static BitmapImage? TryGetFast(string iconPath, int requestedDecodePx, long stamp) {
            if (string.IsNullOrEmpty(iconPath)) return null;
            lock (_gate) {
                if (_hot.TryGetValue(iconPath, out var e) && e.DecodePx >= requestedDecodePx && e.StampUtcTicks == stamp)
                    return e.Bitmap;
                if (_cold.TryGetValue(iconPath, out e) && e.DecodePx >= requestedDecodePx && e.StampUtcTicks == stamp) {
                    Promote(iconPath, e);
                    return e.Bitmap;
                }
            }
            return null;
        }

        public static long ReadStamp(string path) {
            try { return File.GetLastWriteTimeUtc(path).Ticks; }
            catch { return -1; }
        }

        public static void Invalidate(string iconPath) {
            if (string.IsNullOrEmpty(iconPath)) return;
            lock (_gate) {
                ++_generation;
                _hot.Remove(iconPath);
                _cold.Remove(iconPath);
            }
        }

        /// <summary>
        /// Returns the cached bitmap or decodes the icon file. Call from the UI thread: the first cache hit is
        /// validated off-thread. The reveal path passes precomputed stamps directly to TryGetFast.
        /// </summary>
        public static async Task<BitmapImage?> GetOrLoadAsync(string iconPath, int requestedDecodePx) {
            if (string.IsNullOrWhiteSpace(iconPath)) return null;
            long generation;
            lock (_gate) generation = _generation;
            long stamp = await Task.Run(() => ReadStamp(iconPath));
            if (stamp < 0) return null;
            var hit = TryGetFast(iconPath, requestedDecodePx, stamp);
            if (hit != null) {
                BuildConstants.TracePopup($"bank-hit {Path.GetFileName(iconPath)} px={hit.PixelWidth}x{hit.PixelHeight}");
                return hit;
            }

            int decodePx = Math.Max(requestedDecodePx, DefaultDecodePx);
            byte[] bytes;
            try {
                bytes = await Task.Run(() => File.ReadAllBytes(iconPath));
            }
            catch (Exception ex) {
                Debug.WriteLine($"MemoryIconBank read {iconPath}: {ex.Message}");
                return null;
            }

            try {
                using var stream = new InMemoryRandomAccessStream();
                using var writer = new DataWriter(stream);
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                stream.Seek(0);

                var bmp = new BitmapImage { DecodePixelWidth = decodePx, DecodePixelHeight = decodePx };
                await bmp.SetSourceAsync(stream);

                if (await Task.Run(() => ReadStamp(iconPath)) != stamp) return null;
                lock (_gate) {
                    // An edit or cache clear that overlapped this decode wins. Do not repopulate
                    // stale entries, and never downgrade a larger concurrent decode.
                    if (generation != _generation) return bmp;
                    var better = TryGetFast(iconPath, decodePx, stamp);
                    if (better != null) return better;
                    Promote(iconPath, new Entry(bmp, decodePx, stamp));
                }
                BuildConstants.TracePopup($"bank-load {Path.GetFileName(iconPath)} px={bmp.PixelWidth}x{bmp.PixelHeight}");
                return bmp;
            }
            catch (Exception ex) {
                Debug.WriteLine($"MemoryIconBank decode {iconPath}: {ex.Message}");
                return null;
            }
        }
    }
}
