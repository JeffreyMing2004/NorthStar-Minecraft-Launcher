using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.Core;

namespace NorthStar.WinUI.Views;

public sealed partial class SettingsPage : Page
{
    private bool _loading = true;
    public SettingsPage()
    {
        InitializeComponent();
        var settings = App.Workspace.Settings;
        ThemePicker.SelectedIndex = settings.Theme switch { "Dark" => 0, "Light" => 1, _ => 2 };
        ReducedMotion.IsOn = settings.ReducedMotion;
        AutoJava.IsOn = settings.AutoJava; AutoMemory.IsOn = settings.AutoMemory;
        JavaPath.Text = settings.JavaPath; JavaPath.IsEnabled = !settings.AutoJava;
        MemorySlider.Value = Math.Clamp(settings.MemoryGiB, 1, 32); MemorySlider.IsEnabled = !settings.AutoMemory;
        GameDirectory.Text = settings.GameDirectory;
        RefreshDirectories();
        DownloadSource.SelectedIndex = Math.Clamp(settings.SourceIndex, 0, 2);
        CustomSource.Text = settings.CustomSource;
        ThreadsSlider.Value = Math.Clamp(settings.DownloadThreads, 1, 16);
        AutomaticBackup.IsOn = settings.AutomaticBackup;
        LittleSkinSkins.IsOn = settings.LittleSkinSkins;
        DefaultIsolation.SelectedIndex = settings.DefaultIsolation == "shared" ? 1 : 0;
        GlobalLaunch.Load(settings.Launch);
        BackupDirectory.Text = settings.BackupDirectory;
        BackupKeepCount.Value = settings.BackupPolicy.KeepCount; BackupMaxMiB.Value = settings.BackupPolicy.MaxMiB;
        BannerStyle.SelectedIndex = settings.Appearance.BannerStyle switch { "Image" => 1, "Solid" => 2, _ => 0 };
        BannerImage.Text = settings.Appearance.ImagePath; BannerColor.Text = settings.Appearance.Color;
        UseAccent.IsOn = settings.Appearance.UseAccent; AccentColor.Text = settings.Appearance.Accent;
        HideMultiplayer.IsOn = settings.HideMultiplayer;
        _loading = false;
    }
    private void ThemeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_loading && ThemePicker.SelectedItem is ComboBoxItem { Tag: string theme })
        {
            App.Workspace.Settings.Theme = theme;
            App.MainWindow.ApplyTheme(theme);
        }
    }
    private void AutoJavaChanged(object sender, RoutedEventArgs args) { if (JavaPath is not null) JavaPath.IsEnabled = !AutoJava.IsOn; }
    private void AutoMemoryChanged(object sender, RoutedEventArgs args) { if (MemorySlider is not null) MemorySlider.IsEnabled = !AutoMemory.IsOn; }
    private void RefreshDirectories()
    {
        KnownDirectories.ItemsSource = GameDirectories.List(App.Workspace.Settings);
        KnownDirectories.SelectedItem = ((IReadOnlyList<string>)KnownDirectories.ItemsSource).FirstOrDefault(path => GameDirectories.Same(path, App.Workspace.Settings.GameDirectory));
        GameDirectory.Text = App.Workspace.Settings.GameDirectory;
    }
    private void KnownDirectoryChanged(object sender, SelectionChangedEventArgs args)
    {
        if (GameDirectory is not null && KnownDirectories.SelectedItem is string path) GameDirectory.Text = path;
    }
    internal void SwitchDirectory(string path)
    {
        App.Workspace.SwitchGameDirectory(path);
        RefreshDirectories();
    }
    private async void SwitchDirectoryClicked(object sender, RoutedEventArgs args)
    {
        try { SwitchDirectory(GameDirectory.Text); SaveNotice.Title = "游戏目录已切换"; SaveNotice.Message = App.Workspace.Settings.GameDirectory; SaveNotice.IsOpen = true; }
        catch (Exception error) { await Ui.ExplainAsync("切换失败", error.Message); }
    }
    private async void ForgetDirectoryClicked(object sender, RoutedEventArgs args)
    {
        if (KnownDirectories.SelectedItem is not string path) return;
        try { ForgetDirectory(path); }
        catch (Exception error) { await Ui.ExplainAsync("无法从列表移除", error.Message); }
    }
    internal void ForgetDirectory(string path) { App.Workspace.EnsureDirectoryCanChange(); App.Workspace.Core.ForgetGameDirectory(path); RefreshDirectories(); }
    private async void SaveSettings(object sender, RoutedEventArgs args) => await SaveSettingsAsync();
    internal async Task SaveSettingsAsync()
    {
        var settings = App.Workspace.Settings;
        if (App.Workspace.Tasks.Any(t => t.IsRunning)) { await Ui.ExplainAsync("请等待任务结束", "任务运行时不能更改游戏目录或下载配置。"); return; }
        LaunchOptions launch; BackupPolicy policy; AppearanceSettings appearance;
        try
        {
            launch = GlobalLaunch.Read();
            appearance = new AppearanceSettings { BannerStyle = BannerStyle.SelectedIndex switch { 1 => "Image", 2 => "Solid", _ => "Builtin" }, ImagePath = BannerImage.Text.Trim(), Color = BannerColor.Text.Trim(), Accent = AccentColor.Text.Trim(), UseAccent = UseAccent.IsOn };
            appearance.Validate();
            if (!double.IsFinite(BackupKeepCount.Value) || !double.IsFinite(BackupMaxMiB.Value) || BackupKeepCount.Value != Math.Truncate(BackupKeepCount.Value) || BackupMaxMiB.Value != Math.Truncate(BackupMaxMiB.Value)) throw new ArgumentException("备份份数和容量必须为整数。");
            policy = new BackupPolicy { KeepCount = (int)BackupKeepCount.Value, MaxMiB = (long)BackupMaxMiB.Value }; policy.Validate();
            if (BackupDirectory.Text.Trim().Length > 0) { if (!Path.IsPathFullyQualified(BackupDirectory.Text.Trim())) throw new ArgumentException("备份目录必须为绝对路径。"); Storage.Child(BackupDirectory.Text.Trim(), "backup-path-check"); }
        }
        catch (Exception error) { await Ui.ExplainAsync("启动或备份设置无效", error.Message); return; }
        if (DownloadSource.SelectedIndex == 2)
        {
            try { NorthStar.Core.Downloader.WebUri(CustomSource.Text.Trim()); }
            catch (Exception error) { await Ui.ExplainAsync("镜像地址无效", error.Message); return; }
        }
        try
        {
            var directory = GameDirectories.Normalize(GameDirectory.Text);
            if (!GameDirectories.Same(directory, settings.GameDirectory)) SwitchDirectory(directory);
        }
        catch (Exception error) { await Ui.ExplainAsync("目录无效", error.Message); return; }
        settings.Theme = (ThemePicker.SelectedItem as ComboBoxItem)?.Tag as string ?? "Default";
        settings.AutoJava = AutoJava.IsOn; settings.JavaPath = JavaPath.Text.Trim();
        settings.AutoMemory = AutoMemory.IsOn; settings.MemoryGiB = MemorySlider.Value;
        settings.SourceIndex = DownloadSource.SelectedIndex; settings.CustomSource = CustomSource.Text.Trim();
        settings.DownloadThreads = ThreadsSlider.Value; settings.ReducedMotion = ReducedMotion.IsOn;
        settings.AutomaticBackup = AutomaticBackup.IsOn;
        settings.LittleSkinSkins = LittleSkinSkins.IsOn;
        settings.DefaultIsolation = DefaultIsolation.SelectedIndex == 1 ? "shared" : "isolated";
        settings.Launch = launch; settings.BackupPolicy = policy; settings.BackupDirectory = BackupDirectory.Text.Trim();
        settings.Appearance = appearance; settings.HideMultiplayer = HideMultiplayer.IsOn;
        try { App.Workspace.SaveSettings(); App.MainWindow.ApplyPreferences(); App.Workspace.RefreshSkin(); SaveNotice.Title = "设置已保存"; SaveNotice.Message = "设置已保存，首页外观与导航已应用。"; SaveNotice.IsOpen = true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { await Ui.ExplainAsync("无法保存设置", error.Message); }
    }
    private async void ImportLegacy(object sender, RoutedEventArgs args)
    {
        var path = new TextBox { Header = "包含 nscl-settings.json 的旧版数据目录" };
        var dialog = Ui.Dialog("导入旧版配置", Ui.Stack(path, Ui.Text("导入游戏目录、账号资料及离线皮肤与披风缓存，保留已有本地预览。现有新配置先备份，Microsoft 和外置账号请重新登录。", 12)), "导入");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try { App.Workspace.EnsureDirectoryCanChange(); NorthStar.Core.LegacyImport.Import(App.Workspace.Core, path.Text.Trim()); App.Workspace.Reload(); App.MainWindow.ApplyTheme(App.Workspace.Settings.Theme); App.MainWindow.ApplyPreferences(); App.MainWindow.Navigate("home"); }
        catch (Exception error) { await Ui.ExplainAsync("导入失败", error.Message); }
    }
}
