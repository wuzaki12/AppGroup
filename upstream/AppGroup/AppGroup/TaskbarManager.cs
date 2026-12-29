using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using IWshRuntimeLibrary;
using File = System.IO.File;

namespace AppGroup {
    public class TaskbarManager {
        private static readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim _updateGate = new SemaphoreSlim(1, 1);
        
        public static async Task<bool> IsShortcutPinnedToTaskbar(string groupName) {
            return await Task.Run(() => {
                try {
                    string taskbarPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"
                    );

                    if (!Directory.Exists(taskbarPath))
                        return false;

                    var taskbarShortcuts = Directory.GetFiles(taskbarPath, "*.lnk");
                    IWshShell wshShell = new WshShell();

                    foreach (string shortcutFile in taskbarShortcuts) {
                        try {
                            IWshShortcut shortcut = (IWshShortcut)wshShell.CreateShortcut(shortcutFile);
                            if (shortcut.Arguments.Contains($"\"{groupName}\"")) {
                                return true;
                            }
                        }
                        catch { }
                    }
                    return false;
                }
                catch {
                    return false;
                }
            });
        }

        // Fire-and-forget version - returns immediately
        public static void TryRefreshTaskbarWithoutRestartAsync() {
            _ = Task.Run(async () => {
                try {
                    // Minimal delay
                    await Task.Delay(100);
                    
                    // Redraw the taskbar only. Do NOT broadcast SHCNE_ASSOCCHANGED: that
                    // forces Explorer to rebuild the shell image list and makes every
                    // desktop icon flash/reload whenever a group popup opens or closes.
                    IntPtr taskbarWindow = NativeMethods.FindWindow("Shell_TrayWnd", null);
                    if (taskbarWindow != IntPtr.Zero) {
                        NativeMethods.InvalidateRect(taskbarWindow, IntPtr.Zero, true);
                    }
                }
                catch (Exception ex) {
                    Console.WriteLine($"Error in refresh attempt: {ex.Message}");
                }
            });
        }

        // Synchronous version that returns immediately
        public static async Task TryRefreshTaskbarWithoutRestart() {
            await Task.Run(() => {
                try {
                    IntPtr taskbarWindow = NativeMethods.FindWindow("Shell_TrayWnd", null);
                    if (taskbarWindow != IntPtr.Zero) {
                        NativeMethods.InvalidateRect(taskbarWindow, IntPtr.Zero, true);
                    }
                }
                catch (Exception ex) {
                    Console.WriteLine($"Error in refresh attempt: {ex.Message}");
                }
            });
        }

        // Fire-and-forget version for heavy operations
        public static void ForceTaskbarUpdateAsync() {
            _ = Task.Run(async () => {
                if (!await _semaphore.WaitAsync(100)) // Quick timeout
                    return;
                
                try {
                    var killProcess = new Process {
                        StartInfo = new ProcessStartInfo {
                            FileName = "taskkill",
                            Arguments = "/f /im explorer.exe",
                            WindowStyle = ProcessWindowStyle.Hidden,
                            CreateNoWindow = true,
                            UseShellExecute = false
                        }
                    };

                    killProcess.Start();
                    await killProcess.WaitForExitAsync();

                    await Task.Delay(300); // Reduced delay

                    Process.Start("explorer.exe");
                }
                catch (Exception ex) {
                    Console.WriteLine($"Error restarting explorer: {ex.Message}");
                }
                finally {
                    _semaphore.Release();
                }
            });
        }

        private static string _cachedTaskbarPath;
        private static string _cachedExePath;
        private static readonly object _lockObject = new object(); // Thread safety for caching

        // Helper method to extract group name from quoted arguments
        private static string ExtractGroupNameFromArguments(string arguments) {
            if (string.IsNullOrEmpty(arguments))
                return null;

            // Find the last quoted string in the arguments
            int lastQuoteStart = arguments.LastIndexOf('"');
            if (lastQuoteStart == -1)
                return null;

            int secondLastQuoteStart = arguments.LastIndexOf('"', lastQuoteStart - 1);
            if (secondLastQuoteStart == -1)
                return null;

            // Extract the text between the last pair of quotes
            string groupName = arguments.Substring(secondLastQuoteStart + 1, lastQuoteStart - secondLastQuoteStart - 1);
            return groupName;
        }

        public static async Task UpdateTaskbarShortcutIcon(string oldGroupName, string newGroupName, string iconPath) {
            if (!IsIconOwnedByGroup(newGroupName, iconPath)) {
                Debug.WriteLine($"Taskbar shortcut update rejected: icon '{iconPath}' is not in group '{newGroupName}'.");
                return;
            }
            await _updateGate.WaitAsync();
            try {
                await Task.Run(async () => {
                try {
                    // Cache paths to avoid repeated lookups with thread safety
                    if (_cachedTaskbarPath == null) {
                        lock (_lockObject) {
                            _cachedTaskbarPath ??= Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"
                            );
                        }
                    }
                    if (!Directory.Exists(_cachedTaskbarPath))
                        return;

                    if (_cachedExePath == null) {
                        lock (_lockObject) {
                            _cachedExePath ??= Process.GetCurrentProcess().MainModule?.FileName ??
                                              Path.Combine(Path.GetDirectoryName(Environment.ProcessPath), "AppGroup.exe");
                        }
                    }

                    // Use EnumerateFiles instead of GetFiles for better memory efficiency
                    var taskbarShortcuts = Directory.EnumerateFiles(_cachedTaskbarPath, "*.lnk");

                    bool groupNameChanged = oldGroupName != newGroupName;

                    // Create COM object once and reuse
                    IWshShell wshShell = new WshShell();
                    try {
                        foreach (string shortcutFile in taskbarShortcuts) {
                            try {
                                IWshShortcut shortcut = (IWshShortcut)wshShell.CreateShortcut(shortcutFile);
                                try {
                                    // Pre-fetch properties once to avoid multiple COM calls
                                    string targetPath = shortcut.TargetPath;
                                    string arguments = shortcut.Arguments;
                                    string description = shortcut.Description;

                                    // Check if this is our executable
                                    if (!targetPath.Equals(_cachedExePath, StringComparison.OrdinalIgnoreCase))
                                        continue;

                                    // Extract group name from quoted arguments
                                    string extractedGroupName = ExtractGroupNameFromArguments(arguments);

                                    // Check for exact match with the old group name
                                    bool isOurShortcut = false;

                                    if (!string.IsNullOrEmpty(extractedGroupName)) {
                                        // Exact match with extracted group name
                                        isOurShortcut = extractedGroupName.Equals(oldGroupName, StringComparison.OrdinalIgnoreCase);
                                    }
                                    else {
                                        // Fallback: check description for exact match
                                        isOurShortcut = description.Equals($"{oldGroupName} - AppGroup Shortcut", StringComparison.OrdinalIgnoreCase);
                                    }

                                    if (isOurShortcut) {
                                        if (!groupNameChanged && IconLocationEquals(shortcut.IconLocation, iconPath))
                                            return; // already correct: rewriting the .lnk dismisses an open taskbar jump list
                                        string shortcutFileName = Path.GetFileNameWithoutExtension(shortcutFile);
                                        Console.WriteLine($"Updating taskbar shortcut: {shortcutFileName}");
                                        Console.WriteLine($"Extracted group name: '{extractedGroupName}'");
                                        Console.WriteLine($"Target group name: '{oldGroupName}'");

                                        // Update icon location
                                        shortcut.IconLocation = iconPath;

                                        // Update arguments if group name changed
                                        if (groupNameChanged && !string.IsNullOrEmpty(extractedGroupName)) {
                                            // Replace the exact quoted group name
                                            string oldQuotedName = $"\"{extractedGroupName}\"";
                                            string newQuotedName = $"\"{newGroupName}\"";
                                            shortcut.Arguments = arguments.Replace(oldQuotedName, newQuotedName);

                                            // Update description
                                            shortcut.Description = $"{newGroupName} - AppGroup Shortcut";
                                        }

                                        shortcut.Save();

                                        // Rename the shortcut file to match the new group name
                                        string finalShortcutPath = shortcutFile;
                                        if (groupNameChanged) {
                                            try {
                                                string newShortcutPath = Path.Combine(_cachedTaskbarPath, $"{newGroupName}.lnk");
                                                // Only rename if the new filename doesn't already exist
                                                if (!System.IO.File.Exists(newShortcutPath)) {
                                                    System.IO.File.Move(shortcutFile, newShortcutPath);
                                                    finalShortcutPath = newShortcutPath;
                                                    Console.WriteLine($"Renamed shortcut file to: {newGroupName}.lnk");
                                                }
                                                else {
                                                    Console.WriteLine($"Cannot rename shortcut: {newGroupName}.lnk already exists");
                                                }
                                            }
                                            catch (Exception ex) {
                                                Console.WriteLine($"Error renaming shortcut file: {ex.Message}");
                                            }
                                        }

                                        // Target only this shortcut. The old global SHCNE_ASSOCCHANGED
                                        // refresh made Explorer reload every desktop icon (visible flash).
                                        NotifyShortcutUpdated(finalShortcutPath);
                                        return; // Exit early once we find and update our shortcut
                                    }
                                }
                                finally {
                                    // Release COM object immediately after use
                                    System.Runtime.InteropServices.Marshal.ReleaseComObject(shortcut);
                                }
                            }
                            catch (Exception ex) {
                                Console.WriteLine($"Error processing shortcut {shortcutFile}: {ex.Message}");
                            }
                        }
                    }
                    finally {
                        // Release COM shell object
                        System.Runtime.InteropServices.Marshal.ReleaseComObject(wshShell);
                    }
                }
                catch (Exception ex) {
                    Console.WriteLine($"Error updating taskbar shortcut: {ex.Message}");
                }
                });
            }
            finally { _updateGate.Release(); }
        }

        private static bool IconLocationEquals(string current, string desired) {
            try {
                string path = (current ?? "").Trim();
                int comma = path.LastIndexOf(',');
                if (comma > 0) path = path.Substring(0, comma).Trim();
                path = path.Trim('"');
                if (path.Length == 0 || string.IsNullOrWhiteSpace(desired)) return false;
                return string.Equals(Path.GetFullPath(path), Path.GetFullPath(desired), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// Rewriting a pinned shortcut while Explorer shows its taskbar jump list dismisses that menu.
        /// Wait while the shell owns the foreground (taskbar, jump list, shell flyouts) before saving.
        /// </summary>
        public static async Task WaitForShellMenuClosedAsync(Func<bool> cancelled) {
            while (IsShellMenuActive()) {
                if (cancelled != null && cancelled()) return;
                await Task.Delay(80).ConfigureAwait(false);
            }
        }

        private static bool IsShellMenuActive() {
            try {
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (fg != IntPtr.Zero) {
                    NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
                    if (pid != 0) {
                        string proc = "";
                        try { using var p = Process.GetProcessById((int)pid); proc = p.ProcessName; } catch { }
                        bool shellProc = proc.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                            proc.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                            proc.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                            proc.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                            proc.Equals("ShellHost", StringComparison.OrdinalIgnoreCase);
                        if (shellProc) {
                            var sb = new StringBuilder(128);
                            NativeMethods.GetClassName(fg, sb, sb.Capacity);
                            string cls = sb.ToString();
                            bool ordinaryShellWindow = cls is "Progman" or "WorkerW" or "CabinetWClass" or "ExploreWClass"
                                or "ShellTabWindowClass" or "ApplicationFrameWindow";
                            if (!ordinaryShellWindow) return true; // Shell_TrayWnd, jump-list/context-menu host, flyout hosts
                        }
                    }
                }
                // Right-button down on the taskbar before the shell menu takes foreground.
                if ((NativeMethods.GetKeyState(0x02) & 0x8000) != 0 && NativeMethods.GetCursorPos(out var pt)) {
                    foreach (string cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" }) {
                        IntPtr bar = IntPtr.Zero;
                        while ((bar = NativeMethods.FindWindowEx(IntPtr.Zero, bar, cls, null)) != IntPtr.Zero) {
                            if (NativeMethods.GetWindowRect(bar, out var r) &&
                                pt.X >= r.left && pt.X < r.right && pt.Y >= r.top && pt.Y < r.bottom) return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        // A shortcut may only be given an icon that belongs to its own group folder. This guards
        // against stale/racing callers pairing one group's shortcut with another group's artwork.
        private static bool IsIconOwnedByGroup(string groupName, string iconPath) {
            try {
                if (string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(iconPath) ||
                    groupName is "." or ".." || groupName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
                string root = Path.GetFullPath(Path.Combine(AppPaths.BaseDataPath, "Groups", groupName));
                string icon = Path.GetFullPath(iconPath);
                string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return icon.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public static async Task UpdateTaskbarShortcutIcon(string groupName, string iconPath) {
            await UpdateTaskbarShortcutIcon(groupName, groupName, iconPath);
        }

       
        public static void UpdateTaskbarShortcutIconAsync(string groupName, string iconPath) {
            _ = Task.Run(async () => {
                await UpdateTaskbarShortcutIcon(groupName, iconPath);
                
                // Optional delayed refresh
                await Task.Delay(200);
                TryRefreshTaskbarWithoutRestartAsync();
            });
        }

        // Repairs pinned group shortcuts whose icon was left pointing at another group (for example
        // after a crash or an older racing icon update). Called once at startup before the popup opens.
        public static void ReconcilePinnedShortcutIcons() {
            try {
                string taskbarPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                string configPath = JsonConfigHelper.GetDefaultConfigPath();
                if (!Directory.Exists(taskbarPath) || !File.Exists(configPath)) return;

                var icons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (JsonNode.Parse(File.ReadAllText(configPath)) is not JsonObject root) return;
                foreach (var kv in root) {
                    string groupName = kv.Value?["groupName"]?.GetValue<string>();
                    string groupIcon = kv.Value?["groupIcon"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(groupIcon)) continue;
                    if (IsIconOwnedByGroup(groupName, groupIcon) && File.Exists(groupIcon)) icons[groupName] = Path.GetFullPath(groupIcon);
                }
                if (icons.Count == 0) return;

                string exe = Process.GetCurrentProcess().MainModule?.FileName ??
                    Path.Combine(Path.GetDirectoryName(Environment.ProcessPath), "AppGroup.exe");
                IWshShell wshShell = new WshShell();
                bool changed = false;
                try {
                    foreach (string shortcutFile in Directory.EnumerateFiles(taskbarPath, "*.lnk")) {
                        try {
                            IWshShortcut shortcut = (IWshShortcut)wshShell.CreateShortcut(shortcutFile);
                            try {
                                if (!shortcut.TargetPath.Equals(exe, StringComparison.OrdinalIgnoreCase)) continue;
                                string group = ExtractGroupNameFromArguments(shortcut.Arguments);
                                if (string.IsNullOrWhiteSpace(group) || !icons.TryGetValue(group, out string icon)) continue;

                                string current = shortcut.IconLocation ?? string.Empty;
                                int comma = current.LastIndexOf(',');
                                string currentPath = (comma > 0 ? current[..comma] : current).Trim().Trim('"');
                                bool same = false;
                                try { same = Path.GetFullPath(currentPath).Equals(icon, StringComparison.OrdinalIgnoreCase); }
                                catch { }
                                if (same) continue;

                                shortcut.IconLocation = icon;
                                shortcut.Save();
                                NotifyShortcutUpdated(shortcutFile);
                                changed = true;
                            }
                            finally { Marshal.ReleaseComObject(shortcut); }
                        }
                        catch (Exception ex) { Debug.WriteLine($"Reconcile shortcut '{shortcutFile}': {ex.Message}"); }
                    }
                }
                finally { Marshal.ReleaseComObject(wshShell); }
                if (changed) TryRefreshTaskbarWithoutRestartAsync();
            }
            catch (Exception ex) { Debug.WriteLine($"ReconcilePinnedShortcutIcons: {ex.Message}"); }
        }

        private static void NotifyShortcutUpdated(string shortcutFile) {
            try {
                IntPtr pathPtr = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(shortcutFile);
                try {
                    NativeMethods.SHChangeNotify(NativeMethods.SHCNE_UPDATEITEM,
                        NativeMethods.SHCNF_PATH | NativeMethods.SHCNF_FLUSH, pathPtr, IntPtr.Zero);
                }
                finally {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(pathPtr);
                }
            }
            catch { }
        }
    }
}