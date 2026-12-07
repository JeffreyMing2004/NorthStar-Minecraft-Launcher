using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace NorthStar.Core;

public sealed record EnvironmentMod(string Id, string Sha1);
public sealed class GameEnvironment
{
    public string Minecraft { get; set; } = "";
    public string? Loader { get; set; }
    [JsonPropertyName("loader_version")] public string? LoaderVersion { get; set; }
    public object? Pack { get; set; }
    public List<EnvironmentMod> Mods { get; set; } = [];
    public bool Truncated { get; set; }
    public static async Task<GameEnvironment> CollectAsync(LauncherWorkspace workspace, GameInstance instance, CancellationToken ct = default)
    {
        var metadata = workspace.Minecraft.ReadVersion(instance.VersionId);
        var result = new GameEnvironment { Minecraft = metadata["jar"]?.GetValue<string>() ?? metadata["inheritsFrom"]?.GetValue<string>() ?? instance.VersionId, Loader = instance.Loader == "原版" ? null : instance.Loader.ToLowerInvariant() };
        foreach (var library in metadata["libraries"]?.AsArray() ?? [])
        {
            var name = library?["name"]?.GetValue<string>() ?? "";
            if (name.StartsWith("net.fabricmc:fabric-loader:") || name.StartsWith("org.quiltmc:quilt-loader:") || name.StartsWith("net.minecraftforge:forge:") || name.StartsWith("net.neoforged:neoforge:")) result.LoaderVersion = name.Split(':')[2];
        }
        var mods = new LocalContentService(workspace).List(instance).Where(m => m.Enabled).ToArray();
        result.Truncated = mods.Length > 256;
        foreach (var mod in mods.Take(256))
        {
            await using var input = File.OpenRead(mod.Path);
            var hash = Convert.ToHexStringLower(await SHA1.HashDataAsync(input, ct));
            result.Mods.Add(new("sha1:" + hash, hash));
        }
        return result;
    }
    public IReadOnlyList<string> Differences(GameEnvironment remote)
    {
        var differences = new List<string>();
        if (Minecraft != remote.Minecraft) differences.Add($"Minecraft：本机 {Minecraft}，房主 {remote.Minecraft}");
        if (Loader != remote.Loader || LoaderVersion != remote.LoaderVersion) differences.Add($"加载器：本机 {Loader ?? "原版"} {LoaderVersion}，房主 {remote.Loader ?? "原版"} {remote.LoaderVersion}");
        var localHashes = Mods.Select(m => m.Sha1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remoteHashes = remote.Mods.Select(m => m.Sha1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = remoteHashes.Except(localHashes).Count(); var extra = localHashes.Except(remoteHashes).Count();
        if (missing > 0 || extra > 0) differences.Add($"模组差异：本机缺少 {missing} 项，额外或不同版本 {extra} 项。");
        if (Truncated || remote.Truncated) differences.Add("至少一方模组超过 256 项，比较结果不完整。");
        return differences;
    }
}
