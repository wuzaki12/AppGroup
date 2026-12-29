using System.Text.Json;
using AppGroup;

static void Require(bool condition, string message) {
    if (!condition) throw new InvalidOperationException(message);
}

static Task<SettingsHelper.AppSettings> Read() => SettingsHelper.LoadSettingsAsync(applyStartup: false);

string root = AppPaths.BaseDataPath;
string file = Path.Combine(root, "settings.json");
try {
    // First read after a broken update must leave the user's bytes alone.
    File.WriteAllText(file, "{");
    var broken = await Read();
    Require(!broken.EnableTrayMinimize && !broken.EnableRightGravityStrip && !broken.CanSave,
        "Unreadable first load must fail closed.");
    Require(!await SettingsHelper.SaveSettingsAsync(broken) && File.ReadAllText(file) == "{",
        "Do not replace malformed settings.");

    File.Delete(file);
    var fresh = await Read();
    Require(fresh.CanSave && fresh.EnableTrayMinimize && fresh.EnableTrayModernCompat &&
        !fresh.EnableRightGravityStrip && !fresh.SetupCompleted, "First-run defaults");
    string initial = """{"Language":"zh-CN","RunAtStartup":false,"ExtraData":{"name":"深色"}}""";
    File.WriteAllText(file, initial);
    var legacy = await Read();
    Require(legacy.SetupCompleted && !legacy.EnableRightGravityStrip && !legacy.RunAtStartup,
        "Upgrade must preserve existing values.");
    Require(SettingsHelper.ReadSavedLanguage() == "zh-CN", "Language on disk");
    for (int bits = 0; bits < 8; bits++) {
        var before = File.ReadAllText(file);
        var settings = await Read();
        settings.EnableTrayMinimize = (bits & 1) != 0;
        settings.EnableTrayModernCompat = (bits & 2) != 0;
        settings.EnableRightGravityStrip = (bits & 4) != 0;
        Require(await SettingsHelper.SaveSettingsAsync(settings), $"Save {bits}");
        Require(File.ReadAllText(file + ".bak") == before, "Previous settings backup");
        var disk = JsonSerializer.Deserialize<SettingsHelper.AppSettings>(File.ReadAllText(file))!;
        Require(disk.EnableTrayMinimize == settings.EnableTrayMinimize &&
            disk.EnableTrayModernCompat == settings.EnableTrayModernCompat &&
            disk.EnableRightGravityStrip == settings.EnableRightGravityStrip, $"Round trip {bits}");
        Require(disk.Extra!["ExtraData"].GetProperty("name").GetString() == "深色", "Unknown settings");
        settings.EnableRightGravityStrip = !settings.EnableRightGravityStrip;
        Require(SettingsHelper.GetCurrentSettings().EnableRightGravityStrip == disk.EnableRightGravityStrip,
            "No unpublished edits in cache");
    }

    var stale = await Read();
    File.WriteAllText(file, initial);
    Require(!await SettingsHelper.SaveSettingsAsync(stale) && File.ReadAllText(file) == initial,
        "Reject edits made from an outdated page");
    var readers = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(Read)));
    Require(readers.All(s => s.Language == "zh-CN" && !s.RunAtStartup), "Concurrent reads");
    Require(!Directory.EnumerateFiles(root, "*.tmp").Any(), "Temporary files");
    Console.WriteLine("PASS SettingsHelper defaults, 8 toggle combinations, copies, old keys, backup, invalid/stale input and parallel reads");

    string hoverDir = Path.Combine(AppPaths.ExtensionDataPath, "HoverOpen");
    Directory.CreateDirectory(hoverDir);
    string hover = Path.Combine(hoverDir, "settings.json");
    string oldHover = """{"enabled":false,"delayMs":150,"custom":42}""";
    File.WriteAllText(hover, oldHover);
    MigrationHelper.RunStartupMigrations();
    var upgraded = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(hover));
    Require(!upgraded.GetProperty("enabled").GetBoolean() && upgraded.GetProperty("delayMs").GetInt32() == 150 &&
        upgraded.GetProperty("velocityGuard").GetBoolean() && upgraded.GetProperty("custom").GetInt32() == 42,
        "Preserve user choices on migration");
    MigrationHelper.RunStartupMigrations();
    Require(File.ReadAllText(hover + ".bak") == oldHover, "Retain original settings backup on repeated migration");
    Console.WriteLine("PASS migration preserves disabled HoverOpen, custom delay, unknown key and prior file");

    Environment.SetEnvironmentVariable(Loc.EnvVar, null);
    Loc.Init("en");
    var languages = Loc.GetAvailableLanguages();
    Require(languages.Count == 7, "Expected seven packaged languages.");
    foreach (var language in languages) {
        Loc.SetLanguage(language.Tag);
        Require(Loc.CurrentTag == language.Tag && Loc.T("SettingsTabTray.Text") != "SettingsTabTray.Text",
            $"Language failed to load: {language.Tag}");
        Require(!Loc.T("TrayHiddenWindows", 12).Contains("{0}"), "Window count placeholder");
    }
    Console.WriteLine("PASS Loc embedded English and six locale files");
}
finally {
    Directory.Delete(root, recursive: true);
}

namespace AppGroup {
    // The actual reader only sees this disposable data directory. No application process is started.
    internal static class AppPaths {
        public static string ExtensionDataPath => Path.Combine(BaseDataPath, "Extension");
        public static string BaseDataPath { get; } = Directory.CreateTempSubdirectory("ag-settings-").FullName;
    }
}
