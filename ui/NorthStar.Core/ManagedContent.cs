using System.Text.Json;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public sealed record ManagedModInfo(string ProjectId, string Name, string Version, string RelativePath, bool Enabled, bool Locked, bool PackOwned, bool Intact);
public sealed record ContentAudit(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);
public sealed class ModRemovalPlan
{
    public IReadOnlyList<ManagedModInfo> Mods { get; }
    internal string Registry { get; }
    internal string Root { get; }
    internal string Instance { get; }
    internal ModRemovalPlan(IReadOnlyList<ManagedModInfo> mods, string registry, string root, string instance) { Mods = mods; Registry = registry; Root = root; Instance = instance; }
}

/// <summary>Reads the Rust registry in place, preserving fields owned by other content features.</summary>
public sealed class ManagedContentService(LauncherWorkspace workspace)
{
    private string Game(GameInstance instance) => workspace.Instances.GameDirectory(instance);
    private string RegistryPath(GameInstance instance) => Storage.Child(Game(instance), ".nscl-content.json");
    private static string Text(JsonNode? node, string key) => node?[key]?.GetValue<string>() ?? throw new InvalidDataException("模组管理记录缺少字段：" + key);
    private JsonObject Read(GameInstance instance)
    {
        var path = RegistryPath(instance);
        if (!File.Exists(path)) return new JsonObject { ["mods"] = new JsonObject(), ["pinned"] = new JsonArray(), ["pack_mods"] = new JsonArray() };
        if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("模组管理记录过大。");
        var record = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidDataException("模组管理记录无效。");
        record["mods"] ??= new JsonObject();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, mod) in record["mods"]!.AsObject())
        {
            if (id != Text(mod?["version"], "project_id")) throw new InvalidDataException("模组项目标识与管理记录不一致。");
            var relative = Text(mod?["file"], "path");
            if (!relative.StartsWith("mods/", StringComparison.Ordinal) || !(relative.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) || !paths.Add(relative)) throw new InvalidDataException("模组管理路径无效或重复。");
            Storage.Child(Game(instance), relative);
            var hashes = mod?["file"]?["hashes"]?.AsObject() ?? throw new InvalidDataException("模组缺少校验信息。");
            if (hashes.Count == 0 || mod?["file"]?["size"]?.GetValue<long>() is not >= 0) throw new InvalidDataException("模组大小或校验信息无效。");
            foreach (var (algorithm, hash) in hashes)
            {
                var length = algorithm switch { "sha1" => 40, "sha256" => 64, "sha512" => 128, _ => throw new InvalidDataException("不支持的模组校验算法。") };
                var value = hash?.GetValue<string>() ?? "";
                if (value.Length != length || !value.All(Uri.IsHexDigit)) throw new InvalidDataException("模组校验值无效。");
            }
        }
        return record;
    }
    private static HashSet<string> Ids(JsonObject record, string key) => record[key]?.AsArray().Select(node => node!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
    private static bool Enabled(JsonNode mod) => !Text(mod["file"], "path").EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
    private async Task<bool> Intact(GameInstance instance, JsonNode mod, CancellationToken ct)
    {
        var file = mod["file"]!; var path = Storage.Child(Game(instance), Text(file, "path"));
        foreach (var (algorithm, hash) in file["hashes"]!.AsObject())
            if (!await Downloader.ValidAsync(path, hash!.GetValue<string>(), file["size"]!.GetValue<long>(), algorithm.ToUpperInvariant(), ct)) return false;
        return true;
    }
    private async Task<IReadOnlyList<ManagedModInfo>> List(JsonObject record, GameInstance instance, CancellationToken ct)
    {
        var pinned = Ids(record, "pinned"); var pack = Ids(record, "pack_mods"); var result = new List<ManagedModInfo>();
        foreach (var (id, mod) in record["mods"]!.AsObject())
        {
            ct.ThrowIfCancellationRequested(); var version = mod!["version"]!;
            result.Add(new(id, Text(version, "name"), Text(version, "version_number"), Text(mod["file"], "path"), Enabled(mod), pinned.Contains(id), pack.Contains(id), await Intact(instance, mod, ct)));
        }
        return result;
    }
    public Task<IReadOnlyList<ManagedModInfo>> ListAsync(GameInstance instance, CancellationToken ct = default) => List(Read(instance), instance, ct);
    public bool IsManaged(GameInstance instance, string path) => Find(Read(instance), instance, path) is not null;
    private KeyValuePair<string, JsonNode?>? Find(JsonObject record, GameInstance instance, string path)
    {
        var full = Path.GetFullPath(path);
        foreach (var item in record["mods"]!.AsObject())
            if (string.Equals(Storage.Child(Game(instance), Text(item.Value?["file"], "path")), full, StringComparison.OrdinalIgnoreCase)) return item;
        return null;
    }
    public bool IsLocked(GameInstance instance, string path)
    {
        var record = Read(instance); var item = Find(record, instance, path);
        return item is not null && Ids(record, "pinned").Contains(item.Value.Key);
    }
    public bool SetLocked(GameInstance instance, string path, bool locked)
    {
        var record = Read(instance); var item = Find(record, instance, path); if (item is null) return false;
        var pinned = Ids(record, "pinned"); if (locked) pinned.Add(item.Value.Key); else pinned.Remove(item.Value.Key);
        record["pinned"] = new JsonArray(pinned.Select(id => JsonValue.Create(id) as JsonNode).ToArray());
        Storage.Write(RegistryPath(instance), record); return true;
    }
    private static List<string> DependencyIssues(JsonObject mods)
    {
        var active = mods.Where(item => Enabled(item.Value!)).Select(item => item.Value!["version"]!).ToArray(); var errors = new List<string>();
        foreach (var version in active)
            foreach (var dependency in version["dependencies"]?.AsArray() ?? [])
            {
                var project = dependency?["project_id"]?.GetValue<string>(); var id = dependency?["version_id"]?.GetValue<string>();
                var present = (project is not null || id is not null) && active.Any(candidate => (project is null || Text(candidate, "project_id") == project) && (id is null || Text(candidate, "id") == id));
                var type = dependency?["dependency_type"]?.GetValue<string>();
                if (type == "required" && !present || type == "incompatible" && present)
                    errors.Add(Text(version, "name") + (type == "required" ? "：缺少必需依赖或依赖版本不符 " : "：与已安装模组冲突 ") + (id ?? project ?? dependency?["file_name"]?.GetValue<string>() ?? "未知依赖"));
            }
        return errors;
    }
    public async Task<ContentAudit> CheckAsync(GameInstance instance, CancellationToken ct = default)
    {
        var record = Read(instance); var mods = await List(record, instance, ct); var errors = DependencyIssues(record["mods"]!.AsObject()); var warnings = new List<string>();
        var metadata = workspace.Minecraft.ReadVersion(instance.VersionId);
        var minecraft = metadata["jar"]?.GetValue<string>() ?? metadata["inheritsFrom"]?.GetValue<string>() ?? instance.VersionId;
        foreach (var info in mods)
        {
            if (!info.Intact) errors.Add(info.Name + "：文件缺失、被修改或校验失败。");
            if (!info.Enabled) continue;
            var version = record["mods"]![info.ProjectId]!["version"]!;
            if (version["game_versions"] is JsonArray games && games.Count > 0 && !games.Any(node => node?.GetValue<string>() == minecraft)) errors.Add(info.Name + "：不支持当前 Minecraft " + minecraft);
            if (version["loaders"] is JsonArray loaders && loaders.Count > 0 && !loaders.Any(node => string.Equals(node?.GetValue<string>(), instance.Loader, StringComparison.OrdinalIgnoreCase))) errors.Add(info.Name + "：加载器与当前实例不匹配。");
        }
        var known = mods.Select(info => Path.GetFullPath(Storage.Child(Game(instance), info.RelativePath))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unmanaged = Storage.Files(Storage.Child(Game(instance), "mods")).Count(path => path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && !known.Contains(Path.GetFullPath(path)));
        if (unmanaged > 0) warnings.Add($"另有 {unmanaged} 个未登记 JAR，受管项目依赖检查不包含这些文件。");
        warnings.Add("此报告按项目记录检查依赖与目标版本，尚未包含所有 JAR 内声明的版本范围、Java 约束或运行期兼容性。");
        return new(errors, warnings);
    }
    public async Task<ModRemovalPlan> PlanRemovalAsync(GameInstance instance, IEnumerable<string> projectIds, CancellationToken ct = default)
    {
        var record = Read(instance); var selected = projectIds.ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0 || selected.Any(id => !record["mods"]!.AsObject().ContainsKey(id))) throw new ArgumentException("请选择仍登记在实例中的模组。");
        var remaining = record["mods"]!.DeepClone().AsObject(); foreach (var id in selected) remaining.Remove(id);
        var issues = DependencyIssues(remaining); if (issues.Count > 0) throw new InvalidOperationException("卸载会破坏依赖或实例已有冲突，请先处理：\n" + string.Join('\n', issues));
        var mods = (await List(record, instance, ct)).Where(mod => selected.Contains(mod.ProjectId)).ToArray();
        foreach (var mod in mods) if (!mod.Intact && File.Exists(Storage.Child(Game(instance), mod.RelativePath))) throw new IOException(mod.Name + " 已被修改，保留文件并停止卸载。");
        return new(mods, record.ToJsonString(Storage.Json), workspace.Settings.GameDirectory, JsonSerializer.Serialize(instance, Storage.Json));
    }
    public async Task<string> RemoveAsync(GameInstance instance, ModRemovalPlan plan, CancellationToken ct = default)
    {
        workspace.RequireGameDirectory(plan.Root);
        if (JsonSerializer.Serialize(instance, Storage.Json) != plan.Instance || JsonSerializer.Serialize(workspace.Instances.List().FirstOrDefault(item => item.Id == instance.Id), Storage.Json) != plan.Instance) throw new IOException("实例信息已变化，请重新预览卸载。");
        var record = Read(instance); if (record.ToJsonString(Storage.Json) != plan.Registry) throw new IOException("管理记录已变化，请重新预览卸载。");
        var ids = plan.Mods.Select(mod => mod.ProjectId).ToArray(); await PlanRemovalAsync(instance, ids, ct);
        await workspace.Instances.BackupAsync(instance, ct);
        if (Read(instance).ToJsonString(Storage.Json) != plan.Registry) throw new IOException("备份期间管理记录已变化，请重新预览。");
        foreach (var mod in plan.Mods)
        {
            var path = Storage.Child(Game(instance), mod.RelativePath);
            if (File.Exists(path) && !await Intact(instance, record["mods"]![mod.ProjectId]!, ct)) throw new IOException("模组在预览后发生变化。");
        }
        var trash = Storage.Child(Game(instance), ".nscl/trash/mods/" + Guid.NewGuid().ToString("N"));
        var moved = new List<(string Source, string Target)>();
        ct.ThrowIfCancellationRequested();
        try
        {
            foreach (var mod in plan.Mods)
            {
                var source = Storage.Child(Game(instance), mod.RelativePath); var target = Storage.Child(trash, mod.RelativePath);
                if (File.Exists(source)) { Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Move(source, target); moved.Add((source, target)); }
                record["mods"]!.AsObject().Remove(mod.ProjectId);
            }
            foreach (var key in new[] { "pinned", "pack_mods" }) record[key] = new JsonArray(Ids(record, key).Except(ids).Select(id => JsonValue.Create(id) as JsonNode).ToArray());
            if (record["pack"]?["files"] is JsonArray files)
                foreach (var file in files.ToArray()) if (plan.Mods.Any(mod => file?["path"]?.GetValue<string>() == mod.RelativePath)) files.Remove(file);
            Storage.Write(RegistryPath(instance), record);
        }
        catch { foreach (var move in moved.AsEnumerable().Reverse()) File.Move(move.Target, move.Source); throw; }
        return trash;
    }
    public async Task SetEnabledAsync(GameInstance instance, string path, bool enabled, CancellationToken ct = default)
    {
        var record = Read(instance); var item = Find(record, instance, path);
        var before = record.ToJsonString(Storage.Json);
        var root = Game(instance); var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (!relative.StartsWith("mods/", StringComparison.Ordinal) || !(relative.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("只能切换此实例的 JAR 模组。");
        var source = Storage.Child(root, relative); var currentlyEnabled = !relative.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
        if (currentlyEnabled == enabled) return;
        var next = enabled ? relative[..^".disabled".Length] : relative + ".disabled"; var target = Storage.Child(root, next);
        if (item is not null)
        {
            if (!await Intact(instance, item.Value.Value!, ct)) throw new IOException("受管模组文件已修改，启停已停止。");
            if (Read(instance).ToJsonString(Storage.Json) != before) throw new IOException("管理记录已变化，请刷新列表。");
            item.Value.Value!["file"]!["path"] = next;
            var errors = DependencyIssues(record["mods"]!.AsObject()); if (errors.Count > 0) throw new InvalidOperationException("启停会破坏依赖或存在冲突：\n" + string.Join('\n', errors));
        }
        ct.ThrowIfCancellationRequested();
        File.Move(source, target);
        try { if (item is not null) Storage.Write(RegistryPath(instance), record); }
        catch { File.Move(target, source); throw; }
    }
}
