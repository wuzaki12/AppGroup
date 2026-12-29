#!/usr/bin/env python3
"""Structural checks on production XAML, C# and language files. No WinUI process or input."""
from collections import Counter
from pathlib import Path
import json
import re
import xml.etree.ElementTree as ET

app = Path(__file__).resolve().parents[2] / "upstream" / "AppGroup" / "AppGroup"
def read(name):
    return (app / name).read_text(encoding="utf-8-sig")

def unique(pairs):
    result = dict(pairs)
    assert len(result) == len(pairs), "duplicate translation key"
    return result

def short(node):
    return node.tag.split("}")[-1]

def name(node):
    return node.get("{http://schemas.microsoft.com/winfx/2006/xaml}Name")

def placeholders(value):
    return Counter(re.findall(r"\{\d+[^{}]*\}", value))

xaml = ET.parse(app / "SettingsPage.xaml")
page = read("SettingsPage.xaml.cs")
startup = read("App.xaml.cs")
helper = read("SettingsHelper.cs")
extension = read("ExtensionManager.cs")
nodes = list(xaml.iter())
named = [name(n) for n in nodes if name(n)]
assert len(set(named)) == len(named)
required = set()
properties = {"TextBlock": "Text", "Button": "Content", "ComboBoxItem": "Content", "HyperlinkButton": "Content"}
for node in nodes:
    uid = node.get("{using:AppGroup}Loc.Uid")
    if uid:
        required.add(uid + "." + properties[short(node)])
    if short(node) in {"ToggleSwitch", "Slider", "ComboBox", "TextBox"}:
        label = node.get("AutomationProperties.LabeledBy", "")
        assert label == "{Binding ElementName=" + name(node) + "Label}" and name(node) + "Label" in named, name(node)
    for event in ("Click", "Checked", "Toggled", "SelectionChanged"):
        if handler := node.get(event):
            assert re.search(r"\bvoid\s+" + handler + r"\(", page), handler
            assert not re.search(r"\b" + event + r"\s*\+=\s*" + handler, page), "double binding"
assert "SettingsTabHover.Text" in required and "SettingsCompatListSave.Content" in required
runtime = set(re.findall(r'(?:ShowProblem|Loc\.T)\("(Settings\w+)"', page))
runtime.update(("SettingsClearCacheDone", "SettingsJumpListsDone"))
for filename in ("TrayMinimizeService.cs", "SystemTrayManager.cs", "RightStripService.cs"):
    runtime.update(re.findall(r'Loc\.T\("([A-Za-z0-9.]+)"', read(filename)))
assert {"TrayRestoreAll", "TrayHiddenWindows", "TrayHiddenUntitled"} <= runtime
languages = {p.stem: json.loads(p.read_text(encoding="utf-8-sig"), object_pairs_hook=unique)
             for p in (app / "Languages").glob("*.json")}
assert set(languages) == {"de", "en", "es", "fr", "pt-BR", "zh-CN", "zh-TW"}
english = languages["en"]
for tag, data in languages.items():
    assert data["_meta"]["tag"] == tag and data.keys() == english.keys(), tag
    assert not ((runtime | required) - data.keys()), (tag, (runtime | required) - data.keys())
    for key, value in data.items():
        if key != "_meta":
            assert value.strip() and placeholders(value) == placeholders(english[key]), (tag, key)
    for key in (k for k in required | runtime if k.startswith(("SettingsTab", "SettingsTray", "SettingsRightStrip",
                                                              "SettingsCompat", "SettingsHoverFast", "SettingsRestore"))):
        assert tag == "en" or data[key] != english[key], (tag, key, "English fallback")
print(f"PASS {len(required)} distinct XAML property keys, {len(runtime)} runtime keys, {len(languages)} locales, "
      f"{len(english)-1} messages each, placeholders and event bindings")

tags = {n.get("Tag") for n in nodes if short(n) == "RadioButton"}
assert tags == {"Hover", "Tray", "Appearance", "Data"}
for tab in tags:
    assert tab + "TabPanel" in named and f'{tab}TabPanel.Visibility = tag == "{tab}"' in page
assert any(short(n) == "FlowPanel" for n in nodes)
assert len([n for n in nodes if short(n) == "ScrollViewer"]) == 1
assert all(n.get("MinWidth") is None for n in nodes if short(n) == "ColumnDefinition")
print("PASS four panels, wrapping navigation, shared vertical scrolling, flexible text columns and labeled inputs")

fields = {"SystemTrayToggle": "ShowSystemTrayIcon", "StartupToggle": "RunAtStartup",
          "GrayscaleIconToggle": "UseGrayscaleIcon", "WindowSlideAnimationToggle": "EnableWindowSlideAnimation",
          "ContentSlideAnimationToggle": "EnableContentSlideAnimation", "LaunchAllToggle": "EnableLaunchAll",
          "TrayMinimizeToggle": "EnableTrayMinimize", "TrayModernCompatToggle": "EnableTrayModernCompat",
          "RightStripToggle": "EnableRightGravityStrip", "AccentBackgroundToggle": "PopupAccentBackground"}
for toggle, field in fields.items():
    assert toggle in named and page.count(f"BindToggle({toggle}, (s, value) => s.{field} = value") == 1, toggle
    assert f"{toggle}.IsOn = settings.{field};" in page and f"public bool {field}" in helper, toggle
for control, field in [("ThemeComboBox", "AppTheme"), ("PopupThemeComboBox", "PopupTheme"),
                       ("LanguageComboBox", "Language")]:
    assert page.count(f"BindChoice({control}, (s, value) => s.{field} = value") == 1, control
    assert f"settings.{field}" in page
for key, value in (("EnableTrayMinimize", "true"), ("EnableTrayModernCompat", "true"), ("EnableRightGravityStrip", "false")):
    assert f"public bool {key} {{ get; set; }} = {value};" in helper
assert "TrayMinimizeService.FlagsFor(s.EnableTrayMinimize, s.EnableTrayModernCompat)" in page
assert "RightStripService.SetEnabled(s.EnableRightGravityStrip)" in page
assert page.index("await SettingsHelper.SaveSettingsAsync(next)") < page.index("await apply(next)")
launch = startup.split("void OnLaunched(", 1)[1].split("private async Task ApplySavedThemeAsync", 1)[0]
assert launch.index("await SettingsHelper.LoadSettingsAsync()") < launch.index("CreateAllWindows(withMainWindow: false)") < launch.index("CreateAllWindows();")
create = startup.split("private void CreateAllWindows(", 1)[1].split("private MainWindow", 1)[0]
assert create.index("SettingsHelper.GetCurrentSettings()") < create.index("TrayMinimizeService.Start(")
assert "FlagsFor(traySettings.EnableTrayMinimize, traySettings.EnableTrayModernCompat)" in create
assert "RightStripService.StartIfEnabled(" in create and "GetCurrentSettings().EnableRightGravityStrip" in read("RightStripService.cs")
assert "[JsonExtensionData]" in helper and "File.Replace(" in helper and "pending.SourceStamp != GetFileStamp()" in helper
assert 'if (!WriteBool(e.SettingsFile, "enabled", value)) return false;' in extension
assert "if (!WriteSetting(e.SettingsFile, key, node)) return false;" in extension
hover = json.loads(read("../HoverOpen.Extension/HoverOpen.Extension.json"))
delay = next(d for d in hover["settings"] if d["key"] == "delayMs")
slider = next(n for n in nodes if name(n) == "HoverDelaySlider")
for prop, key in (("Minimum", "min"), ("Maximum", "max"), ("StepFrequency", "step"), ("Value", "default")):
    assert int(slider.get(prop)) == delay[key]
assert all(f'"HoverOpen", "{k}"' in page for k in ("velocityGuard", "delayMs"))
print("PASS source wiring for 10 switches, 3 choices, HoverOpen settings, save-before-apply and both startup paths")
migration = read("MigrationHelper.cs")
assert "PostMessage" not in migration and "Directory.Delete" not in migration
assert "backup: true" in migration and 'if (!node.ContainsKey("delayMs"))' in migration
for ext in ("ExtensionSettingsPage", "ExtensionsPage"):
    assert "ExtensionWriteWarning" in read(ext + ".xaml.cs")
    ET.parse(app / (ext + ".xaml"))
print("PASS additive migration and extension error wiring")
print("Scope: structural checks only. Run SettingsProbe.csproj for persistence and Loc. WinUI/DPI and sidecar runtime require Windows.")
