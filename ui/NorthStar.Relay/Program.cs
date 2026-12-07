using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using NorthStar.Core;
using NorthStar.Relay;

if (RelayAdmin.Run(args) is int adminExitCode) return adminExitCode;
if (args.FirstOrDefault() is "serve" or "serve-frpc")
{
    if (args.Length is < 2 or > 4) { Console.Error.WriteLine("用法：serve <凭证JSON> [127.0.0.1:17630] [节点JSON] | serve-frpc <节点JSON> [127.0.0.1:17630]"); return 1; }
    var options = new List<string> { args[0] == "serve" ? "--access" : "--catalog", args[1], "--urls", "http://" + (args.Length > 2 ? args[2] : "127.0.0.1:17630") };
    if (args[0] == "serve" && args.Length == 4) options.AddRange(["--catalog", args[3]]);
    args = options.ToArray();
}

var builder = WebApplication.CreateBuilder(args);
if (!builder.Configuration.AsEnumerable().Any(p => p.Key.Equals("urls", StringComparison.OrdinalIgnoreCase))) builder.WebHost.UseUrls("http://127.0.0.1:27888");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions { PermitLimit = 180, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
var catalogPath = builder.Configuration["catalog"] ?? Path.Combine("relay-data", "frpc-nodes.json");
var accessPath = builder.Configuration["access"];
if (accessPath is not null) RelayAccessList.Load(accessPath);
var catalog = File.Exists(catalogPath) ? JsonNode.Parse(File.ReadAllText(catalogPath))!.AsObject() : null;
var nodes = catalog?["nodes"]?.AsArray() ?? [];
if (nodes.Count > 32 || nodes.Count == 0 && accessPath is null) throw new InvalidDataException("需提供有效节点池或旧协议凭证文件。");
var ids = new HashSet<string>();
foreach (var node in nodes)
{
    var info = node!["info"]!;
    if (!ids.Add(Storage.Id(info["id"]!.GetValue<string>()))) throw new InvalidDataException("节点 ID 重复。");
    foreach (var key in new[] { "server_addr", "public_host" }) if (Uri.CheckHostName(info[key]!.GetValue<string>()) == UriHostNameType.Unknown) throw new InvalidDataException("节点地址无效。");
    if (info["server_port"]!.GetValue<int>() is < 1 or > 65535) throw new InvalidDataException("节点端口无效。");
    var ports = new HashSet<int>();
    foreach (var proxy in node["proxies"]!.AsArray())
        if (proxy!["remote_port"]!.GetValue<int>() is not (>= 1 and <= 65535) || !ports.Add(proxy["remote_port"]!.GetValue<int>())) throw new InvalidDataException("隧道端口无效或重复。");
}
var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    try { await next(); }
    catch (Exception e) when (!context.Response.HasStarted && e is ArgumentException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException or NullReferenceException)
    { context.Response.StatusCode = 400; }
});
// A Minecraft byte stream can legitimately issue hundreds of frame/ack requests.
// Keep the public room-allocation rate limit separate from the legacy stream's
// bounded in-flight requests, connection quota and per-pipe byte budget.
app.UseWhen(context => context.Request.Path.StartsWithSegments("/v1/frpc"), branch => branch.UseRateLimiter());
var legacyState = new HttpRelayState();
var legacyRequests = new SemaphoreSlim(192, 192);
app.MapMethods("/v1/{**legacy}", ["GET", "POST", "DELETE"], async (HttpContext context) =>
{
    if (!await legacyRequests.WaitAsync(0, context.RequestAborted)) { context.Response.StatusCode = 503; return; }
    try
    {
        if (accessPath is null) { context.Response.StatusCode = 503; return; }
        RelayAccessList access;
        try { access = RelayAccessList.Load(accessPath); } catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidDataException) { context.Response.StatusCode = 503; return; }
        var header = context.Request.Headers.Authorization.ToString();
        var member = header.StartsWith("Bearer ", StringComparison.Ordinal) ? access.Authenticate(header[7..]) : null;
        if (member is null) { context.Response.StatusCode = 401; return; }
        using var body = new MemoryStream(); var buffer = new byte[8192]; int length;
        while ((length = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
        {
            if (body.Length + length > HttpRelayState.ChunkSize) { context.Response.StatusCode = 413; return; }
            body.Write(buffer, 0, length);
        }
        var reply = await legacyState.HandleAsync(access, member, context.Request.Method, context.Request.Path.Value!, context.Request.QueryString.Value?.TrimStart('?') ?? "", body.ToArray(), context.RequestAborted);
        context.Response.StatusCode = reply.Status;
        if (reply.Sequence is ulong sequence) context.Response.Headers["X-NSCL-Sequence"] = sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (reply.Bytes is byte[] bytes) { context.Response.ContentType = "application/octet-stream"; await context.Response.Body.WriteAsync(bytes, context.RequestAborted); }
        else if (reply.Json is not null) await context.Response.WriteAsJsonAsync(reply.Json, context.RequestAborted);
    }
    finally { legacyRequests.Release(); }
}).DisableRateLimiting();
var gate = new object();
var rooms = new Dictionary<string, Lease>();
void Prune()
{
    foreach (var id in rooms.Where(pair => DateTimeOffset.UtcNow - pair.Value.Seen > TimeSpan.FromSeconds(90)).Select(pair => pair.Key).ToArray()) rooms.Remove(id);
}
bool Own(HttpContext context, Lease lease)
{
    var header = context.Request.Headers.Authorization.ToString();
    if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length != 71) return false;
    return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(header[7..])), lease.OwnerHash);
}
app.MapGet("/v1/frpc/health", () => nodes.Count == 0 ? (IResult)Results.StatusCode(503) : Results.Json(new { service = "northstar-multiplayer", protocol = 1, max_hosts = 28, nodes = nodes.Count, tunnels = nodes.Sum(n => n!["proxies"]!.AsArray().Count), host_codes = false, anonymous_hosts = true, game_port = 25565 }));
app.MapGet("/v1/frpc/nodes", () => Results.Json(nodes.Select(n => n!["info"]!.DeepClone()).ToArray()));
app.MapPost("/v1/frpc/rooms", (JsonObject selection) =>
{
    if (selection["candidates"] is not JsonArray candidates || candidates.Count is < 1 or > 32 || selection["avoid"] is not JsonArray avoid || avoid.Count > 128) return Results.BadRequest();
    var requested = candidates.Select(n => n!.GetValue<string>()).ToArray();
    if (requested.Distinct().Count() != requested.Length || requested.Any(id => !ids.Contains(id))) return Results.BadRequest();
    lock (gate)
    {
        Prune();
        if (rooms.Count >= 28) return Results.StatusCode(409);
        foreach (var id in requested)
        {
            var node = nodes.First(n => n!["info"]!["id"]!.GetValue<string>() == id)!;
            foreach (var proxy in node["proxies"]!.AsArray().OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)))
            {
                var slot = id + ":" + proxy!["remote_port"]!.GetValue<int>();
                if (rooms.Values.Any(lease => lease.Slot == slot) || avoid.Any(n => n?.GetValue<string>() == slot)) continue;
                var route = node.DeepClone().AsObject(); route.Remove("proxies"); route["proxy"] = proxy.DeepClone();
                var room = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                var owner = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                rooms[room] = new(slot, SHA256.HashData(Encoding.UTF8.GetBytes(owner)), key, route, selection["environment"]?.DeepClone(), DateTimeOffset.UtcNow);
                return Results.Json(new JsonObject { ["room"] = room, ["key"] = key, ["owner_token"] = owner, ["route"] = route.DeepClone() });
            }
        }
        return Results.StatusCode(409);
    }
});
app.MapGet("/v1/frpc/rooms/{room}", (string room) =>
{
    lock (gate)
    {
        Prune(); if (!rooms.TryGetValue(room, out var lease)) return Results.NotFound();
        return Results.Json(new JsonObject { ["environment"] = lease.Environment?.DeepClone(), ["node_name"] = lease.Route["info"]!["name"]!.DeepClone(), ["public_host"] = lease.Route["info"]!["public_host"]!.DeepClone(), ["remote_port"] = lease.Route["proxy"]!["remote_port"]!.DeepClone() });
    }
});
app.MapGet("/v1/frpc/rooms/{room}/status", (HttpContext context, string room) =>
{
    lock (gate)
    {
        Prune(); if (!rooms.TryGetValue(room, out var lease)) return Results.NotFound();
        if (!Own(context, lease)) return Results.Unauthorized();
        lease.Seen = DateTimeOffset.UtcNow; return Results.Json(new { open = true });
    }
});
app.MapDelete("/v1/frpc/rooms/{room}", (HttpContext context, string room) =>
{
    lock (gate)
    {
        Prune(); if (!rooms.TryGetValue(room, out var lease)) return Results.NotFound();
        if (!Own(context, lease)) return Results.Unauthorized();
        rooms.Remove(room); return Results.NoContent();
    }
});
app.MapPost("/v1/frpc/rooms/{room}/tickets", (string room, JsonObject input) =>
{
    var challenge = input["challenge"]?.GetValue<string>() ?? "";
    if (!System.Text.RegularExpressions.Regex.IsMatch(challenge, "^[a-fA-F0-9]{64}$")) return Results.BadRequest();
    lock (gate)
    {
        Prune(); if (!rooms.TryGetValue(room, out var lease)) return Results.NotFound();
        var ticket = RelayTicket.Issue(room, challenge, Guid.NewGuid().ToString("N"), lease.Key);
        return Results.Json(new { room = ticket.Room, challenge = ticket.Challenge, account = ticket.Account, expires = ticket.Expires, signature = ticket.Signature.Select(b => (int)b).ToArray() });
    }
});
app.MapPost("/v1/frpc/rooms/{room}/tickets/{challenge}/heartbeat", (string room, string challenge) =>
{
    lock (gate) { Prune(); return rooms.ContainsKey(room) ? (IResult)Results.NoContent() : Results.NotFound(); }
});
app.MapDelete("/v1/frpc/rooms/{room}/tickets/{challenge}", (string room, string challenge) =>
{
    lock (gate) { Prune(); return rooms.ContainsKey(room) ? (IResult)Results.NoContent() : Results.NotFound(); }
});
app.Run();
return 0;

sealed class Lease(string slot, byte[] ownerHash, string key, JsonObject route, JsonNode? environment, DateTimeOffset seen)
{
    public string Slot { get; } = slot;
    public byte[] OwnerHash { get; } = ownerHash;
    public string Key { get; } = key;
    public JsonObject Route { get; } = route;
    public JsonNode? Environment { get; } = environment;
    public DateTimeOffset Seen { get; set; } = seen;
}
