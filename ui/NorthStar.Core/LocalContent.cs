using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public sealed record LocalMod(string Path, string Name, string Version, bool Enabled, bool Locked);
public sealed record ModUpdate(LocalMod Mod, string ExpectedHash, string VersionId, string Url, string FileName, string Hash, long Size);

public sealed class LocalContentService(LauncherWorkspace workspace)
{
    private string LockPath(GameInstance instance) => Storage.Child(workspace.DataDirectory, "mod-locks/" + GameDirectories.Key(workspace.Settings.GameDirectory) + "/" + Storage.Id(instance.Id) + ".json");
    internal static void MigrateLegacyLocks(string dataDirectory, string gameDirectory)
    {
        var directory = Storage.Child(dataDirectory, "mod-locks");
        if (!Directory.Exists(directory)) return;
        var legacy = Directory.EnumerateFiles(directory, "*.json").ToArray();
        if (legacy.Length == 0) return;
        var marker = Storage.Child(directory, ".legacy-root");
        var originalRoot = Storage.Read(marker, () => GameDirectories.Normalize(gameDirectory));
        var key = GameDirectories.Key(originalRoot);
        if (!File.Exists(marker)) Storage.Write(marker, originalRoot);
        foreach (var file in legacy)
        {
            var id = Storage.Id(Path.GetFileNameWithoutExtension(file));
            var target = Storage.Child(directory, key + "/" + id + ".json");
            if (!File.Exists(target)) Storage.Write(target, Storage.Read(file, () => new HashSet<string>()));
        }
    }
    public async Task ImportAsync(GameInstance instance, string source, CancellationToken ct = default)
    {
        if (!source.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || !File.Exists(source)) throw new InvalidDataException("请选择本地 JAR 模组。");
        using (var archive = ZipFile.OpenRead(source))
        {
            var optifine = archive.GetEntry("optifine/Installer.class") is not null;
            var metadata = workspace.Minecraft.ReadVersion(instance.VersionId);
            var version = metadata["jar"]?.GetValue<string>() ?? metadata["inheritsFrom"]?.GetValue<string>() ?? instance.VersionId;
            if (optifine)
            {
                if (instance.Loader != "Forge" || !Path.GetFileName(source).Replace("preview_", "").StartsWith($"OptiFine_{version}_HD_", StringComparison.Ordinal)) throw new InvalidDataException("OptiFine 文件名必须匹配当前 Minecraft 版本，且只能导入已核对兼容性的 Forge 实例。");
            }
            else if (archive.GetEntry("fabric.mod.json") is null && archive.GetEntry("quilt.mod.json") is null && archive.GetEntry("META-INF/mods.toml") is null && archive.GetEntry("META-INF/neoforge.mods.toml") is null && archive.GetEntry("mcmod.info") is null) throw new InvalidDataException("此 JAR 没有可识别的模组元数据。");
        }
        var target = Storage.Child(workspace.Instances.GameDirectory(instance), "mods/" + Path.GetFileName(source));
        if (File.Exists(target)) throw new IOException("同名模组已存在。");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using var input = File.OpenRead(source);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        try { await input.CopyToAsync(output, ct); }
        catch { output.Close(); if (File.Exists(target)) File.Delete(target); throw; }
    }
    public IReadOnlyList<LocalMod> List(GameInstance instance)
    {
        var directory = Path.Combine(workspace.Instances.GameDirectory(instance), "mods");
        var locks = Storage.Read(LockPath(instance), () => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var mods = new List<LocalMod>();
        if (!Directory.Exists(directory)) return mods;
        foreach (var path in Storage.Files(directory).Where(p => p.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)))
        {
            var name = Path.GetFileName(path); var version = "未知版本";
            try
            {
                using var zip = ZipFile.OpenRead(path);
                var entry = zip.GetEntry("fabric.mod.json") ?? zip.GetEntry("quilt.mod.json");
                if (entry is not null && entry.Length < 1024 * 1024)
                {
                    using var reader = new StreamReader(entry.Open()); var metadata = JsonNode.Parse(reader.ReadToEnd())!;
                    if (metadata["quilt_loader"] is JsonNode quilt) metadata = quilt;
                    name = metadata["name"]?.GetValue<string>() ?? metadata["metadata"]?["name"]?.GetValue<string>() ?? metadata["id"]?.GetValue<string>() ?? name;
                    version = metadata["version"]?.GetValue<string>() ?? version;
                }
                else
                {
                    var toml = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
                    if (toml is not null && toml.Length < 1024 * 1024)
                    {
                        using var reader = new StreamReader(toml.Open()); var text = reader.ReadToEnd();
                        var title = System.Text.RegularExpressions.Regex.Match(text, "(?m)^\\s*displayName\\s*=\\s*\"([^\"]+)\"");
                        var v = System.Text.RegularExpressions.Regex.Match(text, "(?m)^\\s*version\\s*=\\s*\"([^\"]+)\"");
                        if (title.Success) name = title.Groups[1].Value; if (v.Success) version = v.Groups[1].Value;
                    }
                }
            }
            catch (InvalidDataException) { version = "无法读取 JAR"; }
            mods.Add(new(path, name, version, !path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase), locks.Contains(Path.GetFileName(path).Replace(".disabled", "")) || new ManagedContentService(workspace).IsLocked(instance, path)));
        }
        return mods;
    }
    public void SetLocked(GameInstance instance, LocalMod mod, bool locked)
    {
        if (new ManagedContentService(workspace).SetLocked(instance, mod.Path, locked)) return;
        var list = Storage.Read(LockPath(instance), () => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var name = Path.GetFileName(mod.Path).Replace(".disabled", "");
        if (locked) list.Add(name); else list.Remove(name); Storage.Write(LockPath(instance), list);
    }
    public async Task<IReadOnlyList<ModUpdate>> UpdatesAsync(GameInstance instance, CancellationToken ct = default)
    {
        var mods = List(instance).Where(m => m.Enabled && !m.Locked).ToArray();
        var hashes = new Dictionary<string, LocalMod>();
        foreach (var mod in mods)
        {
            await using var stream = File.OpenRead(mod.Path);
            hashes[Convert.ToHexStringLower(await SHA512.HashDataAsync(stream, ct))] = mod;
        }
        if (hashes.Count == 0) return [];
        var metadata = workspace.Minecraft.ReadVersion(instance.VersionId);
        var gameVersion = metadata["jar"]?.GetValue<string>() ?? metadata["inheritsFrom"]?.GetValue<string>() ?? instance.VersionId;
        using var http = new HttpClient(); http.DefaultRequestHeaders.UserAgent.ParseAdd("NorthStar/0.2");
        using var response = await http.PostAsJsonAsync("https://api.modrinth.com/v2/version_files/update", new { hashes = hashes.Keys.ToArray(), algorithm = "sha512", loaders = new[] { instance.Loader.ToLowerInvariant() }, game_versions = new[] { gameVersion } }, ct);
        response.EnsureSuccessStatusCode();
        var updates = (await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct))!;
        var result = new List<ModUpdate>();
        foreach (var (hash, version) in updates)
        {
            if (!hashes.TryGetValue(hash, out var mod)) continue;
            var file = version!["files"]!.AsArray().FirstOrDefault(f => f?["primary"]?.GetValue<bool>() == true) ?? version["files"]!.AsArray().First();
            var nextHash = file!["hashes"]!["sha512"]!.GetValue<string>();
            if (nextHash.Equals(hash, StringComparison.OrdinalIgnoreCase)) continue;
            if (new ManagedContentService(workspace).IsManaged(instance, mod.Path)) throw new InvalidOperationException("发现受管模组更新；完整受管更新事务尚未迁入，当前未更改文件。请勿使用不更新管理记录的替换流程。");
            var filename = file["filename"]!.GetValue<string>(); Storage.Child(Path.GetDirectoryName(mod.Path)!, filename);
            result.Add(new(mod, hash, version["id"]!.GetValue<string>(), file["url"]!.GetValue<string>(), filename, nextHash, file["size"]!.GetValue<long>()));
        }
        return result;
    }
    public async Task ApplyUpdatesAsync(GameInstance instance, IReadOnlyList<ModUpdate> updates, CancellationToken ct = default)
    {
        await workspace.Instances.BackupAsync(instance, ct);
        var staging = Storage.Child(workspace.Settings.GameDirectory, ".nscl/mod-updates/" + Guid.NewGuid().ToString("N"));
        foreach (var update in updates)
        {
            if (new ManagedContentService(workspace).IsManaged(instance, update.Mod.Path)) throw new InvalidOperationException("受管模组须使用同步更新管理记录的更新流程。");
            if (!await Downloader.ValidAsync(update.Mod.Path, update.ExpectedHash, null, "SHA512", ct)) throw new IOException("模组文件在预览后发生变化，请重新检查更新。");
            if (List(instance).FirstOrDefault(m => m.Path == update.Mod.Path)?.Locked == true) throw new InvalidOperationException("模组已锁定，更新已停止。");
            await workspace.Downloader.FileAsync(new(update.Url, Storage.Child(staging, update.FileName), update.Hash, update.Size, "SHA512"), ct);
            var target = Storage.Child(Path.GetDirectoryName(update.Mod.Path)!, update.FileName);
            if (File.Exists(target) && !target.Equals(update.Mod.Path, StringComparison.OrdinalIgnoreCase)) throw new IOException("新版本文件名与已有模组冲突。");
        }
        ct.ThrowIfCancellationRequested();
        foreach (var update in updates)
        {
            var target = Storage.Child(Path.GetDirectoryName(update.Mod.Path)!, update.FileName);
            var old = Storage.Child(staging, "previous/" + Path.GetFileName(update.Mod.Path));
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            File.Move(update.Mod.Path, old);
            try { File.Move(Storage.Child(staging, update.FileName), target); }
            catch { File.Move(old, update.Mod.Path); throw; }
        }
    }
}
