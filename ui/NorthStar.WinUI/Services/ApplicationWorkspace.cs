using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using NorthStar.Core;
using NorthStar.WinUI.Models;

namespace NorthStar.WinUI.Services;

public sealed class ApplicationWorkspace : ObservableModel
{
    public LauncherWorkspace Core { get; }
    public ObservableCollection<InstanceModel> Instances { get; } = [];
    public ObservableCollection<AccountModel> Accounts { get; } = [];
    public ObservableCollection<DownloadTaskModel> Tasks { get; } = [];
    public ObservableCollection<string> Logs { get; } = [];
    public event EventHandler? SkinChanged;
    public void RefreshSkin() => SkinChanged?.Invoke(this, EventArgs.Empty);
    public ContentModel[] Content { get; private set; } = [];
    public GameVersionModel[] Versions { get; private set; } = [];
    public LauncherSettings Settings => Core.Settings;
    public bool IsVerification { get; } = Environment.GetCommandLineArgs().Contains("--verify-ui");
    public string? StartupError { get; private set; }
    private InstanceModel? selectedInstance;
    private AccountModel? selectedAccount;
    public InstanceModel? SelectedInstance
    {
        get => selectedInstance;
        set { if (Set(ref selectedInstance, value)) { Settings.SelectedInstance = value?.Id; SaveSafely(); } }
    }
    public AccountModel? SelectedAccount
    {
        get => selectedAccount;
        set { if (Set(ref selectedAccount, value)) { Settings.SelectedAccount = value?.Id; SaveSafely(); } }
    }
    private readonly Dictionary<string, Process> games = [];
    private readonly SemaphoreSlim operations = new(1, 1);
    public ApplicationWorkspace()
    {
        var testDirectory = Environment.GetEnvironmentVariable("NSCL_TEST_DATA_DIRECTORY");
        Core = new(testDirectory);
        if (IsVerification)
        {
            if (testDirectory is null) throw new InvalidOperationException("UI verification requires an isolated NSCL_TEST_DATA_DIRECTORY.");
            Core.Settings.GameDirectory = Path.Combine(testDirectory, "games");
        }
        try { Reload(); }
        catch (Exception error) { StartupError = error.Message; }
        try
        {
            foreach (var task in Storage.Read(Path.Combine(Core.DataDirectory, "tasks.json"), () => new List<SavedTask>()))
                Tasks.Add(new(task.Name, task.Detail) { Installation = task.Installation is { } installation ? installation with { GameDirectory = installation.GameDirectory ?? Settings.GameDirectory } : null, Status = task.Status == "已完成" || task.Status == "已取消" ? task.Status : "已中断，可重试" });
        }
        catch (Exception error) { StartupError = error.Message; }
    }
    private void SaveSafely() { try { Core.Save(); } catch (Exception error) { StartupError = error.Message; } }
    public void SaveSettings() { Core.Save(); Reload(); }
    public bool HasRunningGames => games.Values.Any(game => !game.HasExited);
    public void EnsureDirectoryCanChange()
    {
        if (Tasks.Any(task => task.IsRunning) || HasRunningGames) throw new InvalidOperationException("请先退出游戏并等待当前任务结束，再更改游戏目录。");
    }
    public void SwitchGameDirectory(string path) { EnsureDirectoryCanChange(); Core.SwitchGameDirectory(path); Reload(); }
    public void Reload()
    {
        var instanceId = Settings.SelectedInstance;
        var accountId = Settings.SelectedAccount;
        Instances.Clear();
        foreach (var instance in Core.Instances.List()) Instances.Add(InstanceModel.From(instance));
        Accounts.Clear();
        foreach (var account in Core.Accounts) Accounts.Add(AccountModel.From(account));
        selectedInstance = null; selectedAccount = null;
        SelectedInstance = Instances.FirstOrDefault(i => i.Id == instanceId) ?? Instances.FirstOrDefault();
        SelectedAccount = Accounts.FirstOrDefault(a => a.Id == accountId) ?? Accounts.FirstOrDefault();
    }
    public async Task LoadVersionsAsync(CancellationToken ct = default)
    {
        var versions = await Core.Minecraft.VersionsAsync(ct);
        Versions = versions.Select(v => new GameVersionModel(v.Id, v.Type == "release" ? "正式版" : v.Type == "snapshot" ? "快照" : "历史版本", v.ReleaseTime.Split('T')[0]) { Source = v }).ToArray();
    }
    public async Task SearchContentAsync(string query, string category, CancellationToken ct = default)
    {
        var type = category switch { "模组" => "mod", "整合包" => "modpack", "资源包" => "resourcepack", "光影" => "shader", _ => "mod" };
        Content = (await Core.Content.SearchAsync(query, type, ct)).Select(p => new ContentModel(p.Title, category, p.Description, p.Downloads.ToString("N0") + " 次下载", "\uE8B9") { ProjectId = p.Id, ProjectType = p.Type }).ToArray();
    }
    public void AddOffline(string name) { var account = Core.AddOffline(name); Reload(); SelectedAccount = Accounts.First(a => a.Id == account.Id); }
    public void AddAccount(PlayerAccount account) { Core.AddAccount(account); Reload(); SelectedAccount = Accounts.First(a => a.Id == account.Id); }
    private void SaveTasks() => Storage.Write(Path.Combine(Core.DataDirectory, "tasks.json"), Tasks.TakeLast(100).Select(task => new SavedTask(task.Name, task.Detail, task.Status, task.Installation)).ToList());
    public async Task RunTaskAsync(string name, string detail, Func<IProgress<DownloadProgress>, CancellationToken, Task> action, InstallJob? installation = null)
    {
        var task = new DownloadTaskModel(name, detail) { Installation = installation };
        var gameDirectory = Settings.GameDirectory;
        Tasks.Add(task);
        var progress = new Progress<DownloadProgress>(p => { if (!task.IsRunning) return; task.Status = p.Stage; task.Progress = p.Total > 0 ? 100d * p.Completed / p.Total : 0; });
        task.IsRunning = true;
        var acquired = false;
        try
        {
            SaveTasks();
            await operations.WaitAsync(task.Cancellation.Token); acquired = true;
            Core.RequireGameDirectory(installation?.GameDirectory ?? gameDirectory);
            await action(progress, task.Cancellation.Token);
            task.Status = "已完成"; task.Progress = 100;
        }
        catch (OperationCanceledException) { task.Status = "已取消"; }
        catch (Exception error) { task.Status = "失败：" + error.Message; }
        finally
        {
            Core.Downloader.Resume();
            if (acquired) operations.Release();
            task.IsRunning = false;
            try { SaveTasks(); Reload(); } catch (Exception error) { StartupError = error.Message; }
        }
    }
    public Task InstallAsync(GameVersionModel version, string name, string loader, string? loaderVersion = null, string? isolation = null)
    {
        if (version.Source is null) throw new InvalidOperationException("版本信息尚未加载。");
        var root = Settings.GameDirectory;
        var selectedIsolation = isolation ?? Settings.DefaultIsolation;
        return RunTaskAsync(name, $"Minecraft {version.Version} · {loader} {loaderVersion}", async (progress, ct) => await Core.InstallAsync(version.Source, name, loader, progress, ct, loaderVersion, root, selectedIsolation), new(version.Source, name, loader, loaderVersion, root, selectedIsolation));
    }
    public async Task RetryAsync(DownloadTaskModel task)
    {
        if (task.Installation is not InstallJob job || task.IsRunning) return;
        if (job.GameDirectory is not null && !GameDirectories.Same(job.GameDirectory, Settings.GameDirectory))
        {
            await Views.Ui.ExplainAsync("请切换游戏目录", "此任务属于：\n" + job.GameDirectory + "\n请先在设置中切换回该目录，再重试。");
            return;
        }
        Tasks.Remove(task);
        await RunTaskAsync(job.Name, task.Detail, async (progress, ct) => await Core.InstallAsync(job.Version, job.Name, job.Loader, progress, ct, job.LoaderVersion, job.GameDirectory, job.Isolation), job);
    }
    public void RemoveTask(DownloadTaskModel task) { if (task.IsRunning) { task.Cancellation.Cancel(); return; } Tasks.Remove(task); SaveTasks(); }
    public async Task LaunchShortcutAsync(ShortcutStartup startup)
    {
        var instance = startup.Resolve(); // Never fall back to whichever instance is currently selected.
        SwitchGameDirectory(startup.GameDirectory!);
        SelectedInstance = Instances.Single(item => item.Id == instance.Id);
        App.MainWindow.Navigate("home");
        await LaunchAsync();
    }
    public async Task LaunchAsync()
    {
        if (SelectedInstance?.Source is not GameInstance instance) { await Views.Ui.ExplainAsync("尚未选择实例", "请先安装或导入一个游戏实例。"); return; }
        if (SelectedAccount?.Source is not PlayerAccount account) { App.MainWindow.Navigate("accounts"); await Views.Ui.ExplainAsync("需要游戏身份", "请先添加 Microsoft、外置认证或离线账号。"); return; }
        if (games.TryGetValue(instance.Id, out var previous) && !previous.HasExited) { await Views.Ui.ExplainAsync("游戏正在运行", "此实例已经启动。"); return; }
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        await RunTaskAsync("启动 " + instance.Name, instance.VersionId, async (progress, ct) =>
        {
            if (games.TryGetValue(instance.Id, out var running) && !running.HasExited) throw new InvalidOperationException("此实例已经启动。");
            var logPath = Storage.Child(Core.DataDirectory, "logs/" + Storage.Id(instance.Id) + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            var logGate = new object();
            var process = await Core.LaunchAsync(instance, account, line =>
            {
                try { lock (logGate) File.AppendAllText(logPath, line + Environment.NewLine); } catch (IOException) { }
                dispatcher.TryEnqueue(() => { Logs.Add(line); while (Logs.Count > 2000) Logs.RemoveAt(0); });
            }, progress, ct);
            games[instance.Id] = process;
            process.Exited += (_, _) => dispatcher.TryEnqueue(() => Logs.Add($"游戏已退出，退出码 {process.ExitCode}"));
        });
    }
    public void StopSelected()
    {
        if (SelectedInstance is null || !games.TryGetValue(SelectedInstance.Id, out var game) || game.HasExited) return;
        game.Kill(entireProcessTree: true);
    }
    public bool IsRunning(InstanceModel instance) => games.TryGetValue(instance.Id, out var process) && !process.HasExited;
}
