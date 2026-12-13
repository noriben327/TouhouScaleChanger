using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using TouhouScaleChanger.Diagnostics;
using TouhouScaleChanger.Models;
using TouhouScaleChanger.Interop;
using TouhouScaleChanger.Services;
using TouhouScaleChanger.Settings;
using Forms = System.Windows.Forms;
using MediaColor = System.Windows.Media.Color;
using WpfMessageBox = System.Windows.MessageBox;
using WpfOpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace TouhouScaleChanger;

public partial class MainWindow : Window
{
    private static readonly System.Windows.Media.Brush WaitingBrush = new SolidColorBrush(MediaColor.FromRgb(242, 184, 75));
    private static readonly System.Windows.Media.Brush ActiveBrush = new SolidColorBrush(MediaColor.FromRgb(55, 190, 125));
    private static readonly System.Windows.Media.Brush PausedBrush = new SolidColorBrush(MediaColor.FromRgb(151, 160, 176));

    private readonly SettingsService _settingsService = new();
    private readonly StartupRegistrationService _startupRegistrationService = new();
    private readonly AppSettings _settings;
    private readonly RuntimeCoordinator _runtime;
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly Forms.ToolStripMenuItem _trayMonitoringItem;
    private readonly System.Drawing.Icon _applicationIcon;
    private Guid? _editingProfileId;
    private bool _reallyClosing;
    private bool _cleanedUp;
    private bool _uiReady;

    public bool ShouldStartMinimizedToTray => _settings.StartMinimizedToTrayOnAutoStart;

    public MainWindow()
    {
        InitializeComponent();
        _settings = _settingsService.Load();
        _runtime = new RuntimeCoordinator(_settings);
        _runtime.StatusChanged += Runtime_OnStatusChanged;

        _trayMonitoringItem = new Forms.ToolStripMenuItem("監視を一時停止");
        _trayMonitoringItem.Click += (_, _) => Dispatcher.Invoke(ToggleMonitoring);
        var trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("TouhouScaleChangerを開く", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        trayMenu.Items.Add(_trayMonitoringItem);
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("終了", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        var associatedIcon = !string.IsNullOrWhiteSpace(Environment.ProcessPath)
            ? System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath)
            : null;
        _applicationIcon = (System.Drawing.Icon)(associatedIcon ?? System.Drawing.SystemIcons.Application).Clone();
        associatedIcon?.Dispose();

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "TouhouScaleChanger - ゲーム起動待機中",
            Icon = _applicationIcon,
            ContextMenuStrip = trayMenu,
            Visible = false
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);

        LimitFpsCheckBox.IsEnabled = NvidiaFrameLimiter.Available;
        if (!NvidiaFrameLimiter.Available)
            LimitFpsCheckBox.ToolTip = "対応するNVIDIA GPUとドライバーが必要です。";
        RefreshProfiles();
        RefreshSizePresets();
        StartWithWindowsCheckBox.IsChecked = _settings.StartWithWindows;
        StartMinimizedToTrayCheckBox.IsChecked = _settings.StartMinimizedToTrayOnAutoStart;
        StartMinimizedToTrayCheckBox.IsEnabled = _settings.StartWithWindows;
        SelectPollingInterval(_settings.PollingIntervalMilliseconds);
        SettingsPathTextBlock.Text = $"設定ファイル: {_settingsService.SettingsPath}";
        _uiReady = true;

        if (_settings.MonitoringEnabled) _runtime.Start(); else UpdateMonitoringUi(false);

        if (_settings.StartWithWindows)
        {
            try { _startupRegistrationService.SetEnabled(true); }
            catch (Exception exception) { AppLog.Error("Windows自動起動の登録を更新できませんでした。", exception); }
        }
    }

    private void RefreshProfiles(Guid? selectId = null)
    {
        foreach (var profile in _settings.GameProfiles)
        {
            var size = _settings.SizePresets.FirstOrDefault(item => item.Id == profile.SizePresetId);
            var sizeText = size is null ? "サイズ未設定" : $"{size.Width}×{size.Height}";
            profile.DisplayDetail = $"{sizeText} · D-pad {(profile.DpadMappingEnabled ? "ON" : "OFF")}";
        }
        ProfileListBox.ItemsSource = null;
        ProfileListBox.ItemsSource = _settings.GameProfiles.OrderBy(item => item.GameName).ToList();
        if (selectId is Guid id)
            ProfileListBox.SelectedItem = _settings.GameProfiles.FirstOrDefault(item => item.Id == id);
    }

    private void RefreshSizePresets(Guid? selectId = null)
    {
        var ordered = _settings.SizePresets.OrderBy(item => AspectOrder(item.AspectGroup))
            .ThenBy(item => item.Width).ThenBy(item => item.Height).ToList();
        SizePresetListView.ItemsSource = null;
        SizePresetListView.ItemsSource = ordered;
        ProfileSizeComboBox.ItemsSource = null;
        ProfileSizeComboBox.ItemsSource = ordered;
        if (selectId is Guid id)
            ProfileSizeComboBox.SelectedItem = ordered.FirstOrDefault(item => item.Id == id);
        else if (ProfileSizeComboBox.SelectedIndex < 0)
            ProfileSizeComboBox.SelectedItem = ordered.FirstOrDefault(item => item.Width == 1600 && item.Height == 1200);
    }

    private static int AspectOrder(string group) => group switch { "4:3" => 0, "16:9" => 1, _ => 2 };

    private void ProfileListBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfileListBox.SelectedItem is not GameProfile profile) return;
        _editingProfileId = profile.Id;
        GameNameTextBox.Text = profile.GameName;
        ExecutablePathTextBox.Text = profile.ExecutablePath;
        ProfileSizeComboBox.SelectedItem = _settings.SizePresets.FirstOrDefault(item => item.Id == profile.SizePresetId);
        DpadMappingCheckBox.IsChecked = profile.DpadMappingEnabled;
        ProfileEnabledCheckBox.IsChecked = profile.IsEnabled;
        LimitFpsCheckBox.IsChecked = profile.MaxFps.HasValue && NvidiaFrameLimiter.Available;
        MaxFpsTextBox.Text = (profile.MaxFps ?? 60).ToString();
    }

    private void NewProfileButton_OnClick(object sender, RoutedEventArgs e)
    {
        ProfileListBox.SelectedItem = null;
        _editingProfileId = null;
        GameNameTextBox.Clear();
        ExecutablePathTextBox.Clear();
        DpadMappingCheckBox.IsChecked = true;
        ProfileEnabledCheckBox.IsChecked = true;
        LimitFpsCheckBox.IsChecked = false;
        MaxFpsTextBox.Text = "60";
        ProfileSizeComboBox.SelectedItem = _settings.SizePresets.FirstOrDefault(item => item.Width == 1600 && item.Height == 1200);
        GameNameTextBox.Focus();
    }

    private void BrowseExecutableButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new WpfOpenFileDialog { Title = "ゲーム実行ファイルを選択", Filter = "実行ファイル (*.exe)|*.exe" };
        if (dialog.ShowDialog(this) != true) return;
        ExecutablePathTextBox.Text = dialog.FileName;
        if (string.IsNullOrWhiteSpace(GameNameTextBox.Text))
        {
            var description = FileVersionInfo.GetVersionInfo(dialog.FileName).FileDescription;
            GameNameTextBox.Text = string.IsNullOrWhiteSpace(description)
                ? Path.GetFileNameWithoutExtension(dialog.FileName)
                : description;
        }
    }

    private void PickRunningWindowButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new WindowPickerDialog { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedWindow is not RunningWindowInfo selected) return;

        ExecutablePathTextBox.Text = selected.ExecutablePath;
        var description = TryGetFileDescription(selected.ExecutablePath);
        GameNameTextBox.Text = !string.IsNullOrWhiteSpace(description)
            ? description
            : !string.IsNullOrWhiteSpace(selected.WindowTitle)
                ? selected.WindowTitle
                : selected.ProcessName;
        FooterStatusText.Text = $"{selected.WindowTitle} を選択しました";
    }

    private static string? TryGetFileDescription(string executablePath)
    {
        try { return FileVersionInfo.GetVersionInfo(executablePath).FileDescription; }
        catch (Exception exception) when (exception is FileNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void SaveProfileButton_OnClick(object sender, RoutedEventArgs e)
    {
        var gameName = GameNameTextBox.Text.Trim();
        var executablePath = ExecutablePathTextBox.Text.Trim();
        if (gameName.Length == 0 || executablePath.Length == 0 || !File.Exists(executablePath))
        {
            WpfMessageBox.Show(this, "ゲーム名と、有効なゲーム実行ファイルを指定してください。", "TouhouScaleChanger");
            return;
        }
        if (ProfileSizeComboBox.SelectedItem is not SizePreset sizePreset)
        {
            WpfMessageBox.Show(this, "拡大サイズを選択してください。", "TouhouScaleChanger");
            return;
        }

        var processName = Path.GetFileNameWithoutExtension(executablePath);
        var duplicate = _settings.GameProfiles.FirstOrDefault(item => item.Id != _editingProfileId &&
            string.Equals(item.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null)
        {
            WpfMessageBox.Show(this, $"{processName}.exe は「{duplicate.GameName}」ですでに登録されています。", "TouhouScaleChanger");
            return;
        }

        var previous = _settings.GameProfiles.FirstOrDefault(item => item.Id == _editingProfileId);
        var profile = new GameProfile { Id = previous?.Id ?? Guid.NewGuid() };
        profile.GameName = gameName;
        profile.ExecutablePath = executablePath;
        profile.ProcessName = processName;
        profile.SizePresetId = sizePreset.Id;
        profile.DpadMappingEnabled = DpadMappingCheckBox.IsChecked == true;
        profile.IsEnabled = ProfileEnabledCheckBox.IsChecked == true;
        if (LimitFpsCheckBox.IsChecked == true)
        {
            if (!uint.TryParse(MaxFpsTextBox.Text, out var fps) || fps is < 20 or > 1000)
            {
                WpfMessageBox.Show(this, "最大FPSは20～1000の整数で指定してください。", "TouhouScaleChanger");
                MaxFpsTextBox.Focus();
                return;
            }
            profile.MaxFps = fps;
        }
        if (!TrySaveProfile(previous, profile)) return;
        _editingProfileId = profile.Id;
        RefreshProfiles(profile.Id);
        _runtime.ReloadProfiles();
        FooterStatusText.Text = $"{profile.GameName} を保存しました" +
            (profile.MaxFps != previous?.MaxFps || previous?.LegacyVSync == true ? "（ゲームを再起動してください）" : "");
    }

    private bool TrySaveProfile(GameProfile? previous, GameProfile? next)
    {
        var original = _settings.GameProfiles;
        try
        {
            var sameExe = string.Equals(previous?.ProcessName, next?.ProcessName, StringComparison.OrdinalIgnoreCase);
            var hasOverride = previous?.MaxFps != null || previous?.LegacyVSync == true;
            var keepBackup = !NvidiaFrameLimiter.Available && sameExe && hasOverride;
            using var driver = !keepBackup && (hasOverride || next?.MaxFps != null)
                ? new NvidiaFrameLimiter() : null;
            if (keepBackup)
            {
                next!.MaxFps = previous!.MaxFps;
                next.PreviousFrameLimit = previous.PreviousFrameLimit;
                next.LegacyVSync = previous.LegacyVSync;
                next.PreviousVSync = previous.PreviousVSync;
            }
            else if (driver != null)
            {
                if (previous?.LegacyVSync == true && previous.PreviousVSync != null)
                    driver.RestoreLegacyVSync(previous.ExecutablePath, previous.PreviousVSync);
                if (previous?.MaxFps != null && (!sameExe || next?.MaxFps == null))
                    driver.SetLimit(previous.ExecutablePath, null, previous.MaxFps, previous.PreviousFrameLimit);
                if (next?.MaxFps != null)
                    next.PreviousFrameLimit = driver.SetLimit(next.ExecutablePath, next.MaxFps,
                        sameExe ? previous?.MaxFps : null, sameExe ? previous?.PreviousFrameLimit : null);
            }

            var updated = new List<GameProfile>(original);
            if (previous != null) updated.Remove(previous);
            if (next != null) updated.Add(next);
            _settings.GameProfiles = updated;
            _settingsService.Save(_settings);
            try { driver?.Commit(); }
            catch
            {
                _settings.GameProfiles = original;
                _settingsService.Save(_settings);
                throw;
            }
            return true;
        }
        catch (Exception error)
        {
            _settings.GameProfiles = original;
            AppLog.Error("プロファイルの保存に失敗しました。", error);
            WpfMessageBox.Show(this, error.Message, "TouhouScaleChanger", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void DeleteProfileButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (ProfileListBox.SelectedItem is not GameProfile profile) return;
        if (WpfMessageBox.Show(this, $"「{profile.GameName}」を削除しますか？", "TouhouScaleChanger",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!TrySaveProfile(profile, null)) return;
        NewProfileButton_OnClick(sender, e);
        RefreshProfiles();
        _runtime.ReloadProfiles();
    }

    private void AddSizePresetButton_OnClick(object sender, RoutedEventArgs e)
    {
        var name = PresetNameTextBox.Text.Trim();
        if (!int.TryParse(PresetWidthTextBox.Text, out var width) || !int.TryParse(PresetHeightTextBox.Text, out var height) ||
            width is < 100 or > 16384 || height is < 100 or > 16384)
        {
            WpfMessageBox.Show(this, "幅と高さは100～16384の整数で指定してください。", "TouhouScaleChanger");
            return;
        }
        if (_settings.SizePresets.Any(item => item.Width == width && item.Height == height))
        {
            WpfMessageBox.Show(this, "同じサイズのプリセットがすでにあります。", "TouhouScaleChanger");
            return;
        }
        var aspect = (PresetAspectComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "その他";
        var preset = new SizePreset
        {
            Name = name.Length == 0 ? $"{aspect} / {width}×{height}" : name,
            Width = width,
            Height = height,
            AspectGroup = aspect,
            IsBuiltIn = false
        };
        _settings.SizePresets.Add(preset);
        SaveSettings();
        RefreshSizePresets(preset.Id);
        PresetNameTextBox.Clear();
        PresetWidthTextBox.Clear();
        PresetHeightTextBox.Clear();
    }

    private void DeleteSizePresetButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (SizePresetListView.SelectedItem is not SizePreset preset) return;
        if (preset.IsBuiltIn)
        {
            WpfMessageBox.Show(this, "標準プリセットは削除できません。", "TouhouScaleChanger");
            return;
        }
        if (_settings.GameProfiles.Any(item => item.SizePresetId == preset.Id))
        {
            WpfMessageBox.Show(this, "このサイズを使用しているゲームプロファイルがあります。先にプロファイルを変更してください。", "TouhouScaleChanger");
            return;
        }
        _settings.SizePresets.Remove(preset);
        SaveSettings();
        RefreshSizePresets();
    }

    private void MonitoringButton_OnClick(object sender, RoutedEventArgs e) => ToggleMonitoring();

    private void StayInTrayButton_OnClick(object sender, RoutedEventArgs e) => StayInTray();

    private void ToggleMonitoring()
    {
        if (_runtime.IsMonitoring) _runtime.Stop(); else _runtime.Start();
        _settings.MonitoringEnabled = _runtime.IsMonitoring;
        SaveSettings();
        UpdateMonitoringUi(_runtime.IsMonitoring);
    }

    private void PollingIntervalComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || PollingIntervalComboBox.SelectedItem is not ComboBoxItem item ||
            !int.TryParse(item.Tag?.ToString(), out var interval)) return;
        _settings.PollingIntervalMilliseconds = interval;
        _runtime.SetPollingInterval(interval);
        SaveSettings();
    }

    private void StartWithWindowsCheckBox_OnClick(object sender, RoutedEventArgs e)
    {
        var requested = StartWithWindowsCheckBox.IsChecked == true;
        try
        {
            _startupRegistrationService.SetEnabled(requested);
            _settings.StartWithWindows = requested;
            StartMinimizedToTrayCheckBox.IsEnabled = requested;
            SaveSettings();
            FooterStatusText.Text = requested
                ? "Windowsへのサインイン時に自動起動します"
                : "Windows自動起動を解除しました";
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
        {
            StartWithWindowsCheckBox.IsChecked = _settings.StartWithWindows;
            StartMinimizedToTrayCheckBox.IsEnabled = _settings.StartWithWindows;
            WpfMessageBox.Show(this, $"Windows自動起動の設定を変更できませんでした。\n{exception.Message}", "TouhouScaleChanger");
        }
    }

    private void StartMinimizedToTrayCheckBox_OnClick(object sender, RoutedEventArgs e)
    {
        _settings.StartMinimizedToTrayOnAutoStart = StartMinimizedToTrayCheckBox.IsChecked == true;
        SaveSettings();
    }

    private void SelectPollingInterval(int interval)
    {
        foreach (var item in PollingIntervalComboBox.Items.OfType<ComboBoxItem>())
            if (item.Tag?.ToString() == interval.ToString()) { PollingIntervalComboBox.SelectedItem = item; return; }
        PollingIntervalComboBox.SelectedIndex = 1;
    }

    private void Runtime_OnStatusChanged(object? sender, RuntimeStatusChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            HeaderStatusText.Text = e.ActiveGameCount > 0 ? $"ゲーム実行中 ({e.ActiveGameCount})" : e.Monitoring ? "ゲーム起動待機中" : "監視停止中";
            FooterStatusText.Text = e.Message;
            StatusIndicator.Fill = e.ActiveGameCount > 0 ? ActiveBrush : e.Monitoring ? WaitingBrush : PausedBrush;
            _trayIcon.Text = e.ActiveGameCount > 0 ? "TouhouScaleChanger - ゲームへ適用中" : e.Monitoring ? "TouhouScaleChanger - ゲーム起動待機中" : "TouhouScaleChanger - 監視停止中";
            UpdateMonitoringUi(e.Monitoring);
        });
    }

    private void UpdateMonitoringUi(bool monitoring)
    {
        MonitoringButton.Content = monitoring ? "監視を一時停止" : "監視を再開";
        _trayMonitoringItem.Text = monitoring ? "監視を一時停止" : "監視を再開";
        if (!monitoring)
        {
            HeaderStatusText.Text = "監視停止中";
            StatusIndicator.Fill = PausedBrush;
        }
    }

    private void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (_reallyClosing) return;
        _reallyClosing = true;
        CleanupApplication();
        // ShutdownMode is OnExplicitShutdown, so closing the window does NOT end the app on
        // its own. Without this call the process would linger headless (no window, no tray
        // icon) holding the single-instance mutex — the "already running" zombie. Shut down
        // explicitly so the X button fully exits.
        System.Windows.Application.Current.Shutdown();
    }

    public void StartInTray() => StayInTray(showBalloonTip: false);

    private void StayInTray(bool showBalloonTip = true)
    {
        _trayIcon.Visible = true;
        Hide();
        if (showBalloonTip)
        {
            _trayIcon.ShowBalloonTip(1500, "TouhouScaleChanger",
                "タスクトレイでゲームの起動を監視しています。終了するにはトレイメニューの「終了」を選んでください。",
                Forms.ToolTipIcon.Info);
        }
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApplication()
    {
        _reallyClosing = true;
        CleanupApplication();
        Close();
        System.Windows.Application.Current.Shutdown();
    }

    /// <summary>
    /// Invoked by the global fatal-exception handler (possibly from a non-UI thread) to
    /// tear down the tray icon and background runtime before the process exits.
    /// </summary>
    public void ForceCleanup() => CleanupApplication();

    private void CleanupApplication()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        SaveSettings();
        _runtime.StatusChanged -= Runtime_OnStatusChanged;
        _runtime.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _applicationIcon.Dispose();
    }

    private void SaveSettings()
    {
        try { _settingsService.Save(_settings); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WpfMessageBox.Show(this, $"設定を保存できませんでした。\n{exception.Message}", "TouhouScaleChanger");
        }
    }
}
