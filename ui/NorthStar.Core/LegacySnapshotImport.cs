using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public sealed partial class InstanceStore
{
    public async Task<string> ImportLegacySnapshotAsync(GameInstance instance, string snapshotDirectory, CancellationToken ct = default)
    {
        if (!Path.IsPathFullyQualified(snapshotDirectory)) throw new ArgumentException("旧快照目录必须为绝对路径。");
        var manifestPath = Storage.Child(snapshotDirectory, "snapshot.json");
        await using var manifestFile = File.OpenRead(manifestPath);
        if (manifestFile.Length > 32 * 1024 * 1024) throw new InvalidDataException("旧快照清单过大。");
        var manifest = (await JsonNode.ParseAsync(manifestFile, cancellationToken: ct))?.AsObject() ?? throw new InvalidDataException("旧快照清单无效。");
        var id = manifest["id"]?.GetValue<string>() ?? throw new InvalidDataException("旧快照缺少 ID。");
        Storage.Id(id);
        if (!id.StartsWith("snapshot-", StringComparison.Ordinal) || Path.GetFileName(Path.TrimEndingDirectorySeparator(snapshotDirectory)) != id) throw new InvalidDataException("旧快照 ID 与目录不匹配。");
        var original = manifest["instance"]?.Deserialize<GameInstance>(Storage.Json) ?? throw new InvalidDataException("旧快照缺少实例信息。");
        Storage.Id(original.Id); Storage.Id(original.VersionId); original.Launch?.Validate();
        var source = manifest["source"]?.GetValue<string>() ?? "";
        if (!Path.IsPathFullyQualified(source) || !string.Equals(Path.GetFullPath(source), Path.GetFullPath(GameDirectory(instance)), StringComparison.OrdinalIgnoreCase) || original.Id != instance.Id || original.Isolation != instance.Isolation)
            throw new InvalidDataException("旧快照属于其他实例或游戏目录。");
        var scope = manifest["scope"]?.GetValue<string>() switch { "Instance" => "instance", "Saves" => "saves", _ => throw new InvalidDataException("旧快照范围无效。") };
        var world = manifest["world"]?.GetValue<string>();
        if (world is not null) { ValidateWorld(world); if (scope != "saves") throw new InvalidDataException("旧单世界范围无效。"); }
        var automatic = manifest["automatic"]?.GetValue<bool>() ?? false;
        var recovery = manifest["recovery"]?.GetValue<bool>() ?? false;
        var pinned = manifest["pinned"]?.GetValue<bool>() ?? false;
        if (automatic && (scope != "saves" || world is not null)) throw new InvalidDataException("旧自动备份范围无效。");
        var extraRoots = ContentScopes.ValidateExtras(manifest["extra_roots"]?.AsArray().Select(value => value?.GetValue<string>() ?? throw new InvalidDataException("旧快照附加根目录无效。")), scope == "saves");
        var entries = manifest["entries"]?.AsArray() ?? throw new InvalidDataException("旧快照缺少文件清单。");
        if (entries.Count > 200000) throw new InvalidDataException("旧快照条目过多。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<(string Relative, string Source, long Size, string? Hash)>(); long total = 0;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var relative = entry?["path"]?.GetValue<string>() ?? throw new InvalidDataException("旧快照条目缺少路径。");
            var path = Storage.Child(snapshotDirectory, "data/" + relative);
            if (!seen.Add(relative) || !IsContent(relative, extraRoots) && !ContentDirectories.Contains(relative) || scope == "saves" && relative != "saves" && !relative.StartsWith("saves/", StringComparison.Ordinal)) throw new InvalidDataException("旧快照含重复或超出范围的路径。");
            if (world is not null && relative != "saves/" + world && !relative.StartsWith("saves/" + world + "/", StringComparison.Ordinal)) throw new InvalidDataException("旧快照含其他世界内容。");
            var size = entry!["size"]?.GetValue<long>() ?? -1; var hash = entry["hash"]?.GetValue<string>();
            ValidateContentType(relative, hash is null);
            if (size < 0 || hash is not null && (hash.Length != 64 || !hash.All(Uri.IsHexDigit))) throw new InvalidDataException("旧快照大小或校验值无效。");
            if (hash is null) { if (size != 0 || !Directory.Exists(path)) throw new InvalidDataException("旧快照目录条目无效。"); }
            else if (!File.Exists(path)) throw new InvalidDataException("旧快照缺少文件。");
            total = checked(total + size); if (total > 32L * 1024 * 1024 * 1024) throw new InvalidDataException("旧快照超出转换大小限制。");
            files.Add((relative, path, size, hash));
        }
        if (total != manifest["bytes"]?.GetValue<long>()) throw new InvalidDataException("旧快照总大小不匹配。");
        var backupRoot = BackupRoot(instance); Directory.CreateDirectory(backupRoot);
        var destination = Storage.Child(backupRoot, "rust-" + id + ".zip");
        if (File.Exists(destination) || File.Exists(destination + ".pinned.json")) throw new IOException("此旧快照已经导入，不能覆盖现有恢复点。");
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var pinPath = destination + ".pinned.json"; var pinCreated = false;
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("_northstar/instance.json").Open())) await writer.WriteAsync(JsonSerializer.Serialize(original, Storage.Json));
                using (var writer = new StreamWriter(zip.CreateEntry("_northstar/backup.json").Open())) await writer.WriteAsync(JsonSerializer.Serialize(new BackupRecord(Root, GameDirectory(instance), instance.Id, automatic, recovery, scope, world, extraRoots, scope == "instance"), Storage.Json));
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (file.Hash is null) { zip.CreateEntry(file.Relative.TrimEnd('/') + "/"); continue; }
                    await using var input = File.OpenRead(file.Source);
                    if (input.Length != file.Size) throw new InvalidDataException("旧快照文件大小不匹配。");
                    await using var output = zip.CreateEntry(file.Relative, CompressionLevel.Fastest).Open();
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[131072]; long copied = 0; int read;
                    while ((read = await input.ReadAsync(buffer, ct)) > 0)
                    {
                        copied += read; if (copied > file.Size) throw new InvalidDataException("旧快照文件在转换时发生变化。");
                        hash.AppendData(buffer, 0, read); await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    if (copied != file.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("旧快照文件 SHA-256 不匹配。");
                }
            }
            ct.ThrowIfCancellationRequested();
            if (pinned) { Storage.Write(pinPath, true); pinCreated = true; }
            File.Move(temporary, destination);
            return destination;
        }
        catch { if (File.Exists(temporary)) File.Delete(temporary); if (pinCreated) File.Delete(pinPath); throw; }
    }
}
