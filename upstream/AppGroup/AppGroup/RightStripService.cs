#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AppGroup {
    /// <summary>Serializes this host's helper transitions away from the WinUI and WM_COPYDATA threads.</summary>
    public static class RightStripService {
        private static readonly object Gate = new();
        private static Task _tail = Task.CompletedTask;
        private static IntPtr _popup;
        private static int _epoch;
        private static bool _desiredEnabled;
        private static bool _manualExit;
        private static Timer? _watchdog;
        private static readonly System.Collections.Generic.Queue<long> RestartStamps = new();
        private static long _nextRetryTick;
        // Only queue workers touch these handles. The dispatcher reads just the published PID.
        private static Process? _process;
        private static EventWaitHandle? _stop;
        private static int _helperPid;

        private static string HelperPath => Path.Combine(AppContext.BaseDirectory, "native", "rightstrip", "RightGravityStrip.exe");

        private static void LogHealth(string message) {
            Debug.WriteLine($"RightStripService: {message}");
            try {
                string path = Path.Combine(AppPaths.BaseDataPath, "rightstrip-health.log");
                if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024) File.Move(path, path + ".1", true);
                File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}");
            }
            catch { }
        }

        private static void UpdateWatchdogLocked(bool active) {
            if (active) {
                _watchdog ??= new Timer(_ => WatchdogTick(), null, 3000, 3000);
            }
            else {
                _watchdog?.Dispose();
                _watchdog = null;
            }
        }

        private static void WatchdogTick() {
            lock (Gate) {
                if (!_desiredEnabled || _manualExit || _popup == IntPtr.Zero || !_tail.IsCompleted) return;
                var popup = _popup;
                int epoch = _epoch;
                QueueLocked(() => EnsureHelperAliveCore(popup, epoch));
            }
        }

        private static void EnsureHelperAliveCore(IntPtr popup, int epoch) {
            if (epoch != Volatile.Read(ref _epoch)) return;
            if (_process is { HasExited: false }) {
                lock (Gate) {
                    if (RestartStamps.Count > 0 && Environment.TickCount64 - Volatile.Read(ref _nextRetryTick) >= 60000)
                        RestartStamps.Clear();
                }
                return;
            }
            if (_process != null) {
                int exitCode = -1;
                try { exitCode = _process.ExitCode; } catch { }
                StopCore();
                if (exitCode == 0) {
                    // User explicitly chose Exit from the strip context menu. Respect it for this session.
                    lock (Gate) {
                        if (epoch == _epoch) {
                            _manualExit = true;
                            UpdateWatchdogLocked(false);
                        }
                    }
                    LogHealth("Helper exited cleanly (code 0); auto-restart paused until re-enabled.");
                    return;
                }
                LogHealth($"Helper exited unexpectedly (code {exitCode}).");
            }
            long now = Environment.TickCount64;
            if (now < Volatile.Read(ref _nextRetryTick)) return;
            long resumeAt = 0;
            long backoff;
            lock (Gate) {
                if (epoch != _epoch || !_desiredEnabled || _manualExit) return;
                while (RestartStamps.Count != 0 && now - RestartStamps.Peek() >= 60000) RestartStamps.Dequeue();
                if (RestartStamps.Count >= 4) {
                    resumeAt = RestartStamps.Peek() + 60000;
                    Volatile.Write(ref _nextRetryTick, resumeAt);
                }
                else {
                    RestartStamps.Enqueue(now);
                    backoff = RestartStamps.Count switch { 1 => 2000, 2 => 5000, _ => 15000 };
                    Volatile.Write(ref _nextRetryTick, now + backoff);
                }
            }
            if (resumeAt != 0) {
                LogHealth($"Helper unavailable after four attempts; cooling down {(resumeAt - now) / 1000}s.");
                return;
            }
            StartCore(popup, epoch);
            LogHealth("Helper started via watchdog recovery.");
        }

        // Gate only protects queue insertion and captures. Never wait with it held.
        private static Task QueueLocked(Action operation, bool reportFailure = false) {
            return _tail = _tail.ContinueWith(previous => {
                _ = previous.Exception; // a failed explicit toggle must not poison the queue
                try { operation(); }
                catch (Exception ex) {
                    LogHealth($"{ex.GetType().Name}: {ex.Message}");
                    if (reportFailure) throw;
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        public static void StartIfEnabled(IntPtr popup) {
            lock (Gate) {
                bool changed = _popup != popup;
                _popup = popup;
                int epoch = Interlocked.Increment(ref _epoch);
                Loc.LanguageChanged -= RefreshLanguage;
                Loc.LanguageChanged += RefreshLanguage;
                bool enabled = SettingsHelper.GetCurrentSettings().EnableRightGravityStrip;
                _desiredEnabled = enabled;
                _manualExit = false;
                Volatile.Write(ref _nextRetryTick, 0);
                RestartStamps.Clear();
                UpdateWatchdogLocked(enabled && popup != IntPtr.Zero);
                QueueLocked(() => {
                    if (changed || !enabled) StopCore();
                    if (enabled && epoch == Volatile.Read(ref _epoch)) {
                        try { StartCore(popup, epoch); }
                        catch (OperationCanceledException) { }
                        catch {
                            Volatile.Write(ref _nextRetryTick, Environment.TickCount64 + 2000);
                            throw;
                        }
                    }
                });
            }
        }

        private static void RefreshLanguage() {
            lock (Gate) {
                var popup = _popup;
                int epoch = _epoch;
                bool active = _desiredEnabled && !_manualExit;
                if (popup == IntPtr.Zero || !active) return;
                QueueLocked(() => {
                    if (epoch != Volatile.Read(ref _epoch)) return;
                    StopCore();
                    StartCore(popup, epoch);
                });
            }
        }

        // SettingsPage already calls this on a worker, and reverts a failed toggle.
        public static void SetEnabled(bool enabled) {
            Task applied;
            int epoch;
            lock (Gate) {
                var popup = _popup;
                epoch = Interlocked.Increment(ref _epoch);
                _desiredEnabled = enabled;
                _manualExit = false;
                Volatile.Write(ref _nextRetryTick, 0);
                RestartStamps.Clear();
                UpdateWatchdogLocked(enabled && popup != IntPtr.Zero);
                applied = QueueLocked(() => {
                    if (enabled) StartCore(popup, epoch);
                    else StopCore();
                }, reportFailure: true);
            }
            try { applied.GetAwaiter().GetResult(); }
            catch {
                lock (Gate) {
                    if (epoch == _epoch && enabled) {
                        _desiredEnabled = false;
                        UpdateWatchdogLocked(false);
                    }
                }
                throw;
            }
        }

        private static void StartCore(IntPtr popup, int epoch) {
            if (epoch != Volatile.Read(ref _epoch) || popup == IntPtr.Zero ||
                NativeMethods.GetWindowThreadProcessId(popup, out uint pid) == 0 || pid != (uint)Environment.ProcessId)
                throw new InvalidOperationException("The popup is not ready.");
            if (_process is { HasExited: false } && Volatile.Read(ref _helperPid) == _process.Id) return;
            StopCore();
            if (!File.Exists(HelperPath)) throw new FileNotFoundException("RightGravityStrip.exe", HelperPath);
            if (!File.Exists(HelperPath + ".config")) throw new FileNotFoundException("RightGravityStrip.exe.config", HelperPath + ".config");
            var start = new ProcessStartInfo {
                FileName = HelperPath,
                WorkingDirectory = Path.GetDirectoryName(HelperPath)!,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("--owner");
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(popup.ToInt64().ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(AppPaths.BaseDataPath);
            start.ArgumentList.Add(Loc.T("EditGroupReset.Text"));
            start.ArgumentList.Add(Loc.T("TrayExit"));
            start.ArgumentList.Add(ExtensionManager.SafeMode ? "safe" : "normal");

            string session = Guid.NewGuid().ToString("N");
            start.Environment["APPGROUP_STRIP_SESSION"] = session;
            using var ready = NewSignal(@"Local\AppGroup.RightStrip.Ready." + session);
            _stop = NewSignal(@"Local\AppGroup.RightStrip.Stop." + session);
            try {
                var child = _process = Process.Start(start) ?? throw new InvalidOperationException("RightGravityStrip.exe");
                var watch = Stopwatch.StartNew();
                while (true) {
                    bool signaled = ready.WaitOne(50);
                    if (child.HasExited) throw new InvalidOperationException($"Right strip exited during startup ({child.ExitCode}).");
                    if (epoch != Volatile.Read(ref _epoch)) throw new OperationCanceledException();
                    if (signaled) break;
                    if (watch.ElapsedMilliseconds >= 15000) throw new TimeoutException("Right strip did not acknowledge startup.");
                }
                lock (Gate) {
                    if (epoch != _epoch) throw new OperationCanceledException();
                    Volatile.Write(ref _helperPid, child.Id);
                }
            }
            catch { StopCore(); throw; }
        }

        private static EventWaitHandle NewSignal(string name) {
            var handle = new EventWaitHandle(false, EventResetMode.ManualReset, name, out bool created);
            if (created) return handle;
            handle.Dispose();
            throw new IOException("Right strip signal name is already in use.");
        }

        public static void Stop() {
            lock (Gate) {
                Loc.LanguageChanged -= RefreshLanguage;
                _popup = IntPtr.Zero;
                _desiredEnabled = false;
                _manualExit = false;
                UpdateWatchdogLocked(false);
                Interlocked.Increment(ref _epoch);
                Volatile.Write(ref _helperPid, 0);
                QueueLocked(StopCore); // best effort at shutdown. Owner liveness also ends the helper.
            }
        }

        private static void StopCore() {
            Volatile.Write(ref _helperPid, 0);
            var child = _process;
            if (child != null) {
                if (!child.HasExited) {
                    _stop?.Set();
                    if (!child.WaitForExit(650)) {
                        try { child.Kill(); }
                        catch (InvalidOperationException) when (child.HasExited) { }
                        if (!child.WaitForExit(750)) throw new TimeoutException("Right strip did not exit.");
                    }
                }
                child.Dispose();
                _process = null;
            }
            _stop?.Dispose();
            _stop = null;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr GetPropW(IntPtr hwnd, string key);
        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(NativeMethods.POINT point);
        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);

        // This distinguishes routes, not callers. wParam can be supplied by another same-integrity client.
        internal static bool ClassifySender(IntPtr sender, out bool strip) {
            strip = false;
            if (sender == IntPtr.Zero) return true; // original NativeMethods.SendString
            if (NativeMethods.GetWindowThreadProcessId(sender, out uint pid) == 0) return false;
            bool marked = GetPropW(sender, "AppGroup.RightStrip.v1") == (IntPtr)1;
            bool owned = pid != 0 && pid == (uint)Volatile.Read(ref _helperPid);
            strip = marked && owned;
            return marked == owned;
        }

        internal static bool CursorOverStrip() {
            if (Volatile.Read(ref _helperPid) == 0 || !NativeMethods.GetCursorPos(out var cursor)) return false;
            var hit = WindowFromPoint(cursor);
            if (hit == IntPtr.Zero) return false;
            if (ClassifySender(hit, out bool strip) && strip) return true;
            // A hidden WinForms owner can sit above the marked root in the ownership chain.
            var root = GetAncestor(hit, 2 /* GA_ROOT */);
            if (root != hit && ClassifySender(root, out strip) && strip) return true;
            var owner = GetAncestor(hit, 3 /* GA_ROOTOWNER */);
            return owner != root && ClassifySender(owner, out strip) && strip;
        }

        internal sealed class Request {
            private readonly IntPtr _sender;
            private readonly NativeMethods.POINT _at;
            private readonly bool _click;
            private readonly long _when = Environment.TickCount64;

            internal Request(IntPtr sender, NativeMethods.POINT at, bool click) {
                _sender = sender;
                _at = at;
                _click = click;
            }

            internal static bool Contains(NativeMethods.RECT bounds, NativeMethods.POINT pt) =>
                pt.X >= bounds.left && pt.X < bounds.right && pt.Y >= bounds.top && pt.Y < bounds.bottom;

            internal static bool WithinPill(NativeMethods.POINT cursor, NativeMethods.POINT at, uint dpi) =>
                dpi > 0 && Math.Abs((long)cursor.X - at.X) <= Math.Ceiling(22.0 * dpi / 96) &&
                Math.Abs((long)cursor.Y - at.Y) <= Math.Ceiling(20.0 * dpi / 96);

            internal bool Current() {
                if (Environment.TickCount64 - _when > (_click ? 2000 : 750) ||
                    !ClassifySender(_sender, out bool strip) || !strip || !NativeMethods.IsWindowVisible(_sender) ||
                    !NativeMethods.GetWindowRect(_sender, out var bounds) || !Contains(bounds, _at)) return false;
                var bar = NativeMethods.FindWindow("Shell_TrayWnd", null);
                if (bar == IntPtr.Zero || !NativeMethods.IsWindowVisible(bar) ||
                    !NativeMethods.GetWindowRect(bar, out var tray) || !Contains(tray, _at)) return false;
                // A chooser click intentionally occurs elsewhere. A hover must still own this pill.
                return _click || (NativeMethods.GetCursorPos(out var cursor) && WindowFromPoint(cursor) == _sender &&
                    WithinPill(cursor, _at, NativeMethods.GetDpiForWindow(_sender)) &&
                    GetAsyncKeyState(1) >= 0 && GetAsyncKeyState(2) >= 0 && GetAsyncKeyState(4) >= 0 &&
                    GetAsyncKeyState(0x10) >= 0);
            }

            // Keep the strip route in sync with StripPolicy.CanSend. Legacy callers keep their own rules.
            internal static bool DeviceName(string name)
            {
                string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
                if (stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$") return true;
                return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                    stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789\u00B9\u00B2\u00B3".IndexOf(stem[3]) >= 0;
            }
        }
    }
}
