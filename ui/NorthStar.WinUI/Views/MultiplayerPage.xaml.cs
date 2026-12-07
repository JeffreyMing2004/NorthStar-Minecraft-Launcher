using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.Core;

namespace NorthStar.WinUI.Views;

public sealed partial class MultiplayerPage : Page
{
    private static IRoomSession? session;
    private static HttpRelayClient? legacyClient;
    internal static async Task CloseSessionAsync()
    {
        if (session is not null) await session.DisposeAsync(); session = null;
        legacyClient?.Dispose(); legacyClient = null;
    }
    public MultiplayerPage() { InitializeComponent(); UpdateStatus(); }
    private void UpdateStatus() => RoomStatus.Text = session is null ? "尚未连接房间" : $"房间码：{session.Code}\n节点：{session.NodeName}\n游戏连接地址：{session.Address}\n状态：{session.Status}";
    private void CodeChanged(object sender, TextChangedEventArgs args) => JoinButton.IsEnabled = !string.IsNullOrWhiteSpace(RoomCode.Text);
    private async void CreateRoom(object sender, RoutedEventArgs args)
    {
        var port = new NumberBox { Header = "游戏对局域网开放后的端口", Value = 25565, Minimum = 1, Maximum = 65535, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var dialog = Ui.Dialog("创建房间", Ui.Stack(port, Ui.Text("请先在 Minecraft 中对局域网开放。启动器会下载并校验 frpc，测速后申请隧道。", 12)), "创建");
        port.ValueChanged += (_, _) => dialog.IsPrimaryButtonEnabled = double.IsFinite(port.Value) && port.Value >= 1 && port.Value <= 65535 && Math.Truncate(port.Value) == port.Value;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await CloseSessionAsync();
            RoomStatus.Text = "正在创建房间…";
            var environment = App.Workspace.SelectedInstance?.Source is GameInstance instance ? await GameEnvironment.CollectAsync(App.Workspace.Core, instance) : null;
            session = await App.Workspace.Core.Multiplayer.HostAsync((int)port.Value, new Progress<DownloadProgress>(p => RoomStatus.Text = p.Stage), environment: environment);
            UpdateStatus();
        }
        catch (Exception error) { await Ui.ExplainAsync("创建房间失败", error.Message); UpdateStatus(); }
    }
    private async void JoinRoom(object sender, RoutedEventArgs args)
    {
        try
        {
            var remote = await App.Workspace.Core.Multiplayer.EnvironmentAsync(RoomCode.Text);
            if (remote is not null && App.Workspace.SelectedInstance?.Source is GameInstance instance)
            {
                var differences = (await GameEnvironment.CollectAsync(App.Workspace.Core, instance)).Differences(remote);
                if (differences.Count > 0)
                {
                    var confirm = Ui.Dialog("核对联机环境", Ui.Text(string.Join("\n", differences)), "仍然连接");
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                }
            }
            await CloseSessionAsync();
            RoomStatus.Text = "正在连接房间…";
            session = await App.Workspace.Core.Multiplayer.JoinAsync(RoomCode.Text);
            UpdateStatus();
            await Ui.ExplainAsync("已连接", $"在 Minecraft 多人游戏中添加服务器地址：\n{session.Address}");
        }
        catch (Exception error) { await Ui.ExplainAsync("加入失败", error.Message); UpdateStatus(); }
    }
    private async void Disconnect(object sender, RoutedEventArgs args)
    {
        await CloseSessionAsync(); UpdateStatus();
    }
    private async void DiscoverLan(object sender, RoutedEventArgs args)
    {
        try
        {
            RoomStatus.Text = "正在搜索局域网世界…";
            var worlds = await LanDiscovery.DiscoverAsync(TimeSpan.FromSeconds(4));
            RoomStatus.Text = worlds.Count == 0 ? "没有发现广播中的局域网世界。请先在游戏内对局域网开放。" : string.Join("\n", worlds.Select(w => $"{w.Description} · {w.Host}:{w.Port}"));
        }
        catch (Exception error) { await Ui.ExplainAsync("搜索失败", error.Message); }
    }
    private async void ConnectLegacy(object sender, RoutedEventArgs args)
    {
        if (App.Workspace.SelectedAccount?.Source is not PlayerAccount account) { await Ui.ExplainAsync("请选择账号", "旧中继凭证需要绑定当前游戏身份，请先添加并选择账号。"); return; }
        var endpoint = new TextBox { Header = "自建中继 HTTPS 地址", PlaceholderText = "https://relay.example.com" };
        var credential = new PasswordBox { Header = "管理员发放的账号凭证" };
        var mode = new ComboBox { Header = "操作", ItemsSource = new[] { "创建房间", "加入房间" }, SelectedIndex = 0 };
        var code = new TextBox { Header = "旧中继房间码（加入时填写）", MaxLength = 32 };
        var port = new NumberBox { Header = "本地游戏端口（创建时使用）", Value = 25565, Minimum = 1, Maximum = 65535 };
        var dialog = Ui.Dialog("自建 HTTP 中继", Ui.Stack(endpoint, credential, mode, code, port, Ui.Text("凭证仅用于本次连接，不写入设置或日志。公开 frpc 房间仍使用页面上的默认入口。", 12)), "连接");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        HttpRelayClient? client = null;
        try
        {
            if (!double.IsFinite(port.Value) || Math.Truncate(port.Value) != port.Value || port.Value is < 1 or > 65535) throw new ArgumentException("本地端口必须为 1–65535 的整数。");
            client = new HttpRelayClient(endpoint.Text.Trim(), credential.Password); credential.Password = "";
            await CloseSessionAsync();
            session = mode.SelectedIndex == 0 ? await client.HostAsync(account, (int)port.Value) : await client.JoinAsync(account, code.Text.Trim());
            legacyClient = client; client = null; UpdateStatus();
            await Ui.ExplainAsync("已连接自建中继", $"房间码：{session.Code}\n游戏连接地址：{session.Address}");
        }
        catch (Exception error) { client?.Dispose(); await Ui.ExplainAsync("连接失败", error.Message); UpdateStatus(); }
        finally { credential.Password = ""; }
    }
}
