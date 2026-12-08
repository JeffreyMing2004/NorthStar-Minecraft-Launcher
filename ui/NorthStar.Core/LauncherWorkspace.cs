using System.Diagnostics;

namespace NorthStar.Core;

public sealed class LauncherWorkspace : IDisposable
{
    public string DataDirectory { get; }
    public LauncherSettings Settings { get; }
    public List<PlayerAccount> Accounts { get; }
    public Downloader Downloader { get; }
    public AccountService Authentication { get; }
    public MinecraftService Minecraft { get; }
    public ContentService Content { get; }
    public MultiplayerService Multiplayer { get; }
    public InstanceStore Instances => new(Settings.GameDirectory, Settings.BackupDirectory);
    private readonly SemaphoreSlim mutation = new(1, 1);
    public LauncherWorkspace(string? dataDirectory = null, ICredentialVault? vault = null, HttpMessageHandler? downloadHandler = null)
    {
        DataDirectory = dataDirectory ?? Storage.DefaultDataDirectory;
        Settings = Storage.Read(Path.Combine(DataDirectory, "settings.json"), () => new LauncherSettings());
        Settings.GameDirectory = GameDirectories.Normalize(Settings.GameDirectory);
        Accounts = Storage.Read(Path.Combine(DataDirectory, "accounts.json"), () => new List<PlayerAccount>());
        LocalContentService.MigrateLegacyLocks(DataDirectory, Settings.GameDirectory);
        Downloader = new(Settings, downloadHandler);
        Authentication = new(vault);
        Minecraft = new(Settings, Downloader);
        Content = new(Downloader, Settings);
        Multiplayer = new(Downloader);
    }
    public void Save()
    {
        ValidatePreferences(Settings);
        Settings.GameDirectory = GameDirectories.Normalize(Settings.GameDirectory);
        Settings.GameDirectories = GameDirectories.List(Settings).ToList();
        RememberSelection(Settings.GameDirectory, Settings.SelectedInstance);
        Directory.CreateDirectory(Settings.GameDirectory);
        Storage.Write(Path.Combine(DataDirectory, "settings.json"), Settings);
        Storage.Write(Path.Combine(DataDirectory, "accounts.json"), Accounts);
    }
    public static void ValidatePreferences(LauncherSettings settings)
    {
        settings.Appearance.Validate();
        if (settings.DefaultIsolation is not ("isolated" or "shared")) throw new ArgumentException("默认隔离必须为独立或共享目录。");
        settings.Launch.Validate(); settings.BackupPolicy.Validate();
        if (!string.IsNullOrWhiteSpace(settings.BackupDirectory))
        {
            if (!Path.IsPathFullyQualified(settings.BackupDirectory)) throw new ArgumentException("备份目录必须为绝对路径。");
            Storage.Child(settings.BackupDirectory, "backup-path-check");
        }
    }
    private void RememberSelection(string directory, string? id)
    {
        foreach (var key in Settings.SelectedInstancesByDirectory.Keys.Where(key => string.Equals(key, directory, StringComparison.OrdinalIgnoreCase)).ToArray())
            Settings.SelectedInstancesByDirectory.Remove(key);
        if (id is not null) Settings.SelectedInstancesByDirectory[directory] = id;
    }
    public void SwitchGameDirectory(string path)
    {
        if (!mutation.Wait(0)) throw new InvalidOperationException("游戏操作正在执行，请结束后再切换目录。");
        try
        {
            var target = GameDirectories.Normalize(path);
            var oldRoot = Settings.GameDirectory; var oldSelection = Settings.SelectedInstance;
            var oldDirectories = Settings.GameDirectories; var oldSelections = Settings.SelectedInstancesByDirectory;
            // Parse target metadata before publishing the new active directory.
            var instances = new InstanceStore(target).List();
            Directory.CreateDirectory(target);
            try
            {
                Settings.SelectedInstancesByDirectory = new(oldSelections, StringComparer.OrdinalIgnoreCase);
                RememberSelection(GameDirectories.Normalize(oldRoot), oldSelection);
                var selected = Settings.SelectedInstancesByDirectory.GetValueOrDefault(target);
                Settings.GameDirectory = target;
                Settings.SelectedInstance = instances.FirstOrDefault(item => item.Id == selected)?.Id ?? instances.FirstOrDefault()?.Id;
                Settings.GameDirectories = GameDirectories.List(Settings).Append(GameDirectories.Normalize(oldRoot)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                RememberSelection(target, Settings.SelectedInstance);
                Storage.Write(Path.Combine(DataDirectory, "settings.json"), Settings);
            }
            catch
            {
                Settings.GameDirectory = oldRoot; Settings.SelectedInstance = oldSelection;
                Settings.GameDirectories = oldDirectories; Settings.SelectedInstancesByDirectory = oldSelections;
                throw;
            }
        }
        finally { mutation.Release(); }
    }
    public void ForgetGameDirectory(string path)
    {
        var target = GameDirectories.Normalize(path);
        if (GameDirectories.Same(target, Settings.GameDirectory)) throw new InvalidOperationException("当前游戏目录不能从列表移除，请先切换目录。");
        var old = Settings.GameDirectories;
        try
        {
            Settings.GameDirectories = GameDirectories.List(Settings).Where(item => !GameDirectories.Same(item, target)).ToList();
            Storage.Write(Path.Combine(DataDirectory, "settings.json"), Settings);
        }
        catch { Settings.GameDirectories = old; throw; }
    }
    public void RequireGameDirectory(string expected)
    {
        if (!GameDirectories.Same(expected, Settings.GameDirectory)) throw new InvalidOperationException("任务所属游戏目录与当前目录不同，请先切换回：" + expected);
    }
    internal async Task<T> MaintainAsync<T>(string expectedRoot, Func<Task<T>> action, CancellationToken ct)
    {
        await mutation.WaitAsync(ct);
        try { RequireGameDirectory(expectedRoot); return await action(); }
        finally { mutation.Release(); }
    }
    public PlayerAccount AddOffline(string name)
    {
        var account = new PlayerAccount { Name = name.Trim(), Id = Storage.OfflineUuid(name.Trim()) };
        AddAccount(account);
        return account;
    }
    public void AddAccount(PlayerAccount account)
    {
        Accounts.RemoveAll(a => a.Id == account.Id && a.Kind == account.Kind && a.Server == account.Server);
        Accounts.Add(account); Settings.SelectedAccount = account.Id; Save();
    }
    public async Task<GameInstance> InstallAsync(GameVersion version, string name, string loader, IProgress<DownloadProgress>? progress, CancellationToken ct = default, string? loaderVersion = null, string? expectedGameDirectory = null, string? isolation = null)
    {
        await mutation.WaitAsync(ct);
        try
        {
            if (expectedGameDirectory is not null) RequireGameDirectory(expectedGameDirectory);
            var selectedIsolation = isolation ?? Settings.DefaultIsolation;
            if (selectedIsolation is not ("isolated" or "shared")) throw new ArgumentException("新实例必须使用独立或共享目录。");
            var id = await Minecraft.InstallAsync(version, loaderVersion is null ? loader : "原版", progress, ct);
            if (loaderVersion is not null && loader != "原版") id = await Minecraft.InstallLoaderAsync(version.Id, loader, loaderVersion, progress, ct);
            var instance = new GameInstance { Name = name, VersionId = id, Loader = loader, Isolation = selectedIsolation };
            Instances.Save(instance); Settings.SelectedInstance = instance.Id; Save();
            return instance;
        }
        finally { mutation.Release(); }
    }
    public async Task<Process> LaunchAsync(GameInstance instance, PlayerAccount account, Action<string>? log, IProgress<DownloadProgress>? progress, CancellationToken ct = default)
    {
        await mutation.WaitAsync(ct);
        try
        {
            var identity = await Authentication.IdentityAsync(account, ct);
            if (Settings.AutomaticBackup) await Instances.CreateAutomaticBackupAsync(instance, Settings.BackupPolicy, ct);
            return await Minecraft.LaunchAsync(instance, identity, log, progress, ct, account.Server);
        }
        finally { mutation.Release(); }
    }
    public void Dispose()
    {
        Downloader.Dispose(); Authentication.Dispose(); Multiplayer.Dispose(); mutation.Dispose();
    }
}
