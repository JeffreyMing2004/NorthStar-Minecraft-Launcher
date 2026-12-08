using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Buffers.Binary;

namespace NorthStar.Core;

public sealed record PlayerSkin(string Path, bool Slim);
public sealed class SkinService(AccountService authentication, string dataDirectory)
{
    public string LocalPath(PlayerAccount account) => Storage.Child(dataDirectory, "skins/local/" + Storage.Id(account.Id) + ".png");
    private string LocalMetaPath(PlayerAccount account) => Storage.Child(dataDirectory, "skins/local/" + Storage.Id(account.Id) + ".json");
    public async Task<PlayerSkin> SaveLocalAsync(PlayerAccount account, string source, bool slim, CancellationToken ct = default)
    {
        if (account.Kind != "offline") throw new InvalidOperationException("仅离线账号支持保存本地预览皮肤。");
        if (!Path.IsPathFullyQualified(source)) throw new ArgumentException("皮肤路径必须为绝对路径。", nameof(source));
        var info = new FileInfo(source);
        if (!info.Exists) throw new FileNotFoundException("找不到皮肤文件。", source);
        if (info.Length > 1024 * 1024) throw new InvalidDataException("皮肤不能超过 1 MiB。");
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, useAsync: true);
        var bytes = new byte[(int)info.Length]; var read = 0;
        while (read < bytes.Length) { var count = await input.ReadAsync(bytes.AsMemory(read), ct); if (count == 0) break; read += count; }
        if (read != bytes.Length || bytes.Length < 33 || !bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)) != 13 || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("皮肤必须是 PNG 文件。");
        var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16));
        var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20));
        if (width != 64 || height is not (32 or 64)) throw new InvalidDataException("皮肤必须为 64×64 或 64×32 PNG。");
        if (height == 32 && slim) throw new InvalidDataException("传统皮肤不支持纤细手臂。");
        ct.ThrowIfCancellationRequested();
        var destination = LocalPath(account); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllBytesAsync(temporary, bytes, ct); File.Move(temporary, destination, true); Storage.Write(LocalMetaPath(account), new LocalSkinMetadata(slim)); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return new(destination, slim);
    }
    public void RemoveLocal(PlayerAccount account)
    {
        if (account.Kind != "offline") throw new InvalidOperationException("仅离线账号支持本地预览皮肤。");
        foreach (var path in new[] { LocalPath(account), LocalMetaPath(account) }) if (File.Exists(path)) File.Delete(path);
    }
    public async Task<PlayerSkin?> GetAsync(PlayerAccount account, CancellationToken ct = default)
    {
        if (account.Kind == "offline" && File.Exists(LocalPath(account)))
        {
            var localSlim = File.Exists(LocalMetaPath(account)) && Storage.Read(LocalMetaPath(account), () => new LocalSkinMetadata(false)).Slim;
            return new(LocalPath(account), localSlim);
        }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(12) };
        string? url = null;
        var slim = false;
        if (account.Kind == "microsoft")
        {
            var profile = await authentication.ProfileAsync(account, ct);
            var skin = profile["skins"]?.AsArray().FirstOrDefault(s => s?["state"]?.GetValue<string>() == "ACTIVE");
            url = skin?["url"]?.GetValue<string>(); slim = skin?["variant"]?.GetValue<string>() == "SLIM";
        }
        else
        {
            var root = account.Kind == "external" ? Downloader.WebUri(account.Server!).AbsoluteUri.TrimEnd('/') : "https://littleskin.cn/api/yggdrasil";
            var profileId = account.ProfileId;
            if (account.Kind == "offline")
            {
                using var response = await http.PostAsJsonAsync(root + "/api/profiles/minecraft", new[] { account.Name }, ct);
                response.EnsureSuccessStatusCode();
                var profiles = await response.Content.ReadFromJsonAsync<JsonArray>(cancellationToken: ct);
                profileId = profiles?.FirstOrDefault()?["id"]?.GetValue<string>();
                if (profileId is null) return null;
            }
            var profile = await http.GetFromJsonAsync<JsonObject>(root + "/sessionserver/session/minecraft/profile/" + Storage.Id(profileId!), ct);
            var encoded = profile?["properties"]?.AsArray().FirstOrDefault(p => p?["name"]?.GetValue<string>() == "textures")?["value"]?.GetValue<string>();
            if (encoded is null) return null;
            var textures = JsonNode.Parse(Convert.FromBase64String(encoded));
            url = textures?["textures"]?["SKIN"]?["url"]?.GetValue<string>();
            slim = textures?["textures"]?["SKIN"]?["metadata"]?["model"]?.GetValue<string>() == "slim";
        }
        if (url is null) return null;
        if (url.StartsWith("http://textures.minecraft.net/")) url = "https://" + url[7..];
        var uri = Downloader.WebUri(url);
        var allowed = uri.Host is "textures.minecraft.net" or "littleskin.cn" or "textures.littleskin.cn" || account.Kind == "external" && uri.Host == Downloader.WebUri(account.Server!).Host;
        if (!allowed) throw new InvalidDataException("皮肤地址不在认证来源的受信任域名内。");
        var key = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)));
        var path = Storage.Child(dataDirectory, "skins/cache/" + key + ".png");
        if (!File.Exists(path))
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct); response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > 4 * 1024 * 1024) throw new InvalidDataException("皮肤文件过大。");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var output = new MemoryStream(); var buffer = new byte[16384]; int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0) { output.Write(buffer, 0, read); if (output.Length > 4 * 1024 * 1024) throw new InvalidDataException("皮肤文件过大。"); }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!); await File.WriteAllBytesAsync(path, output.ToArray(), ct);
        }
        return new(path, slim);
    }
    private sealed record LocalSkinMetadata(bool Slim);
}
