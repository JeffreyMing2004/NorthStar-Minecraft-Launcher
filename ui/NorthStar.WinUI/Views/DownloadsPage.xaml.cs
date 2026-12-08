using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.WinUI.Models;

namespace NorthStar.WinUI.Views;

public sealed partial class DownloadsPage : Page
{
    private CancellationTokenSource? searchCancellation;
    public DownloadsPage()
    {
        InitializeComponent();
        Loaded += async (_, _) => await LoadAsync();
        Unloaded += (_, _) => searchCancellation?.Cancel();
    }
    private async Task LoadAsync()
    {
        if (App.Workspace.IsVerification) { Refresh(); return; }
        try { if (App.Workspace.Versions.Length == 0) await App.Workspace.LoadVersionsAsync(); Refresh(); }
        catch (Exception error) { EmptyLabel.Text = "加载版本失败：" + error.Message; EmptyLabel.Visibility = Visibility.Visible; }
    }
    private void CategoryChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => Refresh();
    private void SearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Refresh();
    private async void Refresh()
    {
        if (Search is null || Categories is null || VersionsList is null) return;
        searchCancellation?.Cancel(); searchCancellation = new();
        var ct = searchCancellation.Token;
        var category = Categories.SelectedItem?.Text ?? "Minecraft";
        var games = category == "Minecraft";
        Search.PlaceholderText = games ? "搜索游戏版本" : $"搜索{category}";
        Source.IsEnabled = !games;
        VersionHint.Visibility = VersionsList.Visibility = games ? Visibility.Visible : Visibility.Collapsed;
        ContentList.Visibility = games ? Visibility.Collapsed : Visibility.Visible;
        try
        {
            if (games)
            {
                var versions = App.Workspace.Versions.Where(item => item.Version.Contains(Search.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
                VersionsList.ItemsSource = versions;
                EmptyLabel.Text = "没有匹配的版本。"; EmptyLabel.Visibility = versions.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                if (App.Workspace.IsVerification) { ContentList.ItemsSource = Array.Empty<ContentModel>(); EmptyLabel.Text = "没有匹配的内容。"; EmptyLabel.Visibility = Visibility.Visible; return; }
                await Task.Delay(350, ct);
                EmptyLabel.Text = "正在搜索…"; EmptyLabel.Visibility = Visibility.Visible;
                await App.Workspace.SearchContentAsync(Search.Text, category, ct);
                ct.ThrowIfCancellationRequested();
                ContentList.ItemsSource = App.Workspace.Content;
                EmptyLabel.Text = "没有匹配的内容。"; EmptyLabel.Visibility = App.Workspace.Content.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { EmptyLabel.Text = "加载失败：" + error.Message; EmptyLabel.Visibility = Visibility.Visible; }
    }
    private async void ChooseVersion(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: GameVersionModel version }) await ShowInstallDialogAsync(version);
    }
    internal async Task ShowInstallDialogAsync(GameVersionModel version)
    {
        var name = new TextBox { Header = "实例名称", Text = $"Minecraft {version.Version}", MaxLength = 64 };
        var isolation = new ComboBox { Header = "游戏目录隔离", ItemsSource = new[] { "独立实例目录", "共享游戏目录" }, SelectedIndex = App.Workspace.Settings.DefaultIsolation == "shared" ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var loader = new ComboBox { Header = "模组加载器", ItemsSource = new[] { "原版", "Fabric", "Forge", "NeoForge", "Quilt" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var loaderVersions = new ComboBox { Header = "加载器版本", ItemsSource = new[] { "自动选择最新版本" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        var status = Ui.Text("下载并校验游戏文件，为实例创建独立目录。", 12);
        var dialog = Ui.Dialog($"安装 Minecraft {version.Version}", Ui.Stack(name, isolation, loader, loaderVersions, status), "安装");
        var fetching = false; var generation = 0;
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !fetching && !string.IsNullOrWhiteSpace(name.Text);
        loader.SelectionChanged += async (_, _) =>
        {
            var request = ++generation;
            loaderVersions.Visibility = loader.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            loaderVersions.ItemsSource = new[] { "自动选择最新版本" }; loaderVersions.SelectedIndex = 0;
            if (loader.SelectedIndex == 0) { fetching = false; dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text); return; }
            fetching = true; dialog.IsPrimaryButtonEnabled = false; status.Text = "正在获取兼容的加载器版本…";
            try
            {
                var versions = App.Workspace.IsVerification ? Array.Empty<string>() : await App.Workspace.Core.Minecraft.LoaderVersionsAsync(version.Version, (string)loader.SelectedItem);
                if (request != generation) return;
                loaderVersions.ItemsSource = new[] { "自动选择最新版本" }.Concat(versions).ToArray(); loaderVersions.SelectedIndex = 0;
                status.Text = versions.Count == 0 ? "未返回兼容版本，自动安装可能不可用。" : "选择加载器版本，或自动使用最新兼容版本。";
            }
            catch (Exception error) { if (request == generation) status.Text = "获取加载器失败：" + error.Message; }
            finally { if (request == generation) { fetching = false; dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text); } }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        App.MainWindow.Navigate("tasks");
        await App.Workspace.InstallAsync(version, name.Text.Trim(), (string)loader.SelectedItem, loaderVersions.SelectedIndex > 0 ? loaderVersions.SelectedItem as string : null, isolation.SelectedIndex == 1 ? "shared" : "isolated");
    }
    private async void ContentDetails(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: ContentModel project }) return;
        if (App.Workspace.SelectedInstance?.Source is not NorthStar.Core.GameInstance instance) { await Ui.ExplainAsync("请选择实例", "请先安装或选择内容的目标实例。"); return; }
        if (App.Workspace.IsRunning(App.Workspace.SelectedInstance)) { await Ui.ExplainAsync("实例正在运行", "请退出游戏后再修改内容。"); return; }
        var dialog = Ui.Dialog(project.Name, Ui.Stack(Ui.Text(project.Description), Ui.Text(project.Downloads), Ui.Text("安装到：" + instance.Name)), project.ProjectType == "modpack" ? "下载并导入" : "安装兼容版本");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        App.MainWindow.Navigate("tasks");
        await App.Workspace.RunTaskAsync(project.Name, "Modrinth · " + project.Category, async (progress, ct) =>
        {
            if (project.ProjectType == "modpack")
            {
                var path = await App.Workspace.Core.Content.DownloadPackAsync(project.ProjectId, ct);
                await App.Workspace.Core.Content.ImportPackAsync(path, progress, ct);
            }
            else await App.Workspace.Core.Content.InstallAsync(project.ProjectId, project.ProjectType, instance, progress, ct);
        });
    }
}
