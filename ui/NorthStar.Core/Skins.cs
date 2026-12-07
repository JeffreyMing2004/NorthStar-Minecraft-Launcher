using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public sealed record PlayerSkin(string Path, bool Slim);
public sealed class SkinService(AccountService authentication, string dataDirectory)
{
    public string LocalPath(PlayerAccount account) => Storage.Child(dataDirectory, "skins/local/" + Storage.Id(account.Id) + ".png");
    public async Task<PlayerSkin?> GetAsync(PlayerAccount account, CancellationToken ct = default)
    {
        if (File.Exists(LocalPath(account))) return new(LocalPath(account), false);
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
}
