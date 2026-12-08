using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NorthStar.Core;

public sealed class InstanceDeletionPlan
{
    internal InstanceDeletionPlan(string root, string id, string? archiveRoot, string? entry, string path, string name, string fingerprint, int files, long bytes, bool synthetic)
    { Root = root; Id = id; ArchiveRoot = archiveRoot; Entry = entry; Path = path; Name = name; Fingerprint = fingerprint; FileCount = files; Bytes = bytes; Synthetic = synthetic; }
    public string Root { get; }
    public string Id { get; }
    public string? ArchiveRoot { get; }
    public string? Entry { get; }
    public string Path { get; }
    public string Name { get; }
    public int FileCount { get; }
    public long Bytes { get; }
    public bool Synthetic { get; }
    internal string Fingerprint { get; }
}

public sealed partial class InstanceStore
{
    public InstanceDeletionPlan PlanDeletion(GameInstance expected, CancellationToken ct = default)
    {
        var current = List().FirstOrDefault(item => item.Id == expected.Id) ?? throw new InvalidOperationException("实例不存在，请刷新列表。");
        if (JsonSerializer.Serialize(current, Storage.Json) != JsonSerializer.Serialize(expected, Storage.Json)) throw new InvalidOperationException("实例配置已变化，请刷新后重新选择。");
        var directory = Storage.Child(Root, "instances/" + Storage.Id(current.Id));
        var synthetic = !File.Exists(Metadata(current));
        if (synthetic && (current.Id != "external-" + current.VersionId || current.Isolation != "version")) throw new InvalidDataException("无法确定实例拥有的目录。");
        // Synthesized installed versions own no instance directory; hide the list entry with a marker.
        if (synthetic && Directory.Exists(directory)) throw new IOException("运行版本存在同名实例目录，无法安全移除。");
        return BuildDeletionPlan(current, directory, synthetic, null, null, ct);
    }

    public InstanceDeletionPlan PlanArchivedDeletion(ArchivedInstance expected, CancellationToken ct = default)
    {
        if (expected.ArchiveRoot is not ("trash" or "archived-instances")) throw new InvalidDataException("回收目录无效。");
        var directory = Storage.Child(Root, expected.ArchiveRoot + "/" + Storage.Id(expected.Entry));
        var current = Storage.Read<GameInstance>(Storage.Child(directory, "nscl-instance.json"), () => throw new InvalidDataException("回收实例缺少元数据。"));
        ValidateArchived(current, expected.ArchiveRoot);
        if (JsonSerializer.Serialize(current, Storage.Json) != JsonSerializer.Serialize(expected.Instance, Storage.Json)) throw new InvalidOperationException("回收实例配置已变化，请刷新后重新选择。");
        return BuildDeletionPlan(current, directory, false, expected.ArchiveRoot, expected.Entry, ct);
    }

    private InstanceDeletionPlan BuildDeletionPlan(GameInstance instance, string directory, bool synthetic, string? archiveRoot, string? entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var entries = new List<string> { JsonSerializer.Serialize(instance, Storage.Json) };
        var count = 0; long bytes = 0;
        if (!synthetic)
        {
            var pending = new Stack<string>(); pending.Push(directory);
            while (pending.TryPop(out var path))
            {
                ct.ThrowIfCancellationRequested();
                var relative = System.IO.Path.GetRelativePath(directory, path).Replace('\\', '/');
                if (relative != ".") Storage.Child(directory, relative);
                else Storage.Child(directory, "deletion-path-check");
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("实例包含链接，不能永久删除。");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    entries.Add("D:" + relative);
                    foreach (var child in Directory.EnumerateFileSystemEntries(path)) pending.Push(child);
                }
                else
                {
                    var info = new FileInfo(path); count++; bytes = checked(bytes + info.Length);
                    entries.Add($"F:{relative}:{info.Length}:{info.LastWriteTimeUtc.Ticks}");
                    if (relative.Equals("nscl-instance.json", StringComparison.OrdinalIgnoreCase)) entries.Add(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
                }
            }
        }
        else
        {
            var version = Storage.Child(Root, $"versions/{Storage.Id(instance.VersionId)}/{instance.VersionId}.json");
            entries.Add(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(version))));
        }
        entries.Sort(StringComparer.Ordinal);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entries))));
        return new(Root, instance.Id, archiveRoot, entry, directory, instance.Name, fingerprint, count, bytes, synthetic);
    }

    public void Delete(InstanceDeletionPlan plan, CancellationToken ct = default)
    {
        if (!string.Equals(Root, plan.Root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("删除预览属于其他游戏目录。");
        ct.ThrowIfCancellationRequested();
        InstanceDeletionPlan current;
        if (plan.ArchiveRoot is not null)
        {
            var archived = Archived().SingleOrDefault(item => item.Entry == plan.Entry && item.ArchiveRoot == plan.ArchiveRoot) ?? throw new InvalidOperationException("回收实例已不存在。");
            current = PlanArchivedDeletion(archived, ct);
        }
        else
        {
            var instance = List().SingleOrDefault(item => item.Id == plan.Id) ?? throw new InvalidOperationException("实例已不存在。");
            current = PlanDeletion(instance, ct);
        }
        if (current.Fingerprint != plan.Fingerprint || current.Path != plan.Path || current.Synthetic != plan.Synthetic) throw new InvalidOperationException("实例内容或配置已变化，请重新预览删除。");
        ct.ThrowIfCancellationRequested();
        if (plan.Synthetic)
        {
            Storage.Write(Storage.Child(Root, "instances/" + Storage.Id(plan.Id) + ".deleted"), true);
            return;
        }
        try { Directory.Delete(plan.Path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new IOException("永久删除失败，部分文件可能已删除。请检查目录权限后刷新列表。", error); }
    }
}
