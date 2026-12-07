using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace NorthStar.Core;

public sealed record LanWorld(string Host, int Port, string Description);
public static class LanDiscovery
{
    public static async Task<IReadOnlyList<LanWorld>> DiscoverAsync(TimeSpan duration, CancellationToken ct = default)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.ExclusiveAddressUse = false;
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 4445));
        udp.JoinMulticastGroup(IPAddress.Parse("224.0.2.60"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(duration);
        var worlds = new Dictionary<string, LanWorld>();
        try
        {
            while (!timeout.IsCancellationRequested)
            {
                var response = await udp.ReceiveAsync(timeout.Token);
                if (response.Buffer.Length > 4096) continue;
                var text = Encoding.UTF8.GetString(response.Buffer);
                var match = Regex.Match(text, @"^\[MOTD\](.*?)\[/MOTD\]\[AD\]([0-9]{1,5})\[/AD\]$");
                if (!match.Success || !int.TryParse(match.Groups[2].Value, out var port) || port is < 1 or > 65535) continue;
                var host = response.RemoteEndPoint.Address.ToString();
                worlds[host + ":" + port] = new(host, port, match.Groups[1].Value);
            }
        }
        catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
        return worlds.Values.ToArray();
    }
}
