using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

internal static class LegacyAppearanceImport
{
    internal sealed record PendingFile(string Path, byte[] Bytes);
    public static List<PendingFile> Prepare(string source, string destination, JsonArray accounts)
    {
        var files = new Dictionary<string, PendingFile>(StringComparer.OrdinalIgnoreCase);
        void Add(string path, byte[] bytes) { if (!File.Exists(path)) files.TryAdd(path, new(path, bytes)); }
        string? CacheFile(string path, bool cape, bool slim = false)
        {
            if (!File.Exists(path)) return null;
            var bytes = Read(path, TexturePng.MaximumBytes); TexturePng.Validate(bytes, cape, slim);
            var relative = "skins/cache/" + Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".png";
            Add(Storage.Child(destination, relative), bytes); return relative;
        }
        foreach (var item in accounts)
        {
            if (item?["kind"]?.GetValue<string>() != "offline") continue;
            var name = item["name"]!.GetValue<string>(); var id = item["id"]!.GetValue<string>();
            if (id != Storage.OfflineUuid(name)) throw new InvalidDataException("旧离线账号 UUID 与玩家名不匹配。");
            var local = Storage.Child(source, $"cache/local-skins/{id}.json");
            var target = Storage.Child(destination, $"skins/local/{id}.png"); var meta = Path.ChangeExtension(target, ".json");
            if (File.Exists(local) && !File.Exists(target) && !File.Exists(meta))
            {
                JsonObject record;
                try { record = JsonNode.Parse(Read(local, 2 * TexturePng.MaximumBytes)) as JsonObject ?? throw new InvalidDataException("旧本地皮肤记录无效。"); }
                catch (Exception error) when (error is JsonException or InvalidOperationException) { throw new InvalidDataException("旧本地皮肤记录无效。"); }
                var model = record["model"]?.GetValue<string>() ?? "Classic";
                if (model is not ("Classic" or "Slim")) throw new InvalidDataException("旧本地皮肤模型无效。");
                byte[] bytes;
                try { bytes = Convert.FromBase64String(record["png"]?.GetValue<string>() ?? ""); }
                catch (FormatException) { throw new InvalidDataException("旧本地皮肤编码无效。"); }
                TexturePng.Validate(bytes, slim: model == "Slim");
                Add(target, bytes); Add(meta, JsonSerializer.SerializeToUtf8Bytes(new SkinService.LocalSkinMetadata(model == "Slim"), Storage.Json));
            }
            var cacheMetadata = Storage.Child(destination, $"skins/remote/offline-{id}.json");
            if (File.Exists(cacheMetadata)) continue;
            var prefix = $"cache/littleskin/{name.ToLowerInvariant()}";
            var modelPath = Storage.Child(source, prefix + ".model");
            var cachedSlim = File.Exists(modelPath) && System.Text.Encoding.UTF8.GetString(Read(modelPath, 32)).Trim() == "slim";
            var skin = CacheFile(Storage.Child(source, prefix + ".png"), false, cachedSlim);
            var cape = CacheFile(Storage.Child(source, prefix + ".cape.png"), true);
            if (skin is not null || cape is not null) Add(cacheMetadata, JsonSerializer.SerializeToUtf8Bytes(new SkinService.AppearanceCache(skin, cachedSlim, cape), Storage.Json));
        }
        return files.Values.ToList();
    }
    private static byte[] Read(string path, int limit)
    {
        using var file = File.OpenRead(path);
        if (file.Length > limit) throw new InvalidDataException("旧皮肤缓存记录过大。");
        var bytes = new byte[(int)file.Length]; file.ReadExactly(bytes); return bytes;
    }
    internal sealed class Transaction : IDisposable
    {
        private readonly List<string> created = [];
        private bool completed;
        public void Write(IEnumerable<PendingFile> files)
        {
            foreach (var file in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
                // Re-check path links immediately before writing and never overwrite a newer file.
                Storage.Child(Path.GetDirectoryName(file.Path)!, Path.GetFileName(file.Path));
                if (File.Exists(file.Path)) continue;
                using var output = new FileStream(file.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created.Add(file.Path); output.Write(file.Bytes); output.Flush(true);
            }
        }
        public void Complete() => completed = true;
        public void Dispose() { if (!completed) foreach (var path in created.AsEnumerable().Reverse()) File.Delete(path); }
    }
}
