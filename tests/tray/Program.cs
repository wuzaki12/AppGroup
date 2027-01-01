using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AppGroup;

// No application startup, installed config, standard pipe names, hooks, UIA calls or input.
// These tests run the product's managed code with an anonymous view and a random local pipe.
const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
static void Require(bool ok, string check) {
    if (!ok) throw new InvalidOperationException(check);
}
var service = typeof(TrayMinimizeService);
Require(TrayMinimizeService.FlagsFor(false, false) == 0, "master off");
Require(TrayMinimizeService.FlagsFor(false, true) == 0, "master dominates");
Require(TrayMinimizeService.FlagsFor(true, false) == 0x3f, "classic flags");
Require(TrayMinimizeService.FlagsFor(true, true) == 0x1ff, "modern flags");
var role = typeof(CaptionButtonWatcher).GetMethod("CaptionRole", PrivateStatic)!
    .CreateDelegate<Func<string, int>>();
Require(role("Close tab") == 0 && role("Close document") == 0 && role("Close") == 3, "caption labels");
Require(role("最小化") == 1 && role("還原") == 2 && role("关闭") == 3, "caption localization");

using (var map = MemoryMappedFile.CreateNew(null, 256))
using (var view = map.CreateViewAccessor()) {
    var field = service.GetField("_view", PrivateStatic)!;
    field.SetValue(null, view);
    try {
        var rects = new[] {
            new TrayMinimizeService.CaptionRect(-50, -12, -10, 16),
            new TrayMinimizeService.CaptionRect(-10, -12, 20, 16)
        };
        TrayMinimizeService.PublishCaptionRects((IntPtr)1234, rects, default, 9000);
        Require(view.ReadUInt64(8) == 1234 && view.ReadUInt64(16) == 9000 &&
                view.ReadInt32(24) == 2 && view.ReadUInt32(28) == 2, "cache metadata");
        Require(view.ReadInt32(32) == -50 && view.ReadInt32(60) == 16, "cache coordinates");
        TrayMinimizeService.PublishCaptionRects((IntPtr)1234, rects, default, 1);
        uint beforeTouch = view.ReadUInt32(28);
        TrayMinimizeService.TouchCaptionRects((IntPtr)1234);
        Require(view.ReadUInt64(8) == 1234 && view.ReadInt32(24) == 2 &&
                view.ReadUInt32(28) == beforeTouch + 2 && view.ReadUInt64(16) > 1,
                "heartbeat refresh keeps rects and advances sequence");
        TrayMinimizeService.TouchCaptionRects((IntPtr)9999);
        Require(view.ReadUInt32(28) == beforeTouch + 2, "heartbeat ignores another hwnd");
        TrayMinimizeService.ClearCaptionRects();
        TrayMinimizeService.PublishCaptionRects((IntPtr)4567, rects, new CancellationToken(true));
        Require(view.ReadUInt64(8) == 0 && view.ReadInt32(24) == 0 && view.ReadUInt32(28) == beforeTouch + 4,
                "stopped probe cannot publish after clear");
    }
    finally { field.SetValue(null, null); }
}
Console.WriteLine("PASS caption writer, cancellation, modern flags and labels");

var send = service.GetMethod("SendPipeCommandAsync", PrivateStatic)!
    .CreateDelegate<Func<string, string, int, Task<string>>>();
async Task TestPipe(bool stalled) {
    string name = "AGFreshTest_" + Guid.NewGuid().ToString("N");
    using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
        PipeTransmissionMode.Message, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    using var limit = new CancellationTokenSource(5000);
    var connected = server.WaitForConnectionAsync(limit.Token);
    var result = send(name, "LIST", stalled ? 400 : 3000);
    await connected;
    byte[] buffer = new byte[128];
    int n = await server.ReadAsync(buffer.AsMemory(), limit.Token);
    Require(Encoding.UTF8.GetString(buffer, 0, n) == "LIST", "client request");
    string reply = "OK\n" + new string('中', 42000) + "\n";
    if (!stalled) await server.WriteAsync(Encoding.UTF8.GetBytes(reply).AsMemory(), limit.Token);
    string value = await result.WaitAsync(limit.Token);
    Require(value == (stalled ? "" : reply), stalled ? "deadline" : "large response");
}
await TestPipe(false);
await TestPipe(true);
Console.WriteLine("PASS managed client large UTF-8 message and stalled reply");

namespace AppGroup {
    internal static class AppPaths {
        public static string BaseDataPath => throw new InvalidOperationException("No app data access in this test");
    }
    internal static class Loc {
        public static string T(string key) => key;
    }
}
