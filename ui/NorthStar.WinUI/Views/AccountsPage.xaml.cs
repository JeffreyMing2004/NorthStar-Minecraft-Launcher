using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.Core;
using NorthStar.WinUI.Models;
using NorthStar.WinUI.Services;
using System.Diagnostics;

namespace NorthStar.WinUI.Views;

public sealed partial class AccountsPage : Page
{
    public ApplicationWorkspace Workspace => App.Workspace;
    public AccountsPage() { InitializeComponent(); UpdateDetails(); }
    private void AccountChanged(object sender, SelectionChangedEventArgs args) => UpdateDetails();
    private void UpdateDetails()
    {
        if (SelectedName is null) return;
        var account = AccountList.SelectedItem as AccountModel ?? Workspace.SelectedAccount;
        Workspace.SelectedAccount = account;
        SelectedName.Text = account?.Name ?? "尚未添加账号";
        SelectedDescription.Text = account is null ? "添加一个游戏身份以开始冒险。" : $"当前选择 · {account.Kind}";
    }
    private async void AddAccount(object sender, RoutedEventArgs args)
    {
        await ShowAddAccountAsync();
    }
    internal async Task ShowAddAccountAsync()
    {
        var kind = new ComboBox { Header = "账号类型", ItemsSource = new[] { "离线账号", "Microsoft", "外置认证" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var name = new TextBox { Header = "玩家名 / 认证站登录名", MaxLength = 128 };
        var server = new TextBox { Header = "Yggdrasil API 根地址", PlaceholderText = "https://example.com/api/yggdrasil/", Visibility = Visibility.Collapsed };
        var password = new PasswordBox { Header = "密码", Visibility = Visibility.Collapsed };
        var client = new TextBox { Header = "Microsoft Client ID", Text = Workspace.Settings.MicrosoftClientId, Visibility = Visibility.Collapsed };
        var method = new ComboBox { Header = "Microsoft 登录方式", ItemsSource = new[] { "浏览器登录（推荐）", "设备码登录（备用）" }, SelectedIndex = 0, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Stretch };
        var dialog = Ui.Dialog("添加账号", Ui.Stack(kind, name, server, password, client, method), "添加 / 登录");
        void Update()
        {
            name.Visibility = kind.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
            client.Visibility = kind.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            method.Visibility = client.Visibility;
            server.Visibility = password.Visibility = kind.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = kind.SelectedIndex switch
            {
                0 => System.Text.RegularExpressions.Regex.IsMatch(name.Text, "^[A-Za-z0-9_]{3,16}$"),
                1 => Guid.TryParse(client.Text, out _),
                _ => !string.IsNullOrWhiteSpace(name.Text) && password.Password.Length > 0 && Uri.TryCreate(server.Text, UriKind.Absolute, out var uri) && uri.Scheme == "https"
            };
        }
        kind.SelectionChanged += (_, _) => Update(); name.TextChanged += (_, _) => Update();
        client.TextChanged += (_, _) => Update(); server.TextChanged += (_, _) => Update(); password.PasswordChanged += (_, _) => Update(); Update();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            if (kind.SelectedIndex == 0) Workspace.AddOffline(name.Text);
            else if (kind.SelectedIndex == 2)
            {
                var secret = password.Password; password.Password = "";
                var session = await Workspace.Core.Authentication.LoginExternalAsync(server.Text, name.Text, secret);
                Workspace.AddAccount(session.Account);
            }
            else
            {
                Workspace.Settings.MicrosoftClientId = client.Text.Trim(); Workspace.Core.Save();
                if (method.SelectedIndex == 1)
                {
                    await ShowDeviceLoginAsync(client.Text.Trim());
                    AccountList.SelectedItem = Workspace.SelectedAccount;
                    UpdateDetails();
                    return;
                }
                using var cancellation = new CancellationTokenSource();
                var status = new TextBox { IsReadOnly = true, Header = "登录状态", Text = "正在打开 Microsoft 登录页面…" };
                var login = Ui.Dialog("登录 Microsoft", Ui.Stack(Ui.Text("请在浏览器中完成 Microsoft 登录。授权回调只监听本机地址，完成后此窗口会自动关闭。"), status));
                login.PrimaryButtonText = ""; login.CloseButtonText = "取消";
                login.CloseButtonClick += (_, _) => cancellation.Cancel();
                var showing = login.ShowAsync();
                try
                {
                    var session = await Workspace.Core.Authentication.LoginMicrosoftBrowserAsync(client.Text.Trim(), authorization =>
                    {
                        status.Text = "已打开 Microsoft 登录页面，等待授权回调…";
                        Process.Start(new ProcessStartInfo(authorization.AbsoluteUri) { UseShellExecute = true });
                    }, ct: cancellation.Token);
                    Workspace.AddAccount(session.Account);
                }
                finally { login.Hide(); await showing; }
            }
            AccountList.SelectedItem = Workspace.SelectedAccount;
            UpdateDetails();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { await Ui.ExplainAsync("账号操作失败", error.Message); }
    }
    internal async Task ShowDeviceLoginAsync(string clientId, Func<Action<DeviceAuthorization>, CancellationToken, Task<AccountSession>>? authenticate = null)
    {
        using var cancellation = new CancellationTokenSource();
        var code = new TextBox { Header = "一次性验证码", IsReadOnly = true, Text = "正在获取…", FontSize = 24 };
        var address = new TextBox { Header = "Microsoft 授权网址", IsReadOnly = true };
        var status = Ui.Text("正在请求设备码…", 12);
        Uri? verificationUri = null;
        var open = Ui.Button("打开授权网页", (_, _) =>
        {
            if (verificationUri is null) return;
            try { Process.Start(new ProcessStartInfo(verificationUri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception) { status.Text = "无法打开浏览器，请复制上方网址手动打开。"; }
        });
        open.IsEnabled = false;
        var login = Ui.Dialog("Microsoft 设备码登录", Ui.Stack(Ui.Text("在 Microsoft 授权网页输入下方验证码。仅在你主动发起的登录中使用此码，完成授权后窗口自动关闭。"), code, address, open, status));
        login.PrimaryButtonText = "";
        login.CloseButtonClick += (_, _) => cancellation.Cancel();
        login.Closed += (_, _) => cancellation.Cancel();
        var showing = login.ShowAsync();
        try
        {
            void Show(DeviceAuthorization authorization)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                code.Text = authorization.Code;
                verificationUri = authorization.VerificationUri;
                address.Text = verificationUri.AbsoluteUri;
                status.Text = $"等待授权，有效期至 {authorization.Expires.ToLocalTime():HH:mm:ss}。";
                open.IsEnabled = true;
            }
            var session = await (authenticate is null
                ? Workspace.Core.Authentication.LoginMicrosoftDeviceAsync(clientId, Show, ct: cancellation.Token)
                : authenticate(Show, cancellation.Token));
            cancellation.Token.ThrowIfCancellationRequested();
            Workspace.AddAccount(session.Account);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally { login.Hide(); await showing; }
    }
    private async void RemoveAccount(object sender, RoutedEventArgs args)
    {
        if (Workspace.SelectedAccount?.Source is not PlayerAccount account) return;
        var dialog = Ui.Dialog("移除账号", Ui.Text($"从启动器移除 {account.Name} 及其保存的登录凭据？"), "移除");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try { Workspace.Core.Authentication.Remove(account); Workspace.Core.Accounts.Remove(account); Workspace.Core.Save(); Workspace.Reload(); UpdateDetails(); }
        catch (Exception error) { await Ui.ExplainAsync("移除失败", error.Message); }
    }
    private async void ManageSkin(object sender, RoutedEventArgs args)
    {
        if (Workspace.SelectedAccount?.Source is not PlayerAccount account) return;
        try
        {
            using var local = new SkinService(Workspace.Core.Authentication, Workspace.Core.DataDirectory);
            if (account.Kind == "offline")
            {
                var offlinePath = new TextBox { Header = "皮肤 PNG 文件绝对路径" };
                var offlineSlim = new CheckBox { Content = "纤细手臂（Alex）" };
                var remove = new CheckBox { Content = "移除已保存的本地预览皮肤" };
                var offlineDialog = Ui.Dialog("离线账号皮肤预览", Ui.Stack(offlinePath, offlineSlim, remove, Ui.Text("本地预览只影响启动器内展示。LittleSkin 皮肤和披风按玩家名读取；本地皮肤覆盖不会隐藏披风。", 12)), "保存");
                if (await offlineDialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (remove.IsChecked == true) local.RemoveLocal(account);
                else
                {
                    await Controls.PlayerPreview.DecodeAsync(offlinePath.Text.Trim(), offlineSlim.IsChecked == true, default);
                    await local.SaveLocalAsync(account, offlinePath.Text.Trim(), offlineSlim.IsChecked == true);
                }
                Workspace.RefreshSkin();
                return;
            }
            if (account.Kind != "microsoft") { await Ui.ExplainAsync("皮肤管理", "正版皮肤与披风管理需要 Microsoft 账号。"); return; }
            var profile = await Workspace.Core.Authentication.ProfileAsync(account);
            var path = new TextBox { Header = "皮肤 PNG 文件绝对路径" };
            var slim = new CheckBox { Content = "纤细手臂（Alex）" };
            var capes = profile["capes"]?.AsArray().Select(n => (Id: n!["id"]!.GetValue<string>(), Name: n["alias"]?.GetValue<string>() ?? "披风")).ToArray() ?? [];
            var cape = new ComboBox { Header = "披风", ItemsSource = new[] { "保持当前披风", "隐藏披风" }.Concat(capes.Select(c => c.Name)).ToArray(), SelectedIndex = 0 };
            var dialog = Ui.Dialog("皮肤与披风", Ui.Stack(path, slim, cape), "应用");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (!string.IsNullOrWhiteSpace(path.Text)) await Workspace.Core.Authentication.UploadSkinAsync(account, path.Text.Trim(), slim.IsChecked == true);
            if (cape.SelectedIndex == 1) await Workspace.Core.Authentication.SelectCapeAsync(account, null);
            if (cape.SelectedIndex > 1) await Workspace.Core.Authentication.SelectCapeAsync(account, capes[cape.SelectedIndex - 2].Id);
            Workspace.RefreshSkin();
            await Ui.ExplainAsync("已应用", "皮肤与披风设置已提交到 Minecraft 服务。");
        }
        catch (Exception error) { await Ui.ExplainAsync("皮肤操作失败", error.Message); }
    }
}
