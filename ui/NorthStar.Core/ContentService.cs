using System.IO.Compression;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public sealed record ContentProject(string Id, string Title, string Type, string Description, long Downloads);
public sealed record ContentVersion(string Id, string Name, string ProjectId);
public sealed class ContentService(Downloader downloader, LauncherSettings settings)
{
    private const string Api = "https://api.modrinth.com/v2";
    public async Task<string> ExportPackAsync(GameInstance instance, string destination, bool includeSaves = false, CancellationToken ct = default)
    {
        if (File.Exists(destination)) throw new IOException("导出文件已存在。");
        var game = new InstanceStore(settings.GameDirectory).GameDirectory(instance);
        var version = new MinecraftService(settings, downloader).ReadVersion(instance.VersionId);
        var minecraft = version["jar"]?.GetValue<string>() ?? version["inheritsFrom"]?.GetValue<string>() ?? instance.VersionId;
        var dependencies = new JsonObject { ["minecraft"] = minecraft };
        var loader = instance.Loader.Split(' ')[0];
        foreach (var library in version["libraries"]?.AsArray() ?? [])
        {
            var name = library?["name"]?.GetValue<string>() ?? "";
            if (name.StartsWith("net.fabricmc:fabric-loader:")) dependencies["fabric-loader"] = name.Split(':')[2];
            if (name.StartsWith("org.quiltmc:quilt-loader:")) dependencies["quilt-loader"] = name.Split(':')[2];
            if (name.StartsWith("net.minecraftforge:forge:")) dependencies["forge"] = name.Split(':')[2].Replace(minecraft + "-", "");
            if (name.StartsWith("net.neoforged:neoforge:")) dependencies["neoforge"] = name.Split(':')[2];
        }
        var manifest = new JsonObject { ["formatVersion"] = 1, ["game"] = "minecraft", ["versionId"] = "1.0.0", ["name"] = instance.Name, ["dependencies"] = dependencies, ["files"] = new JsonArray() };
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        try
        {
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("modrinth.index.json");
                using (var writer = new StreamWriter(entry.Open())) await writer.WriteAsync(manifest.ToJsonString(Storage.Json));
                foreach (var folder in new[] { "mods", "config", "defaultconfigs", "resourcepacks", "shaderpacks", "kubejs", "scripts" }.Concat(includeSaves ? ["saves"] : Array.Empty<string>()))
                    foreach (var path in Storage.Files(Path.Combine(game, folder)))
                    {
                        ct.ThrowIfCancellationRequested();
                        var relative = Path.GetRelativePath(game, path).Replace('\\', '/');
                        if (Path.GetFileName(path).StartsWith(".env") || path.EndsWith(".lock")) continue;
                        archive.CreateEntryFromFile(path, "overrides/" + relative, CompressionLevel.Fastest);
                    }
            }
            File.Move(temporary, destination, overwrite: false); return destination;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public async Task<string> DownloadPackAsync(string project, CancellationToken ct = default)
    {
        var versions = JsonNode.Parse(await downloader.TextAsync($"{Api}/project/{Uri.EscapeDataString(project)}/version", ct))!.AsArray();
        var version = versions.FirstOrDefault() ?? throw new InvalidOperationException("整合包没有可用版本。");
        var file = version["files"]!.AsArray().FirstOrDefault(f => f?["primary"]?.GetValue<bool>() == true) ?? version["files"]!.AsArray().First();
        var hash = file!["hashes"]!["sha512"]!.GetValue<string>();
        var path = Storage.Child(Storage.DefaultDataDirectory, "downloads/" + Storage.Id(version["id"]!.GetValue<string>()) + ".mrpack");
        await downloader.FileAsync(new(file["url"]!.GetValue<string>(), path, hash, file["size"]!.GetValue<long>(), "SHA512"), ct);
        return path;
    }
    public async Task<IReadOnlyList<ContentProject>> SearchAsync(string query, string type, CancellationToken ct = default)
    {
        var facets = System.Text.Json.JsonSerializer.Serialize(new[] { new[] { "project_type:" + type } });
        var result = await downloader.JsonAsync($"{Api}/search?query={Uri.EscapeDataString(query)}&facets={Uri.EscapeDataString(facets)}&limit=30", ct);
        return result["hits"]!.AsArray().Select(p => new ContentProject(p!["project_id"]!.GetValue<string>(), p["title"]!.GetValue<string>(), p["project_type"]!.GetValue<string>(), p["description"]!.GetValue<string>(), p["downloads"]!.GetValue<long>())).ToArray();
    }
    public async Task InstallAsync(string project, string type, GameInstance instance, IProgress<DownloadProgress>? progress, CancellationToken ct = default)
    {
        var visited = new HashSet<string>();
        var directory = new InstanceStore(settings.GameDirectory).GameDirectory(instance);
        var metadata = new MinecraftService(settings, downloader).ReadVersion(instance.VersionId);
        var baseVersion = metadata["jar"]?.GetValue<string>() ?? metadata["inheritsFrom"]?.GetValue<string>() ?? instance.VersionId;
        var gameVersions = Uri.EscapeDataString(System.Text.Json.JsonSerializer.Serialize(new[] { baseVersion }));
        var loaders = Uri.EscapeDataString(System.Text.Json.JsonSerializer.Serialize(new[] { instance.Loader.Split(' ')[0].ToLowerInvariant() }));
        async Task InstallProject(string id, string? versionId = null)
        {
            if (!visited.Add(versionId ?? id)) return;
            JsonObject version;
            if (versionId is not null) version = await downloader.JsonAsync($"{Api}/version/{Uri.EscapeDataString(versionId)}", ct);
            else
            {
                var suffix = type == "mod" ? "&loaders=" + loaders : "";
                var versions = JsonNode.Parse(await downloader.TextAsync($"{Api}/project/{Uri.EscapeDataString(id)}/version?game_versions={gameVersions}{suffix}", ct))!.AsArray();
                version = versions.FirstOrDefault()?.AsObject() ?? throw new InvalidOperationException("没有兼容当前实例的内容版本。");
            }
            foreach (var dependency in version["dependencies"]?.AsArray() ?? [])
                if (dependency?["dependency_type"]?.GetValue<string>() == "required")
                    await InstallProject(dependency["project_id"]?.GetValue<string>() ?? "", dependency["version_id"]?.GetValue<string>());
            var file = version["files"]!.AsArray().FirstOrDefault(f => f?["primary"]?.GetValue<bool>() == true) ?? version["files"]!.AsArray().First();
            var filename = file!["filename"]!.GetValue<string>();
            var folder = type switch { "mod" => "mods", "resourcepack" => "resourcepacks", "shader" => "shaderpacks", _ => throw new NotSupportedException("整合包请通过本地 .mrpack 导入。") };
            var hash = file["hashes"]?["sha512"]?.GetValue<string>() ?? throw new InvalidDataException("内容缺少校验信息。");
            progress?.Report(new("安装 " + filename));
            var target = Storage.Child(directory, folder + "/" + filename);
            if (File.Exists(target) && !await Downloader.ValidAsync(target, hash, null, "SHA512", ct)) throw new IOException("同名内容已存在，安装未覆盖原文件。");
            await downloader.FileAsync(new(file["url"]!.GetValue<string>(), target, hash, file["size"]!.GetValue<long>(), "SHA512"), ct);
        }
        await InstallProject(project);
    }
    public async Task<GameInstance> ImportPackAsync(string path, IProgress<DownloadProgress>? progress, CancellationToken ct = default, bool register = true)
    {
        using var archive = ZipFile.OpenRead(path);
        using var stream = archive.GetEntry("modrinth.index.json")?.Open() ?? throw new InvalidDataException("此文件不是 Modrinth 整合包。");
        var manifest = (await JsonNode.ParseAsync(stream, cancellationToken: ct))!.AsObject();
        if (manifest["game"]?.GetValue<string>() != "minecraft" || manifest["formatVersion"]?.GetValue<int>() != 1) throw new InvalidDataException("不支持的整合包格式。");
        var dependencies = manifest["dependencies"]!.AsObject();
        var versionId = dependencies["minecraft"]!.GetValue<string>();
        var minecraft = new MinecraftService(settings, downloader);
        var version = (await minecraft.VersionsAsync(ct)).FirstOrDefault(v => v.Id == versionId) ?? throw new InvalidDataException("整合包 Minecraft 版本不存在。");
        var installedId = await minecraft.InstallAsync(version, "原版", progress, ct);
        var loader = "原版";
        foreach (var (key, title) in new[] { ("fabric-loader", "Fabric"), ("quilt-loader", "Quilt"), ("forge", "Forge"), ("neoforge", "NeoForge") })
            if (dependencies[key]?.GetValue<string>() is string selected)
            {
                installedId = await minecraft.InstallLoaderAsync(versionId, title, title == "Forge" && !selected.StartsWith(versionId + "-") ? versionId + "-" + selected : selected, progress, ct);
                loader = title;
            }
        var instance = new GameInstance { Id = "pack-" + Guid.NewGuid().ToString("N"), Name = manifest["name"]!.GetValue<string>(), VersionId = installedId, Loader = loader, Group = "整合包" };
        if (!register) instance.GamePath = Storage.Child(settings.GameDirectory, ".nscl/pack-preview/" + instance.Id);
        var store = new InstanceStore(settings.GameDirectory);
        var destination = store.GameDirectory(instance);
        var stage = Storage.Child(settings.GameDirectory, ".nscl/staging/" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var files = new List<DownloadFile>();
        if (archive.Entries.Count > 200000 || archive.Entries.Sum(e => e.Length) > 32L * 1024 * 1024 * 1024) throw new InvalidDataException("整合包解压规模超出限制。");
        foreach (var file in manifest["files"]!.AsArray())
        {
            if (file?["env"]?["client"]?.GetValue<string>() == "unsupported") continue;
            var url = file!["downloads"]!.AsArray().Select(n => n!.GetValue<string>()).FirstOrDefault(u => Downloader.WebUri(u).Host is "cdn.modrinth.com" or "github.com") ?? throw new InvalidDataException("整合包包含不支持的下载来源。");
            files.Add(new(url, Storage.Child(stage, file["path"]!.GetValue<string>()), file["hashes"]!["sha1"]!.GetValue<string>(), file["fileSize"]!.GetValue<long>()));
        }
        await downloader.FilesAsync(files, progress, ct);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            var prefix = entry.FullName.StartsWith("client-overrides/") ? "client-overrides/" : entry.FullName.StartsWith("overrides/") ? "overrides/" : null;
            if (prefix is null) continue;
            var target = Storage.Child(stage, entry.FullName[prefix.Length..]);
            if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000) throw new InvalidDataException("整合包包含链接。");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = entry.Open();
            await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
            await input.CopyToAsync(output, ct);
        }
        ct.ThrowIfCancellationRequested();
        var receiptFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Storage.Files(stage))
        {
            await using var input = File.OpenRead(file);
            receiptFiles[Path.GetRelativePath(stage, file).Replace('\\', '/')] = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(input, ct));
        }
        Storage.Write(Path.Combine(stage, ".nscl-pack.json"), new PackReceipt(instance.Name, manifest["versionId"]?.GetValue<string>() ?? "", receiptFiles));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Directory.Move(stage, destination);
        if (register) store.Save(instance);
        return instance;
    }
}
