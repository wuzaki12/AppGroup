// Platform independent. Does not load WinUI or a user's configuration.
using AppGroup;
using System.Globalization;
using System.Text.Json.Nodes;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Diagnostics;

static void Require(bool result, string message) {
    if (!result) throw new InvalidOperationException(message);
}

if (args is ["--published", var path, var version]) {
    // Inspect managed resources without executing the released assembly.
    using var stream = File.OpenRead(Path.Combine(path, "AppGroup.dll"));
    using var pe = new PEReader(stream);
    var md = pe.GetMetadataReader();
    Require(md.GetAssemblyDefinition().Version == Version.Parse(version + ".0"), "Assembly version");
    Require(FileVersionInfo.GetVersionInfo(Path.Combine(path, "AppGroup.exe")).FileVersion == version + ".0", "File version");
    var data = pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
    var expected = new HashSet<string> { "FolderPopup", "GroupHotkeys", "HoverOpen", "NestedGroups",
        "NotificationBadges", "RunningIndicator", "TaskbarSeparator" };
    const string prefix = "AppGroup.Ext.";
    int resources = 0, top = 0;
    foreach (var handle in md.ManifestResources) {
        var resource = md.GetManifestResource(handle);
        string name = md.GetString(resource.Name);
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".zip", StringComparison.Ordinal)) continue;
        string stem = name[prefix.Length..^4];
        Require(stem.EndsWith(".Extension") && expected.Remove(stem[..^10]), "Unexpected resource " + name);
        int offset = checked((int)resource.Offset);
        int length = data.GetReader(offset, 4).ReadInt32();
        var raw = data.GetReader(offset + 4, length).ReadBytes(length);
        using var package = new ZipArchive(new MemoryStream(raw), ZipArchiveMode.Read);
        Require(package.GetEntry(stem + ".dll")?.Length > 0 && package.GetEntry(stem + ".json")?.Length > 0, name);
        foreach (var file in package.Entries.Where(e => e.Name.Length > 0)) {
            using var entry = file.Open();
            entry.CopyTo(Stream.Null);
            string member = file.FullName.Replace('\\', '/');
            if (member.Contains('/')) {
                ++resources;
                Require(member.StartsWith(stem + "/") && !member.Contains(".."), member);
                Require(File.Exists(Path.Combine(path, member)), "Published file missing " + member);
            }
            else {
                ++top;
                Require(!member.EndsWith(".xbf", StringComparison.OrdinalIgnoreCase), "Misplaced XBF");
            }
        }
        Console.WriteLine("PASS embedded " + name);
    }
    Require(expected.Count == 0 && resources == 8 && top == 21, $"Embedded payload {top}+{resources}");
    Console.WriteLine($"PASS {version} assembly, executable, seven extension seeds, {top}+{resources} files");
    return;
}

foreach (var delay in new[] { -1, 0, 10, 29, 30, 31, 40, 500 }) {
    Require(PopupPolicy.SkipSlides("HoverOpen", false, delay) == (delay is >= 0 and <= 30), "hover threshold");
    Require(!PopupPolicy.SkipSlides("HoverOpen", true, delay), "click from extension");
    Require(!PopupPolicy.SkipSlides("pinned", true, delay), "pinned");
    Require(!PopupPolicy.SkipSlides("hotkey", false, delay), "hotkey");
}
Require(PopupPolicy.LeadingItems(0, 4) == 0 && PopupPolicy.LeadingItems(25, 4) == 8 &&
        PopupPolicy.LeadingItems(2, 5) == 2 && PopupPolicy.LeadingItems(4, 0) == 2, "leading rows");
Require(GroupOrder.GridSize("grid_name.ico") == 0 && GroupOrder.GridSize("News_grid3.ico") == 3 &&
        GroupOrder.GridSize("Work_grid.ico") == 2, "icon classification");
Console.WriteLine("PASS hover, click, hotkey, leading rows and grid suffixes");

var sample = JsonNode.Parse("""
{"1":{"groupName":"A","path":{"x":{"args":"--keep","unknown":1},"y":{"icon":"my.png"}},"extra":42},
 "2":{"groupName":"B","path":{"a":{}}}}
""")!.AsObject();
string before = sample.ToJsonString();
Require(!GroupOrder.TryApply(sample, "1", "B", ["y","x"]), "identity");
Require(!GroupOrder.TryApply(sample, "1", "A", ["x","x"]), "duplicate");
Require(!GroupOrder.TryApply(sample, "1", "A", ["x"]), "missing");
Require(!GroupOrder.TryApply(sample, "1", "A", ["x","z"]), "foreign path");
Require(sample.ToJsonString() == before, "refusal changed JSON");
string temp = Directory.CreateTempSubdirectory("agf-order-").FullName;
try {
    string file = Path.Combine(temp, "appgroups.json");
    GroupOrder.WriteSnapshot(file, sample);
    Require(GroupOrder.TryApply(sample, "1", "A", ["y","x"]), "permutation");
    GroupOrder.WriteSnapshot(file, sample);
    Require(JsonNode.Parse(File.ReadAllText(file + ".bak"))!.ToJsonString() == before, "backup");
    var reloaded = JsonNode.Parse(File.ReadAllText(file))!;
    Require(reloaded["1"]!["path"]!.AsObject().First().Key == "y", "order");
    Require(reloaded["1"]!["path"]!["x"]!["unknown"]!.GetValue<int>() == 1, "per-item extension field");
    Require(reloaded["1"]!["extra"]!.GetValue<int>() == 42 && reloaded["2"]!["path"]!["a"] != null, "group fields");
    GroupOrder.WriteSnapshot(file, sample);
    Require(Directory.GetFiles(temp).Length == 2, "leftover temp files");
    Console.WriteLine("PASS reorder, conflicts, backup, unrelated and unknown fields");
}
finally { Directory.Delete(temp, true); }

Environment.SetEnvironmentVariable("APPGROUP_PERF_LOG", "1");
CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
try {
    foreach (bool cold in new[] { false, true }) {
        var session = PopupPerfTelemetry.Start("HoverOpen", false, true)!;
        session.MarkGate(); session.MarkConfig(); session.MarkLnk(); session.MarkIconSync(10, 8);
        if (!cold) session.MarkContentReady(false);
        session.MarkLayout(); session.MarkShow();
        if (cold) session.MarkContentReady(true);
        session.MarkShow();
    }
    string[] rows = File.ReadAllLines(PopupPerfTelemetry.CsvPath);
    Require(rows.Length == 3 && rows.All(line => line.Split(',').Length == 13), "CSV structure");
    Require(rows[1].EndsWith(",0") && rows[2].EndsWith(",1"), "budget status");
    Console.WriteLine("PASS telemetry ordering and invariant decimal separator. Synthetic events only.");
}
finally { File.Delete(PopupPerfTelemetry.CsvPath); }
