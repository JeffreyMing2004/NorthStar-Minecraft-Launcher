using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using NorthStar.Core;
namespace NorthStar.WinUI.Views;

public sealed partial class AboutPage : Page
{
    public AboutPage() => InitializeComponent();
    private async void CheckUpdates(object sender, RoutedEventArgs args)
    {
        try
        {
            var service = new UpdateService(App.Workspace.Core.Downloader);
            var update = await service.CheckAsync("0.2.0-alpha.1");
            if (update is null) { await Ui.ExplainAsync("暂无更新", "当前未发现适用于此版本的新发布。"); return; }
            var dialog = Ui.Dialog(update.Title, Ui.Stack(Ui.Text(update.Tag), Ui.Text(update.Notes.Length > 3000 ? update.Notes[..3000] : update.Notes, 12), new HyperlinkButton { Content = "打开发布页", NavigateUri = update.Page }), update.DownloadUrl is not null && update.Hash is not null ? "下载更新包" : "关闭");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || update.DownloadUrl is null || update.Hash is null) return;
            var path = await service.DownloadAsync(update);
            await Ui.ExplainAsync("下载完成", $"已校验完整更新包：\n{path}\n\n退出启动器后，将完整分发包解压到新目录运行。游戏与账号数据保存在用户数据目录中。");
        }
        catch (Exception error) { await Ui.ExplainAsync("检查更新失败", error.Message); }
    }
}
