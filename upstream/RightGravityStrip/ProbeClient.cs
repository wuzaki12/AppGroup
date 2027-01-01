#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AppGroupRightStrip;

// A hung UIA provider cannot be cancelled by dropping its Task. Keep one reusable
// child, with one outstanding line. Never launch a replacement until it exits.
internal sealed class ProbeClient : IDisposable
{
    private Process? _child;
    private Task<(string? Line, long Ms)>? _reply;
    private bool _retiring;
    private readonly string _executable;
    // Kept separate from the polling time so a late timer tick cannot reject a timely reply.
    internal long CompletionMs => _reply?.Status == TaskStatus.RanToCompletion ? _reply.Result.Ms : -1;
    private readonly Stopwatch _age = new();
    public long ElapsedMs => _age.ElapsedMilliseconds;
    public bool Busy => _reply != null;

    public ProbeClient(string executable) => _executable = executable;

    private bool Retire()
    {
        _retiring = true;
        if (_child != null)
        {
            try
            {
                if (!_child.HasExited)
                {
                    _child.Kill();
                    try { _child.WaitForExit(80); } catch { }
                }
                if (!_child.HasExited) return false;
                if (_reply != null && !_reply.IsCompleted)
                {
                    try { _reply.Wait(40); } catch { }
                    if (!_reply.IsCompleted) return false;
                }
                CloseHandles(_child);
                _child = null;
            }
            catch { return false; }
        }
        if (_reply != null && !_reply.IsCompleted) return false;
        _reply = null;
        _retiring = false;
        return true;
    }

    private static void CloseHandles(Process child)
    {
        // Process.Close on .NET Framework leaves redirected streams to its caller.
        try { child.StandardInput.Dispose(); } catch { }
        try { child.StandardOutput.Dispose(); } catch { }
        child.Dispose();
    }

    public void Abort() => Retire();

    public bool Begin()
    {
        if (_retiring && !Retire()) return false;
        if (Busy) return false;
        _age.Restart();
        try
        {
            if (_child != null && _child.HasExited && !Retire()) return false;
            if (_child == null)
            {
                using var self = Process.GetCurrentProcess();
                var info = new ProcessStartInfo
                {
                    FileName = _executable,
                    Arguments = "--uia-worker " + self.Id.ToString(CultureInfo.InvariantCulture),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true
                };
                info.EnvironmentVariables.Remove("APPGROUP_STRIP_SESSION");
                _child = Process.Start(info) ?? throw new IOException("worker");
            }
            var child = _child;
            _reply = Task.Run<(string? Line, long Ms)>(() =>
            {
                try
                {
                    child.StandardInput.WriteLine("scan");
                    child.StandardInput.Flush();
                    return (child.StandardOutput.ReadLine(), ElapsedMs);
                }
                catch { return (null, ElapsedMs); }
            });
            return true;
        }
        catch { Retire(); return false; }
    }

    // The polling caller never waits for a synchronous UIA or pipe operation.
    public bool Take(out string? line)
    {
        line = null;
        if (_retiring) { Retire(); return false; }
        if (_reply == null) return false;
        // A 1050 ms reply seen on a 1230 ms timer tick still met the deadline.
        long now = ElapsedMs;
        bool ready = _reply.IsCompleted;
        long completed = ready ? CompletionMs : -1;
        long elapsed = completed >= 0 ? completed : now;
        if (elapsed > ScanPolicy.DeadlineMs)
        {
            line = "hide|deadline";
            Retire();
            return true;
        }
        if (!ready) return false;
        line = _reply.Status == TaskStatus.RanToCompletion ? _reply.Result.Line : null;
        _reply = null;
        if (line == null) Retire();
        return true;
    }

    // Parent lifetime is watched independently of the MTA's UIA calls and stdin.
    public static int Serve(int parent, Func<string> scan)
    {
        try
        {
            using var owner = Process.GetProcessById(parent);
            if (owner.HasExited) return 2;
            var watch = new Thread(() =>
            {
                try { owner.WaitForExit(); }
                catch { }
                Environment.Exit(0);
            }) { IsBackground = true };
            watch.Start();
            using var input = new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.ASCII);
            using var output = new StreamWriter(Console.OpenStandardOutput(), System.Text.Encoding.ASCII) { AutoFlush = true };
            while (input.ReadLine() == "scan")
            {
                string line;
                try { line = scan(); } catch { line = "hide|worker-error"; }
                output.WriteLine(line);
            }
            return 0;
        }
        catch { return 1; }
    }

    public void Dispose()
    {
        if (!Retire() && _child != null)
        {
            var child = _child;
            if (_reply == null || _reply.IsCompleted) CloseHandles(child);
            else _ = _reply.ContinueWith(_ => CloseHandles(child), TaskScheduler.Default);
            _child = null;
        }
    }
}
