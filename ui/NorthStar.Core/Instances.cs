using System.IO.Compression;
using System.Text.Json.Serialization;

namespace NorthStar.Core;

public sealed class GameInstance
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    [JsonPropertyName("version_id")] public string VersionId { get; set; } = "";
    public string Isolation { get; set; } = "isolated";
    public string Group { get; set; } = "日常游玩";
    public bool Pinned { get; set; }
    [JsonPropertyName("java_path")] public string? JavaPath { get; set; }
    public uint? Memory { get; set; }
    [JsonPropertyName("last_played")] public long? LastPlayed { get; set; }
    public string? GamePath { get; set; }
    public string Loader { get; set; } = "原版";
    public LaunchOptions? Launch { get; set; }
    [JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? AdditionalData { get; set; }
}

public sealed partial class InstanceStore(string root, string? backupDirectory = null)
{
    public static readonly string[] ContentDirectories = ["mods", "config", "defaultconfigs", "kubejs", "scripts", "resourcepacks", "shaderpacks", "resources", "patchouli_books", "global_packs", "saves", "screenshots", ContentScopes.DisabledRoot];
    public static readonly string[] ContentFiles = ["options.txt", "optionsof.txt", "optionsshaders.txt", "servers.dat", "servers.dat_old", "icon.png", "pack.png", ".nscl-content.json", ".nscl-pack.json"];
    public string Root { get; } = Path.GetFullPath(root);
    public string Metadata(GameInstance instance) => Storage.Child(Root, $"instances/{Storage.Id(instance.Id)}/nscl-instance.json");
    public string GameDirectory(GameInstance instance) => instance.GamePath is not null ? Path.GetFullPath(instance.GamePath) : instance.Isolation switch
    {
        "shared" => Root,
        "version" => Storage.Child(Root, $"versions/{Storage.Id(instance.VersionId)}"),
        _ => Storage.Child(Root, $"instances/{Storage.Id(instance.Id)}")
    };
    public IReadOnlyList<GameInstance> List()
    {
        var items = new List<GameInstance>();
        var folder = Path.Combine(Root, "instances");
        if (Directory.Exists(folder))
            foreach (var path in Directory.EnumerateDirectories(folder).Select(p => Path.Combine(p, "nscl-instance.json")).Where(File.Exists))
            {
                var item = Storage.Read(path, () => new GameInstance());
                Storage.Id(item.Id); Storage.Id(item.VersionId);
                if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), item.Id, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("实例 ID 与目录不一致。");
                item.Loader = DetectLoader(item.VersionId, item.Loader);
                items.Add(item);
            }
        var versions = Path.Combine(Root, "versions");
        if (Directory.Exists(versions))
            foreach (var dir in Directory.EnumerateDirectories(versions))
            {
                var id = Path.GetFileName(dir);
                if (!File.Exists(Path.Combine(dir, id + ".json")) || items.Any(i => i.VersionId == id)) continue;
                if (File.Exists(Storage.Child(Root, "instances/external-" + id + ".deleted"))) continue;
                items.Add(new() { Id = "external-" + id, Name = id, VersionId = id, Isolation = "version", Group = "已有游戏", Loader = DetectLoader(id, "原版") });
            }
        return items;
    }
    private string DetectLoader(string id, string current)
    {
        var path = Storage.Child(Root, $"versions/{Storage.Id(id)}/{id}.json");
        if (!File.Exists(path)) return current;
        try
        {
            var version = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path));
            var names = version?["libraries"]?.AsArray().Select(n => n?["name"]?.GetValue<string>() ?? "").ToArray() ?? [];
            if (names.Any(n => n.StartsWith("net.fabricmc:fabric-loader:"))) return "Fabric";
            if (names.Any(n => n.StartsWith("org.quiltmc:quilt-loader:"))) return "Quilt";
            if (names.Any(n => n.StartsWith("net.neoforged:"))) return "NeoForge";
            if (names.Any(n => n.StartsWith("net.minecraftforge:forge:"))) return "Forge";
            return current;
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Keep damaged installations visible so the health report can explain the metadata failure.
            return current;
        }
    }
    public void Save(GameInstance instance)
    {
        Storage.Id(instance.Id); Storage.Id(instance.VersionId);
        if (instance.Isolation is not ("isolated" or "shared" or "version")) throw new ArgumentException("实例隔离类型无效。");
        if (instance.Id.StartsWith("pack-", StringComparison.Ordinal) && instance.Isolation != "isolated") throw new ArgumentException("整合包必须使用独立目录。");
        instance.Launch?.Validate();
        if (string.IsNullOrWhiteSpace(instance.Name) || instance.Name.Length > 64) throw new ArgumentException("实例名称不能为空且最多 64 字。");
        Directory.CreateDirectory(GameDirectory(instance));
        Storage.Write(Metadata(instance), instance);
    }
    public Task<string> BackupWorldAsync(GameInstance instance, string world, CancellationToken ct = default)
    {
        ValidateWorld(world);
        var directory = Storage.Child(GameDirectory(instance), "saves/" + world);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("所选存档不存在，请刷新存档列表。");
        return BackupAsync(instance, ct, world: world);
    }
    public async Task<string> BackupAsync(GameInstance instance, CancellationToken ct = default, bool automatic = false, bool recovery = false, string? world = null, IReadOnlyList<string>? extraRoots = null)
    {
        if (world is not null)
        {
            ValidateWorld(world);
            if (automatic) throw new ArgumentException("自动备份不能指定单个世界。");
            if (!Directory.Exists(Storage.Child(GameDirectory(instance), "saves/" + world))) throw new DirectoryNotFoundException("所选存档不存在。");
        }
        var directory = GameDirectory(instance);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("实例目录不存在。");
        var extras = ContentScopes.ValidateExtras(extraRoots, automatic || world is not null);
        if (!automatic && world is null) extras = ContentScopes.ValidateExtras(ContentScopes.DiscoverExtras(directory).Concat(extras).Distinct(StringComparer.OrdinalIgnoreCase));
        var roots = world is not null ? new[] { "saves/" + world } : automatic ? new[] { "saves" } : ContentDirectories.Concat(ContentFiles).Concat(extras).ToArray();
        var backupRoot = BackupRoot(instance);
        foreach (var contentRoot in roots)
        {
            var content = Path.GetFullPath(Path.Combine(directory, contentRoot)).TrimEnd(Path.DirectorySeparatorChar);
            if (backupRoot.Equals(content, StringComparison.OrdinalIgnoreCase) || backupRoot.StartsWith(content + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("备份目录不能位于被备份的存档、模组或其他内容目录内。");
        }
        Directory.CreateDirectory(backupRoot);
        var path = Path.Combine(backupRoot, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + "-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
        try
        {
            await Task.Run(() =>
            {
                using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
                var metadata = archive.CreateEntry("_northstar/instance.json");
                using (var writer = new StreamWriter(metadata.Open())) writer.Write(System.Text.Json.JsonSerializer.Serialize(instance, Storage.Json));
                var record = new BackupRecord(Root, Path.GetFullPath(directory), instance.Id, automatic, recovery, automatic || world is not null ? "saves" : "instance", world, extras, !automatic && world is null);
                using (var writer = new StreamWriter(archive.CreateEntry("_northstar/backup.json").Open())) writer.Write(System.Text.Json.JsonSerializer.Serialize(record, Storage.Json));
                foreach (var (relative, isDirectory) in ContentEntries(directory, roots, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    ValidateContentType(relative, isDirectory);
                    if (isDirectory) archive.CreateEntry(relative + "/");
                    else archive.CreateEntryFromFile(Storage.Child(directory, relative), relative, CompressionLevel.Fastest);
                }
            }, ct);
            return path;
        }
        catch { if (File.Exists(path)) File.Delete(path); throw; }
    }
    private static bool IsContent(string relative, IEnumerable<string>? extraRoots = null) => ContentDirectories.Any(root => relative.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) || ContentFiles.Contains(relative, StringComparer.OrdinalIgnoreCase) || (extraRoots ?? []).Any(root => relative.Equals(root, StringComparison.OrdinalIgnoreCase) || relative.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase));
    private static void ValidateContentType(string relative, bool isDirectory)
    {
        ContentScopes.ValidateDisabledEntry(relative, isDirectory);
        if (isDirectory && ContentFiles.Contains(relative, StringComparer.OrdinalIgnoreCase) || !isDirectory && ContentDirectories.Contains(relative, StringComparer.OrdinalIgnoreCase)) throw new InvalidDataException("备份内容的文件与目录类型不匹配。");
    }
    private static IEnumerable<(string Relative, bool Directory)> ContentEntries(string directory, IEnumerable<string> roots, CancellationToken ct)
    {
        var pending = new Stack<(string Relative, int Depth)>(roots.Select(root => (root, 0))); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out var item))
        {
            ct.ThrowIfCancellationRequested();
            if (item.Depth > 64 || seen.Count >= 200000) throw new InvalidDataException("备份内容层级或条目数超过限制。");
            if (!seen.Add(item.Relative)) continue;
            var path = Storage.Child(directory, item.Relative);
            if (System.IO.Directory.Exists(path))
            {
                yield return (item.Relative, true);
                foreach (var child in System.IO.Directory.EnumerateFileSystemEntries(path)) pending.Push((item.Relative + "/" + Path.GetFileName(child), item.Depth + 1));
            }
            else if (File.Exists(path)) yield return (item.Relative, false);
        }
    }
    public IReadOnlyList<string> Backups(GameInstance instance)
    {
        var directory = BackupRoot(instance);
        return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.zip").OrderDescending().ToArray() : [];
    }
    public async Task RestoreAsync(GameInstance instance, string archive, CancellationToken ct = default)
    {
        var allowed = Backups(instance);
        if (!allowed.Contains(Path.GetFullPath(archive), StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("只能恢复此实例的备份。");
        var record = ReadBackupRecord(instance, archive);
        var staging = Storage.Child(Root, ".nscl/restore/" + Guid.NewGuid().ToString("N"));
        await ExtractAsync(archive, staging, ct);
        if (record?.World is not null) Directory.CreateDirectory(Storage.Child(staging, "saves/" + record.World));
        foreach (var (relative, isDirectory) in ContentEntries(staging, Directory.EnumerateFileSystemEntries(staging).Select(Path.GetFileName).Select(name => name!), ct))
        {
            if (relative is "_northstar/instance.json" or "_northstar/backup.json") continue;
            if (relative == "_northstar" && isDirectory) continue;
            if (relative == ".nscl" && isDirectory && record?.DisabledContent == true) continue;
            ValidateContentType(relative, isDirectory);
            if (ContentScopes.IsDisabledPath(relative) && record?.DisabledContent != true) throw new InvalidDataException("此备份未声明禁用资源范围。");
            var worldRoot = record?.World is null ? null : "saves/" + record.World;
            if (!IsContent(relative, record?.ExtraRoots) && !(isDirectory && ContentDirectories.Contains(relative)) || record?.Scope == "saves" && relative != "saves" && !relative.StartsWith("saves/", StringComparison.Ordinal)) throw new InvalidDataException("备份包含不允许恢复的文件或目录。");
            if (worldRoot is not null && !(relative == "saves" && isDirectory) && relative != worldRoot && !relative.StartsWith(worldRoot + "/", StringComparison.Ordinal)) throw new InvalidDataException("单世界备份包含其他世界或内容。");
        }
        var restoredMetadataPath = Path.Combine(staging, "_northstar", "instance.json");
        var restored = File.Exists(restoredMetadataPath) ? Storage.Read(restoredMetadataPath, () => instance) : instance;
        if (restored.Id != instance.Id) throw new InvalidDataException("备份不属于此实例。");
        Storage.Id(restored.VersionId);
        await BackupAsync(instance, ct, recovery: true, extraRoots: record?.ExtraRoots);
        var directory = GameDirectory(instance);
        var rollback = Storage.Child(Root, ".nscl/restore-rollback/" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rollback);
        var moved = new List<string>();
        var installed = new List<string>();
        var previousVersion = instance.VersionId; var previousLoader = instance.Loader;
        try
        {
            ct.ThrowIfCancellationRequested();
            var roots = record?.World is not null ? new[] { "saves/" + record.World } : record?.Scope == "saves" ? new[] { "saves" } : ContentDirectories.Where(root => root != ContentScopes.DisabledRoot || record?.DisabledContent == true).Concat(ContentFiles).Concat(record?.ExtraRoots ?? []);
            foreach (var name in roots)
            {
                var target = Storage.Child(directory, name);
                if (Directory.Exists(target)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(rollback, name))!); Directory.Move(target, Path.Combine(rollback, name)); moved.Add(name); }
                else if (File.Exists(target)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(rollback, name))!); File.Move(target, Path.Combine(rollback, name)); moved.Add(name); }
                var source = Path.Combine(staging, name);
                if (Directory.Exists(source)) { Directory.CreateDirectory(Path.GetDirectoryName(target)!); Directory.Move(source, target); installed.Add(name); }
                else if (File.Exists(source)) { File.Move(source, target); installed.Add(name); }
            }
            if (record?.Scope != "saves") { instance.VersionId = restored.VersionId; instance.Loader = restored.Loader; }
            Save(instance);
        }
        catch
        {
            instance.VersionId = previousVersion; instance.Loader = previousLoader;
            foreach (var name in installed)
            {
                var target = Path.Combine(directory, name);
                var failed = Path.Combine(staging, name);
                Directory.CreateDirectory(Path.GetDirectoryName(failed)!);
                if (Directory.Exists(target)) Directory.Move(target, failed); else if (File.Exists(target)) File.Move(target, failed);
            }
            foreach (var name in moved)
            {
                var old = Path.Combine(rollback, name);
                if (Directory.Exists(old)) Directory.Move(old, Path.Combine(directory, name)); else File.Move(old, Path.Combine(directory, name));
            }
            throw;
        }
    }
    public async Task<GameInstance> CloneAsync(GameInstance source, string name, CancellationToken ct = default, CloneOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64) throw new ArgumentException("实例名称不能为空且最多 64 字。");
        options ??= new();
        var backup = await BackupAsync(source, ct);
        var instance = new GameInstance { Name = name, VersionId = source.VersionId, Loader = source.Loader, Group = source.Group, JavaPath = source.JavaPath, Memory = source.Memory, Launch = source.Launch is null ? null : System.Text.Json.JsonSerializer.Deserialize<LaunchOptions>(System.Text.Json.JsonSerializer.Serialize(source.Launch, Storage.Json), Storage.Json) };
        var staging = Storage.Child(Root, ".nscl/clone/" + Guid.NewGuid().ToString("N"));
        await ExtractAsync(backup, staging, ct);
        var backupRecord = ReadBackupRecord(source, backup);
        var destination = GameDirectory(instance);
        // Copy only approved content into a new directory. Do not delete excluded source content.
        var selectedDirectories = ContentDirectories.Where(name => (name != "saves" || options.Saves) && (name != "screenshots" || options.Screenshots));
        var selectedFiles = ContentFiles.Where(name => options.Servers || name is not ("servers.dat" or "servers.dat_old"));
        ct.ThrowIfCancellationRequested();
        var prepared = Storage.Child(Root, ".nscl/clone-ready/" + instance.Id);
        Directory.CreateDirectory(prepared);
        foreach (var entry in selectedDirectories.Concat(selectedFiles).Concat(backupRecord?.ExtraRoots ?? []))
        {
            ct.ThrowIfCancellationRequested();
            var path = Storage.Child(staging, entry); var target = Storage.Child(prepared, entry);
            if (Directory.Exists(path) || File.Exists(path)) Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (Directory.Exists(path)) Directory.Move(path, target); else if (File.Exists(path)) File.Move(path, target);
        }
        Storage.Write(Path.Combine(prepared, "nscl-instance.json"), instance);
        ct.ThrowIfCancellationRequested(); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            Storage.Child(Root, Path.GetRelativePath(Root, prepared).Replace('\\', '/'));
            Storage.Child(Root, Path.GetRelativePath(Root, destination).Replace('\\', '/'));
            try { Directory.Move(prepared, destination); break; }
            catch (IOException error) when (attempt < 4 && (error.HResult & 0xffff) is 5 or 32 or 33 && Directory.Exists(prepared) && !Directory.Exists(destination) && !File.Exists(destination))
            {
                // Indexers and scanners can briefly hold the freshly written directory on Windows.
                await Task.Delay(50 * (1 << attempt), ct);
            }
        }
        return instance;
    }
    public string Archive(GameInstance instance)
    {
        if (instance.Isolation != "isolated" || instance.GamePath is not null) throw new InvalidOperationException("共享或外部目录不能整体移除。");
        Save(instance);
        var directory = Path.GetDirectoryName(Metadata(instance))!;
        // Validate the entire tree before moving it, including nested links.
        foreach (var file in Storage.Files(directory)) Storage.Child(directory, Path.GetRelativePath(directory, file).Replace('\\', '/'));
        var trash = Storage.Child(Root, $"trash/archive-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
        Directory.Move(directory, trash);
        return trash;
    }
    public IReadOnlyList<ArchivedInstance> Archived()
    {
        var items = new List<ArchivedInstance>();
        foreach (var archiveRoot in new[] { "trash", "archived-instances" })
        {
            var trash = Storage.Child(Root, archiveRoot);
            if (!Directory.Exists(trash)) continue;
            foreach (var directory in Directory.EnumerateDirectories(trash))
            {
                var entry = Path.GetFileName(directory);
                var metadata = Storage.Child(Root, $"{archiveRoot}/{Storage.Id(entry)}/nscl-instance.json");
                if (!File.Exists(metadata)) continue;
                var instance = Storage.Read(metadata, () => new GameInstance());
                ValidateArchived(instance, archiveRoot);
                items.Add(new(entry, instance) { ArchiveRoot = archiveRoot });
            }
        }
        return items.OrderBy(item => item.Instance.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static void ValidateArchived(GameInstance instance, string archiveRoot)
    {
        Storage.Id(instance.Id); Storage.Id(instance.VersionId);
        var isolationValid = instance.Isolation == "isolated" || archiveRoot == "archived-instances" && instance.Isolation is "shared" or "version";
        if (!isolationValid || instance.GamePath is not null || string.IsNullOrWhiteSpace(instance.Name) || instance.Name.Length > 64)
            throw new InvalidDataException("回收实例的元数据无效。");
        instance.Launch?.Validate();
    }
    public GameInstance RestoreArchived(string entry, string archiveRoot = "trash")
    {
        if (archiveRoot is not ("trash" or "archived-instances")) throw new InvalidDataException("回收目录无效。");
        var source = Storage.Child(Root, $"{archiveRoot}/{Storage.Id(entry)}");
        var metadata = Storage.Child(source, "nscl-instance.json");
        if (!File.Exists(metadata)) throw new InvalidDataException("回收实例缺少元数据。");
        var instance = Storage.Read(metadata, () => new GameInstance());
        ValidateArchived(instance, archiveRoot);
        var target = Path.GetDirectoryName(Metadata(instance))!;
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("同名实例目录已存在，请先处理目录冲突。");
        foreach (var file in Storage.Files(source)) Storage.Child(source, Path.GetRelativePath(source, file).Replace('\\', '/'));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(source, target);
        return instance;
    }
    public static async Task ExtractAsync(string zip, string destination, CancellationToken ct = default)
    {
        using var archive = ZipFile.OpenRead(zip);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var isDirectory = entry.FullName.EndsWith('/');
            var path = Storage.Child(destination, isDirectory ? entry.FullName[..^1] : entry.FullName);
            if (!seen.Add(path) || (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000) throw new InvalidDataException("压缩包包含重复路径或链接。");
            if (isDirectory && entry.Length != 0) throw new InvalidDataException("压缩包目录条目包含数据。");
            if (!isDirectory) files.Add(path);
            total = checked(total + entry.Length);
            if (total > 32L * 1024 * 1024 * 1024) throw new InvalidDataException("压缩包超出解压大小限制。");
            if (File.Exists(path)) throw new IOException("目标文件已存在，解压已停止。");
            if (!isDirectory && Directory.Exists(path)) throw new IOException("目标被同名目录占用，解压已停止。");
        }
        foreach (var path in seen)
            for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                if (files.Contains(parent)) throw new InvalidDataException("压缩包文件与子目录路径冲突。");
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(Storage.Child(destination, entry.FullName[..^1])); continue; }
            var path = Storage.Child(destination, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var input = entry.Open();
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
            await input.CopyToAsync(output, ct);
        }
    }
}

public sealed record CloneOptions(bool Saves = true, bool Screenshots = true, bool Servers = true);

public sealed record ArchivedInstance(string Entry, GameInstance Instance)
{
    public string ArchiveRoot { get; init; } = "trash";
}
