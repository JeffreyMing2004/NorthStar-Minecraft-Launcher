using System.IO.Compression;
using System.Text.Json;

namespace NorthStar.Core;

public sealed class BackupPolicy
{
    public int KeepCount { get; set; } = 10;
    public long MaxMiB { get; set; } = 4096;
    public void Validate()
    {
        if (KeepCount is < 1 or > 1000 || MaxMiB is < 64 or > 1048576) throw new ArgumentException("自动备份应保留 1–1000 份，总容量为 64–1048576 MiB。");
    }
}
public sealed record BackupSnapshot(string Path, long Bytes, bool Automatic, bool Recovery, bool Pinned, string Scope, string? World = null, IReadOnlyList<string>? ExtraRoots = null, bool DisabledContent = false);

public sealed partial class InstanceStore
{
    private sealed record BackupRecord(string Root, string Source, string InstanceId, bool Automatic, bool Recovery, string Scope, string? World = null, string[]? ExtraRoots = null, bool DisabledContent = false);
    private static void ValidateWorld(string world)
    {
        if (world.Contains('/') || world.Contains('\\')) throw new InvalidDataException("存档名称必须是 saves 下的单个目录。");
        Storage.Child(Path.GetTempPath(), world);
    }
    private string BackupRoot(GameInstance instance)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory)) return Storage.Child(Root, $"backups/{Storage.Id(instance.Id)}");
        if (!Path.IsPathFullyQualified(backupDirectory)) throw new ArgumentException("备份目录必须为绝对路径。");
        // Separate same-id instances in different game roots even with one shared destination.
        return Storage.Child(backupDirectory, GameDirectories.Key(Root) + "/" + Storage.Id(instance.Id));
    }
    private BackupRecord? ReadBackupRecord(GameInstance instance, string path)
    {
        Storage.Child(BackupRoot(instance), Path.GetFileName(path));
        using var archive = ZipFile.OpenRead(path);
        var entries = archive.Entries.Where(entry => entry.FullName == "_northstar/backup.json").ToArray();
        if (entries.Length == 0) return null; // Existing C# manual ZIPs have no policy metadata.
        if (entries.Length != 1 || entries[0].Length > 256 * 1024) throw new InvalidDataException("备份元数据无效。");
        using var input = entries[0].Open();
        var record = JsonSerializer.Deserialize<BackupRecord>(input, Storage.Json) ?? throw new InvalidDataException("备份元数据为空。");
        if (!GameDirectories.Same(record.Root, Root) || !string.Equals(Path.GetFullPath(record.Source), Path.GetFullPath(GameDirectory(instance)), StringComparison.OrdinalIgnoreCase) || record.InstanceId != instance.Id || record.Scope is not ("saves" or "instance"))
            throw new InvalidDataException("备份属于其他实例或游戏目录。");
        if (record.World is not null)
        {
            ValidateWorld(record.World);
            if (record.Scope != "saves" || record.Automatic) throw new InvalidDataException("单世界备份范围无效。");
        }
        ContentScopes.ValidateExtras(record.ExtraRoots, record.Scope == "saves");
        if (record.DisabledContent && record.Scope != "instance") throw new InvalidDataException("仅存档备份不能包含禁用资源范围。");
        return record;
    }
    public IReadOnlyList<BackupSnapshot> Snapshots(GameInstance instance) => Backups(instance).Select(path =>
    {
        var record = ReadBackupRecord(instance, path);
        var pinned = Storage.Read(Storage.Child(BackupRoot(instance), Path.GetFileName(path) + ".pinned.json"), () => false);
        return new BackupSnapshot(path, new FileInfo(path).Length, record?.Automatic ?? false, record?.Recovery ?? false, pinned, record?.Scope ?? "instance", record?.World, record?.ExtraRoots is null ? null : Array.AsReadOnly(record.ExtraRoots), record?.DisabledContent ?? false);
    }).ToArray();
    public void SetBackupPinned(GameInstance instance, string path, bool pinned)
    {
        if (!Backups(instance).Contains(Path.GetFullPath(path), StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("只能固定此实例的备份。");
        ReadBackupRecord(instance, path);
        Storage.Write(Storage.Child(BackupRoot(instance), Path.GetFileName(path) + ".pinned.json"), pinned);
    }
    public async Task<string?> CreateAutomaticBackupAsync(GameInstance instance, BackupPolicy policy, CancellationToken ct = default)
    {
        policy.Validate(); ct.ThrowIfCancellationRequested();
        var saves = Storage.Child(GameDirectory(instance), "saves");
        if (!Directory.Exists(saves) || !Storage.Files(saves).Any()) return null;
        var path = await BackupAsync(instance, ct, automatic: true);
        PruneAutomaticBackups(instance, policy, ct);
        return path;
    }
    public int PruneAutomaticBackups(GameInstance instance, BackupPolicy policy, CancellationToken ct = default)
    {
        policy.Validate(); ct.ThrowIfCancellationRequested();
        var automatic = Snapshots(instance).Where(snapshot => snapshot.Automatic && !snapshot.Recovery)
            .OrderByDescending(snapshot => File.GetLastWriteTimeUtc(snapshot.Path)).ThenByDescending(snapshot => snapshot.Path, StringComparer.Ordinal).ToArray();
        var count = automatic.Length; var bytes = automatic.Sum(snapshot => snapshot.Bytes); var removed = 0;
        foreach (var snapshot in automatic.Skip(1).Reverse())
        {
            if (count <= policy.KeepCount && bytes <= policy.MaxMiB * 1024 * 1024) break;
            if (snapshot.Pinned) continue;
            ct.ThrowIfCancellationRequested();
            var path = Storage.Child(BackupRoot(instance), Path.GetFileName(snapshot.Path));
            // Only ZIPs tagged automatic for this exact root/source are eligible.
            var record = ReadBackupRecord(instance, path);
            if (record is not { Automatic: true, Recovery: false }) throw new InvalidDataException("自动备份信息在清理前发生变化。");
            if (Storage.Read(Storage.Child(BackupRoot(instance), Path.GetFileName(path) + ".pinned.json"), () => false)) continue;
            File.Delete(path);
            var marker = Storage.Child(BackupRoot(instance), Path.GetFileName(path) + ".pinned.json");
            if (File.Exists(marker)) File.Delete(marker);
            count--; bytes -= snapshot.Bytes; removed++;
        }
        return removed;
    }
}
