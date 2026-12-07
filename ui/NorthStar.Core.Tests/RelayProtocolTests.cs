using System.Text;
using System.Text.Json;
using NorthStar.Core;

internal static class RelayProtocolTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Relay protocol assertion failed"); }
    private static string Id(RelayResponse reply, string name) => JsonSerializer.SerializeToElement(reply.Json!).GetProperty(name).GetString()!;
    public static async Task ReplayAsync()
    {
        var access = new RelayAccessList(); var ownerToken = access.IssueMember("offline", "", "RelayHost"); var guestToken = access.IssueMember("offline", "", "RelayGuest");
        var host = access.Authenticate(ownerToken)!; var guest = access.Authenticate(guestToken)!;
        var state = new HttpRelayState();
        var room = Id(await state.HandleAsync(access, host, "POST", "/v1/rooms"), "room");
        Check((await state.HandleAsync(access, host, "POST", "/v1/rooms")).Status == 409);
        var connection = Id(await state.HandleAsync(access, guest, "POST", $"/v1/rooms/{room}/join"), "connection");
        var prefix = $"/v1/connections/{connection}";
        var data = new byte[] { 0, 255, 128, 1 };
        Check((await state.HandleAsync(access, guest, "POST", prefix + "/guest/send", "seq=0", data)).Status == 204);
        Check((await state.HandleAsync(access, guest, "POST", prefix + "/guest/send", "seq=0", [9])).Status == 204);
        var frame = await state.HandleAsync(access, host, "GET", prefix + "/host/receive");
        Check(frame.Sequence == 0 && frame.Bytes!.SequenceEqual(data));
        Check((await state.HandleAsync(access, host, "GET", prefix + "/host/receive")).Bytes!.SequenceEqual(data));
        Check((await state.HandleAsync(access, guest, "POST", prefix + "/host/send", "seq=0", [8])).Status == 403);
        Check((await state.HandleAsync(access, host, "GET", prefix + "/host/receive", "ack=100")).Status == 400);
        Check((await state.HandleAsync(access, guest, "POST", prefix + "/guest/finish")).Status == 204);
        Check((await state.HandleAsync(access, host, "GET", prefix + "/host/receive", "ack=0")).Status == 205);
        Check((await state.HandleAsync(access, host, "GET", prefix + "/host/receive", "ack=0")).Status == 205);
        Check((await state.HandleAsync(access, guest, "POST", prefix + "/guest/send", "seq=1", [1])).Status == 400);
        Check((await state.HandleAsync(access, host, "POST", prefix + "/host/send", "seq=0", [11])).Status == 204);
        Check((await state.HandleAsync(access, guest, "GET", prefix + "/guest/receive")).Bytes!.SequenceEqual(new byte[] { 11 }));
        access.Members.Remove(guest);
        Check((await state.HandleAsync(access, host, "GET", prefix + "/host/receive")).Status == 410);
        Check((await state.HandleAsync(access, guest, "GET", "/v1/me")).Status == 401);
    }
    public static async Task LimitsAsync()
    {
        var access = new RelayAccessList(); var host = new RelayMember(new(Storage.OfflineUuid("RelayHost"), "RelayHost", "offline"), RelayAccessList.Digest(RelayAccessList.Secret())); access.Members.Add(host);
        var state = new HttpRelayState(); var room = Id(await state.HandleAsync(access, host, "POST", "/v1/rooms"), "room");
        var connection = Id(await state.HandleAsync(access, host, "POST", $"/v1/rooms/{room}/join"), "connection");
        var prefix = $"/v1/connections/{connection}/guest/send";
        var bytes = new byte[HttpRelayState.ChunkSize];
        for (var i = 0; i < 8; i++) Check((await state.HandleAsync(access, host, "POST", prefix, "seq=" + i, bytes)).Status == 204);
        Check((await state.HandleAsync(access, host, "POST", prefix, "seq=8", bytes)).Status == 429);
        Check((await state.HandleAsync(access, host, "POST", prefix, "seq=8", new byte[HttpRelayState.ChunkSize + 1])).Status == 413);
        var receive = $"/v1/connections/{connection}/host/receive";
        Check((await state.HandleAsync(access, host, "GET", receive, "ack=0")).Sequence == 1);
        Check((await state.HandleAsync(access, host, "POST", prefix, "seq=8", bytes)).Status == 204);
        for (var i = 1; i < 6; i++) Check((await state.HandleAsync(access, host, "POST", $"/v1/rooms/{room}/join")).Status == 200);
        Check((await state.HandleAsync(access, host, "POST", $"/v1/rooms/{room}/join")).Status == 429);
        for (var i = 0; i < 19; i++)
        {
            var name = "Guest" + i; var member = new RelayMember(new(Storage.OfflineUuid(name), name, "offline"), RelayAccessList.Digest(RelayAccessList.Secret())); access.Members.Add(member);
            for (var j = 0; j < 6; j++) Check((await state.HandleAsync(access, member, "POST", $"/v1/rooms/{room}/join")).Status == 200);
        }
        var observer = new RelayMember(new(Storage.OfflineUuid("Observer"), "Observer", "offline"), RelayAccessList.Digest(RelayAccessList.Secret())); access.Members.Add(observer);
        Check((await state.HandleAsync(access, observer, "POST", $"/v1/rooms/{room}/join")).Status == 429);
        await state.HandleAsync(access, host, "DELETE", $"/v1/connections/{connection}");
        var other = Id(await state.HandleAsync(access, observer, "POST", "/v1/rooms/" + room + "/join"), "connection");
        using var cancellation = new CancellationTokenSource(80);
        try { await state.HandleAsync(access, observer, "GET", $"/v1/connections/{other}/guest/receive", ct: cancellation.Token); throw new Exception("Long poll ignored cancellation"); }
        catch (OperationCanceledException) { }
    }
    public static async Task WakeAndRevokeAsync()
    {
        var access = new RelayAccessList(); var token = access.IssueMember("offline", "", "RelayHost"); var host = access.Authenticate(token)!;
        var state = new HttpRelayState(); var room = Id(await state.HandleAsync(access, host, "POST", "/v1/rooms"), "room");
        var waiting = state.HandleAsync(access, host, "GET", $"/v1/rooms/{room}/events");
        await Task.Delay(40); Check(!waiting.IsCompleted);
        var connection = Id(await state.HandleAsync(access, host, "POST", $"/v1/rooms/{room}/join"), "connection");
        var events = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Check(JsonSerializer.SerializeToElement(events.Json!).GetProperty("connections").EnumerateArray().Single().GetString() == connection);
        access.Members.Clear(); var observer = new RelayMember(new(Storage.OfflineUuid("Observer"), "Observer", "offline"), RelayAccessList.Digest(RelayAccessList.Secret())); access.Members.Add(observer);
        Check((await state.HandleAsync(access, observer, "POST", $"/v1/rooms/{room}/join")).Status == 404);
        Check((await state.HandleAsync(access, observer, "GET", $"/v1/connections/{connection}/guest/receive")).Status == 410);
    }
    public static Task TicketsAsync()
    {
        var now = DateTimeOffset.UtcNow; var room = new string('a', 32); var account = new string('b', 32); var challenge = new string('c', 64); var key = new string('d', 64);
        var ticket = RelayTicket.Issue(room, challenge, account, key, now);
        Check(ticket.Verify(room, challenge, key, now));
        Check(!ticket.Verify(room, challenge, key, now.AddSeconds(31)) && !ticket.Verify(room, new string('e', 64), key, now));
        var expected = System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"[\"{room}\",\"{challenge}\",\"{account}\",{ticket.Expires}]"));
        Check(expected.SequenceEqual(ticket.Signature));
        return Task.CompletedTask;
    }
}
