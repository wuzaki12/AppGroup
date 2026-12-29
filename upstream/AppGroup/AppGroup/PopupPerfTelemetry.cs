#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace AppGroup {
    // Records UI scheduling, not hardware scan-out. TraceSession is owned by the popup dispatcher.
    // Each process gets a separate file. Group names and paths never go to disk.
    internal static class PopupPerfTelemetry {
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("APPGROUP_PERF_LOG") == "1";
        private static readonly string Session = Guid.NewGuid().ToString("N");
        internal static readonly string CsvPath = Path.Combine(Path.GetTempPath(), $"appgroup_perf_{Session}.csv");
        private static readonly object Gate = new();
        internal static TraceSession? Start(string source, bool fromClick, bool hotSwitch) =>
            Enabled ? new TraceSession(fromClick ? "click" : PopupPolicy.IsHover(source, false) ? "hover" : "other", hotSwitch) : null;

        internal sealed class TraceSession {
            private const string Header = "sequence,source,hot_switch,items,sync_bank_hits,gate_ms,config_ms,lnk_ms,icon_sync_ms,layout_ms,show_ms,total_reveal_ms,budget_expired";
            private static int _next;
            private readonly int _sequence = ++_next;
            private readonly string _source;
            private readonly bool _switch;
            private readonly long _start = Stopwatch.GetTimestamp();
            private long _gate, _config, _lnk, _icons, _layout, _show;
            private int _total, _hits;
            private bool _ready, _written, _expired;

            internal TraceSession(string source, bool hotSwitch) { _source = source; _switch = hotSwitch; }
            public void MarkGate() => _gate = Stopwatch.GetTimestamp();
            public void MarkConfig() => _config = Stopwatch.GetTimestamp();
            public void MarkLnk() => _lnk = Stopwatch.GetTimestamp();
            public void MarkIconSync(int total, int hits) {
                _total = total;
                _hits = hits;
                _icons = Stopwatch.GetTimestamp();
            }
            public void MarkLayout() => _layout = Stopwatch.GetTimestamp();
            public void MarkShow() { _show = Stopwatch.GetTimestamp(); FinishIfReady(); }
            public void MarkContentReady(bool budgetExpired) {
                _expired = budgetExpired;
                _ready = true;
                FinishIfReady();
            }

            private static string Ms(long a, long b) =>
                Stopwatch.GetElapsedTime(a, b).TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture);

            private void FinishIfReady() {
                if (_written || !_ready || _show == 0) return;
                _written = true;
                long end = Stopwatch.GetTimestamp();
                string row = string.Join(",", _sequence, _source, _switch ? 1 : 0, _total, _hits,
                    Ms(_start, _gate), Ms(_gate, _config), Ms(_config, _lnk), Ms(_lnk, _icons),
                    Ms(_icons, _layout), Ms(_layout, _show), Ms(_start, end), _expired ? 1 : 0);
                lock (Gate) {
                    try {
                        bool header = !File.Exists(CsvPath) || new FileInfo(CsvPath).Length == 0;
                        File.AppendAllText(CsvPath, (header ? Header + "\n" : "") + row + "\n", Encoding.UTF8);
                    }
                    catch (Exception ex) { Debug.WriteLine($"Popup timing log: {ex.Message}"); }
                }
            }
        }
    }
}
