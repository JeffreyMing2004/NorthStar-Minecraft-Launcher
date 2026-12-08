using System.ComponentModel;
using System.Runtime.CompilerServices;
using NorthStar.Core;

namespace NorthStar.WinUI.Models;

public abstract class ObservableModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

public sealed class InstanceModel(string name, string version, string loader, string group, string glyph) : ObservableModel
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public GameInstance? Source { get; init; }
    public static InstanceModel From(GameInstance source) => new(source.Name, source.VersionId, source.Loader, source.Group, "\uE80F")
    {
        Id = source.Id, Source = source, IsPinned = source.Pinned,
        LastPlayed = source.LastPlayed is long time ? DateTimeOffset.FromUnixTimeSeconds(time).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "尚未启动"
    };
    public string Name { get; } = name;
    public string Version { get; } = version;
    public string Loader { get; } = loader;
    public string Group { get; } = group;
    public string Glyph { get; } = glyph;
    public string Description => $"Minecraft {Version} · {Loader}";
    public string LastPlayed { get; init; } = "尚未启动";
    public int ModCount { get; init; }
    private bool _isPinned;
    public bool IsPinned { get => _isPinned; set => Set(ref _isPinned, value); }
    public string Memory => Loader == "原版" ? "4 GB" : "6 GB";
}

public sealed record AccountModel(string Name, string Kind, string Detail)
{
    public string Id => Source?.Id ?? "";
    public PlayerAccount? Source { get; init; }
    public static AccountModel From(PlayerAccount account) => new(account.Name, account.Kind switch { "microsoft" => "Microsoft", "external" => "外置认证", _ => "离线账号" }, account.Kind == "offline" ? "本地离线身份" : account.Kind == "external" ? account.Server ?? "" : "Minecraft Java Edition") { Source = account };
}
public sealed record ContentModel(string Name, string Category, string Description, string Downloads, string Glyph)
{
    public string ProjectId { get; init; } = "";
    public string ProjectType { get; init; } = "mod";
}
public sealed record GameVersionModel(string Version, string Kind, string ReleaseDate)
{
    public GameVersion? Source { get; init; }
}
public sealed record ModModel(string Name, string Version, string Author, string Glyph);

public sealed class DownloadTaskModel(string name, string detail) : ObservableModel
{
    public InstallJob? Installation { get; init; }
    public bool CanRetry => Installation is not null && !IsRunning;
    public string Name { get; } = name;
    public string Detail { get; } = detail;
    private string _status = "排队中";
    public string Status { get => _status; set => Set(ref _status, value); }
    private double progress;
    public double Progress { get => progress; set => Set(ref progress, value); }
    private bool isRunning;
    public bool IsRunning { get => isRunning; set => Set(ref isRunning, value); }
    public CancellationTokenSource Cancellation { get; } = new();
}
public sealed record InstallJob(GameVersion Version, string Name, string Loader, string? LoaderVersion = null, string? GameDirectory = null, string Isolation = "isolated");
public sealed record SavedTask(string Name, string Detail, string Status, InstallJob? Installation);
