using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace NorthStar.Core;

public sealed class MicrosoftBrowserAuthorization : IDisposable
{
    public const string DefaultRedirectUri = "http://localhost:29111/auth-response";
    public Uri RedirectUri { get; }
    public string State { get; } = Base64Url(RandomNumberGenerator.GetBytes(32));
    internal string CodeVerifier { get; } = Base64Url(RandomNumberGenerator.GetBytes(48));
    private readonly TcpListener listener;
    public MicrosoftBrowserAuthorization(string? redirectUri = null)
    {
        RedirectUri = ValidateRedirect(redirectUri ?? DefaultRedirectUri);
        listener = new(IPAddress.Loopback, RedirectUri.Port);
        try { listener.Start(8); }
        catch (SocketException) { throw new IOException("Microsoft 登录回调端口已占用，请关闭其他登录窗口或使用设备码登录。"); }
    }
    public static Uri ValidateRedirect(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host is not ("localhost" or "127.0.0.1") || uri.Port is < 1024 or > 65535 || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath == "/") throw new ArgumentException("登录回调必须为带明确端口和路径的本机 HTTP 地址。");
        return uri;
    }
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static string ChallengeFor(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    public Uri AuthorizationUri(string clientId)
    {
        if (!Guid.TryParse(clientId, out _)) throw new ArgumentException("Microsoft Client ID 必须为 GUID。");
        var fields = new Dictionary<string, string> { ["client_id"] = clientId, ["response_type"] = "code", ["redirect_uri"] = RedirectUri.AbsoluteUri, ["response_mode"] = "query", ["scope"] = "XboxLive.signin offline_access", ["state"] = State, ["code_challenge"] = ChallengeFor(CodeVerifier), ["code_challenge_method"] = "S256", ["prompt"] = "select_account" };
        return new("https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize?" + string.Join('&', fields.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))));
    }
    public string ParseCallback(Uri callback)
    {
        if (callback.Scheme != RedirectUri.Scheme || callback.Host != RedirectUri.Host || callback.Port != RedirectUri.Port || callback.AbsolutePath != RedirectUri.AbsolutePath || callback.UserInfo.Length > 0 || callback.Fragment.Length > 0) throw new InvalidDataException("登录回调地址不匹配。");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in callback.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2); var key = Uri.UnescapeDataString(parts[0].Replace('+', ' ')); var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : "";
            if (!fields.TryAdd(key, value)) throw new InvalidDataException("登录回调包含重复参数。");
        }
        if (!fields.TryGetValue("state", out var state) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(State))) throw new InvalidDataException("登录请求状态不匹配，请重新登录。");
        if (fields.ContainsKey("error")) throw new OperationCanceledException("Microsoft 授权被拒绝或取消。");
        return fields.TryGetValue("code", out var code) && code.Length is > 0 and < 8192 ? code : throw new InvalidDataException("登录回调缺少授权码。");
    }
    public async Task<string> ReceiveCodeAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromMinutes(5));
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token); requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            var stream = client.GetStream();
            try
            {
                using var request = new MemoryStream(); var buffer = new byte[1024]; string headers;
                while (true)
                {
                    var count = await stream.ReadAsync(buffer, requestTimeout.Token); if (count == 0) throw new InvalidDataException("回调连接未发送请求。");
                    request.Write(buffer, 0, count); if (request.Length > 16384) throw new InvalidDataException("回调请求过大。");
                    headers = Encoding.ASCII.GetString(request.GetBuffer(), 0, (int)request.Length); if (headers.Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                }
                var lines = headers.Split("\r\n"); var first = lines[0].Split(' ');
                var hosts = lines.Where(l => l.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (first.Length != 3 || first[0] != "GET" || !first[1].StartsWith('/') || first[1].StartsWith("//") || hosts.Length != 1 || !hosts[0][5..].Trim().Equals(RedirectUri.Authority, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("回调 HTTP 请求无效。");
                var callback = new Uri(RedirectUri.GetLeftPart(UriPartial.Authority) + first[1]);
                string code;
                try { code = ParseCallback(callback); }
                catch (OperationCanceledException) { await ReplyAsync(stream, 200, "Authorization cancelled. Return to NorthStar.", requestTimeout.Token); throw; }
                await ReplyAsync(stream, 200, "Authorization received. Return to NorthStar to finish signing in.", requestTimeout.Token); return code;
            }
            catch (OperationCanceledException) when (!requestTimeout.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is IOException or InvalidDataException or UriFormatException or OperationCanceledException)
            {
                timeout.Token.ThrowIfCancellationRequested();
                try { await ReplyAsync(stream, 400, "Invalid authorization callback.", requestTimeout.Token); } catch (Exception e) when (e is IOException or OperationCanceledException) { }
            }
        }
    }
    private static async Task ReplyAsync(NetworkStream stream, int status, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text); var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Bad Request")}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, ct); await stream.WriteAsync(bytes, ct);
    }
    public void Dispose() => listener.Stop();
}
