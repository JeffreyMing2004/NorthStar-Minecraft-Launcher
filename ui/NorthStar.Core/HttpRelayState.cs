namespace NorthStar.Core;

public sealed record RelayResponse(int Status, object? Json = null, byte[]? Bytes = null, ulong? Sequence = null);

/// <summary>Compatibility state machine for the authenticated /v1 byte relay protocol.</summary>
public sealed class HttpRelayState(TimeProvider? clock = null)
{
    public const int ChunkSize = 64 * 1024, QueueLimit = 512 * 1024, MaxConnections = 120;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, Room> rooms = [];
    private readonly Dictionary<string, Connection> connections = [];
    private TaskCompletionSource changed = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset Now => time.GetUtcNow();
    private void Signal() { var previous = changed; changed = NewSignal(); previous.TrySetResult(); }
    private sealed class Room(RelayMember owner, DateTimeOffset seen)
    {
        public RelayMember Owner = owner;
        public DateTimeOffset Seen = seen;
        public Queue<string> Pending = new();
    }
    private sealed class Pipe
    {
        public Queue<(ulong Sequence, byte[] Bytes)> Frames = new();
        public int Bytes;
        public ulong Next;
        public ulong? Acknowledged;
        public bool Finished;
    }
    private sealed class Connection(string room, RelayMember guest, DateTimeOffset seen)
    {
        public string Room = room;
        public RelayMember Guest = guest;
        public DateTimeOffset Seen = seen;
        public Pipe ToHost = new(), ToGuest = new();
    }
    private void RemoveConnection(string id)
    {
        if (connections.Remove(id, out var connection) && rooms.TryGetValue(connection.Room, out var room)) room.Pending = new(room.Pending.Where(p => p != id));
    }
    private void Prune(RelayAccessList access)
    {
        bool Valid(RelayMember m) => access.Members.Contains(m);
        foreach (var id in rooms.Where(pair => Now - pair.Value.Seen >= TimeSpan.FromSeconds(60) || !Valid(pair.Value.Owner)).Select(pair => pair.Key).ToArray()) rooms.Remove(id);
        foreach (var id in connections.Where(pair => !rooms.ContainsKey(pair.Value.Room) || !Valid(pair.Value.Guest) || Now - pair.Value.Seen >= TimeSpan.FromSeconds(60)).Select(pair => pair.Key).ToArray()) RemoveConnection(id);
    }
    public async Task<RelayResponse> HandleAsync(RelayAccessList access, RelayMember member, string method, string path, string query = "", byte[]? body = null, CancellationToken ct = default)
    {
        if (!access.Members.Contains(member)) return new(401);
        body ??= [];
        if (body.Length > ChunkSize) return new(413);
        var parts = path.Trim('/').Split('/');
        var waited = false; var acknowledged = false;
        while (true)
        {
            Task? wait = null;
            lock (gate)
            {
                Prune(access);
                if (method == "GET" && path.TrimEnd('/') == "/v1/me") return new(200, member.Identity);
                if (method == "POST" && path.TrimEnd('/') == "/v1/rooms")
                {
                    if (rooms.Values.Any(r => r.Owner.Identity.Id == member.Identity.Id)) return new(409);
                    var id = Guid.NewGuid().ToString("N"); rooms[id] = new(member, Now); Signal(); return new(200, new { room = id });
                }
                if (parts.Length >= 3 && parts[0] == "v1" && parts[1] == "rooms")
                {
                    var id = parts[2];
                    if (!rooms.TryGetValue(id, out var room)) return new(404);
                    var owns = room.Owner.Identity.Id == member.Identity.Id;
                    if (parts.Length == 3 && method == "DELETE")
                    {
                        if (!owns) return new(404);
                        rooms.Remove(id);
                        foreach (var connection in connections.Where(p => p.Value.Room == id).Select(p => p.Key).ToArray()) RemoveConnection(connection);
                        Signal(); return new(204);
                    }
                    if (parts.Length == 4 && parts[3] == "events" && method == "GET")
                    {
                        if (!owns) return new(404); room.Seen = Now;
                        if (room.Pending.Count == 0 && !waited) wait = changed.Task;
                        else { var pending = room.Pending.ToArray(); room.Pending.Clear(); return new(200, new { connections = pending }); }
                    }
                    else if (parts.Length == 4 && parts[3] == "join" && method == "POST")
                    {
                        if (connections.Count >= MaxConnections || connections.Values.Count(c => c.Guest.Identity.Id == member.Identity.Id) >= 6) return new(429);
                        var connection = Guid.NewGuid().ToString("N"); connections[connection] = new(id, member, Now); room.Pending.Enqueue(connection); Signal(); return new(200, new { connection });
                    }
                    else return new(404);
                }
                else if (parts.Length >= 3 && parts[0] == "v1" && parts[1] == "connections")
                {
                    var id = parts[2];
                    if (!connections.TryGetValue(id, out var connection)) return new(parts.Length == 3 ? 404 : 410);
                    var owns = rooms.TryGetValue(connection.Room, out var room) && room.Owner.Identity.Id == member.Identity.Id;
                    var guest = connection.Guest.Identity.Id == member.Identity.Id;
                    if (parts.Length == 3 && method == "DELETE")
                    {
                        if (!owns && !guest) return new(404); RemoveConnection(id); Signal(); return new(204);
                    }
                    if (parts.Length != 5 || parts[3] is not ("host" or "guest")) return new(404);
                    var hostSide = parts[3] == "host";
                    if (hostSide ? !owns : !guest) return new(403);
                    connection.Seen = Now;
                    var outbound = hostSide ? connection.ToGuest : connection.ToHost;
                    var inbound = hostSide ? connection.ToHost : connection.ToGuest;
                    if (parts[4] == "finish" && method == "POST") { outbound.Finished = true; Signal(); return new(204); }
                    if (parts[4] == "send" && method == "POST")
                    {
                        if (!query.StartsWith("seq=", StringComparison.Ordinal) || !ulong.TryParse(query[4..], out var sequence)) return new(400);
                        if (sequence < outbound.Next) return new(204);
                        if (sequence != outbound.Next || body.Length == 0 || outbound.Finished) return new(400);
                        if (outbound.Bytes + body.Length > QueueLimit) return new(429);
                        outbound.Frames.Enqueue((sequence, body.ToArray())); outbound.Next++; outbound.Bytes += body.Length; Signal(); return new(204);
                    }
                    if (parts[4] != "receive" || method != "GET") return new(404);
                    if (query.Length > 0 && !acknowledged)
                    {
                        if (!query.StartsWith("ack=", StringComparison.Ordinal) || !ulong.TryParse(query[4..], out var ack)) return new(400);
                        if (inbound.Frames.TryPeek(out var first) && first.Sequence == ack) { inbound.Frames.Dequeue(); inbound.Bytes -= first.Bytes.Length; inbound.Acknowledged = ack; Signal(); }
                        else if (inbound.Acknowledged != ack) return new(400);
                        acknowledged = true;
                    }
                    if (inbound.Frames.TryPeek(out var frame)) return new(200, Bytes: frame.Bytes, Sequence: frame.Sequence);
                    if (inbound.Finished) return new(205);
                    if (waited) return new(204);
                    wait = changed.Task;
                }
                else return new(404);
            }
            if (wait is not null)
            {
                try { await wait.WaitAsync(TimeSpan.FromSeconds(1), ct); } catch (TimeoutException) { }
                waited = true;
            }
        }
    }
}
