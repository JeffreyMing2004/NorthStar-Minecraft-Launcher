using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public sealed record PlayerSkin(string Path, bool Slim);
public sealed record PlayerAppearance(PlayerSkin? Skin, string? CapePath);

public sealed class SkinService : IDisposable
{
    private readonly AccountService authentication;
    private readonly string dataDirectory;
    private readonly HttpClient http;
    public SkinService(AccountService authentication, string dataDirectory, HttpMessageHandler? handler = null)
    {
        this.authentication = authentication; this.dataDirectory = dataDirectory;
        http = handler is null ? new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) : new(handler);
        http.Timeout = TimeSpan.FromSeconds(12);
    }
    public string LocalPath(PlayerAccount account)
    {
        var metadata = Storage.Read(LocalMetaPath(account), () => new LocalSkinMetadata(false));
        return Storage.Child(dataDirectory, "skins/local/" + Storage.Id(metadata.TextureFile ?? Storage.Id(account.Id) + ".png"));
    }
    private string LocalMetaPath(PlayerAccount account) => Storage.Child(dataDirectory, "skins/local/" + Storage.Id(account.Id) + ".json");
    internal string CacheMetadata(PlayerAccount account) => Storage.Child(dataDirectory, $"skins/remote/{Storage.Id(account.Kind)}-{Storage.Id(account.Id)}.json");
    private PlayerSkin? Local(PlayerAccount account) => account.Kind == "offline" && File.Exists(LocalPath(account))
        ? new(LocalPath(account), Storage.Read(LocalMetaPath(account), () => new LocalSkinMetadata(false)).Slim) : null;
    public async Task<PlayerSkin> SaveLocalAsync(PlayerAccount account, string source, bool slim, CancellationToken ct = default)
    {
        if (account.Kind != "offline") throw new InvalidOperationException("仅离线账号支持保存本地预览皮肤。");
        if (!Path.IsPathFullyQualified(source)) throw new ArgumentException("皮肤路径必须为绝对路径。", nameof(source));
        var bytes = await ReadFileAsync(source, ct);
        TexturePng.Validate(bytes, slim: slim);
        var textureFile = Storage.Id(account.Id) + "-" + Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".png";
        await WriteBytesAsync(Storage.Child(dataDirectory, "skins/local/" + textureFile), bytes, ct);
        ct.ThrowIfCancellationRequested();
        // Publish pixels and model together through one atomic metadata replacement.
        Storage.Write(LocalMetaPath(account), new LocalSkinMetadata(slim, textureFile));
        return new(LocalPath(account), slim);
    }
    public void RemoveLocal(PlayerAccount account)
    {
        if (account.Kind != "offline") throw new InvalidOperationException("仅离线账号支持本地预览皮肤。");
        foreach (var path in new[] { LocalPath(account), Storage.Child(dataDirectory, "skins/local/" + Storage.Id(account.Id) + ".png"), LocalMetaPath(account) }.Distinct())
            if (File.Exists(path)) File.Delete(path);
    }
    public async Task<PlayerSkin?> GetAsync(PlayerAccount account, CancellationToken ct = default) => Local(account) ?? (await GetAppearanceAsync(account, ct)).Skin;
    public PlayerAppearance CachedAppearance(PlayerAccount account)
    {
        var cache = Storage.Read<AppearanceCache?>(CacheMetadata(account), () => null);
        var skin = CachedPath(cache?.SkinFile); var cape = CachedPath(cache?.CapeFile);
        return new(Local(account) ?? (skin is null ? null : new(skin, cache!.Slim)), cape);
    }
    private string? CachedPath(string? relative)
    {
        if (relative is null) return null;
        var path = Storage.Child(dataDirectory, relative);
        return File.Exists(path) ? path : null;
    }
    public async Task<PlayerAppearance> GetAppearanceAsync(PlayerAccount account, CancellationToken ct = default, bool allowOfflineLookup = true)
    {
        ct.ThrowIfCancellationRequested();
        var cached = CachedAppearance(account);
        if (account.Kind == "offline" && !allowOfflineLookup) return cached;
        try
        {
            var (skinUrl, slim, capeUrl) = await TextureUrlsAsync(account, ct);
            if (skinUrl is not null) TextureUri(account, skinUrl);
            if (capeUrl is not null) TextureUri(account, capeUrl);
            var skin = skinUrl is null ? null : await DownloadTextureAsync(account, skinUrl, false, slim, ct);
            var cape = capeUrl is null ? null : await DownloadTextureAsync(account, capeUrl, true, false, ct);
            Storage.Write(CacheMetadata(account), new AppearanceCache(skin, slim, cape));
            return new(Local(account) ?? (skin is null ? null : new(Storage.Child(dataDirectory, skin), slim)), cape is null ? null : Storage.Child(dataDirectory, cape));
        }
        catch (Exception error) when (!ct.IsCancellationRequested && (error is HttpRequestException || error is OperationCanceledException))
        {
            if (cached.Skin is null && cached.CapePath is null) throw;
            return cached;
        }
    }
    private async Task<(string? Skin, bool Slim, string? Cape)> TextureUrlsAsync(PlayerAccount account, CancellationToken ct)
    {
        if (account.Kind == "microsoft")
        {
            var profile = await authentication.ProfileAsync(account, ct);
            var skin = profile["skins"]?.AsArray().FirstOrDefault(s => s?["state"]?.GetValue<string>() == "ACTIVE");
            var cape = profile["capes"]?.AsArray().FirstOrDefault(s => s?["state"]?.GetValue<string>() == "ACTIVE");
            return (skin?["url"]?.GetValue<string>(), skin?["variant"]?.GetValue<string>() == "SLIM", cape?["url"]?.GetValue<string>());
        }
        if (account.Kind is not ("offline" or "external")) throw new InvalidDataException("账号类型无效。");
        var root = account.Kind == "external" ? Downloader.WebUri(account.Server!).AbsoluteUri.TrimEnd('/') : "https://littleskin.cn/api/yggdrasil";
        var profileId = account.ProfileId;
        if (account.Kind == "offline")
        {
            Storage.OfflineUuid(account.Name);
            using var lookup = new HttpRequestMessage(HttpMethod.Post, root + "/api/profiles/minecraft") { Content = JsonContent.Create(new[] { account.Name }) };
            var profiles = await JsonAsync<JsonArray>(lookup, ct);
            var profile = profiles.FirstOrDefault(p => string.Equals(p?["name"]?.GetValue<string>(), account.Name, StringComparison.OrdinalIgnoreCase));
            profileId = profile?["id"]?.GetValue<string>();
            if (profileId is null) return (null, false, null);
        }
        if (profileId is null || profileId.Length != 32 || !profileId.All(Uri.IsHexDigit)) throw new InvalidDataException("皮肤玩家标识无效。");
        using var request = new HttpRequestMessage(HttpMethod.Get, root + "/sessionserver/session/minecraft/profile/" + profileId);
        var session = await JsonAsync<JsonObject>(request, ct);
        if (!string.Equals(session["id"]?.GetValue<string>(), profileId, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("皮肤资料与所选玩家不一致。");
        var encoded = session["properties"]?.AsArray().FirstOrDefault(p => p?["name"]?.GetValue<string>() == "textures")?["value"]?.GetValue<string>();
        if (encoded is null) return (null, false, null);
        JsonNode? textures;
        try { textures = JsonNode.Parse(Convert.FromBase64String(encoded)); }
        catch (Exception error) when (error is FormatException or JsonException) { throw new InvalidDataException("皮肤资料编码无效。"); }
        var textureId = textures?["profileId"]?.GetValue<string>();
        if (textureId is not null && !string.Equals(textureId, profileId, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("纹理资料与所选玩家不一致。");
        var skinTexture = textures?["textures"]?["SKIN"]; var capeTexture = textures?["textures"]?["CAPE"];
        return (skinTexture?["url"]?.GetValue<string>(), string.Equals(skinTexture?["metadata"]?["model"]?.GetValue<string>(), "slim", StringComparison.OrdinalIgnoreCase), capeTexture?["url"]?.GetValue<string>());
    }
    private static Uri TextureUri(PlayerAccount account, string url)
    {
        if (url.StartsWith("http://textures.minecraft.net/", StringComparison.Ordinal)) url = "https://" + url[7..];
        var uri = Downloader.WebUri(url);
        var allowed = account.Kind switch
        {
            "offline" => uri.Host is "littleskin.cn" or "textures.littleskin.cn",
            "microsoft" => uri.Host == "textures.minecraft.net",
            "external" => uri.Host == "textures.minecraft.net" || uri.Host == Downloader.WebUri(account.Server!).Host,
            _ => false
        };
        if (!allowed || uri.Port != 443) throw new InvalidDataException("纹理地址不在认证来源的受信任域名内。");
        return uri;
    }
    private async Task<T> JsonAsync<T>(HttpRequestMessage request, CancellationToken ct) where T : JsonNode
    {
        var bytes = await FetchAsync(request, ct);
        try { return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("皮肤响应为空。"); }
        catch (JsonException) { throw new InvalidDataException("皮肤响应格式无效。"); }
    }
    private async Task<byte[]> FetchAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"纹理请求失败（HTTP {(int)response.StatusCode}）。");
        if (response.Content.Headers.ContentLength > TexturePng.MaximumBytes) throw new InvalidDataException("纹理响应超过 1 MiB。");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream(); var buffer = new byte[16384]; int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + read > TexturePng.MaximumBytes) throw new InvalidDataException("纹理响应超过 1 MiB。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
    private async Task<string> DownloadTextureAsync(PlayerAccount account, string url, bool cape, bool slim, CancellationToken ct)
    {
        var uri = TextureUri(account, url);
        var relative = "skins/cache/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))) + ".png";
        var path = Storage.Child(dataDirectory, relative);
        if (File.Exists(path))
        {
            try
            {
                var cachedBytes = await ReadFileAsync(path, ct);
                TexturePng.Validate(cachedBytes, cape, slim);
                return relative;
            }
            catch (InvalidDataException) { /* Replace corrupt cache only after a valid download. */ }
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        var bytes = await FetchAsync(request, ct);
        TexturePng.Validate(bytes, cape, slim);
        await WriteBytesAsync(path, bytes, ct);
        return relative;
    }
    internal static async Task<byte[]> ReadFileAsync(string path, CancellationToken ct = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, true);
        if (file.Length > TexturePng.MaximumBytes) throw new InvalidDataException("纹理不能超过 1 MiB。");
        var bytes = new byte[(int)file.Length]; await file.ReadExactlyAsync(bytes, ct); return bytes;
    }
    internal static async Task WriteBytesAsync(string path, byte[] bytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllBytesAsync(temporary, bytes, ct); ct.ThrowIfCancellationRequested(); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    internal sealed record LocalSkinMetadata(bool Slim, string? TextureFile = null);
    internal sealed record AppearanceCache(string? SkinFile, bool Slim, string? CapeFile);
    public void Dispose() => http.Dispose();
}
