using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.Core;
using NorthStar.WinUI.Models;
using NorthStar.WinUI.ViewModels;

namespace NorthStar.WinUI.Views;

public sealed partial class InstancesPage : Page
{
    public InstancesViewModel ViewModel { get; } = new();
    public InstancesPage() { InitializeComponent(); Refresh(); }
    private void Refresh()
    {
        if (Search is null || GroupFilter is null || InstanceList is null) return;
        ViewModel.Refresh(Search.Text, GroupFilter.SelectedItem as string ?? "全部实例");
        InstanceList.SelectedItem = ViewModel.Filtered.FirstOrDefault(item => item.Id == App.Workspace.SelectedInstance?.Id) ?? ViewModel.Filtered.FirstOrDefault();
        EmptyLabel.Visibility = ViewModel.Filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailsCard.Visibility = ViewModel.Filtered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    private void SearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Refresh();
    private void GroupChanged(object sender, SelectionChangedEventArgs args) => Refresh();
    private void InstanceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (InstanceList.SelectedItem is not InstanceModel instance || DetailName is null) return;
        App.Workspace.SelectedInstance = instance;
        DetailName.Text = instance.Name; DetailVersion.Text = instance.Description;
        DetailInfo.Text = $"分组       {instance.Group}\n目录       {instance.Source?.Isolation}\nJava       自动 / 实例设置\n最近游玩   {instance.LastPlayed}";
        PinButton.IsChecked = instance.IsPinned;
    }
    private async void PinInstance(object sender, RoutedEventArgs args)
    {
        if (InstanceList.SelectedItem is not InstanceModel { Source: GameInstance source } instance) return;
        try { source.Pinned = PinButton.IsChecked == true; instance.IsPinned = source.Pinned; App.Workspace.Core.Instances.Save(source); Refresh(); }
        catch (Exception error) { await Ui.ExplainAsync("保存失败", error.Message); }
    }
    private void NewInstance(object sender, RoutedEventArgs args) => App.MainWindow.Navigate("downloads");
    private async void ImportInstance(object sender, RoutedEventArgs args) => await ShowImportDialogAsync();
    internal async Task ShowImportDialogAsync()
    {
        var path = new TextBox { Header = "已有 .minecraft 目录或 .mrpack 文件的绝对路径" };
        var mode = new ComboBox { Header = "已有目录的处理方式", ItemsSource = new[] { "复用原目录", "复制为独立实例" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var dialog = Ui.Dialog("导入游戏", Ui.Stack(path, mode, Ui.Text("复用只添加目录；复制会扫描并预览所选实例。原文件保留。.mrpack 始终安装到当前目录。", 12)), "继续");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            if (!Path.IsPathFullyQualified(path.Text.Trim())) throw new ArgumentException("请填写绝对路径。");
            var input = Path.GetFullPath(path.Text.Trim());
            if (input.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
            {
                App.MainWindow.Navigate("tasks");
                await App.Workspace.RunTaskAsync("导入整合包", Path.GetFileName(input), async (progress, ct) => await App.Workspace.Core.Content.ImportPackAsync(input, progress, ct));
            }
            else
            {
                input = GameDirectories.Normalize(input);
                if (mode.SelectedIndex == 1) { await ShowMigrationDialogAsync(input); return; }
                if (!Directory.Exists(Path.Combine(input, "versions"))) throw new DirectoryNotFoundException("目录中未找到 versions 文件夹。");
                App.Workspace.SwitchGameDirectory(input); Refresh();
            }
        }
        catch (Exception error) { await Ui.ExplainAsync("导入失败", error.Message); }
    }
    private static void EnsureMigrationIdle()
    {
        if (App.Workspace.HasRunningGames || App.Workspace.Tasks.Any(task => task.IsRunning)) throw new InvalidOperationException("请退出游戏并等待当前任务结束后再复制迁入。");
    }
    internal async Task ShowMigrationDialogAsync(string source)
    {
        try
        {
            EnsureMigrationIdle();
            var target = App.Workspace.Settings.GameDirectory;
            var instances = await Task.Run(() => InstanceMigrationService.Scan(source));
            App.Workspace.Core.RequireGameDirectory(target); EnsureMigrationIdle();
            if (instances.Count == 0) { await Ui.ExplainAsync("没有来源实例", "来源目录中没有可识别的实例或版本。"); return; }
            var picker = new ComboBox { Header = "来源实例", ItemsSource = instances.Select(instance => $"{instance.Name} · {instance.VersionId} · {instance.Isolation}").ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            var select = Ui.Dialog("选择复制迁入的实例", Ui.Stack(picker, Ui.Text($"来源：{source}\n目标：{target}\n请先退出来源启动器和游戏。只复制所选实例及所需运行文件，不复制账号、日志或下载缓存。", 12)), "预览复制");
            if (await select.ShowAsync() != ContentDialogResult.Primary) return;
            App.Workspace.Core.RequireGameDirectory(target); EnsureMigrationIdle();
            var selected = instances[picker.SelectedIndex]; var service = new InstanceMigrationService(App.Workspace.Core);
            InstanceMigrationPlan? plan = null;
            await App.Workspace.RunTaskAsync("预览复制迁入", selected.Name, async (_, ct) => plan = await service.PrepareAsync(source, selected, ct));
            if (plan is null) { App.MainWindow.Navigate("tasks"); return; }
            await ShowMigrationPreviewAsync(plan);
        }
        catch (Exception error) { await Ui.ExplainAsync("复制迁入失败", error.Message); }
    }
    internal async Task ShowMigrationPreviewAsync(InstanceMigrationPlan plan)
    {
        App.Workspace.Core.RequireGameDirectory(plan.Target); EnsureMigrationIdle();
        var panel = Ui.Stack(Ui.Text($"{plan.Name}\n来源：{plan.Source}\n内容目录：{plan.SourceGame}\n目标：{plan.Target}\n运行文件 {plan.RuntimeFiles:N0} 个，实例内容 {plan.ContentFiles:N0} 个，共 {plan.Bytes / 1048576d:F2} MiB。"), Ui.Text("创建新的独立实例，保留存档、截图、服务器列表、配置与启动覆盖。相同运行文件会复用，冲突文件拒绝覆盖。来源变化或复制失败时停止，不发布新实例。原生库在首次启动时重新提取。", 12));
        foreach (var warning in plan.Warnings.Take(20)) panel.Children.Add(Ui.Text("提示：" + warning, 12));
        var confirm = Ui.Dialog("确认复制迁入", new ScrollViewer { Content = panel, MaxHeight = 420 }, "复制为独立实例");
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        App.Workspace.Core.RequireGameDirectory(plan.Target); EnsureMigrationIdle();
        GameInstance? copied = null;
        await App.Workspace.RunTaskAsync("复制迁入实例", plan.Name, async (progress, ct) => copied = await new InstanceMigrationService(App.Workspace.Core).ApplyAsync(plan, progress, ct));
        if (copied is null) { App.MainWindow.Navigate("tasks"); return; }
        App.Workspace.Settings.SelectedInstance = copied.Id; App.Workspace.SaveSettings(); Refresh();
    }
    private async void LaunchInstance(object sender, RoutedEventArgs args) => await App.Workspace.LaunchAsync();
    private async void InspectHealth(object sender, RoutedEventArgs args) => await ShowHealthDialogAsync();
    internal async Task ShowHealthDialogAsync()
    {
        try
        {
            void EnsureIdle()
            {
                if (App.Workspace.HasRunningGames || App.Workspace.Tasks.Any(task => task.IsRunning)) throw new InvalidOperationException("请退出游戏并等待当前任务结束后再检查或修复。");
            }
            EnsureIdle();
            if (App.Workspace.SelectedInstance?.Source is not GameInstance source) return;
            var root = App.Workspace.Settings.GameDirectory; var service = new InstanceHealthService(App.Workspace.Core);
            InstanceHealthReport? report = null;
            await App.Workspace.RunTaskAsync("健康检查 " + source.Name, source.VersionId, async (progress, ct) => report = await service.InspectAsync(source, progress, ct));
            while (report is not null)
            {
                App.Workspace.Core.RequireGameDirectory(root); EnsureIdle();
                var panel = Ui.Stack(Ui.Text(report.Passed ? "当前检查项均通过；仍需留意下方检查范围。" : "发现需要处理的项目，请按各项说明处理。"));
                foreach (var check in report.Checks) panel.Children.Add(Ui.Text($"{(check.Passed ? "通过" : "未通过")} · {check.Title}\n{check.Detail}", 13));
                foreach (var warning in report.Warnings.Take(50)) panel.Children.Add(Ui.Text("提示：" + warning, 12));
                if (report.Warnings.Count > 50) panel.Children.Add(Ui.Text($"另有 {report.Warnings.Count - 50} 项提示；部分文件缺少哈希，只能检查存在性或大小。", 12));
                var dialog = Ui.Dialog("实例健康报告：" + report.Name, new ScrollViewer { Content = panel, MaxHeight = 460 }, report.RepairPlan is null ? "" : "修复游戏文件");
                dialog.CloseButtonText = "关闭";
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || report.RepairPlan is not { } plan) return;
                var confirm = Ui.Dialog("确认修复游戏文件", Ui.Text("将按当前版本配置从所选下载源补齐或替换缺失、损坏的客户端、库和资源文件，并重新生成原生库。修复可能影响使用同一版本的其他实例。存档、模组、账号与 Java 设置保持原状。完成后重新检查。"), "下载并修复");
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                App.Workspace.Core.RequireGameDirectory(root); EnsureIdle();
                report = null;
                await App.Workspace.RunTaskAsync("修复游戏文件 " + source.Name, source.VersionId, async (progress, ct) => report = await service.RepairAsync(plan, progress, ct));
            }
            App.MainWindow.Navigate("tasks");
        }
        catch (Exception error) { await Ui.ExplainAsync("健康检查失败", error.Message); }
    }
    private async void CreateShortcut(object sender, RoutedEventArgs args)
    {
        try { await ShowShortcutDialogAsync(); }
        catch (Exception error) { await Ui.ExplainAsync("创建快捷方式失败", error.Message); }
    }
    internal async Task ShowShortcutDialogAsync()
    {
        if (App.Workspace.SelectedInstance?.Source is not GameInstance source) return;
        var root = App.Workspace.Settings.GameDirectory;
        var path = new TextBox { Header = "快捷方式 .lnk 文件绝对路径", Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), source.Id + ".lnk") };
        var dialog = Ui.Dialog("创建实例快捷方式", Ui.Stack(path, Ui.Text($"实例：{source.Name}\n游戏目录：{root}\n快捷方式使用启动器中选择的账号。已有同名文件不会覆盖。", 12)), "创建");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        App.Workspace.Core.RequireGameDirectory(root);
        await InstanceShortcuts.CreateAsync(root, source.Id, Environment.ProcessPath ?? throw new IOException("无法定位启动器 EXE。"), path.Text.Trim());
        await Ui.ExplainAsync("快捷方式已创建", path.Text.Trim());
    }
    private async void StopInstance(object sender, RoutedEventArgs args)
    {
        var dialog = Ui.Dialog("结束游戏", Ui.Text("强制结束当前实例的 Java 进程？尚未保存的游戏进度可能丢失。"), "结束进程");
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) App.Workspace.StopSelected();
    }
    private async void BackupInstance(object sender, RoutedEventArgs args)
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance)) { await Ui.ExplainAsync("请先退出游戏", "退出后再进行备份，以避免写入中的世界文件不一致。"); return; }
        await App.Workspace.RunTaskAsync("备份 " + source.Name, source.VersionId, async (_, ct) => await App.Workspace.Core.Instances.BackupAsync(source, ct));
    }
    private async void ArchiveInstance(object sender, RoutedEventArgs args)
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance)) { await Ui.ExplainAsync("实例正在运行", "请先退出游戏。"); return; }
        var dialog = Ui.Dialog("移入回收目录", Ui.Text($"将 {instance.Name} 的独立目录移入游戏目录下的 trash？文件不会永久删除。"), "移入回收目录");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try { App.Workspace.Core.Instances.Archive(source); App.Workspace.Reload(); Refresh(); }
        catch (Exception error) { await Ui.ExplainAsync("移除失败", error.Message); }
    }
    private async void RestoreBackup(object sender, RoutedEventArgs args)
    {
        try { await ShowBackupDialogAsync(); }
        catch (Exception error) { await Ui.ExplainAsync("备份操作失败", error.Message); }
    }
    internal async Task ShowBackupDialogAsync()
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance)) { await Ui.ExplainAsync("请先退出游戏", "恢复操作需要游戏完全退出。"); return; }
        var backups = App.Workspace.Core.Instances.Snapshots(source);
        if (backups.Count == 0) { await Ui.ExplainAsync("暂无备份", "先创建一个实例备份。"); return; }
        var picker = new ComboBox { Header = "恢复点", ItemsSource = backups.Select(snapshot => Path.GetFileName(snapshot.Path) + (snapshot.World is not null ? " · 世界 " + snapshot.World : snapshot.Automatic ? " · 自动存档" : snapshot.Recovery ? " · 恢复前快照" : " · 手动备份") + (snapshot.ExtraRoots is { Count: > 0 } ? $" · 附加范围 {snapshot.ExtraRoots.Count} 项" : "")).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var extraScope = Ui.Text("", 12);
        void UpdateExtraScope()
        {
            var roots = backups[picker.SelectedIndex].ExtraRoots;
            extraScope.Text = roots is { Count: > 0 } ? "将同时恢复这些附加根目录或文件：\n" + string.Join("、", roots) : "此恢复点没有附加范围。";
            extraScope.Text += backups[picker.SelectedIndex].DisabledContent ? "\n包含禁用资源包与光影范围；恢复后仍保持禁用，其他内部数据保留。" : "\n此恢复点未声明禁用资源范围，当前禁用资源包与光影保留。";
        }
        UpdateExtraScope();
        var pinned = new CheckBox { Content = "固定所选备份（不参与自动清理）", IsChecked = backups[0].Pinned };
        picker.SelectionChanged += (_, _) => { if (picker.SelectedIndex >= 0) { pinned.IsChecked = App.Workspace.Core.Instances.Snapshots(source).First(snapshot => snapshot.Path == backups[picker.SelectedIndex].Path).Pinned; UpdateExtraScope(); } };
        pinned.Click += (_, _) =>
        {
            try { App.Workspace.Core.Instances.SetBackupPinned(source, backups[picker.SelectedIndex].Path, pinned.IsChecked == true); }
            catch (Exception error) { pinned.IsChecked = !pinned.IsChecked; pinned.Content = "固定失败：" + error.Message; }
        };
        var dialog = Ui.Dialog("恢复实例内容", Ui.Stack(picker, pinned, extraScope, Ui.Text("固定状态立即保存。恢复前先创建完整快照；单世界备份仅替换指定世界，自动存档备份替换 saves，不改动模组、配置或版本。完整手动备份恢复实例内容及其附加范围。", 12)), "备份当前内容并恢复");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await App.Workspace.RunTaskAsync("恢复 " + source.Name, Path.GetFileName(backups[picker.SelectedIndex].Path), async (_, ct) => await App.Workspace.Core.Instances.RestoreAsync(source, backups[picker.SelectedIndex].Path, ct));
    }
    private async void RestoreArchivedInstance(object sender, RoutedEventArgs args) => await ShowRestoreArchivedDialogAsync();
    private async void DeleteInstance(object sender, RoutedEventArgs args) => await ShowDeletionDialogAsync();
    private async void DeleteArchivedInstance(object sender, RoutedEventArgs args) => await ShowDeletionDialogAsync(archived: true);
    internal async Task ShowDeletionDialogAsync(bool archived = false)
    {
        try
        {
            void EnsureIdle()
            {
                if (App.Workspace.HasRunningGames || App.Workspace.Tasks.Any(task => task.IsRunning)) throw new InvalidOperationException("请退出游戏并等待当前任务结束后再永久删除。");
            }
            EnsureIdle();
            var root = App.Workspace.Settings.GameDirectory;
            var store = App.Workspace.Core.Instances;
            InstanceDeletionPlan plan;
            if (archived)
            {
                var items = store.Archived();
                if (items.Count == 0) { await Ui.ExplainAsync("回收目录为空", "没有可清理的回收实例。"); return; }
                var picker = new ComboBox { Header = "永久删除的回收实例", ItemsSource = items.Select(item => $"{item.Instance.Name} · {item.ArchiveRoot}/{item.Entry}").ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
                var select = Ui.Dialog("清理回收实例", Ui.Stack(picker, Ui.Text("选择一项后预览删除范围。此操作无法通过启动器恢复。", 12)), "预览删除");
                if (await select.ShowAsync() != ContentDialogResult.Primary) return;
                App.Workspace.Core.RequireGameDirectory(root); EnsureIdle();
                var selected = items[picker.SelectedIndex];
                plan = await Task.Run(() => store.PlanArchivedDeletion(selected));
            }
            else
            {
                if (App.Workspace.SelectedInstance?.Source is not GameInstance source) return;
                plan = await Task.Run(() => store.PlanDeletion(source));
            }
            App.Workspace.Core.RequireGameDirectory(root); EnsureIdle();
            var name = new TextBox { Header = "输入实例名称以确认永久删除" };
            var scope = plan.Synthetic ? "仅隐藏已有运行版本的实例入口，保留版本文件。" : $"将永久删除实例拥有的目录：\n{plan.Path}\n共 {plan.FileCount:N0} 个文件，{plan.Bytes / 1048576d:F2} MiB。";
            var confirm = Ui.Dialog("永久删除：" + plan.Name, Ui.Stack(Ui.Text(scope), Ui.Text("共享游戏文件、运行库、其他实例和独立备份目录保留。删除开始后无法撤销；如需恢复请先使用备份或移入回收目录。", 12), Ui.Text("实例名称：" + plan.Name), name), "永久删除");
            confirm.IsPrimaryButtonEnabled = false;
            name.TextChanged += (_, _) => confirm.IsPrimaryButtonEnabled = string.Equals(name.Text, plan.Name, StringComparison.Ordinal);
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            App.Workspace.Core.RequireGameDirectory(root); EnsureIdle();
            await App.Workspace.RunTaskAsync("永久删除 " + plan.Name, plan.Path, async (_, ct) => await Task.Run(() => store.Delete(plan, ct), ct));
            Refresh();
        }
        catch (Exception error) { await Ui.ExplainAsync("永久删除失败", error.Message); }
    }
    private async void ImportLegacySnapshot(object sender, RoutedEventArgs args) => await ShowLegacySnapshotDialogAsync();
    internal async Task ShowLegacySnapshotDialogAsync()
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance)) { await Ui.ExplainAsync("请先退出游戏", "退出后再导入快照。"); return; }
        var path = new TextBox { Header = "包含 snapshot.json 和 data 的 snapshot-* 目录绝对路径" };
        var dialog = Ui.Dialog("导入 Rust 旧快照", Ui.Stack(path, Ui.Text("逐文件验证来源、大小与 SHA-256，转换为当前实例恢复点。支持清单声明的自定义附加根目录，以及旧 .nscl/disabled 中的资源包和光影；恢复后仍保持禁用，其他内部路径不接受。原快照不修改。", 12)), "验证并转换");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await App.Workspace.RunTaskAsync("导入旧快照", source.Name, async (_, ct) => await App.Workspace.Core.Instances.ImportLegacySnapshotAsync(source, path.Text.Trim(), ct));
    }
    internal async Task ShowRestoreArchivedDialogAsync()
    {
        try
        {
            if (App.Workspace.Tasks.Any(t => t.IsRunning)) { await Ui.ExplainAsync("请等待任务结束", "当前任务结束后再恢复回收实例。"); return; }
            var archived = App.Workspace.Core.Instances.Archived();
            if (archived.Count == 0) { await Ui.ExplainAsync("回收目录为空", "没有可以恢复的实例。"); return; }
            var picker = new ComboBox { Header = "回收实例", ItemsSource = archived.Select(item => item.Instance.Name + " · " + item.Instance.VersionId).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            var dialog = Ui.Dialog("恢复回收实例", Ui.Stack(picker, Ui.Text("恢复实例原有的模组、存档和设置。同名目录已存在时会停止恢复。", 12)), "恢复");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var selected = archived[picker.SelectedIndex];
            var restored = App.Workspace.Core.Instances.RestoreArchived(selected.Entry, selected.ArchiveRoot);
            App.Workspace.Settings.SelectedInstance = restored.Id;
            App.Workspace.SaveSettings(); Refresh();
        }
        catch (Exception error) { await Ui.ExplainAsync("恢复失败", error.Message); }
    }
    private async void CloneInstance(object sender, RoutedEventArgs args) => await ShowCloneDialogAsync();
    internal async Task ShowCloneDialogAsync()
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance)) { await Ui.ExplainAsync("请先退出游戏", "退出后再复制完整的实例内容。"); return; }
        var name = new TextBox { Header = "新实例名称", Text = source.Name + " 副本", MaxLength = 64 };
        var saves = new CheckBox { Content = "包含存档", IsChecked = true };
        var screenshots = new CheckBox { Content = "包含截图", IsChecked = true };
        var servers = new CheckBox { Content = "包含服务器列表", IsChecked = true };
        var dialog = Ui.Dialog("克隆实例", Ui.Stack(name, saves, screenshots, servers, Ui.Text("创建独立副本，保留模组、配置和启动设置。未选内容不复制，原实例保持不变。", 12)), "创建独立副本");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(name.Text)) return;
        await App.Workspace.RunTaskAsync("克隆 " + source.Name, source.VersionId, async (_, ct) => await App.Workspace.Core.Instances.CloneAsync(source, name.Text.Trim(), ct, new(saves.IsChecked == true, screenshots.IsChecked == true, servers.IsChecked == true)));
    }
    private async void ExportInstance(object sender, RoutedEventArgs args)
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance)) { await Ui.ExplainAsync("请先退出游戏", "退出后再导出实例内容。"); return; }
        var path = new TextBox { Header = "输出 .mrpack 文件绝对路径", Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), source.Id + ".mrpack") };
        var saves = new CheckBox { Content = "包含存档", IsChecked = false };
        var dialog = Ui.Dialog("导出整合包", Ui.Stack(path, saves, Ui.Text("包含本地模组与配置，默认不含存档、截图、账号和日志。", 12)), "导出");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!Path.IsPathFullyQualified(path.Text)) { await Ui.ExplainAsync("路径无效", "请提供导出文件的绝对路径。"); return; }
        await App.Workspace.RunTaskAsync("导出 " + source.Name, path.Text, async (_, ct) => await App.Workspace.Core.Content.ExportPackAsync(source, path.Text.Trim(), saves.IsChecked == true, ct));
    }
    private async void CheckModUpdates(object sender, RoutedEventArgs args)
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance)) { await Ui.ExplainAsync("请先退出游戏", "更新模组需要退出当前实例。"); return; }
        try
        {
            var originalDirectory = App.Workspace.Settings.GameDirectory;
            var service = new LocalContentService(App.Workspace.Core);
            var updates = await service.UpdatesAsync(source);
            App.Workspace.Core.RequireGameDirectory(originalDirectory);
            if (updates.Count == 0) { await Ui.ExplainAsync("暂无更新", "Modrinth 未返回匹配当前游戏版本和加载器的新版本。已锁定或禁用的模组不会更新。"); return; }
            var summary = Ui.Stack(Ui.Text("自动备份后更新以下模组："));
            foreach (var update in updates) summary.Children.Add(Ui.Text(update.Mod.Name + " → " + update.FileName, 12));
            var dialog = Ui.Dialog("确认模组更新", new ScrollViewer { Content = summary, MaxHeight = 400 }, "备份并更新");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await App.Workspace.RunTaskAsync("更新模组", source.Name, async (_, ct) => await service.ApplyUpdatesAsync(source, updates, ct));
        }
        catch (Exception error) { await Ui.ExplainAsync("检查更新失败", error.Message); }
    }
    private async void CheckManagedContent(object sender, RoutedEventArgs args)
    {
        if (App.Workspace.SelectedInstance?.Source is not GameInstance source) return;
        try
        {
            var root = App.Workspace.Settings.GameDirectory;
            var report = await new ManagedContentService(App.Workspace.Core).CheckAsync(source);
            App.Workspace.Core.RequireGameDirectory(root);
            await Ui.ExplainAsync("受管模组兼容性", string.Join("\n", (report.Errors.Count == 0 ? new[] { "未发现受管项目记录中的依赖、目标版本或文件校验错误。" } : report.Errors).Concat(report.Warnings.Select(warning => "提示：" + warning))));
        }
        catch (Exception error) { await Ui.ExplainAsync("检查失败", error.Message); }
    }
    private async void ManageContent(object sender, RoutedEventArgs args)
    {
        try { await ShowManagedContentAsync(); }
        catch (Exception error) { await Ui.ExplainAsync("管理模组失败", error.Message); }
    }
    internal async Task ShowManagedContentAsync()
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance) || App.Workspace.Tasks.Any(task => task.IsRunning)) { await Ui.ExplainAsync("请等待实例空闲", "退出游戏并等待当前任务结束后再管理受管模组。"); return; }
        var root = App.Workspace.Settings.GameDirectory; var service = new ManagedContentService(App.Workspace.Core);
        var mods = await service.ListAsync(source); App.Workspace.Core.RequireGameDirectory(root);
        if (mods.Count == 0) { await Ui.ExplainAsync("没有受管模组", "此实例没有 .nscl-content.json 模组记录；本地 JAR 仍可在实例内容页查看。"); return; }
        var selected = new HashSet<string>(); var panel = Ui.Stack(Ui.Text("读取原管理记录。卸载先检查依赖和文件校验，创建备份后移入实例的 .nscl/trash/mods。", 12));
        foreach (var mod in mods)
        {
            var box = new CheckBox { Content = $"{mod.Name} · {mod.Version} · {(mod.Enabled ? "启用" : "禁用")} · {(mod.Locked ? "锁定" : "未锁定")} · {(mod.Intact ? "校验通过" : "缺失或已修改")}" };
            box.Click += (_, _) => { if (box.IsChecked == true) selected.Add(mod.ProjectId); else selected.Remove(mod.ProjectId); };
            panel.Children.Add(box);
        }
        var dialog = Ui.Dialog("受管模组", new ScrollViewer { Content = panel, MaxHeight = 420 }, "预览卸载");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || selected.Count == 0) return;
        App.Workspace.Core.RequireGameDirectory(root);
        var plan = await service.PlanRemovalAsync(source, selected);
        var confirm = Ui.Dialog("确认卸载方案", Ui.Text(string.Join('\n', plan.Mods.Select(mod => mod.Name + " · " + mod.RelativePath))), "备份并移入回收目录");
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        await App.Workspace.RunTaskAsync("卸载受管模组", source.Name, async (_, ct) => await service.RemoveAsync(source, plan, ct));
        Refresh();
    }
    private async void ManageResources(object sender, RoutedEventArgs args) => await ShowResourcesAsync();
    internal async Task ShowResourcesAsync(LocalResourceKind initialKind = LocalResourceKind.ResourcePack)
    {
        try
        {
            if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
            void Idle()
            {
                if (App.Workspace.IsRunning(instance) || App.Workspace.Tasks.Any(task => task.IsRunning)) throw new InvalidOperationException("退出游戏并等待当前任务结束后再管理资源。");
            }
            Idle(); var root = App.Workspace.Settings.GameDirectory;
            var service = new LocalResourceService(App.Workspace.Core);
            var kind = new ComboBox { Header = "资源类型", ItemsSource = new[] { "资源包", "光影" }, SelectedIndex = (int)initialKind, HorizontalAlignment = HorizontalAlignment.Stretch };
            var picker = new ComboBox { Header = "资源", HorizontalAlignment = HorizontalAlignment.Stretch };
            var action = new ComboBox { Header = "操作", ItemsSource = new[] { "启用", "禁用", "移入回收目录" }, SelectedIndex = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
            IReadOnlyList<LocalResourceEntry> entries = [];
            var dialog = Ui.Dialog("管理资源包 / 光影", Ui.Stack(kind, picker, action, Ui.Text("支持 ZIP 和文件夹，缺失的登记项仅显示。禁用会将文件移出游戏资源目录；启用后需在游戏中选择。每次变更先创建完整备份，回收文件保存在实例内。", 12)), "预览变更");
            void Select() { var valid = picker.SelectedIndex >= 0 && picker.SelectedIndex < entries.Count; dialog.IsPrimaryButtonEnabled = valid && !entries[picker.SelectedIndex].Missing; if (valid) action.SelectedIndex = entries[picker.SelectedIndex].Enabled ? 1 : 0; }
            void Load()
            {
                App.Workspace.Core.RequireGameDirectory(root);
                entries = service.List(source, (LocalResourceKind)kind.SelectedIndex);
                picker.ItemsSource = entries.Select(entry => $"{entry.Name} · {(entry.Missing ? "缺失" : entry.Enabled ? "启用" : "禁用")} · {(entry.IsDirectory ? "文件夹" : "ZIP")} · {entry.Bytes:N0} 字节{(entry.PackOwned ? " · 整合包资源" : "")}\n{entry.RelativePath}").ToArray();
                picker.SelectedIndex = entries.Count > 0 ? 0 : -1; Select();
            }
            picker.SelectionChanged += (_, _) => Select();
            kind.SelectionChanged += (_, _) => { try { Load(); } catch (Exception error) { entries = []; picker.ItemsSource = new[] { error.Message }; picker.SelectedIndex = -1; dialog.IsPrimaryButtonEnabled = false; } };
            Load();
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            Idle(); App.Workspace.Core.RequireGameDirectory(root);
            var plan = await service.PlanAsync(source, (LocalResourceKind)kind.SelectedIndex, entries[picker.SelectedIndex], (LocalResourceAction)action.SelectedIndex);
            await ShowResourcePreviewAsync(source, plan);
        }
        catch (Exception error) { await Ui.ExplainAsync("管理资源失败", error.Message); }
    }
    internal async Task ShowResourcePreviewAsync(GameInstance source, LocalResourcePlan plan)
    {
        var label = plan.Action switch { LocalResourceAction.Enable => "启用", LocalResourceAction.Disable => "禁用", _ => "移入回收目录" };
        var confirm = Ui.Dialog("确认资源变更", Ui.Text($"{label}：{plan.Entry.Name}\n来源：{plan.Entry.RelativePath}\n目标：{plan.Target}\n大小：{plan.Entry.Bytes:N0} 字节\n{(plan.Entry.PackOwned ? "此资源属于整合包，操作将同步整合包文件记录。\n" : "")}将先创建完整备份。启用仅恢复文件位置，仍需在游戏内选择资源包或光影。"), "备份并执行");
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        if (App.Workspace.SelectedInstance is not { } instance || instance.Id != source.Id || App.Workspace.IsRunning(instance) || App.Workspace.Tasks.Any(task => task.IsRunning)) throw new InvalidOperationException("实例已切换或正在运行，请刷新后重试。");
        App.Workspace.Core.RequireGameDirectory(plan.Root);
        await App.Workspace.RunTaskAsync(label + "资源", source.Name, async (progress, ct) => await new LocalResourceService(App.Workspace.Core).ApplyAsync(plan, progress, ct));
        Refresh();
    }
    private async void UpgradePack(object sender, RoutedEventArgs args)
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance) || App.Workspace.Tasks.Any(t => t.IsRunning)) { await Ui.ExplainAsync("请等待实例空闲", "退出游戏并等待当前任务结束后再预览整合包升级。"); return; }
        var path = new TextBox { Header = "新版 .mrpack 文件绝对路径" };
        var select = Ui.Dialog("预览整合包升级", Ui.Stack(path, Ui.Text("下载新包至临时目录，列出变更与本地修改冲突；确认前不改动当前实例。", 12)), "准备升级预览");
        if (await select.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            var originalDirectory = App.Workspace.Settings.GameDirectory;
            var service = new PackUpdateService(App.Workspace.Core);
            PackUpdatePlan? plan = null;
            await App.Workspace.RunTaskAsync("准备整合包升级", source.Name, async (progress, ct) => plan = await service.PrepareAsync(source, path.Text.Trim(), progress, ct));
            App.Workspace.Core.RequireGameDirectory(originalDirectory);
            if (plan is null) { App.MainWindow.Navigate("tasks"); return; }
            var changes = Ui.Stack(Ui.Text($"{plan.PreviousVersion} → {plan.NextVersion}"));
            foreach (var change in plan.Changes.Take(200)) changes.Children.Add(Ui.Text(change, 12));
            foreach (var conflict in plan.Conflicts.Take(100)) changes.Children.Add(Ui.Text("冲突：" + conflict, 12));
            var replace = new CheckBox { Content = "我已核对冲突，允许替换有本地修改的受管文件", IsChecked = false };
            if (plan.Conflicts.Count > 0) changes.Children.Add(replace);
            changes.Children.Add(Ui.Text("升级前自动备份。存档、截图和个人游戏设置保持原状；可在「恢复备份」回退版本和内容。", 12));
            var confirm = Ui.Dialog("确认升级", new ScrollViewer { Content = changes, MaxHeight = 420 }, "备份并升级");
            confirm.IsPrimaryButtonEnabled = plan.Conflicts.Count == 0;
            replace.Click += (_, _) => confirm.IsPrimaryButtonEnabled = replace.IsChecked == true;
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            await App.Workspace.RunTaskAsync("升级整合包", source.Name, async (_, ct) => await service.ApplyAsync(plan, replace.IsChecked == true, ct));
            App.MainWindow.Navigate("tasks");
        }
        catch (Exception error) { await Ui.ExplainAsync("整合包升级失败", error.Message); }
    }
    private async void ImportMod(object sender, RoutedEventArgs args)
    {
        if (App.Workspace.SelectedInstance is not { Source: GameInstance source } instance) return;
        if (App.Workspace.IsRunning(instance)) { await Ui.ExplainAsync("请先退出游戏", "退出后再导入模组。"); return; }
        var path = new TextBox { Header = "本地模组 JAR 的绝对路径" };
        var dialog = Ui.Dialog("导入本地模组", Ui.Stack(path, Ui.Text("OptiFine 仅支持 Forge 实例。导入前请核对其官方说明中的 Forge 兼容版本。", 12)), "已核对版本，导入");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await App.Workspace.RunTaskAsync("导入模组", source.Name, async (_, ct) => await new LocalContentService(App.Workspace.Core).ImportAsync(source, path.Text.Trim(), ct));
    }
    private async void OpenDetails(object sender, RoutedEventArgs args)
    {
        try { await ShowDetailsAsync(); }
        catch (Exception error) { await Ui.ExplainAsync("无法打开实例内容", error.Message); }
    }
    internal async Task ShowDetailsAsync()
    {
        if (InstanceList.SelectedItem is not InstanceModel { Source: GameInstance source } instance) return;
        var originalDirectory = App.Workspace.Settings.GameDirectory;
        var directory = App.Workspace.Core.Instances.GameDirectory(source);
        var tabs = new TabView { IsAddTabButtonVisible = false, Width = 540, Height = 380 };
        StackPanel Files(string folder, bool toggles)
        {
            var stack = Ui.Stack();
            var path = Path.Combine(directory, folder);
            var files = Directory.Exists(path) ? Directory.EnumerateFileSystemEntries(path).ToArray() : [];
            foreach (var file in files.Take(500))
            {
                if (toggles && (file.EndsWith(".jar") || file.EndsWith(".jar.disabled")))
                {
                    var toggle = new CheckBox { Content = Path.GetFileName(file), IsChecked = !file.EndsWith(".disabled"), IsEnabled = !App.Workspace.IsRunning(instance) };
                    var current = file;
                    var errorLabel = Ui.Text("", 12);
                    toggle.Click += async (_, _) =>
                    {
                        try
                        {
                            var next = toggle.IsChecked == true ? current[..^".disabled".Length] : current + ".disabled";
                            toggle.IsEnabled = false;
                            await new ManagedContentService(App.Workspace.Core).SetEnabledAsync(source, current, toggle.IsChecked == true); current = next;
                        }
                        catch (Exception error) { toggle.IsChecked = !current.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase); errorLabel.Text = error.Message; }
                        finally { toggle.IsEnabled = !App.Workspace.IsRunning(instance); }
                    };
                    stack.Children.Add(toggle);
                    var local = new LocalContentService(App.Workspace.Core);
                    var mod = local.List(source).FirstOrDefault(m => m.Path == file);
                    if (mod is not null)
                    {
                        var locked = new CheckBox { Content = "锁定此模组版本", IsChecked = mod.Locked };
                        locked.Click += (_, _) => { try { local.SetLocked(source, mod with { Path = current }, locked.IsChecked == true); } catch (Exception error) { errorLabel.Text = error.Message; } };
                        stack.Children.Add(locked);
                    }
                    stack.Children.Add(errorLabel);
                }
                else stack.Children.Add(Ui.Text(Path.GetFileName(file)));
            }
            if (files.Length == 0) stack.Children.Add(Ui.Text("这里还没有内容。"));
            var open = new Button { Content = "打开目录" };
            open.Click += (_, _) => { Directory.CreateDirectory(path); Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); };
            stack.Children.Add(open); return stack;
        }
        var java = new TextBox { Header = "Java 路径（留空自动选择）", Text = source.JavaPath ?? "" };
        var memory = new NumberBox { Header = "内存 GB（0 为使用全局设置）", Minimum = 0, Maximum = 32, Value = (source.Memory ?? 0) / 1024d };
        var group = new TextBox { Header = "分组", Text = source.Group, MaxLength = 32 };
        var launch = source.Launch ?? App.Workspace.Settings.Launch;
        var inheritLaunch = new CheckBox { Content = "使用全局启动参数与窗口设置", IsChecked = source.Launch is null };
        var jvm = new TextBox { Header = "附加 JVM 参数（每行一项）", AcceptsReturn = true, Text = string.Join('\n', launch.JvmArguments), MaxHeight = 100 };
        var gameArguments = new TextBox { Header = "附加游戏参数（每行一项）", AcceptsReturn = true, Text = string.Join('\n', launch.GameArguments), MaxHeight = 100 };
        var custom = new CheckBox { Content = "自定义游戏分辨率", IsChecked = launch.CustomResolution };
        var width = new NumberBox { Header = "宽度", Value = launch.Width, Minimum = 320, Maximum = 16384 };
        var height = new NumberBox { Header = "高度", Value = launch.Height, Minimum = 240, Maximum = 16384 };
        var fullscreen = new CheckBox { Content = "全屏启动", IsChecked = launch.Fullscreen };
        var overrides = Ui.Stack(jvm, gameArguments, custom, width, height, fullscreen);
        void UpdateLaunchOverrides() { foreach (var input in overrides.Children.OfType<Control>()) input.IsEnabled = inheritLaunch.IsChecked != true; }
        UpdateLaunchOverrides();
        inheritLaunch.Click += (_, _) => UpdateLaunchOverrides();
        var settings = Ui.Stack(java, memory, group, inheritLaunch, overrides);
        var worlds = Ui.Stack();
        var selectedWorlds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var world in await Task.Run(() => GameData.Worlds(directory)))
        {
            worlds.Children.Add(Ui.Text(world.Error is null ? $"{world.Name}\n{world.Version} · {world.Mode}\n最近游玩：{world.LastPlayed?.ToLocalTime():yyyy-MM-dd HH:mm}\n游玩时长：{world.PlayTime?.TotalHours:F1} 小时" : world.Name + "：" + world.Error, 13));
            var worldName = Path.GetFileName(world.Directory);
            var selectWorld = new CheckBox { Content = "备份世界：" + worldName, IsEnabled = !App.Workspace.IsRunning(instance) };
            selectWorld.Click += (_, _) => { if (selectWorld.IsChecked == true) selectedWorlds.Add(worldName); else selectedWorlds.Remove(worldName); };
            worlds.Children.Add(selectWorld);
        }
        if (worlds.Children.Count == 0) worlds.Children.Add(Ui.Text("没有找到存档。"));
        else worlds.Children.Add(Ui.Text("勾选世界后点击底部「备份所选世界」，每个世界生成独立恢复点。", 12));
        App.Workspace.Core.RequireGameDirectory(originalDirectory);
        var screenshots = Ui.Stack();
        var screenshotDirectory = Path.Combine(directory, "screenshots");
        if (Directory.Exists(screenshotDirectory))
            foreach (var file in Storage.Files(screenshotDirectory).Where(p => p.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).OrderByDescending(File.GetLastWriteTimeUtc).Take(100))
            {
                screenshots.Children.Add(new Image { Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(file)), MaxHeight = 220, HorizontalAlignment = HorizontalAlignment.Left });
                screenshots.Children.Add(Ui.Text(Path.GetFileName(file), 12));
            }
        if (screenshots.Children.Count == 0) screenshots.Children.Add(Ui.Text("还没有截图。"));
        foreach (var entry in new (string Title, UIElement Content)[] { ("模组", Files("mods", true)), ("存档", worlds), ("资源包", Files("resourcepacks", false)), ("截图", screenshots), ("启动设置", settings) })
            tabs.TabItems.Add(new TabViewItem { Header = entry.Title, IsClosable = false, Content = new ScrollViewer { Content = entry.Content, Padding = new Thickness(16) } });
        var dialog = Ui.Dialog(instance.Name, tabs, "保存实例设置");
        dialog.SecondaryButtonText = "备份所选世界";
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (selectedWorlds.Count == 0 || App.Workspace.IsRunning(instance)) args.Cancel = true;
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary)
        {
            App.Workspace.Core.RequireGameDirectory(originalDirectory);
            await App.Workspace.RunTaskAsync("备份世界", source.Name, async (_, ct) =>
            {
                foreach (var world in selectedWorlds) await App.Workspace.Core.Instances.BackupWorldAsync(source, world, ct);
            });
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        try
        {
            if (App.Workspace.IsRunning(instance)) throw new InvalidOperationException("游戏运行时不能修改启动设置。");
            if (!double.IsFinite(memory.Value) || memory.Value < 0 || memory.Value > 32) throw new ArgumentException("内存必须为 0–32 GB。");
            var nextLaunch = inheritLaunch.IsChecked == true ? null : new LaunchOptions { JvmArguments = jvm.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), GameArguments = gameArguments.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), CustomResolution = custom.IsChecked == true, Width = double.IsFinite(width.Value) ? (int)width.Value : 0, Height = double.IsFinite(height.Value) ? (int)height.Value : 0, Fullscreen = fullscreen.IsChecked == true };
            nextLaunch?.Validate();
            source.JavaPath = string.IsNullOrWhiteSpace(java.Text) ? null : java.Text.Trim(); source.Memory = memory.Value > 0 ? (uint)(memory.Value * 1024) : null; source.Group = group.Text.Trim(); source.Launch = nextLaunch;
            App.Workspace.Core.Instances.Save(source); App.Workspace.Reload(); Refresh();
        }
        catch (Exception error) { await Ui.ExplainAsync("保存失败", error.Message); }
    }
}
