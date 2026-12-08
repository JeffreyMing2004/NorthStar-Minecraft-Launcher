using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public sealed record RuntimeHealth(int CheckedFiles, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings, bool RepairAvailable);

public sealed partial class MinecraftService
{
    internal string HealthMetadataFingerprint(string id)
    {
        var entries = new List<string>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            if (seen.Count > 16 || !seen.Add(id)) throw new InvalidDataException("版本继承存在循环或层数过多。");
            var path = VersionPath(id);
            var bytes = File.ReadAllBytes(path);
            entries.Add(id + ":" + Convert.ToHexString(SHA256.HashData(bytes)));
            var node = JsonNode.Parse(bytes)?.AsObject() ?? throw new InvalidDataException("版本配置为空。");
            if (node["inheritsFrom"]?.GetValue<string>() is not string parent) break;
            id = Storage.Id(parent);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', entries))));
    }

    public Task<RuntimeHealth> InspectFilesAsync(string id, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) => InspectFilesCoreAsync(id, progress, ct, null);

    internal async Task<(IReadOnlyList<string> Files, IReadOnlyList<string> Warnings)> RuntimeFilesForCopyAsync(string id, CancellationToken ct)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var report = await InspectFilesCoreAsync(id, null, ct, paths);
        if (report.Problems.Count > 0) throw new InvalidDataException("来源运行文件缺失或损坏，请先修复：\n" + string.Join('\n', report.Problems.Take(30)));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (seen.Count > 16 || !seen.Add(id)) throw new InvalidDataException("版本继承存在循环或层数过多。");
            var path = VersionPath(id); paths.Add(path);
            var node = JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!.AsObject();
            if (node["inheritsFrom"]?.GetValue<string>() is not string parent) break;
            id = Storage.Id(parent);
        }
        return (paths.Order(StringComparer.OrdinalIgnoreCase).ToArray(), report.Warnings);
    }

    private async Task<RuntimeHealth> InspectFilesCoreAsync(string id, IProgress<DownloadProgress>? progress, CancellationToken ct, HashSet<string>? paths)
    {
        var version = ReadVersion(id);
        if (string.IsNullOrWhiteSpace(version["mainClass"]?.GetValue<string>())) throw new InvalidDataException("版本配置缺少游戏入口类。");
        var files = Libraries(version).Select(item => item.File).ToList();
        var clientId = version["jar"]?.GetValue<string>() ?? version["inheritsFrom"]?.GetValue<string>() ?? id;
        var clientPath = Storage.Child(Root, $"versions/{Storage.Id(clientId)}/{clientId}.jar");
        if (version["downloads"]?["client"] is JsonNode client) files.Add(Artifact(client, clientPath));
        else files.Add(new("", clientPath));
        if (version["logging"]?["client"]?["file"] is JsonNode log)
            files.Add(Artifact(log, Storage.Child(Root, "assets/log_configs/" + Storage.Id(log["id"]!.GetValue<string>()))));
        var problems = new List<string>(); var warnings = new List<string>(); var repairable = true; var checkedFiles = 0;
        async Task<bool> Check(DownloadFile file)
        {
            paths?.Add(file.Path);
            ct.ThrowIfCancellationRequested(); checkedFiles++;
            var relative = Path.GetRelativePath(Root, file.Path);
            progress?.Report(new("校验游戏文件", checkedFiles, 0));
            bool valid;
            if (file.Hash is null)
            {
                warnings.Add(relative + "：无哈希，仅检查存在性" + (file.Size is null ? "。" : "和大小。"));
                valid = File.Exists(file.Path) && (file.Size is null || new FileInfo(file.Path).Length == file.Size);
            }
            else
            {
                if (file.Hash.Length != 40 || !file.Hash.All(Uri.IsHexDigit)) throw new InvalidDataException("游戏文件 SHA-1 格式无效。");
                valid = await Downloader.ValidAsync(file.Path, file.Hash, file.Size, ct: ct);
            }
            if (!valid)
            {
                problems.Add(relative + "：缺失或校验失败。");
                if (string.IsNullOrWhiteSpace(file.Url)) repairable = false;
            }
            return valid;
        }
        foreach (var file in files) await Check(file);
        if (version["assetIndex"] is JsonNode index)
        {
            var indexPath = Storage.Child(Root, "assets/indexes/" + Storage.Id(index["id"]!.GetValue<string>()) + ".json");
            if (await Check(Artifact(index, indexPath)))
            {
                var assets = JsonNode.Parse(await File.ReadAllTextAsync(indexPath, ct))?["objects"]?.AsObject() ?? throw new InvalidDataException("资源索引格式无效。");
                foreach (var (_, asset) in assets)
                {
                    var hash = asset?["hash"]?.GetValue<string>() ?? "";
                    if (hash.Length != 40 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("资源哈希格式无效。");
                    await Check(new($"https://resources.download.minecraft.net/{hash[..2]}/{hash}", Storage.Child(Root, $"assets/objects/{hash[..2]}/{hash}"), hash, asset!["size"]!.GetValue<long>()));
                }
            }
            else warnings.Add("资源索引未通过校验，尚未检查其引用的资源文件；修复后请重新检查。");
        }
        warnings.Add("检查覆盖版本配置引用的客户端、库、原生库压缩包、资源与日志配置；不验证已解压原生库或启动时生成的传统资源副本。");
        if (!repairable) warnings.Add("缺失文件没有下载来源，请在原启动器修复或重新安装加载器。");
        return new(checkedFiles, problems, warnings, problems.Count > 0 && repairable);
    }
}
