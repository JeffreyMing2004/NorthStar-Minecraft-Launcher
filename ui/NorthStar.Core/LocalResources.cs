using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public enum LocalResourceKind { ResourcePack, Shader }
public enum LocalResourceAction { Enable, Disable, Recycle }
public sealed record LocalResourceEntry(string RelativePath, string Name, bool Enabled, bool IsDirectory, long Bytes, string? ProjectId, bool PackOwned, bool Missing = false);
public sealed class LocalResourcePlan
{
    internal LocalResourcePlan(string root, string instance, LocalResourceKind kind, LocalResourceEntry entry, LocalResourceAction action, string target, string fingerprint, byte[]? registry, byte[]? receipt)
    { Root = root; Instance = instance; Kind = kind; Entry = entry; Action = action; Target = target; Fingerprint = fingerprint; Registry = registry; Receipt = receipt; }
    public string Root { get; }
    public LocalResourceKind Kind { get; }
    public LocalResourceEntry Entry { get; }
    public LocalResourceAction Action { get; }
    public string Target { get; }
    internal string Instance { get; }
    internal string Fingerprint { get; }
    internal byte[]? Registry { get; }
    internal byte[]? Receipt { get; }
}

public sealed class LocalResourceService(LauncherWorkspace workspace)
{
    public static string Folder(LocalResourceKind kind) => kind switch { LocalResourceKind.ResourcePack => "resourcepacks", LocalResourceKind.Shader => "shaderpacks", _ => throw new ArgumentOutOfRangeException(nameof(kind)) };
    private string Game(GameInstance instance) => workspace.Instances.GameDirectory(instance);
    private static bool Belongs(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    private static bool Same(byte[]? left, byte[]? right) => left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);
    private static byte[]? ReadRaw(string path)
    {
        if (Directory.Exists(path)) throw new IOException("资源登记路径被目录占用。");
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("资源登记文件过大。");
        return File.ReadAllBytes(path);
    }
    private static JsonObject Parse(byte[]? bytes) => bytes is null ? new JsonObject() : JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidDataException("资源登记不是有效 JSON 对象。");
    private static LocalResourceKind RecordKind(JsonNode value) => value["kind"]?.GetValue<string>() switch { "ResourcePack" => LocalResourceKind.ResourcePack, "Shader" => LocalResourceKind.Shader, _ => throw new InvalidDataException("资源登记类型无效。") };
    private static string RecordPath(JsonNode value) => value["file"]?["path"]?.GetValue<string>() ?? throw new InvalidDataException("资源登记缺少路径。");
    private static bool ValidRelative(string relative, LocalResourceKind kind)
    {
        var folder = Folder(kind);
        foreach (var prefix in new[] { folder + "/", ContentScopes.DisabledRoot + "/" + folder + "/" })
            if (relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && relative.Length > prefix.Length && !relative[prefix.Length..].Contains('/')) return true;
        return false;
    }
    private JsonObject Registry(GameInstance instance, byte[]? bytes)
    {
        var record = Parse(bytes); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, value) in record["resources"]?.AsObject() ?? new JsonObject())
        {
            if (value is null) throw new InvalidDataException("资源登记为空。");
            var path = RecordPath(value);
            if (!ValidRelative(path, RecordKind(value)) || !paths.Add(path)) throw new InvalidDataException("资源登记路径越界或重复。");
            Storage.Child(Game(instance), path);
        }
        return record;
    }
    private GameInstance Current(GameInstance expected)
    {
        var current = workspace.Instances.List().SingleOrDefault(item => item.Id == expected.Id);
        if (current is null || JsonSerializer.Serialize(current, Storage.Json) != JsonSerializer.Serialize(expected, Storage.Json)) throw new InvalidOperationException("实例已变化，请刷新资源列表。");
        return current;
    }
    private static IEnumerable<(string Path, string Relative, bool Directory)> Tree(string path, CancellationToken ct)
    {
        var pending = new Stack<(string Path, string Relative, int Depth)>(); pending.Push((path, "", 0)); var count = 0;
        while (pending.TryPop(out var item))
        {
            ct.ThrowIfCancellationRequested(); if (++count > 100000 || item.Depth > 64) throw new InvalidDataException("资源文件数或目录层级超限。");
            Storage.Child(Path.GetDirectoryName(item.Path)!, Path.GetFileName(item.Path));
            var isDirectory = Directory.Exists(item.Path);
            if (!isDirectory && !File.Exists(item.Path)) throw new IOException("资源文件已不存在，请刷新。");
            yield return (item.Path, item.Relative, isDirectory);
            if (isDirectory)
                foreach (var child in Directory.EnumerateFileSystemEntries(item.Path)) pending.Push((child, item.Relative.Length == 0 ? Path.GetFileName(child) : item.Relative + "/" + Path.GetFileName(child), item.Depth + 1));
        }
    }
    private static async Task<(string Hash, long Bytes)> Fingerprint(string path, CancellationToken ct)
    {
        var entries = new List<string>(); long bytes = 0;
        foreach (var entry in Tree(path, ct))
        {
            if (entry.Directory) { entries.Add("D:" + entry.Relative); continue; }
            var info = new FileInfo(entry.Path); var length = info.Length; var time = info.LastWriteTimeUtc.Ticks;
            await using var input = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
            info.Refresh(); if (length != info.Length || time != info.LastWriteTimeUtc.Ticks) throw new IOException("资源在读取时发生变化。");
            bytes = checked(bytes + length); entries.Add(JsonSerializer.Serialize(new { entry.Relative, length, time, hash }));
        }
        entries.Sort(StringComparer.Ordinal);
        return (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entries)))), bytes);
    }
    public IReadOnlyList<LocalResourceEntry> List(GameInstance instance, LocalResourceKind kind, CancellationToken ct = default)
    {
        Current(instance); var game = Game(instance); var folder = Folder(kind);
        var record = Registry(instance, ReadRaw(Storage.Child(game, ".nscl-content.json")));
        var receipt = Parse(ReadRaw(Storage.Child(game, ".nscl-pack.json")));
        var resources = (record["resources"]?.AsObject() ?? new JsonObject()).Where(item => RecordKind(item.Value!) == kind).ToArray();
        var packPaths = new List<string>();
        foreach (var item in record["pack"]?["files"]?.AsArray() ?? new JsonArray()) packPaths.Add(item is JsonValue ? item.GetValue<string>() : item?["path"]?.GetValue<string>() ?? throw new InvalidDataException("整合包路径无效。"));
        packPaths.AddRange(receipt["files"]?.AsObject().Select(item => item.Key) ?? []);
        var entries = new Dictionary<string, LocalResourceEntry>(StringComparer.OrdinalIgnoreCase);
        LocalResourceEntry Entry(string relative, bool enabled, bool missing)
        {
            var path = Storage.Child(game, relative); var directory = Directory.Exists(path); long bytes = 0;
            if (!missing) foreach (var entry in Tree(path, ct)) if (!entry.Directory) bytes = checked(bytes + new FileInfo(entry.Path).Length);
            var managed = resources.SingleOrDefault(item => RecordPath(item.Value!).Equals(relative, StringComparison.OrdinalIgnoreCase));
            var name = managed.Value?["version"]?["name"]?.GetValue<string>() ?? Path.GetFileName(path);
            var project = managed.Value?["version"]?["project_id"]?.GetValue<string>() ?? managed.Key;
            return new(relative, name, enabled, directory, bytes, project, packPaths.Any(item => Belongs(item, relative)), missing);
        }
        foreach (var (location, enabled) in new[] { (folder, true), (ContentScopes.DisabledRoot + "/" + folder, false) })
        {
            var directory = Storage.Child(game, location); if (!Directory.Exists(directory)) continue;
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested(); var relative = location + "/" + Path.GetFileName(path); Storage.Child(game, relative);
                if (!Directory.Exists(path) && !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                entries.Add(relative, Entry(relative, enabled, false));
                if (entries.Count > 1000) throw new InvalidDataException("资源列表超过 1000 项，请先整理目录。");
            }
        }
        foreach (var resource in resources)
        {
            var relative = RecordPath(resource.Value!);
            if (!entries.ContainsKey(relative)) entries.Add(relative, Entry(relative, relative.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase), true));
        }
        return entries.Values.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    public async Task<LocalResourcePlan> PlanAsync(GameInstance instance, LocalResourceKind kind, LocalResourceEntry expected, LocalResourceAction action, CancellationToken ct = default)
    {
        var entry = List(instance, kind, ct).SingleOrDefault(item => item.RelativePath.Equals(expected.RelativePath, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry != expected || entry.Missing) throw new IOException("资源状态已变化或文件缺失，请刷新。");
        if (action == LocalResourceAction.Enable && entry.Enabled || action == LocalResourceAction.Disable && !entry.Enabled) throw new InvalidOperationException("资源已处于所选状态，请刷新。");
        var folder = Folder(kind); var name = Path.GetFileName(entry.RelativePath);
        var target = action switch { LocalResourceAction.Enable => folder + "/" + name, LocalResourceAction.Disable => ContentScopes.DisabledRoot + "/" + folder + "/" + name, LocalResourceAction.Recycle => ".nscl/trash/" + folder + "/" + Guid.NewGuid().ToString("N") + "/" + name, _ => throw new ArgumentOutOfRangeException(nameof(action)) };
        var destination = Storage.Child(Game(instance), target); if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("目标已有同名资源，不会覆盖。");
        var fingerprint = await Fingerprint(Storage.Child(Game(instance), entry.RelativePath), ct);
        return new(workspace.Settings.GameDirectory, JsonSerializer.Serialize(instance, Storage.Json), kind, entry, action, target, fingerprint.Hash, ReadRaw(Storage.Child(Game(instance), ".nscl-content.json")), ReadRaw(Storage.Child(Game(instance), ".nscl-pack.json")));
    }
    private static JsonObject Rewrite(JsonObject node, LocalResourcePlan plan, bool receipt)
    {
        var old = plan.Entry.RelativePath;
        string Next(string path) => plan.Target + path[old.Length..];
        if (receipt && node["files"] is JsonObject paths)
            foreach (var item in paths.ToArray()) if (Belongs(item.Key, old)) { paths.Remove(item.Key); if (plan.Action != LocalResourceAction.Recycle) { var next = Next(item.Key); if (paths.ContainsKey(next)) throw new IOException("整合包登记中存在目标路径冲突。"); paths[next] = item.Value; } }
        if (!receipt)
        {
            if (node["resources"] is JsonObject resources)
                foreach (var item in resources.ToArray()) if (RecordPath(item.Value!).Equals(old, StringComparison.OrdinalIgnoreCase)) { if (plan.Action == LocalResourceAction.Recycle) resources.Remove(item.Key); else item.Value!["file"]!["path"] = plan.Target; }
            if (node["pack"]?["files"] is JsonArray files)
                foreach (var item in files.ToArray())
                {
                    var path = item is JsonValue ? item.GetValue<string>() : item?["path"]?.GetValue<string>() ?? throw new InvalidDataException("整合包路径无效。");
                    if (!Belongs(path, old)) continue;
                    if (plan.Action == LocalResourceAction.Recycle) files.Remove(item);
                    else if (item is JsonValue) files[files.IndexOf(item)] = Next(path);
                    else item!["path"] = Next(path);
                }
        }
        return node;
    }
    private static void WriteRaw(string path, byte[]? bytes)
    {
        if (bytes is null) { if (File.Exists(path)) File.Delete(path); return; }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(bytes); stream.Flush(true); } File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public Task<string> ApplyAsync(LocalResourcePlan plan, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) => workspace.MaintainAsync(plan.Root, async () =>
    {
        var instance = JsonSerializer.Deserialize<GameInstance>(plan.Instance, Storage.Json)!; Current(instance); var game = Game(instance);
        var registryPath = Storage.Child(game, ".nscl-content.json"); var receiptPath = Storage.Child(game, ".nscl-pack.json");
        var source = Storage.Child(game, plan.Entry.RelativePath); var target = Storage.Child(game, plan.Target);
        async Task Validate()
        {
            ct.ThrowIfCancellationRequested(); Current(instance);
            if (!Same(ReadRaw(registryPath), plan.Registry) || !Same(ReadRaw(receiptPath), plan.Receipt) || (await Fingerprint(source, ct)).Hash != plan.Fingerprint) throw new IOException("资源或管理记录在预览后变化，请重新预览。");
            Storage.Child(game, plan.Target); if (File.Exists(target) || Directory.Exists(target)) throw new IOException("目标已有同名资源，不会覆盖。");
        }
        await Validate();
        var registry = Registry(instance, plan.Registry); var receipt = Parse(plan.Receipt);
        var nextRegistry = Rewrite(registry.DeepClone().AsObject(), plan, false); Registry(instance, JsonSerializer.SerializeToUtf8Bytes(nextRegistry, Storage.Json));
        var nextReceipt = Rewrite(receipt.DeepClone().AsObject(), plan, true);
        await workspace.Instances.BackupAsync(instance, ct); await Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(target)!); await Validate(); var published = new List<(string Path, byte[]? Before, byte[] After)>();
        void Move(string from, string to) { if (plan.Entry.IsDirectory) Directory.Move(from, to); else File.Move(from, to); }
        Move(source, target);
        try
        {
            progress?.Report(new("发布资源变更")); ct.ThrowIfCancellationRequested();
            foreach (var item in new[] { (Path: registryPath, Before: plan.Registry, Original: registry, Next: nextRegistry), (Path: receiptPath, Before: plan.Receipt, Original: receipt, Next: nextReceipt) })
            {
                if (JsonNode.DeepEquals(item.Original, item.Next)) continue;
                if (!Same(ReadRaw(item.Path), item.Before)) throw new IOException("管理记录在发布前变化。");
                Storage.Child(game, Path.GetFileName(item.Path));
                var bytes = JsonSerializer.SerializeToUtf8Bytes(item.Next, Storage.Json); WriteRaw(item.Path, bytes); published.Add((item.Path, item.Before, bytes));
            }
        }
        catch (Exception error)
        {
            var failures = new List<Exception>();
            foreach (var item in published.AsEnumerable().Reverse())
                try { if (!Same(ReadRaw(item.Path), item.After)) throw new IOException("登记在回滚期间被其他程序修改。"); WriteRaw(item.Path, item.Before); } catch (Exception failure) { failures.Add(failure); }
            try { Move(target, source); } catch (Exception failure) { failures.Add(failure); }
            if (failures.Count > 0) throw new IOException("回滚未完全完成，请保留资源及恢复前备份并检查目录：" + target, new AggregateException(failures.Prepend(error)));
            throw;
        }
        return plan.Target;
    }, ct);
}
