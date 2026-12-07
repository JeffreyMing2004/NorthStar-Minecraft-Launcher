using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public sealed class PlayerAccount
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "offline";
    public string ClientId { get; set; } = "";
    public string Xuid { get; set; } = "";
    public string? Server { get; set; }
    public string? Login { get; set; }
    public string? ProfileId { get; set; }
}
public sealed record DeviceAuthorization(string Code, Uri VerificationUri, DateTimeOffset Expires);
public sealed record AccountCredential(string RefreshToken = "", string AccessToken = "", string ClientToken = "", string ClientId = "");
public sealed record AccountSession(PlayerAccount Account, string Token, DateTimeOffset Expires)
{
    public bool IsPersistent { get; init; } = true;
}

public interface ICredentialVault
{
    void Write(string id, AccountCredential credential);
    AccountCredential Read(string id);
    void Remove(string id);
}

public sealed class WindowsCredentialVault : ICredentialVault
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist, AttributeCount;
        public nint Attributes;
        public string? TargetAlias, UserName;
    }
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredRead(string target, uint type, uint flags, out nint credential);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(nint credential);
    private static string Target(string id) => "NorthStar.WinUI/" + Storage.Id(id);
    public void Write(string id, AccountCredential credential)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(credential, Storage.Json);
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            var native = new Credential { Type = 1, TargetName = Target(id), CredentialBlobSize = (uint)bytes.Length, CredentialBlob = pointer, Persist = 2, UserName = id };
            if (!CredWrite(ref native, 0)) throw new IOException("无法保存系统凭据，请检查 Windows 凭据管理器。");
        }
        finally { Marshal.Copy(new byte[bytes.Length], 0, pointer, bytes.Length); Marshal.FreeHGlobal(pointer); CryptographicOperations.ZeroMemory(bytes); }
    }
    public AccountCredential Read(string id)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!CredRead(Target(id), 1, 0, out var pointer)) throw new InvalidOperationException("登录凭据不可用，请重新登录。");
        try
        {
            var native = Marshal.PtrToStructure<Credential>(pointer);
            var bytes = new byte[native.CredentialBlobSize];
            Marshal.Copy(native.CredentialBlob, bytes, 0, bytes.Length);
            try { return System.Text.Json.JsonSerializer.Deserialize<AccountCredential>(bytes, Storage.Json) ?? throw new InvalidDataException("登录凭据无效。"); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CredFree(pointer); }
    }
    public void Remove(string id)
    {
        if (!CredDelete(Target(id), 1, 0) && Marshal.GetLastWin32Error() != 1168) throw new IOException("无法删除系统凭据。");
    }
}

public sealed class AccountService : IDisposable
{
    private const string MicrosoftRoot = "https://login.microsoftonline.com/consumers/oauth2/v2.0";
    private const string MinecraftRoot = "https://api.minecraftservices.com";
    private const string Scope = "XboxLive.signin offline_access";
    private readonly HttpClient http;
    private readonly ICredentialVault vault;
    private readonly Dictionary<string, AccountSession> sessions = [];
    public AccountService(ICredentialVault? vault = null, HttpMessageHandler? handler = null)
    {
        this.vault = vault ?? new WindowsCredentialVault();
        http = handler is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(45);
    }
    private async Task<JsonObject> RequestAsync(HttpRequestMessage request, string stage, CancellationToken ct, bool allowMissing = false)
    {
        using (request)
        using (var response = await http.SendAsync(request, ct))
        {
            if (allowMissing && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return new JsonObject { ["missing"] = true };
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{stage}失败（HTTP {(int)response.StatusCode}）。请检查账号授权或重新登录。");
            return (await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct)) ?? throw new InvalidDataException(stage + "响应为空。");
        }
    }
    private Task<JsonObject> PostAsync(string url, object body, string stage, CancellationToken ct) => RequestAsync(new(HttpMethod.Post, url) { Content = JsonContent.Create(body) }, stage, ct);
    private Task<JsonObject> GetAsync(string url, string token, string stage, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new("Bearer", token);
        return RequestAsync(request, stage, ct);
    }
    private static string String(JsonNode node, string key) => node[key]?.GetValue<string>() is { Length: > 0 } value ? value : throw new InvalidDataException("认证响应缺少 " + key);
    private AccountSession Remember(AccountSession session, AccountCredential credential)
    {
        try { vault.Write(session.Account.Id, credential); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { session = session with { IsPersistent = false }; }
        sessions[session.Account.Id] = session;
        return session;
    }
    public async Task<AccountSession> LoginMicrosoftBrowserAsync(string clientId, Action<Uri> show, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default, string? redirectUri = null)
    {
        using var authorization = new MicrosoftBrowserAuthorization(redirectUri);
        show(authorization.AuthorizationUri(clientId));
        var code = await authorization.ReceiveCodeAsync(ct);
        var token = await RequestAsync(new(HttpMethod.Post, MicrosoftRoot + "/token") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = clientId, ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = authorization.RedirectUri.AbsoluteUri, ["code_verifier"] = authorization.CodeVerifier, ["scope"] = Scope }) }, "Microsoft 授权码交换", ct);
        var refresh = String(token, "refresh_token");
        var session = await ExchangeMicrosoftAsync(clientId, String(token, "access_token"), progress, ct);
        return Remember(session, new(refresh, ClientId: clientId));
    }
    public async Task<AccountSession> LoginMicrosoftDeviceAsync(string clientId, Action<DeviceAuthorization> show, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        if (!Guid.TryParse(clientId, out _)) throw new ArgumentException("Microsoft Client ID 必须为 GUID。");
        var code = await RequestAsync(new(HttpMethod.Post, MicrosoftRoot + "/devicecode") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = clientId, ["scope"] = Scope }) }, "Microsoft 设备授权", ct);
        var expires = DateTimeOffset.UtcNow.AddSeconds(code["expires_in"]!.GetValue<int>());
        var verification = Downloader.WebUri(String(code, "verification_uri"));
        if (verification.Host is not ("microsoft.com" or "www.microsoft.com" or "login.microsoftonline.com")) throw new InvalidDataException("Microsoft 授权网址无效。");
        show(new(String(code, "user_code"), verification, expires));
        var interval = Math.Clamp(code["interval"]?.GetValue<int>() ?? 5, 1, 60);
        while (DateTimeOffset.UtcNow < expires)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            using var response = await http.PostAsync(MicrosoftRoot + "/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = clientId, ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["device_code"] = String(code, "device_code") }), ct);
            var token = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct) ?? throw new InvalidDataException("Microsoft 响应为空。");
            var error = token["error"]?.GetValue<string>();
            if (error == "authorization_pending") continue;
            if (error == "slow_down") { interval = Math.Min(interval + 5, 120); continue; }
            if (!response.IsSuccessStatusCode || error is not null) throw new InvalidOperationException("Microsoft 授权被拒绝或已过期。");
            var session = await ExchangeMicrosoftAsync(clientId, String(token, "access_token"), progress, ct);
            return Remember(session, new(String(token, "refresh_token"), ClientId: clientId));
        }
        throw new TimeoutException("Microsoft 授权码已过期，请重试。");
    }
    private async Task<AccountSession> ExchangeMicrosoftAsync(string clientId, string token, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new("验证 Xbox 身份"));
        var xbox = await PostAsync("https://user.auth.xboxlive.com/user/authenticate", new { Properties = new { AuthMethod = "RPS", SiteName = "user.auth.xboxlive.com", RpsTicket = "d=" + token }, RelyingParty = "http://auth.xboxlive.com", TokenType = "JWT" }, "Xbox Live", ct);
        var hash = xbox["DisplayClaims"]!["xui"]![0]!["uhs"]!.GetValue<string>();
        var xsts = await PostAsync("https://xsts.auth.xboxlive.com/xsts/authorize", new { Properties = new { SandboxId = "RETAIL", UserTokens = new[] { String(xbox, "Token") } }, RelyingParty = "rp://api.minecraftservices.com/", TokenType = "JWT" }, "Xbox XSTS", ct);
        if (xsts["DisplayClaims"]!["xui"]![0]!["uhs"]!.GetValue<string>() != hash) throw new InvalidDataException("Xbox 身份不一致。");
        var identity = "XBL3.0 x=" + hash + ";" + String(xsts, "Token");
        var minecraft = await RequestAsync(new(HttpMethod.Post, MinecraftRoot + "/launcher/login") { Content = JsonContent.Create(new { xtoken = identity, platform = "PC_LAUNCHER" }) }, "Minecraft 登录", ct, allowMissing: true);
        if (minecraft["missing"] is not null) minecraft = await PostAsync(MinecraftRoot + "/authentication/login_with_xbox", new { identityToken = identity, ensureLegacyEnabled = true }, "Minecraft 登录", ct);
        var access = String(minecraft, "access_token");
        progress?.Report(new("验证 Minecraft Java 授权"));
        var entitlementRequest = new HttpRequestMessage(HttpMethod.Get, MinecraftRoot + "/entitlements/license?requestId=" + Guid.NewGuid());
        entitlementRequest.Headers.Authorization = new("Bearer", access);
        var entitlements = await RequestAsync(entitlementRequest, "Java 授权验证", ct, allowMissing: true);
        if (entitlements["missing"] is not null) entitlements = await GetAsync(MinecraftRoot + "/entitlements/mcstore", access, "Java 授权验证", ct);
        if (entitlements["items"]?.AsArray().Any(item => item?["name"]?.GetValue<string>() is "game_minecraft" or "product_minecraft") != true)
            throw new InvalidOperationException("此账号没有有效的 Minecraft Java Edition 授权。");
        var profile = await GetAsync(MinecraftRoot + "/minecraft/profile", access, "获取玩家档案", ct);
        var account = new PlayerAccount { Id = String(profile, "id"), Name = String(profile, "name"), Kind = "microsoft", ClientId = clientId, Xuid = xsts["DisplayClaims"]!["xui"]![0]!["xid"]?.GetValue<string>() ?? "" };
        ValidateProfile(account);
        return new(account, access, DateTimeOffset.UtcNow.AddSeconds(minecraft["expires_in"]?.GetValue<int>() ?? 3600));
    }
    private static void ValidateProfile(PlayerAccount account)
    {
        var nameValid = account.Kind == "external" ? !string.IsNullOrWhiteSpace(account.Name) && account.Name.Length <= 16 && !account.Name.Any(char.IsControl) : System.Text.RegularExpressions.Regex.IsMatch(account.Name, "^[A-Za-z0-9_]{1,16}$");
        if (!System.Text.RegularExpressions.Regex.IsMatch(account.Id, "^[0-9a-fA-F]{32}$") || !nameValid) throw new InvalidDataException("玩家档案无效。");
    }
    public async Task<AccountSession> LoginExternalAsync(string server, string username, string password, CancellationToken ct = default)
    {
        var root = Downloader.WebUri(server).AbsoluteUri.TrimEnd('/') + "/";
        var client = Guid.NewGuid().ToString("N");
        var response = await PostAsync(root + "authserver/authenticate", new { agent = new { name = "Minecraft", version = 1 }, username, password, clientToken = client, requestUser = true }, "外置认证", ct);
        var profile = response["selectedProfile"] ?? response["availableProfiles"]?.AsArray().FirstOrDefault() ?? throw new InvalidOperationException("认证站没有可用游戏角色。");
        var profileId = String(profile, "id");
        var account = new PlayerAccount { Id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root + "\0" + username + "\0" + profileId)))[..32], ProfileId = profileId, Name = String(profile, "name"), Kind = "external", Server = root, Login = username };
        ValidateProfile(account);
        if (String(response, "clientToken") != client) throw new InvalidDataException("外置认证客户端标识不匹配。");
        if (response["selectedProfile"] is null)
        {
            response = await PostAsync(root + "authserver/refresh", new { accessToken = String(response, "accessToken"), clientToken = client, selectedProfile = new { id = profileId, name = account.Name }, requestUser = true }, "选择外置认证角色", ct);
            if (response["selectedProfile"]?["id"]?.GetValue<string>() != profileId || String(response, "clientToken") != client) throw new InvalidDataException("外置认证角色绑定失败。");
        }
        var token = String(response, "accessToken");
        var session = new AccountSession(account, token, DateTimeOffset.UtcNow.AddMinutes(5));
        return Remember(session, new(AccessToken: token, ClientToken: String(response, "clientToken")));
    }
    public async Task<LaunchIdentity> IdentityAsync(PlayerAccount account, CancellationToken ct = default)
    {
        if (account.Kind == "offline") return new(account.Name, account.Id);
        if (sessions.TryGetValue(account.Id, out var cached) && cached.Expires > DateTimeOffset.UtcNow.AddMinutes(2))
            return Identity(cached);
        var credential = vault.Read(account.Id);
        if (account.Kind == "microsoft")
        {
            var token = await RequestAsync(new(HttpMethod.Post, MicrosoftRoot + "/token") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = account.ClientId, ["grant_type"] = "refresh_token", ["refresh_token"] = credential.RefreshToken, ["scope"] = Scope }) }, "Microsoft 续期", ct);
            var session = await ExchangeMicrosoftAsync(account.ClientId, String(token, "access_token"), null, ct);
            if (session.Account.Id != account.Id) throw new InvalidOperationException("续期后的身份与所选账号不一致。");
            session = Remember(session, credential with { RefreshToken = token["refresh_token"]?.GetValue<string>() ?? credential.RefreshToken });
            return Identity(session);
        }
        if (account.Kind != "external" || account.Server is null) throw new InvalidDataException("账号类型无效。");
        var refresh = await PostAsync(Downloader.WebUri(account.Server).AbsoluteUri.TrimEnd('/') + "/authserver/refresh", new { accessToken = credential.AccessToken, clientToken = credential.ClientToken, selectedProfile = new { id = account.ProfileId, name = account.Name }, requestUser = true }, "外置认证续期", ct);
        if (refresh["selectedProfile"]?["id"]?.GetValue<string>() != account.ProfileId || String(refresh, "clientToken") != credential.ClientToken) throw new InvalidOperationException("认证站返回了不同的游戏角色。");
        var renewed = String(refresh, "accessToken");
        var externalSession = new AccountSession(account, renewed, DateTimeOffset.UtcNow.AddMinutes(5));
        externalSession = Remember(externalSession, credential with { AccessToken = renewed });
        return Identity(externalSession);
    }
    private static LaunchIdentity Identity(AccountSession session) => new(session.Account.Name, session.Account.ProfileId ?? session.Account.Id, session.Token, session.Account.Kind == "external" ? "mojang" : "msa", session.Account.Xuid, session.Account.ClientId);
    public void Remove(PlayerAccount account)
    {
        if (account.Kind != "offline") vault.Remove(account.Id);
        sessions.Remove(account.Id);
    }
    public async Task<JsonObject> ProfileAsync(PlayerAccount account, CancellationToken ct = default)
    {
        if (account.Kind != "microsoft") throw new InvalidOperationException("正版皮肤管理需要 Microsoft 账号。");
        var identity = await IdentityAsync(account, ct);
        return await GetAsync(MinecraftRoot + "/minecraft/profile", identity.AccessToken, "获取皮肤与披风", ct);
    }
    public async Task UploadSkinAsync(PlayerAccount account, string path, bool slim, CancellationToken ct = default)
    {
        var identity = await IdentityAsync(account, ct);
        await using var file = File.OpenRead(path);
        if (file.Length > 4 * 1024 * 1024) throw new InvalidDataException("皮肤图片不能超过 4 MB。");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(slim ? "slim" : "classic"), "variant");
        var content = new StreamContent(file); content.Headers.ContentType = new("image/png");
        form.Add(content, "file", "skin.png");
        var request = new HttpRequestMessage(HttpMethod.Post, MinecraftRoot + "/minecraft/profile/skins") { Content = form };
        request.Headers.Authorization = new("Bearer", identity.AccessToken);
        await RequestAsync(request, "上传皮肤", ct);
    }
    public async Task SelectCapeAsync(PlayerAccount account, string? capeId, CancellationToken ct = default)
    {
        var identity = await IdentityAsync(account, ct);
        using var request = new HttpRequestMessage(capeId is null ? HttpMethod.Delete : HttpMethod.Put, MinecraftRoot + "/minecraft/profile/capes/active");
        request.Headers.Authorization = new("Bearer", identity.AccessToken);
        if (capeId is not null) request.Content = JsonContent.Create(new { capeId });
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }
    public void Dispose() => http.Dispose();
}
