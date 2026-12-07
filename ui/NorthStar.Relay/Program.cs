using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using NorthStar.Core;

var builder = WebApplication.CreateBuilder(args);
if (!builder.Configuration.AsEnumerable().Any(p => p.Key.Equals("urls", StringComparison.OrdinalIgnoreCase))) builder.WebHost.UseUrls("http://127.0.0.1:27888");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions { PermitLimit = 180, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
var catalogPath = builder.Configuration["catalog"] ?? Path.Combine("relay-data", "frpc-nodes.json");
var catalog = JsonNode.Parse(File.ReadAllText(catalogPath))!.AsObject();
var nodes = catalog["nodes"]!.AsArray();
if (nodes.Count is < 1 or > 32) throw new InvalidDataException("节点数量应为 1–32。");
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
app.UseRateLimiter();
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
app.MapGet("/v1/frpc/health", () => Results.Json(new { service = "northstar-multiplayer", protocol = 1, max_hosts = 28, nodes = nodes.Count, tunnels = nodes.Sum(n => n!["proxies"]!.AsArray().Count), host_codes = false, anonymous_hosts = true, game_port = 25565 }));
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
                rooms[room] = new(slot, SHA256.HashData(Encoding.UTF8.GetBytes(owner)), route, selection["environment"]?.DeepClone(), DateTimeOffset.UtcNow);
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
app.Run();

sealed class Lease(string slot, byte[] ownerHash, JsonObject route, JsonNode? environment, DateTimeOffset seen)
{
    public string Slot { get; } = slot;
    public byte[] OwnerHash { get; } = ownerHash;
    public JsonObject Route { get; } = route;
    public JsonNode? Environment { get; } = environment;
    public DateTimeOffset Seen { get; set; } = seen;
}
