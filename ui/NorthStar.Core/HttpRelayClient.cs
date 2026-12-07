using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NorthStar.Core;

public sealed class HttpRelayClient : IDisposable
{
    private readonly HttpClient http;
    public HttpRelayClient(string endpoint, string token, HttpMessageHandler? handler = null)
    {
        var uri = ValidateEndpoint(endpoint);
        if (!Regex.IsMatch(token, "^[0-9a-fA-F]{64}$")) throw new ArgumentException("联机凭证必须为 64 位十六进制字符串。");
        http = handler is null ? new(new HttpClientHandler { AllowAutoRedirect = false }) : new(handler);
        http.BaseAddress = new(uri.AbsoluteUri.TrimEnd('/') + "/");
        http.Timeout = TimeSpan.FromSeconds(15); http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        http.DefaultRequestHeaders.CacheControl = new() { NoStore = true };
    }
    public static Uri ValidateEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) throw new ArgumentException("中继地址须为 HTTPS；HTTP 仅允许本机回环调试。");
        return uri;
    }
    private async Task<HttpResponseMessage> RequestAsync(HttpMethod method, string path, byte[]? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new ByteArrayContent(body);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return response;
    }
    private async Task<T> JsonAsync<T>(HttpMethod method, string path, CancellationToken ct)
    {
        using var response = await RequestAsync(method, path, null, ct); Check(response);
        var bytes = await ReadAsync(response, ct);
        return JsonSerializer.Deserialize<T>(bytes, Storage.Json) ?? throw new InvalidDataException("中继响应为空。");
    }
    private static void Check(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) throw new IOException($"中继请求失败（HTTP {(int)response.StatusCode}），请检查凭证、房间状态和连接权限。");
    }
    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > HttpRelayState.ChunkSize) throw new InvalidDataException("中继响应过大。");
        await using var input = await response.Content.ReadAsStreamAsync(ct); using var output = new MemoryStream();
        var buffer = new byte[8192]; int length;
        while ((length = await input.ReadAsync(buffer, ct)) > 0) { if (output.Length + length > HttpRelayState.ChunkSize) throw new InvalidDataException("中继响应过大。"); output.Write(buffer, 0, length); }
        return output.ToArray();
    }
    public async Task AuthorizeAsync(PlayerAccount account, CancellationToken ct = default)
    {
        var member = await JsonAsync<RelayIdentity>(HttpMethod.Get, "v1/me", ct);
        if (member.Id != account.Id || member.Kind != account.Kind) throw new InvalidOperationException("中继凭证不属于当前选择的账号。");
    }
    private async Task DeleteAsync(string path)
    {
        try { using var response = await RequestAsync(HttpMethod.Delete, path, null, CancellationToken.None); } catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
    }
    public async Task<HttpRelaySession> HostAsync(PlayerAccount account, int port, CancellationToken ct = default)
    {
        if (port is < 1 or > 65535) throw new ArgumentException("本地游戏端口无效。");
        await AuthorizeAsync(account, ct);
        using (var probe = new TcpClient()) await probe.ConnectAsync(IPAddress.Loopback, port, ct);
        var reply = await JsonAsync<RoomReply>(HttpMethod.Post, "v1/rooms", ct);
        if (!RelayAccessList.ValidId(reply.Room)) throw new InvalidDataException("房间 ID 无效。");
        var session = new HttpRelaySession(reply.Room, "127.0.0.1:" + port, null, () => DeleteAsync("v1/rooms/" + reply.Room));
        session.Start(async token =>
        {
            while (!token.IsCancellationRequested)
            {
                var events = await JsonAsync<Events>(HttpMethod.Get, $"v1/rooms/{reply.Room}/events", token);
                if (events.Connections.Length > 120 || events.Connections.Any(id => !RelayAccessList.ValidId(id))) throw new InvalidDataException("中继返回的连接列表无效。");
                foreach (var connection in events.Connections)
                {
                    var game = new TcpClient();
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(3));
                        await game.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
                        session.Track(game, () => BridgeAsync(connection, "host", game, token));
                    }
                    catch (Exception e) when (e is SocketException or OperationCanceledException) { game.Dispose(); await DeleteAsync("v1/connections/" + connection); token.ThrowIfCancellationRequested(); }
                }
            }
        });
        return session;
    }
    public async Task<HttpRelaySession> JoinAsync(PlayerAccount account, string room, CancellationToken ct = default)
    {
        if (!RelayAccessList.ValidId(room)) throw new ArgumentException("旧中继房间码应为 32 位小写十六进制字符串。");
        await AuthorizeAsync(account, ct);
        var probe = await JsonAsync<ConnectionReply>(HttpMethod.Post, $"v1/rooms/{room}/join", ct);
        if (!RelayAccessList.ValidId(probe.Connection)) throw new InvalidDataException("连接 ID 无效。");
        await DeleteAsync("v1/connections/" + probe.Connection);
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var session = new HttpRelaySession(room, ((IPEndPoint)listener.LocalEndpoint).ToString(), listener, () => Task.CompletedTask);
        session.Start(async token =>
        {
            while (!token.IsCancellationRequested)
            {
                var game = await listener.AcceptTcpClientAsync(token);
                session.Track(game, async () =>
                {
                    var connection = await JsonAsync<ConnectionReply>(HttpMethod.Post, $"v1/rooms/{room}/join", token);
                    if (!RelayAccessList.ValidId(connection.Connection)) throw new InvalidDataException("连接 ID 无效。");
                    await BridgeAsync(connection.Connection, "guest", game, token);
                }, maximum: 6);
            }
        });
        return session;
    }
    private async Task BridgeAsync(string connection, string side, TcpClient game, CancellationToken ct)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = cancellation.Token;
        game.NoDelay = true; var stream = game.GetStream(); var path = $"v1/connections/{connection}/{side}";
        async Task Upload()
        {
            var buffer = new byte[HttpRelayState.ChunkSize]; ulong sequence = 0;
            while (true)
            {
                var length = await stream.ReadAsync(buffer, token);
                if (length == 0) { using var finish = await RequestAsync(HttpMethod.Post, path + "/finish", null, token); Check(finish); return; }
                var payload = buffer[..length];
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        using var response = await RequestAsync(HttpMethod.Post, path + "/send?seq=" + sequence, payload, token);
                        if (response.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(25, token); continue; }
                        Check(response); sequence++; break;
                    }
                    catch (HttpRequestException) when (attempt < 2) { await Task.Delay(100, token); }
                }
            }
        }
        async Task Download()
        {
            ulong? ack = null;
            while (true)
            {
                using var response = await RequestAsync(HttpMethod.Get, path + "/receive" + (ack is ulong n ? "?ack=" + n : ""), null, token); Check(response);
                if (response.StatusCode == HttpStatusCode.NoContent) continue;
                if (response.StatusCode == HttpStatusCode.ResetContent) { game.Client.Shutdown(SocketShutdown.Send); return; }
                if (!response.Headers.TryGetValues("X-NSCL-Sequence", out var values) || !ulong.TryParse(values.Single(), out var sequence) || sequence != (ack is ulong previous ? previous + 1 : 0)) throw new InvalidDataException("中继数据序号无效。");
                var bytes = await ReadAsync(response, token); if (bytes.Length == 0) throw new InvalidDataException("中继数据为空。");
                await stream.WriteAsync(bytes, token); ack = sequence;
            }
        }
        async Task Guard(Func<Task> action) { try { await action(); } catch { cancellation.Cancel(); throw; } }
        try { await Task.WhenAll(Guard(Upload), Guard(Download)); }
        finally { cancellation.Cancel(); await DeleteAsync("v1/connections/" + connection); }
    }
    public void Dispose() => http.Dispose();
    private sealed record RoomReply(string Room);
    private sealed record ConnectionReply(string Connection);
    private sealed record Events(string[] Connections);
}

public sealed class HttpRelaySession(string code, string address, TcpListener? listener, Func<Task> release) : IRoomSession
{
    public string Code { get; } = code;
    public string Address { get; } = address;
    public string NodeName => "HTTP 中继";
    public string Status { get; private set; } = "已连接";
    public string? ConnectionError { get; private set; }
    private readonly CancellationTokenSource stopped = new();
    private readonly ConcurrentDictionary<TcpClient, Task> clients = new();
    private Task? loop;
    private int disposed;
    public void Start(Func<CancellationToken, Task> run) => loop = LoopAsync(run);
    private async Task LoopAsync(Func<CancellationToken, Task> run)
    {
        try { await run(stopped.Token); }
        catch (Exception e) when (stopped.IsCancellationRequested && e is OperationCanceledException or SocketException or ObjectDisposedException) { }
        catch (Exception) { Status = "中继连接已中断，请重新连接。"; stopped.Cancel(); listener?.Stop(); foreach (var client in clients.Keys) client.Dispose(); await release(); }
    }
    public void Track(TcpClient client, Func<Task> bridge, int maximum = 120)
    {
        if (clients.Count >= maximum || stopped.IsCancellationRequested) { client.Dispose(); return; }
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Run()
        {
            await start.Task;
            try { await bridge(); }
            catch (Exception e) when (e is IOException or HttpRequestException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidDataException) { ConnectionError = e.Message; }
            finally { clients.TryRemove(client, out _); client.Dispose(); }
        }
        clients[client] = Run(); start.SetResult();
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopped.Cancel(); listener?.Stop(); foreach (var client in clients.Keys) client.Dispose();
        if (loop is not null) await loop;
        await Task.WhenAll(clients.Values); await release(); Status = "已断开";
    }
}
