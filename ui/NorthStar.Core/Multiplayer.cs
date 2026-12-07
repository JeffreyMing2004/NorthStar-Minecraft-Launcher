using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NorthStar.Core;

public sealed class MultiplayerService(Downloader downloader) : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly string[] Endpoints = ["https://auth.minguncle.cn", "https://auth.northstarmc.cn"];
    private async Task<JsonNode> RequestAsync(string endpoint, HttpMethod method, string path, JsonNode? body, string? owner, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, endpoint.TrimEnd('/') + "/" + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (owner is not null) request.Headers.Authorization = new("Bearer", owner);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"联机服务返回 HTTP {(int)response.StatusCode}，请检查房间状态或稍后重试。");
        return response.Content.Headers.ContentLength == 0 || response.StatusCode == HttpStatusCode.NoContent ? new JsonObject() : await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken: ct) ?? new JsonObject();
    }
    private async Task<string> CoordinatorAsync(CancellationToken ct)
    {
        foreach (var endpoint in Endpoints)
        {
            try
            {
                var health = await RequestAsync(endpoint, HttpMethod.Get, "v1/frpc/health", null, null, ct);
                if (health["service"]?.GetValue<string>() == "northstar-multiplayer" && health["protocol"]?.GetValue<int>() == 1) return endpoint;
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException) { ct.ThrowIfCancellationRequested(); }
        }
        throw new IOException("联机主备服务均不可用。");
    }
    public async Task<RoomSession> HostAsync(int port, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default, GameEnvironment? environment = null)
    {
        if (port is < 1 or > 65535) throw new ArgumentException("游戏端口必须为 1–65535。");
        using (var probe = new TcpClient()) await probe.ConnectAsync(IPAddress.Loopback, port, ct);
        var coordinator = await CoordinatorAsync(ct);
        var nodes = (await RequestAsync(coordinator, HttpMethod.Get, "v1/frpc/nodes", null, null, ct)).AsArray();
        progress?.Report(new("正在测速联机节点"));
        var measured = await Task.WhenAll(nodes.Select(async node =>
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(2500);
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(node!["server_addr"]!.GetValue<string>(), node["server_port"]!.GetValue<int>(), timeout.Token);
                return (Node: node, Elapsed: stopwatch.ElapsedMilliseconds);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException) { return (Node: node, Elapsed: long.MaxValue); }
        }));
        var candidates = new JsonArray(measured.Where(n => n.Elapsed < long.MaxValue).OrderBy(n => n.Elapsed).Select(n => JsonValue.Create(n.Node!["id"]!.GetValue<string>()) as JsonNode).ToArray());
        if (candidates.Count == 0) throw new IOException("没有可用联机节点。");
        var executable = await InstallFrpcAsync(ct);
        var lease = await RequestAsync(coordinator, HttpMethod.Post, "v1/frpc/rooms", new JsonObject { ["candidates"] = candidates, ["avoid"] = new JsonArray(), ["environment"] = environment is null ? null : System.Text.Json.JsonSerializer.SerializeToNode(environment, Storage.Json) }, null, ct);
        var room = ValidateRoom(lease["room"]!.GetValue<string>());
        var owner = lease["owner_token"]!.GetValue<string>();
        if (!Regex.IsMatch(owner, "^[0-9a-fA-F]{64}$")) throw new InvalidDataException("房间管理凭据无效。");
        Process? process = null;
        string? configPath = null;
        try
        {
            var route = lease["route"]!;
            var info = route["info"]!;
            var proxy = route["proxy"]!;
            var publicHost = Host(info["public_host"]!.GetValue<string>());
            var remotePort = Port(proxy["remote_port"]!.GetValue<int>());
            configPath = Storage.Child(Storage.DefaultDataDirectory, "relay-runtime/" + Guid.NewGuid().ToString("N") + ".json");
            var transport = new JsonObject { ["heartbeatInterval"] = route["heartbeat_interval"]?.DeepClone(), ["heartbeatTimeout"] = route["heartbeat_timeout"]?.DeepClone() };
            if (route["protocol"] is not null) transport["protocol"] = route["protocol"]!.DeepClone();
            Storage.Write(configPath, new JsonObject
            {
                ["serverAddr"] = Host(info["server_addr"]!.GetValue<string>()), ["serverPort"] = Port(info["server_port"]!.GetValue<int>()),
                ["user"] = route["user"]!.DeepClone(), ["loginFailExit"] = true, ["transport"] = transport,
                ["log"] = new JsonObject { ["to"] = "console", ["level"] = "info", ["disablePrintColor"] = true },
                ["proxies"] = new JsonArray(new JsonObject
                {
                    ["name"] = proxy["name"]!.DeepClone(), ["type"] = "tcp", ["localIP"] = "127.0.0.1", ["localPort"] = port, ["remotePort"] = remotePort,
                    ["transport"] = new JsonObject { ["useEncryption"] = proxy["use_encryption"]?.DeepClone(), ["useCompression"] = proxy["use_compression"]?.DeepClone() }
                })
            });
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-c"); start.ArgumentList.Add(configPath);
            process = Process.Start(start)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Drain(StreamReader reader)
            {
                while (await reader.ReadLineAsync() is string line)
                {
                    if (line.Contains("start proxy success", StringComparison.OrdinalIgnoreCase)) ready.TrySetResult();
                    if (line.Contains("start error", StringComparison.OrdinalIgnoreCase) || line.Contains("login to server failed", StringComparison.OrdinalIgnoreCase)) ready.TrySetException(new IOException("frpc 隧道启动失败。"));
                }
                ready.TrySetException(new IOException("frpc 已退出。"));
            }
            _ = Drain(process.StandardOutput); _ = Drain(process.StandardError);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(25), ct);
            var session = new RoomSession("frpc:" + room, publicHost + ":" + remotePort, info["name"]!.GetValue<string>(), process, null, configPath,
                async () => { try { await RequestAsync(coordinator, HttpMethod.Delete, "v1/frpc/rooms/" + room, null, owner, CancellationToken.None); } catch (Exception) { } });
            session.Monitor(async token =>
            {
                var status = await RequestAsync(coordinator, HttpMethod.Get, "v1/frpc/rooms/" + room + "/status", null, owner, token);
                if (status["open"]?.GetValue<bool>() != true) throw new IOException("房间已关闭。");
            });
            return session;
        }
        catch
        {
            if (process is not null) { if (!process.HasExited) process.Kill(true); process.Dispose(); }
            if (configPath is not null && File.Exists(configPath)) File.Delete(configPath);
            try { await RequestAsync(coordinator, HttpMethod.Delete, "v1/frpc/rooms/" + room, null, owner, CancellationToken.None); } catch (Exception) { }
            throw;
        }
    }
    public async Task<RoomSession> JoinAsync(string code, CancellationToken ct = default)
    {
        if (!code.Trim().StartsWith("frpc:")) throw new ArgumentException("请输入 frpc: 开头的房间码。");
        var room = ValidateRoom(code.Trim()[5..]);
        var coordinator = await CoordinatorAsync(ct);
        var info = await RequestAsync(coordinator, HttpMethod.Get, "v1/frpc/rooms/" + room, null, null, ct);
        var host = Host(info["public_host"]!.GetValue<string>());
        var port = Port(info["remote_port"]!.GetValue<int>());
        using (var probe = new TcpClient()) await probe.ConnectAsync(host, port, ct);
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var session = new RoomSession("frpc:" + room, ((IPEndPoint)listener.LocalEndpoint).ToString(), info["node_name"]?.GetValue<string>() ?? "", null, listener, null, () => Task.CompletedTask);
        session.Forward(host, port);
        session.Monitor(async token => { await RequestAsync(coordinator, HttpMethod.Get, "v1/frpc/rooms/" + room, null, null, token); });
        return session;
    }
    public async Task<GameEnvironment?> EnvironmentAsync(string code, CancellationToken ct = default)
    {
        if (!code.Trim().StartsWith("frpc:")) throw new ArgumentException("请输入 frpc: 开头的房间码。");
        var room = ValidateRoom(code.Trim()[5..]);
        var coordinator = await CoordinatorAsync(ct);
        var info = await RequestAsync(coordinator, HttpMethod.Get, "v1/frpc/rooms/" + room, null, null, ct);
        return info["environment"]?.Deserialize<GameEnvironment>(Storage.Json);
    }
    private static string ValidateRoom(string value) => Regex.IsMatch(value, "^[A-Za-z0-9_-]{8,128}$") ? value : throw new ArgumentException("房间码无效。");
    private static string Host(string value) => Uri.CheckHostName(value) != UriHostNameType.Unknown ? value : throw new InvalidDataException("节点主机名无效。");
    private static int Port(int value) => value is >= 1 and <= 65535 ? value : throw new InvalidDataException("节点端口无效。");
    private async Task<string> InstallFrpcAsync(CancellationToken ct)
    {
        var release = await downloader.JsonAsync("https://api.github.com/repos/fatedier/frp/releases/latest", ct);
        var assets = release["assets"]!.AsArray();
        var asset = assets.FirstOrDefault(a => a?["name"]?.GetValue<string>().EndsWith("_windows_amd64.zip") == true) ?? throw new InvalidDataException("FRP 发布缺少 Windows x64 包。");
        var name = asset["name"]!.GetValue<string>();
        var digest = asset["digest"]?.GetValue<string>();
        string hash;
        if (digest?.StartsWith("sha256:") == true) hash = digest[7..];
        else
        {
            var sums = assets.FirstOrDefault(a => a?["name"]?.GetValue<string>().Contains("sha256", StringComparison.OrdinalIgnoreCase) == true) ?? throw new InvalidDataException("FRP 发布缺少校验清单。");
            var text = await downloader.TextAsync(sums["browser_download_url"]!.GetValue<string>(), ct);
            hash = text.Split('\n').Select(line => line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)).FirstOrDefault(parts => parts.Length == 2 && parts[1].TrimStart('*') == name)?[0] ?? throw new InvalidDataException("FRP 包缺少对应校验值。");
        }
        if (!Regex.IsMatch(hash, "^[0-9a-fA-F]{64}$")) throw new InvalidDataException("FRP 校验值无效。");
        var url = Downloader.WebUri(asset["browser_download_url"]!.GetValue<string>());
        if (url.Host != "github.com" || !url.AbsolutePath.StartsWith("/fatedier/frp/releases/")) throw new InvalidDataException("FRP 下载来源无效。");
        var directory = Storage.Child(Storage.DefaultDataDirectory, "tools/frpc/" + hash);
        var archive = Path.Combine(directory, name);
        await downloader.FileAsync(new(url.AbsoluteUri, archive, hash, asset["size"]!.GetValue<long>(), "SHA256"), ct);
        using var zip = ZipFile.OpenRead(archive);
        var entries = zip.Entries.Where(e => e.Name.Equals("frpc.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length != 1 || entries[0].Length > 128 * 1024 * 1024) throw new InvalidDataException("FRP 压缩包无效。");
        var executable = Path.Combine(directory, "frpc.exe");
        await using (var input = entries[0].Open())
        await using (var output = new FileStream(executable, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true)) await input.CopyToAsync(output, ct);
        return executable;
    }
    public void Dispose() => http.Dispose();
}

public interface IRoomSession : IAsyncDisposable
{
    string Code { get; }
    string Address { get; }
    string NodeName { get; }
    string Status { get; }
}
public sealed class RoomSession(string code, string address, string nodeName, Process? process, TcpListener? listener, string? config, Func<Task> release) : IRoomSession
{
    public string Code { get; } = code;
    public string Address { get; } = address;
    public string NodeName { get; } = nodeName;
    public string Status { get; private set; } = "已连接";
    private readonly CancellationTokenSource stopped = new();
    private readonly SemaphoreSlim connections = new(64);
    private int disposed;
    public void Monitor(Func<CancellationToken, Task> heartbeat) => _ = MonitorLoop(heartbeat);
    private async Task MonitorLoop(Func<CancellationToken, Task> heartbeat)
    {
        try
        {
            while (!stopped.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stopped.Token);
                if (process?.HasExited == true) throw new IOException("frpc 已退出。");
                await heartbeat(stopped.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Status = error.Message; await DisposeAsync(); }
    }
    public void Forward(string host, int port) => _ = AcceptLoop(host, port);
    private async Task AcceptLoop(string host, int port)
    {
        try
        {
            while (!stopped.IsCancellationRequested)
            {
                var local = await listener!.AcceptTcpClientAsync(stopped.Token);
                if (!await connections.WaitAsync(0, stopped.Token)) { local.Dispose(); continue; }
                _ = ForwardOne(local, host, port);
            }
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException or ObjectDisposedException) { }
    }
    private async Task ForwardOne(TcpClient local, string host, int port)
    {
        using (local)
        using (var remote = new TcpClient())
        {
            try
            {
                await remote.ConnectAsync(host, port, stopped.Token);
                async Task Copy(TcpClient from, TcpClient to)
                {
                    await from.GetStream().CopyToAsync(to.GetStream(), stopped.Token);
                    to.Client.Shutdown(SocketShutdown.Send);
                }
                await Task.WhenAll(Copy(local, remote), Copy(remote, local));
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
            finally { connections.Release(); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopped.Cancel(); listener?.Stop();
        if (process is not null) { if (!process.HasExited) process.Kill(true); process.Dispose(); }
        await release();
        if (config is not null && File.Exists(config)) File.Delete(config);
        Status = "已断开";
    }
}
