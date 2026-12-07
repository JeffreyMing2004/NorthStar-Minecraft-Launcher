using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using NorthStar.Core;

internal static class RelayIntegration
{
    public static async Task<int> RunAsync(string url, string accessPath)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)); var ct = timeout.Token;
        try
        {
            var access = new RelayAccessList();
            var hostToken = access.IssueMember("offline", "", "RelayHost"); var guestToken = access.IssueMember("offline", "", "RelayGuest"); var observerToken = access.IssueMember("offline", "", "Observer");
            Storage.Write(accessPath, access);
            var hostAccount = new PlayerAccount { Id = Storage.OfflineUuid("RelayHost"), Name = "RelayHost", Kind = "offline" };
            var guestAccount = new PlayerAccount { Id = Storage.OfflineUuid("RelayGuest"), Name = "RelayGuest", Kind = "offline" };
            using var host = new HttpRelayClient(url, hostToken); using var guest = new HttpRelayClient(url, guestToken);
            using var raw = new HttpClient { BaseAddress = new(url) };
            raw.DefaultRequestHeaders.Authorization = new("Bearer", hostToken);
            var identity = await raw.GetFromJsonAsync<RelayIdentity>("/v1/me", ct);
            Check(identity?.Id == hostAccount.Id, "legacy /me response");
            try { await host.AuthorizeAsync(guestAccount, ct); throw new Exception("wrong selected identity accepted"); } catch (InvalidOperationException) { }
            var game = new TcpListener(IPAddress.Loopback, 0); game.Start(); var gamePort = ((IPEndPoint)game.LocalEndpoint).Port;
            using var gameStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var echo = EchoAsync(game, gameStop.Token);
            try
            {
                await using var hosted = await host.HostAsync(hostAccount, gamePort, ct);
                await using var joined = await guest.JoinAsync(guestAccount, hosted.Code, ct);
                var endpoint = IPEndPoint.Parse(joined.Address);
                raw.DefaultRequestHeaders.Authorization = new("Bearer", observerToken);
                for (var request = 0; request < 190; request++)
                {
                    using var identityProbe = await raw.GetAsync("/v1/me", ct);
                    Check(identityProbe.StatusCode == HttpStatusCode.OK, "legacy streams must not hit the public allocation rate limit");
                }
                raw.DefaultRequestHeaders.Authorization = new("Bearer", hostToken);
                for (var round = 0; round < 3; round++)
                {
                    using var peer = new TcpClient(); await peer.ConnectAsync(endpoint, ct);
                    var stream = peer.GetStream();
                    var bytes = new byte[150000 + round]; new Random(round).NextBytes(bytes);
                    await stream.WriteAsync(bytes, ct); peer.Client.Shutdown(SocketShutdown.Send);
                    using var received = new MemoryStream(); await stream.CopyToAsync(received, ct);
                    if (!bytes.SequenceEqual(received.ToArray())) throw new Exception($"Binary echo mismatch: expected {bytes.Length}, received {received.Length}. Host: {hosted.ConnectionError}; guest: {joined.ConnectionError}");
                }
                Check(hosted.Status == "已连接" && joined.Status == "已连接", "normal disconnect must keep room alive");
                using var duplicate = await raw.PostAsync("/v1/rooms", null, ct); Check(duplicate.StatusCode == HttpStatusCode.Conflict, "one room per member");
                access.Members.RemoveAll(m => m.Identity.Id == guestAccount.Id); Storage.Write(accessPath, access);
                raw.DefaultRequestHeaders.Authorization = new("Bearer", guestToken);
                using var revoked = await raw.GetAsync("/v1/me", ct); Check(revoked.StatusCode == HttpStatusCode.Unauthorized, "guest credential revocation");
                access.Members.RemoveAll(m => m.Identity.Id == hostAccount.Id); Storage.Write(accessPath, access);
                raw.DefaultRequestHeaders.Authorization = new("Bearer", observerToken);
                using var closed = await raw.PostAsync($"/v1/rooms/{hosted.Code}/join", null, ct); Check(closed.StatusCode == HttpStatusCode.NotFound, "revoked owner's room closes");
            }
            finally { gameStop.Cancel(); game.Stop(); await echo; }
            Console.WriteLine("HTTP relay integration passed: selected identity, binary TCP forwarding, frame acknowledgments, half-close replies, repeated connections and live credential revocation.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    private static void Check(bool value, string name) { if (!value) throw new Exception("Integration failure: " + name); }
    private static async Task EchoAsync(TcpListener listener, CancellationToken ct)
    {
        var peers = new List<Task>();
        async Task One(TcpClient peer)
        {
            using (peer)
            {
                try { var stream = peer.GetStream(); using var data = new MemoryStream(); await stream.CopyToAsync(data, ct); await stream.WriteAsync(data.ToArray(), ct); peer.Client.Shutdown(SocketShutdown.Send); }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException) { }
            }
        }
        try { while (!ct.IsCancellationRequested) peers.Add(One(await listener.AcceptTcpClientAsync(ct))); }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { }
        await Task.WhenAll(peers);
    }
}
