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
    public InstanceStore Instances => new(Settings.GameDirectory);
    private readonly SemaphoreSlim mutation = new(1, 1);
    public LauncherWorkspace(string? dataDirectory = null, ICredentialVault? vault = null)
    {
        DataDirectory = dataDirectory ?? Storage.DefaultDataDirectory;
        Settings = Storage.Read(Path.Combine(DataDirectory, "settings.json"), () => new LauncherSettings());
        Accounts = Storage.Read(Path.Combine(DataDirectory, "accounts.json"), () => new List<PlayerAccount>());
        Downloader = new(Settings);
        Authentication = new(vault);
        Minecraft = new(Settings, Downloader);
        Content = new(Downloader, Settings);
        Multiplayer = new(Downloader);
    }
    public void Save()
    {
        if (!Path.IsPathFullyQualified(Settings.GameDirectory)) throw new ArgumentException("游戏目录必须为绝对路径。");
        Directory.CreateDirectory(Settings.GameDirectory);
        Storage.Write(Path.Combine(DataDirectory, "settings.json"), Settings);
        Storage.Write(Path.Combine(DataDirectory, "accounts.json"), Accounts);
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
    public async Task<GameInstance> InstallAsync(GameVersion version, string name, string loader, IProgress<DownloadProgress>? progress, CancellationToken ct = default, string? loaderVersion = null)
    {
        await mutation.WaitAsync(ct);
        try
        {
            var id = await Minecraft.InstallAsync(version, loaderVersion is null ? loader : "原版", progress, ct);
            if (loaderVersion is not null && loader != "原版") id = await Minecraft.InstallLoaderAsync(version.Id, loader, loaderVersion, progress, ct);
            var instance = new GameInstance { Name = name, VersionId = id, Loader = loader };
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
            if (Settings.AutomaticBackup && Directory.Exists(Path.Combine(Instances.GameDirectory(instance), "saves")))
                await Instances.BackupAsync(instance, ct);
            return await Minecraft.LaunchAsync(instance, identity, log, progress, ct, account.Server);
        }
        finally { mutation.Release(); }
    }
    public void Dispose()
    {
        Downloader.Dispose(); Authentication.Dispose(); Multiplayer.Dispose(); mutation.Dispose();
    }
}
