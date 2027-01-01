using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AppGroup {
    /// <summary>
    /// Owns the native tray sidecar processes and the session-scoped shared-memory hot switch.
    /// The sidecars live in native\ next to AppGroup.exe; they are optional at runtime so a
    /// missing native payload never prevents the main app from starting.
    /// </summary>
    public static class TrayMinimizeService {
        public const int FlagEnabled = 0x0001;
        public const int FlagMinButton = 0x0002;
        public const int FlagMaxButton = 0x0004;
        public const int FlagCloseButton = 0x0008;
        public const int FlagShiftCaption = 0x0010;
        public const int FlagSmartDedup = 0x0020;
        public const int FlagShiftTopClient = 0x0040;
        public const int FlagCompatList = 0x0080;
        public const int FlagUiaCaption = 0x0100;
        public const int DefaultFlags = FlagEnabled | FlagMinButton | FlagMaxButton | FlagCloseButton | FlagShiftCaption | FlagSmartDedup | FlagShiftTopClient | FlagCompatList | FlagUiaCaption;
        public const int ModernCompatFlags = FlagShiftTopClient | FlagCompatList | FlagUiaCaption;

        public static int FlagsFor(bool trayMinimizeEnabled, bool modernCompatEnabled) {
            if (!trayMinimizeEnabled) return 0;
            return modernCompatEnabled ? DefaultFlags : (DefaultFlags & ~ModernCompatFlags);
        }

        public static bool IsUiaCaptionProbeActive {
            get {
                lock (_gate)
                    return !_stopping && _view != null && (_lastFlags & (FlagEnabled | FlagUiaCaption)) == (FlagEnabled | FlagUiaCaption);
            }
        }

        private static MemoryMappedFile? _map;
        private static MemoryMappedViewAccessor? _view;
        private static readonly object _gate = new();
        private static int _lastFlags = DefaultFlags;
        private static IntPtr _captionHwnd;
        private static CaptionRect[] _captionRects = Array.Empty<CaptionRect>();

        private static readonly object Lifecycle = new();
        private static Timer? _watchdogTimer;
        private static readonly bool IsElevated = IsCurrentProcessElevated();
        private static readonly Host Health64 = new("AppGroupTrayHost64.exe", () => IsElevated ? PipeNameH64 : PipeNameM64);
        private static readonly Host Health32 = new("AppGroupTrayHost32.exe", () => IsElevated ? PipeNameH32 : PipeNameM32);
        private static uint _sequence;
        private static bool _stopping;
        private static string NativeDir => Path.Combine(AppContext.BaseDirectory, "native");
        private static readonly int SessionId = GetSession();
        private static int GetSession() {
            using var app = Process.GetCurrentProcess();
            return app.SessionId;
        }
        private static string SharedMemoryName => $"Local\\AppGroupTrayHookFlags2_S{SessionId}";
        public static string PipeNameM64 => $"AppGroupTrayIPC_{SessionId}_M64";
        public static string PipeNameH64 => $"AppGroupTrayIPC_{SessionId}_H64";
        public static string PipeNameM32 => $"AppGroupTrayIPC_{SessionId}_M32";
        public static string PipeNameH32 => $"AppGroupTrayIPC_{SessionId}_H32";
        private static string[] AllPipeNames => new[] { PipeNameM64, PipeNameH64, PipeNameM32, PipeNameH32 };
        public static string CompatListPath => Path.Combine(AppPaths.BaseDataPath, "tray_compat_exe.txt");

        private const int SharedBytes = 256;
        public readonly record struct CaptionRect(int Left, int Top, int Right, int Bottom);

        public static string ReadCompatList() {
            try { return File.Exists(CompatListPath) ? File.ReadAllText(CompatListPath) : ""; }
            catch { return ""; }
        }

        public static void SaveCompatList(string text) {
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
            if (bytes.Length > 8191) throw new InvalidDataException("Maximum UTF-8 size is 8191 bytes.");
            string target = CompatListPath;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, target, overwrite: true);
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        public static void Start(int initialFlags = -1) {
            lock (Lifecycle) {
                _stopping = false;
                Configure(initialFlags < 0 ? _lastFlags : initialFlags, startup: true);
            }
        }

        public static void SetFlags(int flags) {
            lock (Lifecycle) {
                if (!_stopping) Configure(flags, startup: false);
            }
        }

        private static void Configure(int flags, bool startup) {
            bool changed;
            Exception? publicationError = null;
            lock (_gate) {
                changed = ((_lastFlags ^ flags) & FlagEnabled) != 0;
                _lastFlags = flags;
                try {
                    if (_view == null) {
                        _map ??= MemoryMappedFile.CreateOrOpen(SharedMemoryName, SharedBytes);
                        _view = _map.CreateViewAccessor(0, SharedBytes);
                        _view.Write(0, 0);
                        _view.Write(4, 2);
                        _sequence = _view.ReadUInt32(28) & ~1u;
                        ClearCaptionRects();
                    }
                    // The controller PID lives just after the fixed 96-byte caption record.
                    _view.Write(96, Environment.ProcessId);
                    Thread.MemoryBarrier();
                    _view.Write(0, flags);
                }
                catch (Exception ex) {
                    Log("Cannot publish tray settings. Hosts disabled. " + ex.Message);
                    publicationError = ex;
                    flags = 0;
                    changed = true;
                }
            }
            if ((flags & FlagEnabled) == 0) {
                if (changed || startup) ShutdownHosts();
                if (!startup && publicationError != null)
                    throw new IOException("Tray settings could not be published.", publicationError);
                return;
            }
            if ((flags & FlagUiaCaption) != 0) CaptionButtonWatcher.Start();
            else CaptionButtonWatcher.Stop();

            // Never wait for pipe I/O while starting the WinUI window.
            _watchdogTimer ??= new Timer(_ => EnsureHostsAlive(), null, 0, 1000);
        }

        public static void PublishCaptionRects(IntPtr hwnd, IReadOnlyList<CaptionRect> rects,
                                               CancellationToken token = default, long? sampledAt = null) {
            lock (_gate) {
                if (_view == null || token.IsCancellationRequested || !IsUiaCaptionProbeActive) return;
                WriteCaptionCache(hwnd, rects, sampledAt ?? Environment.TickCount64);
            }
        }

        public static void ClearCaptionRects(CancellationToken token = default) {
            lock (_gate) {
                if (!token.IsCancellationRequested) WriteCaptionCache(IntPtr.Zero, Array.Empty<CaptionRect>(), 0);
            }
        }

        public static void TouchCaptionRects(IntPtr hwnd, CancellationToken token = default) {
            lock (_gate) {
                if (_view == null || token.IsCancellationRequested || !IsUiaCaptionProbeActive) return;
                if (hwnd == IntPtr.Zero || _captionHwnd != hwnd || _captionRects.Length == 0) return;
                WriteCaptionCache(hwnd, _captionRects, Environment.TickCount64);
            }
        }

        // Single writer under _gate. Readers reject odd or changed sequence numbers,
        // including a torn 64-bit read in a 32-bit process. Layout is in TrayPolicy.h.
        private static void WriteCaptionCache(IntPtr hwnd, IReadOnlyList<CaptionRect> rects, long stamp) {
            if (_view == null) return;
            try {
                int n = Math.Min(4, rects.Count);
                _sequence = unchecked(_sequence + 2);
                if (_sequence == 0) _sequence = 2;
                _view.Write(28, _sequence - 1u);
                Thread.MemoryBarrier();
                _view.Write(24, 0);
                for (int i = 0; i < n; i++) {
                    int o = 32 + i * 16;
                    _view.Write(o, rects[i].Left);
                    _view.Write(o + 4, rects[i].Top);
                    _view.Write(o + 8, rects[i].Right);
                    _view.Write(o + 12, rects[i].Bottom);
                }
                _view.Write(8, (ulong)hwnd.ToInt64());
                _view.Write(16, (ulong)stamp);
                _view.Write(24, n);
                Thread.MemoryBarrier();
                _view.Write(28, _sequence);
                _captionHwnd = hwnd;
                _captionRects = n == 0 ? Array.Empty<CaptionRect>() : new CaptionRect[n];
                for (int i = 0; i < n; i++) _captionRects[i] = rects[i];
            }
            catch (Exception ex) { Debug.WriteLine(ex.Message); }
        }

        private static void Log(string message) {
            Debug.WriteLine(message);
            try {
                string path = Path.Combine(AppPaths.BaseDataPath, "tray-health.log");
                if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024) File.Move(path, path + ".1", true);
                File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}");
            }
            catch { }
        }

        private sealed class Host(string exeName, Func<string> pipeName) {
            private readonly Queue<long> _starts = new();
            private long _next;
            private Process? _owned;

            public void Reset() {
                _owned?.Dispose();
                _owned = null;
                _next = 0;
                _starts.Clear();
            }

            public void Check(long now) {
                if (now < _next) return;
                _next = now + 10000;
                if (TrySendPipeCommand(pipeName(), "PING", out _, 400)) return;
                if (_owned != null) {
                    if (!_owned.HasExited) {
                        Log($"{exeName} is running but did not respond. No duplicate launched.");
                        return;
                    }
                    _owned.Dispose();
                    _owned = null;
                }
                while (_starts.Count != 0 && now - _starts.Peek() >= 60000) _starts.Dequeue();
                if (_starts.Count >= 3) {
                    _next = _starts.Peek() + 60000;
                    Log($"{exeName} unavailable after three attempts. Retry in {(_next - now) / 1000}s.");
                    return;
                }
                _starts.Enqueue(now);
                _next = now + (_starts.Count switch { 1 => 2000, 2 => 5000, _ => 15000 });
                string path = Path.Combine(NativeDir, exeName);
                if (!File.Exists(path)) { Log($"Missing {exeName}. Repair the native payload."); return; }
                try {
                    _owned = Process.Start(new ProcessStartInfo {
                        FileName = path, WorkingDirectory = NativeDir, UseShellExecute = false,
                        CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                    });
                }
                catch (Exception ex) { Log($"{exeName} launch failed. {ex.Message}"); }
            }
        }

        private static void EnsureHostsAlive() {
            if (!Monitor.TryEnter(Lifecycle)) return;
            try {
                if (_stopping || _watchdogTimer == null || (_lastFlags & FlagEnabled) == 0) return;
                long now = Environment.TickCount64;
                Health64.Check(now);
                Health32.Check(now);
            }
            catch (Exception ex) { Log("Watchdog " + ex.Message); }
            finally { Monitor.Exit(Lifecycle); }
        }

        private static void ShutdownHosts() {
            _watchdogTimer?.Dispose();
            _watchdogTimer = null;
            CaptionButtonWatcher.Stop();
            Health64.Reset();
            Health32.Reset();
            // A disabled flag also triggers each host's own reconciliation timer if EXIT is missed.
            if (_view != null) Broadcast("EXIT", 250);
        }

        public static void Stop() {
            lock (Lifecycle) {
                if (_stopping) return;
                lock (_gate) {
                    _stopping = true;
                    try { _view?.Write(0, 0); _view?.Write(96, 0); } catch { }
                }
                ShutdownHosts();
                lock (_gate) {
                    _view?.Dispose();
                    _map?.Dispose();
                    _view = null;
                    _map = null;
                }
            }
        }

        public static bool PauseHook() => Broadcast("PAUSE_HOOK", 400);
        public static bool ResumeHook() => Broadcast("RESUME_HOOK", 400);
        public static bool RestoreAll() => Broadcast("RESTORE_ALL", 500);

        public static bool RestoreWindow(IntPtr hwnd, int pid = 0) {
            if (hwnd == IntPtr.Zero || pid < 0) return false;
            string command = "RESTORE 0x" + ((ulong)hwnd.ToInt64()).ToString("X");
            if (pid > 0) command += " " + pid;
            return Broadcast(command, 500);
        }

        private static bool Broadcast(string command, int timeoutMs) =>
            QueryHosts(command, timeoutMs).Count != 0;

        private static List<string> QueryHosts(string command, int timeoutMs) {
            string[] names = AllPipeNames;
            var tasks = new Task<string>[names.Length];
            for (int i = 0; i < names.Length; i++) {
                string name = names[i];
                tasks[i] = SendPipeCommandAsync(name, command, timeoutMs);
            }
            // A silent or inaccessible host must not starve other replies.
            Task.WhenAll(tasks).Wait(timeoutMs);
            var replies = new List<string>();
            foreach (var task in tasks)
                if (task.IsCompletedSuccessfully && task.Result.Length != 0) replies.Add(task.Result);
            return replies;
        }

        /// <summary>Returns one "0xHWND|PID|TITLE" line per hidden window reported by active hosts.</summary>
        public static List<string> ListHiddenWindows(int timeoutMs = 500) {
            var result = new List<string>();
            foreach (string reply in QueryHosts("LIST", timeoutMs)) {
                foreach (string line in reply.Split('\n'))
                    if (line.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) result.Add(line.Trim());
            }
            return result;
        }

        public sealed record HiddenWindowInfo(IntPtr Hwnd, int Pid, string Title);

        public static List<HiddenWindowInfo> ListHiddenWindowsDetailed(int totalTimeoutMs = 120) {
            var result = new List<HiddenWindowInfo>();
            var seen = new HashSet<IntPtr>();
            foreach (string line in ListHiddenWindows(Math.Clamp(totalTimeoutMs, 1, 5000))) {
                string[] parts = line.Split('|', 3);
                if (parts.Length != 3 || !long.TryParse(parts[0].AsSpan(2),
                    System.Globalization.NumberStyles.HexNumber, null, out long value) || value == 0 ||
                    !int.TryParse(parts[1], out int pid) || pid <= 0) continue;
                IntPtr hwnd = new IntPtr(value);
                if (!seen.Add(hwnd)) continue;
                string title = parts[2].Trim().Replace('\t', ' ');
                if (title.Length > 60) title = title.Substring(0, char.IsHighSurrogate(title[56]) ? 56 : 57) + "...";
                result.Add(new HiddenWindowInfo(hwnd, pid, title.Length > 0 ? title : Loc.T("TrayHiddenUntitled")));
            }
            return result;
        }

        private static bool TrySendPipeCommand(string pipeName, string command, out string response, int timeoutMs) {
            response = SendPipeCommandAsync(pipeName, command, timeoutMs).GetAwaiter().GetResult();
            return response.Length > 0;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
                                                       IntPtr tokenInformation, int tokenInformationLength, out int returnLength);
        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);
        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

        // Match RBTray.cpp IsProcessElevated() (TokenIntegrityLevel >= SECURITY_MANDATORY_HIGH_RID)
        // so elevated AppGroup instances ping the _H64/_H32 pipes bound by their inherited High-IL child hosts.
        private static bool IsCurrentProcessElevated() {
            const uint TokenQuery = 0x0008;
            const int TokenIntegrityLevel = 25;
            const uint SecurityMandatoryHighRid = 0x00003000;
            IntPtr token = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try {
                if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token) || token == IntPtr.Zero) return false;
                GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int needed);
                if (needed <= 0) return false;
                buffer = Marshal.AllocHGlobal(needed);
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, needed, out needed)) return false;
                IntPtr sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero) return false;
                IntPtr countPtr = GetSidSubAuthorityCount(sid);
                if (countPtr == IntPtr.Zero) return false;
                byte count = Marshal.ReadByte(countPtr);
                if (count == 0) return false;
                IntPtr subPtr = GetSidSubAuthority(sid, (uint)(count - 1));
                if (subPtr == IntPtr.Zero) return false;
                uint rid = unchecked((uint)Marshal.ReadInt32(subPtr));
                return rid >= SecurityMandatoryHighRid;
            }
            catch { return false; }
            finally {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafePipeHandle OpenPipe(string path, uint access, uint share, IntPtr security,
                                                      uint disposition, uint flags, IntPtr template);

        private static async Task<string> SendPipeCommandAsync(string name, string command, int timeoutMs) {
            try {
                using var cts = new CancellationTokenSource(timeoutMs);
                while (!cts.IsCancellationRequested) {
                    // GENERIC_WRITE would also request FILE_CREATE_PIPE_INSTANCE, intentionally
                    // absent from the host's same-user ACL. Use the precise client mask.
                    const uint access = 0x0012019B;
                    const uint options = 0x40000000 | 0x00100000 | 0x00010000; // OVERLAPPED, SQOS, IDENTIFICATION
                    using var handle = OpenPipe(@"\\.\pipe\" + name, access, 0, IntPtr.Zero, 3, options, IntPtr.Zero);
                    if (handle.IsInvalid) {
                        if (Marshal.GetLastWin32Error() != 231 /* ERROR_PIPE_BUSY */) return "";
                        await Task.Delay(5, cts.Token).ConfigureAwait(false);
                        continue;
                    }
                    using var pipe = new NamedPipeClientStream(PipeDirection.InOut, true, true, handle);
                    pipe.ReadMode = PipeTransmissionMode.Message;
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(command).AsMemory(), cts.Token).ConfigureAwait(false);
                    byte[] buffer = new byte[command == "LIST" ? 262144 : 512];
                    int total = 0;
                    do {
                        if (total >= buffer.Length) return "";
                        int n = await pipe.ReadAsync(buffer.AsMemory(total), cts.Token).ConfigureAwait(false);
                        if (n <= 0) return "";
                        total += n;
                    } while (!pipe.IsMessageComplete);
                    string response = Encoding.UTF8.GetString(buffer, 0, total);
                    return response.StartsWith("OK ", StringComparison.Ordinal) ||
                           response.StartsWith("OK\n", StringComparison.Ordinal) ? response : "";
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Debug.WriteLine($"Tray pipe {name} failed. {ex.Message}"); }
            return "";
        }
    }
}
