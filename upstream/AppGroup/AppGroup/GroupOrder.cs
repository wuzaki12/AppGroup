#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AppGroup {
    internal static class GroupOrder {
        // Reorder the actual JSON nodes. Retain extension metadata, custom icons and empty tooltips.
        // Reject a stale view if membership or identity changed during a drag.
        internal static bool TryApply(JsonObject root, string id, string name, IReadOnlyList<string> order) {
            if (root[id] is not JsonObject group || group["groupName"]?.GetValue<string>() != name ||
                group["path"] is not JsonObject paths || paths.Count != order.Count ||
                string.Equals(group["sortMode"]?.GetValue<string>(), "Alphabetical", StringComparison.OrdinalIgnoreCase))
                return false;
            var result = new JsonObject();
            foreach (string p in order) {
                if (!paths.TryGetPropertyValue(p, out var entry) || result.ContainsKey(p)) return false;
                result.Add(p, entry?.DeepClone());
            }
            group["path"] = result;
            return true;
        }

        internal static int GridSize(string iconPath) {
            string stem = Path.GetFileNameWithoutExtension(iconPath ?? "");
            if (stem.EndsWith("_grid3", StringComparison.OrdinalIgnoreCase)) return 3;
            return stem.EndsWith("_grid", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        }

        internal static void WriteSnapshot(string path, JsonNode root) {
            string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                File.WriteAllText(staging, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                if (File.Exists(path)) File.Replace(staging, path, path + ".bak");
                else File.Move(staging, path);
            }
            finally {
                try { File.Delete(staging); } catch (IOException) { }
            }
        }
    }
}
