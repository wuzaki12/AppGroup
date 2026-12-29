using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AppGroup {
    /// <summary>One-time defaults for legacy HoverOpen settings in this installation only.</summary>
    public static class MigrationHelper {
        public static void RunStartupMigrations() {
            try {
                string root = AppPaths.ExtensionDataPath;
                string marker = Path.Combine(root, ".migrated_v2_1");
                if (File.Exists(marker)) return;

                // Never send close requests to other tray utilities or remove their data.
                // A fresh install already has these defaults in the extension manifest.
                string settings = Path.Combine(root, "HoverOpen", "settings.json");
                if (File.Exists(settings)) {
                    if (JsonNode.Parse(File.ReadAllText(settings)) is not JsonObject node) return;
                    int originalCount = node.Count;
                    if (!node.ContainsKey("enabled")) node["enabled"] = true;
                    if (!node.ContainsKey("delayMs")) node["delayMs"] = 0;
                    if (!node.ContainsKey("velocityGuard")) node["velocityGuard"] = true;
                    if (node.Count != originalCount) {
                        string text = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                        SettingsHelper.WriteAtomic(settings, text, backup: true);
                    }
                }
                SettingsHelper.WriteAtomic(marker, "v2.1\n");
            }
            catch (Exception ex) {
                Debug.WriteLine($"MigrationHelper: {ex.Message}");
            }
        }
    }
}