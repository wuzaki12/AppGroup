using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AppGroup {
    public class SettingsHelper {
        private const string STARTUP_REGISTRY_KEY = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string APP_NAME = "AppGroup";
        private static string SettingsPath => Path.Combine(AppPaths.BaseDataPath, "settings.json");

        public class AppSettings {
            public bool ShowSystemTrayIcon { get; set; } = true;
            public bool RunAtStartup { get; set; } = true;
            public bool UseGrayscaleIcon { get; set; } = false;
            public bool CheckForUpdatesOnStartup { get; set; } = true;
            public bool EnableWindowSlideAnimation { get; set; } = true;
            public bool EnableContentSlideAnimation { get; set; } = true;
            public string AppTheme { get; set; } = "System"; // "Light", "Dark", "System"
            public string PopupTheme { get; set; } = "WindowsMode";
            public bool PopupAccentBackground { get; set; } = true;
            public bool EnableLaunchAll { get; set; } = false;
            public bool EnableTrayMinimize { get; set; } = true;
            public bool EnableTrayModernCompat { get; set; } = true;
            public bool EnableRightGravityStrip { get; set; } = false;
            public bool SetupCompleted { get; set; } = true;   // false only on a new install
            public string Language { get; set; } = "System"; // "System" (follow Windows) or a tag such as "es", "zh-CN"
            // Keep unrecognized keys across upgrades and do not let a caller mutate the shared cache.
            [JsonExtensionData]
            public Dictionary<string, JsonElement>? Extra { get; set; }
            internal (DateTime Written, long Length) SourceStamp;
            internal bool CanSave = true;

            internal AppSettings Snapshot() {
                var copy = (AppSettings)MemberwiseClone();
                if (Extra != null) copy.Extra = new Dictionary<string, JsonElement>(Extra);
                return copy;
            }
        }

        private static readonly SemaphoreSlim FileGate = new(1, 1);
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
        private static volatile AppSettings? _currentSettings;
        private static bool _startupApplied;

        private static (DateTime, long) GetFileStamp(string? path = null) {
            var file = new FileInfo(path ?? SettingsPath);
            return file.Exists ? (file.LastWriteTimeUtc, file.Length) : default;
        }

        /// <summary>
        /// Reads only the saved language, without the startup-registry side effects of LoadSettingsAsync,
        /// so every process (popups, jump-list helpers) can pick its language cheaply at start.
        /// </summary>
        public static string ReadSavedLanguage() {
            try {
                if (File.Exists(SettingsPath)) {
                    using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
                    if (doc.RootElement.TryGetProperty("Language", out var value) && value.ValueKind == JsonValueKind.String)
                        return value.GetString() ?? "System";
                }
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine($"Error reading saved language: {ex.Message}");
            }
            return "System";
        }

        public static Task<AppSettings> LoadSettingsAsync() => LoadSettingsAsync(applyStartup: true);

        // The portable probe uses the same reader without synchronizing the Windows Run key.
        internal static async Task<AppSettings> LoadSettingsAsync(bool applyStartup) {
            await FileGate.WaitAsync().ConfigureAwait(false);
            try {
                var stamp = GetFileStamp();
                var current = _currentSettings;
                if (stamp == default) {
                    string groups = Path.Combine(AppPaths.BaseDataPath, "appgroups.json");
                    bool newInstall = !File.Exists(groups) || File.ReadAllText(groups).Trim() is "" or "{}";
                    current = new AppSettings { SetupCompleted = !newInstall };
                    await CommitAsync(current).ConfigureAwait(false);
                }
                else if (current == null || stamp != current.SourceStamp) {
                    string json = await File.ReadAllTextAsync(SettingsPath).ConfigureAwait(false);
                    current = JsonSerializer.Deserialize<AppSettings>(json) ?? throw new JsonException();
                    current.SourceStamp = stamp;
                    _currentSettings = current;
                }

                // Opening a popup must not reapply the registry setting on every read.
                if (applyStartup && OperatingSystem.IsWindows() && !_startupApplied) {
                    try {
                        if (current.RunAtStartup != IsInStartupRegistry()) {
                            if (current.RunAtStartup) AddToStartup();
                            else RemoveFromStartup();
                        }
                        _startupApplied = true;
                    }
                    catch (Exception ex) { Debug.WriteLine($"Startup setting: {ex.Message}"); }
                }
                return current.Snapshot();
            }
            catch (Exception ex) {
                Debug.WriteLine($"Error loading settings: {ex.Message}");
                // Never promote an invalid file to writable defaults or silently enable sidecars.
                var fallback = _currentSettings?.Snapshot() ?? new AppSettings {
                    RunAtStartup = false, EnableTrayMinimize = false, EnableTrayModernCompat = false
                };
                fallback.CanSave = false;
                fallback.SourceStamp = default;
                _currentSettings = fallback;
                return fallback.Snapshot();
            }
            finally { FileGate.Release(); }
        }

        [SupportedOSPlatform("windows")]
        public static void AddToStartup() {
            try {
                string exePath = Environment.ProcessPath ?? throw new InvalidOperationException();
                string startupCommand = $"\"{exePath}\" --silent";

                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(STARTUP_REGISTRY_KEY, true)) {
                    if (key == null) throw new IOException("Run key unavailable.");
                    key.SetValue(APP_NAME, startupCommand, RegistryValueKind.String);
                }
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine($"Error adding to startup: {ex.Message}");
                throw;
            }
        }

        [SupportedOSPlatform("windows")]
        public static void RemoveFromStartup() {
            try {
                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(STARTUP_REGISTRY_KEY, true)) {
                    if (key != null) {
                        if (key.GetValue(APP_NAME) != null) {
                            key.DeleteValue(APP_NAME, false);
                            System.Diagnostics.Debug.WriteLine("Removed from startup");
                        }
                    }
                }
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine($"Error removing from startup: {ex.Message}");
                throw;
            }
        }

        [SupportedOSPlatform("windows")]
        public static bool IsInStartupRegistry() {
            try {
                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(STARTUP_REGISTRY_KEY, false)) {
                    if (key != null) {
                        object? value = key.GetValue(APP_NAME);
                        return value != null;
                    }
                }
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine($"Error checking startup registry: {ex.Message}");
            }
            return false;
        }

        public static async Task<bool> SaveSettingsAsync(AppSettings settings) {
            var pending = settings.Snapshot();
            await FileGate.WaitAsync().ConfigureAwait(false);
            try {
                // A stale page or an unreadable file must never replace newer or unknown settings.
                if (!pending.CanSave || pending.SourceStamp != GetFileStamp()) return false;
                await CommitAsync(pending).ConfigureAwait(false);
                settings.SourceStamp = pending.SourceStamp;
                return true;
            }
            catch (Exception ex) {
                Debug.WriteLine($"Error saving settings: {ex.Message}");
                return false;
            }
            finally { FileGate.Release(); }
        }

        // Called with FileGate held. Publish only after the durable file operation succeeded.
        private static async Task CommitAsync(AppSettings settings) {
            string path = SettingsPath;
            string text = JsonSerializer.Serialize(settings, Options);
            await Task.Run(() => WriteAtomic(path, text, backup: true, expected: settings.SourceStamp)).ConfigureAwait(false);
            settings.SourceStamp = GetFileStamp();
            _currentSettings = settings;
        }

        internal static void WriteAtomic(string path, string text, bool backup = false,
            (DateTime Written, long Length)? expected = null) {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                File.WriteAllText(temp, text);
                if (expected is { } stamp && stamp != GetFileStamp(path))
                    throw new IOException("Settings changed while saving.");
                if (expected.HasValue ? expected.Value != default : File.Exists(path))
                    File.Replace(temp, path, backup ? path + ".bak" : null);
                else File.Move(temp, path);
            }
            finally {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        public static AppSettings GetCurrentSettings() => _currentSettings?.Snapshot() ?? new AppSettings();
    }
}