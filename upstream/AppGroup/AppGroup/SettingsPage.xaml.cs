using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AppSettings = AppGroup.SettingsHelper.AppSettings;

namespace AppGroup {
    public sealed partial class SettingsPage : Page {
        // Serialize edits AND side effects across page navigation. A second edit starts with the
        // latest file, not a copy of all controls taken before the first edit finished.
        private static readonly SemaphoreSlim ChangeGate = new(1, 1);
        private bool _isLoading = true;

        public SettingsPage() {
            InitializeComponent();
            // Wire once per page, including when the navigation cache unloads and reuses it.
            BindChoice(ThemeComboBox, (s, value) => s.AppTheme = value, s => {
                RequestedTheme = App.ThemeFromSetting(s.AppTheme);
                if (Application.Current is App app) app.ApplyTheme(RequestedTheme);
            });
            BindChoice(PopupThemeComboBox, (s, value) => s.PopupTheme = value,
                s => UpdateAccentBackgroundState(s.PopupTheme));
            BindChoice(LanguageComboBox, (s, value) => s.Language = value, s => {
                Loc.SetLanguage(s.Language);
                RefreshJumpLists();
            });
            BindToggle(AccentBackgroundToggle, (s, value) => s.PopupAccentBackground = value);
            BindToggle(SystemTrayToggle, (s, value) => s.ShowSystemTrayIcon = value, s => {
                // The message window and its pump belong to the WinUI thread.
                if (s.ShowSystemTrayIcon) SystemTrayManager.ShowSystemTray();
                else SystemTrayManager.HideSystemTray();
                return Task.CompletedTask;
            });
            BindToggle(StartupToggle, (s, value) => s.RunAtStartup = value, s => Task.Run(() => {
                if (s.RunAtStartup) SettingsHelper.AddToStartup();
                else SettingsHelper.RemoveFromStartup();
            }), undoOnApplyFailure: true);
            BindToggle(GrayscaleIconToggle, (s, value) => s.UseGrayscaleIcon = value);
            BindToggle(WindowSlideAnimationToggle, (s, value) => s.EnableWindowSlideAnimation = value);
            BindToggle(ContentSlideAnimationToggle, (s, value) => s.EnableContentSlideAnimation = value);
            BindToggle(LaunchAllToggle, (s, value) => s.EnableLaunchAll = value, s => {
                ExtensionManager.NotifyGroupsChanged();
                RefreshJumpLists();
                return Task.CompletedTask;
            });
            BindToggle(TrayMinimizeToggle, (s, value) => s.EnableTrayMinimize = value, ApplyTrayAsync);
            BindToggle(TrayModernCompatToggle, (s, value) => s.EnableTrayModernCompat = value, ApplyTrayAsync);
            BindToggle(RightStripToggle, (s, value) => s.EnableRightGravityStrip = value,
                s => Task.Run(() => RightStripService.SetEnabled(s.EnableRightGravityStrip)), undoOnApplyFailure: true);
            HoverEnabledToggle.Toggled += HoverEnabledToggle_Toggled;
            HoverDelaySlider.ValueChanged += HoverDelaySlider_ValueChanged;
            HoverVelocityToggle.Toggled += HoverVelocityToggle_Toggled;
            CompatListTextBox.TextChanged += (_, _) => CompatListStatusText.Text = "";
            Loaded += SettingsPage_Loaded;
            Unloaded += (_, _) => Loc.LanguageChanged -= OnLanguageChanged;
        }

        private async void SettingsPage_Loaded(object sender, RoutedEventArgs e) {
            Loc.LanguageChanged -= OnLanguageChanged;
            Loc.LanguageChanged += OnLanguageChanged;
            _isLoading = true;
            IsEnabled = false;
            await ChangeGate.WaitAsync();
            try {
                var settings = await SettingsHelper.LoadSettingsAsync();
                PopulateLanguages(settings.Language);
                ThemeComboBox.SelectedIndex = settings.AppTheme switch {
                    "Light" => 0, "Dark" => 1, _ => 2
                };
                PopupThemeComboBox.SelectedIndex = settings.PopupTheme switch {
                    "Light" => 0, "Dark" => 1, "AppMode" => 2, _ => 3
                };
                AccentBackgroundToggle.IsOn = settings.PopupAccentBackground;
                UpdateAccentBackgroundState(settings.PopupTheme);
                RequestedTheme = App.ThemeFromSetting(settings.AppTheme);
                SystemTrayToggle.IsOn = settings.ShowSystemTrayIcon;
                StartupToggle.IsOn = settings.RunAtStartup;
                GrayscaleIconToggle.IsOn = settings.UseGrayscaleIcon;
                WindowSlideAnimationToggle.IsOn = settings.EnableWindowSlideAnimation;
                ContentSlideAnimationToggle.IsOn = settings.EnableContentSlideAnimation;
                LaunchAllToggle.IsOn = settings.EnableLaunchAll;
                TrayMinimizeToggle.IsOn = settings.EnableTrayMinimize;
                TrayModernCompatToggle.IsOn = settings.EnableTrayModernCompat;
                RightStripToggle.IsOn = settings.EnableRightGravityStrip;
                LoadHoverSettings();
                CompatListTextBox.Text = TrayMinimizeService.ReadCompatList();
                if (!settings.CanSave) ShowProblem("SettingsSaveFailed");
                else if (settings.RunAtStartup != SettingsHelper.IsInStartupRegistry())
                    ShowProblem("SettingsApplyFailed");
            }
            catch (Exception ex) {
                Debug.WriteLine($"Error loading settings: {ex.Message}");
                ShowProblem("SettingsSaveFailed");
            }
            finally {
                ChangeGate.Release();
                _isLoading = false;
                IsEnabled = true;
            }
        }

        private static Task ApplyTrayAsync(AppSettings s) => Task.Run(() =>
            TrayMinimizeService.SetFlags(TrayMinimizeService.FlagsFor(s.EnableTrayMinimize, s.EnableTrayModernCompat)));

        private static void RefreshJumpLists() {
            foreach (string file in Directory.EnumerateFiles(AppPaths.BaseDataPath, "jl_*")) File.Delete(file);
            Program.SyncGroupJumpLists();
        }

        private void BindToggle(ToggleSwitch toggle, Action<AppSettings, bool> edit,
            Func<AppSettings, Task>? apply = null, bool undoOnApplyFailure = false) {
            toggle.Toggled += async (_, _) => {
                if (_isLoading) return;
                bool value = toggle.IsOn;
                await CommitChangeAsync(toggle, s => edit(s, value), () => toggle.IsOn = !value,
                    apply, undoOnApplyFailure);
            };
        }

        private void BindChoice(ComboBox box, Action<AppSettings, string> edit, Action<AppSettings> apply) {
            box.SelectionChanged += async (_, e) => {
                if (_isLoading || box.SelectedItem is not ComboBoxItem item || item.Tag is not string value) return;
                object? previous = e.RemovedItems.FirstOrDefault();
                await CommitChangeAsync(box, s => edit(s, value), () => box.SelectedItem = previous, s => {
                    apply(s);
                    return Task.CompletedTask;
                });
            };
        }

        private async Task CommitChangeAsync(Control origin, Action<AppSettings> edit, Action revert,
            Func<AppSettings, Task>? apply, bool undoOnApplyFailure = false) {
            origin.IsEnabled = false;
            await ChangeGate.WaitAsync();
            try {
                var previous = await SettingsHelper.LoadSettingsAsync();
                var next = previous.Snapshot();
                edit(next);
                if (!await SettingsHelper.SaveSettingsAsync(next)) {
                    WithoutEvents(revert);
                    ShowProblem("SettingsSaveFailed");
                    return;
                }
                if (apply == null) return;
                try { await apply(next); }
                catch (Exception ex) {
                    Debug.WriteLine($"Error applying settings: {ex.Message}");
                    if (undoOnApplyFailure) {
                        previous.SourceStamp = next.SourceStamp;
                        if (await SettingsHelper.SaveSettingsAsync(previous)) WithoutEvents(revert);
                    }
                    ShowProblem("SettingsApplyFailed");
                }
            }
            catch (Exception ex) {
                Debug.WriteLine($"Settings write error: {ex.Message}");
                WithoutEvents(revert);
                ShowProblem("SettingsSaveFailed");
            }
            finally {
                ChangeGate.Release();
                origin.IsEnabled = origin != AccentBackgroundToggle ||
                    (PopupThemeComboBox.SelectedItem as ComboBoxItem)?.Tag as string == "WindowsMode";
            }
        }

        private void ShowProblem(string key) {
            SettingsInfoBar.Title = Loc.T(key);
            SettingsInfoBar.IsOpen = true;
            SettingsInfoBar.StartBringIntoView();
        }

        private void WithoutEvents(Action update) {
            bool previous = _isLoading;
            _isLoading = true;
            try { update(); }
            finally { _isLoading = previous; }
        }

        private void SettingsTab_Checked(object sender, RoutedEventArgs e) {
            if (HoverTabPanel == null || TrayTabPanel == null || AppearanceTabPanel == null || DataTabPanel == null) return;
            string tag = (sender as FrameworkElement)?.Tag as string ?? "Hover";
            HoverTabPanel.Visibility = tag == "Hover" ? Visibility.Visible : Visibility.Collapsed;
            TrayTabPanel.Visibility = tag == "Tray" ? Visibility.Visible : Visibility.Collapsed;
            AppearanceTabPanel.Visibility = tag == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
            DataTabPanel.Visibility = tag == "Data" ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void SaveCompatList_Click(object sender, RoutedEventArgs e) {
            string text = CompatListTextBox.Text;
            SaveCompatListButton.IsEnabled = false;
            try {
                await Task.Run(() => TrayMinimizeService.SaveCompatList(text));
                if (CompatListTextBox.Text == text) CompatListStatusText.Text = Loc.T("SettingsCompatListSaved");
            }
            catch (Exception ex) {
                Debug.WriteLine($"Save compatibility list: {ex.Message}");
                CompatListStatusText.Text = Loc.T("SettingsCompatListError");
            }
            finally { SaveCompatListButton.IsEnabled = true; }
        }

        private async void RestoreAllHidden_Click(object sender, RoutedEventArgs e) {
            RestoreButton.IsEnabled = false;
            try {
                if (!await Task.Run(() => TrayMinimizeService.RestoreAll())) ShowProblem("SettingsRestoreFailed");
            }
            catch (Exception ex) {
                Debug.WriteLine($"Restore windows: {ex.Message}");
                ShowProblem("SettingsRestoreFailed");
            }
            finally { RestoreButton.IsEnabled = true; }
        }

        // Item 0 ("Use system language") is declared in XAML; the rest come from Loc, one per Languages/*.json.
        private void PopulateLanguages(string selectedTag) {
            while (LanguageComboBox.Items.Count > 1) LanguageComboBox.Items.RemoveAt(1);
            foreach (var language in Loc.GetAvailableLanguages()) {
                string label = language.IsDraft ? language.Name + " (beta)" : language.Name;
                LanguageComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = language.Tag });
            }
            var match = LanguageComboBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag as string, selectedTag, StringComparison.OrdinalIgnoreCase));
            LanguageComboBox.SelectedItem = match ?? LanguageComboBox.Items[0];
        }

        private void OnLanguageChanged() {
            DispatcherQueue.TryEnqueue(() => WithoutEvents(() => {
                // Re-select to refresh the closed ComboBox label without triggering a second save.
                foreach (var box in new[] { LanguageComboBox, ThemeComboBox, PopupThemeComboBox }) {
                    int index = box.SelectedIndex;
                    box.SelectedIndex = -1;
                    box.SelectedIndex = index;
                }
                SettingsInfoBar.IsOpen = false;
                CompatListStatusText.Text = "";
            }));
        }

        private void LoadHoverSettings() {
            bool available = !ExtensionManager.SafeMode && ExtensionManager.Get("HoverOpen") != null;
            HoverEnabledToggle.IsEnabled = HoverDelaySlider.IsEnabled = HoverVelocityToggle.IsEnabled = available;
            HoverEnabledToggle.IsOn = available && ExtensionManager.IsExtensionEnabled("HoverOpen", false);
            int delay = Math.Clamp(ExtensionManager.GetIntSetting("HoverOpen", "delayMs", 0), 0, 500);
            HoverDelaySlider.Value = delay;
            HoverDelayValueText.Text = $"{delay} ms";
            HoverVelocityToggle.IsOn = ExtensionManager.GetBoolSetting("HoverOpen", "velocityGuard", true);
            if (!available) ShowProblem("SettingsHoverError");
        }

        private void SaveHover(Func<bool> update) {
            if (_isLoading) return;
            try { if (update()) return; }
            catch (Exception ex) { Debug.WriteLine($"Hover settings: {ex.Message}"); }
            WithoutEvents(LoadHoverSettings);
            ShowProblem("SettingsHoverError");
        }

        private void HoverEnabledToggle_Toggled(object sender, RoutedEventArgs e) =>
            SaveHover(() => ExtensionManager.SetEnabled("HoverOpen", HoverEnabledToggle.IsOn));

        private void HoverDelaySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) {
            if (_isLoading) return;
            int ms = Math.Clamp((int)Math.Round(e.NewValue), 0, 500);
            HoverDelayValueText.Text = $"{ms} ms";
            SaveHover(() => ExtensionManager.SetValue("HoverOpen", "delayMs", ms));
        }

        private void HoverVelocityToggle_Toggled(object sender, RoutedEventArgs e) =>
            SaveHover(() => ExtensionManager.SetValue("HoverOpen", "velocityGuard", HoverVelocityToggle.IsOn));

        private void UpdateAccentBackgroundState(string popupTheme) {
            bool isWindowsMode = popupTheme == "WindowsMode";
            AccentBackgroundToggle.IsEnabled = isWindowsMode;
            AccentBackgroundInfoBar.IsOpen = !isWindowsMode;
        }

        private void ClearIconCache_Click(object sender, RoutedEventArgs e) =>
            RunAdvanced(IconCache.Clear, "SettingsClearCacheDone");

        private void RebuildJumpLists_Click(object sender, RoutedEventArgs e) =>
            RunAdvanced(Program.RebuildJumpLists, "SettingsJumpListsDone");

        private void OpenDataFolder_Click(object sender, RoutedEventArgs e) =>
            RunAdvanced(() => Process.Start(new ProcessStartInfo(AppPaths.BaseDataPath) { UseShellExecute = true }), null);

        private void RunAdvanced(Action action, string? doneKey) {
            AdvancedInfoBar.IsOpen = false;
            try {
                action();
                if (doneKey == null) return;
                AdvancedInfoBar.Severity = InfoBarSeverity.Success;
                AdvancedInfoBar.Title = Loc.T(doneKey);
            }
            catch (Exception ex) {
                Debug.WriteLine($"Advanced action failed: {ex.Message}");
                AdvancedInfoBar.Severity = InfoBarSeverity.Error;
                AdvancedInfoBar.Title = ex.Message;
            }
            AdvancedInfoBar.IsOpen = true;
        }

    }
}