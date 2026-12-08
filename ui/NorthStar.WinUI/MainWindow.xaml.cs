using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.WinUI.Views;
using NorthStar.WinUI.Services;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace NorthStar.WinUI;

public sealed partial class MainWindow : Window
{
    internal Frame PageFrame => ContentFrame;
    internal FrameworkElement LayoutRoot => Root;
    public ApplicationWorkspace Workspace => App.Workspace;
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
    private static readonly Dictionary<string, (Type Page, string Title, string Subtitle)> Routes = new()
    {
        ["home"] = (typeof(HomePage), "开始", "下一段旅程，从这里开始。"),
        ["instances"] = (typeof(InstancesPage), "游戏实例", "收藏不同的世界，保留每一种玩法。"),
        ["accounts"] = (typeof(AccountsPage), "账号", "选择这次冒险使用的身份。"),
        ["downloads"] = (typeof(DownloadsPage), "下载", "从一个方块，到一个全新的世界。"),
        ["multiplayer"] = (typeof(MultiplayerPage), "联机", "把你的世界，分享给同行的人。"),
        ["tasks"] = (typeof(TasksPage), "下载任务", "安装与更新，都在这里有序进行。"),
        ["logs"] = (typeof(LogsPage), "运行日志", "查看游戏输出与当前会话的诊断信息。"),
        ["settings"] = (typeof(SettingsPage), "设置", "让 NorthStar 更适合你。"),
        ["about"] = (typeof(AboutPage), "关于 NorthStar", "循着星光，出发。")
    };
    public MainWindow()
    {
        InitializeComponent();
        Closed += async (_, _) =>
        {
            foreach (var task in App.Workspace.Tasks.Where(task => task.IsRunning)) task.Cancellation.Cancel();
            await MultiplayerPage.CloseSessionAsync();
        };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var scale = dpi > 0 ? dpi / 96d : 1d;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)(1360 * scale), area.Width - 40);
        var height = Math.Min((int)(870 * scale), area.Height - 40);
        AppWindow.Resize(new SizeInt32(width, height));
        AppWindow.Move(new PointInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min((int)(900 * scale), area.Width);
            presenter.PreferredMinimumHeight = Math.Min((int)(620 * scale), area.Height);
        }
        ApplyTheme(App.Workspace.Settings.Theme);
        ApplyPreferences();
        Navigation.SelectedItem = Navigation.MenuItems[0];
        var shortcuts = new[] { "home", "instances", "accounts", "downloads", "multiplayer", "settings" };
        for (var index = 0; index < shortcuts.Length; index++)
        {
            var route = shortcuts[index];
            var key = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.Number1 + index, Modifiers = Windows.System.VirtualKeyModifiers.Control };
            key.Invoked += (_, args) => { if (!Ui.IsDialogOpen) Navigate(route); args.Handled = true; };
            Root.KeyboardAccelerators.Add(key);
        }
    }
    public void ApplyTheme(string theme)
    {
        Root.RequestedTheme = theme switch { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        var dark = Root.RequestedTheme == ElementTheme.Dark || (Root.RequestedTheme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Dark);
        AppWindow.TitleBar.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
    }
    public void Navigate(string route)
    {
        if (route == "multiplayer" && Workspace.Settings.HideMultiplayer) return;
        var item = Navigation.MenuItems.Concat(Navigation.FooterMenuItems).OfType<NavigationViewItem>().FirstOrDefault(item => (string)item.Tag == route);
        if (item is not null) Navigation.SelectedItem = item;
    }
    public void ApplyPreferences()
    {
        AppearanceUi.ApplyAccent(Workspace.Settings.Appearance);
        foreach (var theme in new[] { "Dark", "Light" })
        {
            var resources = (ResourceDictionary)Navigation.Resources.ThemeDictionaries[theme];
            var color = AppearanceUi.Color(Workspace.Settings.Appearance.UseAccent ? Workspace.Settings.Appearance.Accent : theme == "Dark" ? "#B1EDC7" : "#286B45");
            foreach (var key in new[] { "NavigationViewItemForegroundSelected", "NavigationViewItemForegroundSelectedPointerOver" })
                ((Microsoft.UI.Xaml.Media.SolidColorBrush)resources[key]).Color = color;
        }
        var multiplayer = Navigation.MenuItems.OfType<NavigationViewItem>().Single(item => (string)item.Tag == "multiplayer");
        multiplayer.Visibility = Workspace.Settings.HideMultiplayer ? Visibility.Collapsed : Visibility.Visible;
        if (Workspace.Settings.HideMultiplayer && ReferenceEquals(Navigation.SelectedItem, multiplayer)) Navigate("home");
        if (ContentFrame.Content is HomePage home) home.ApplyBanner();
    }
    internal bool IsMultiplayerVisible => Navigation.MenuItems.OfType<NavigationViewItem>().Single(item => (string)item.Tag == "multiplayer").Visibility == Visibility.Visible;
    private void NavigationChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem { Tag: string route } || !Routes.TryGetValue(route, out var page)) return;
        if (route == "multiplayer" && Workspace.Settings.HideMultiplayer) { Navigate("home"); return; }
        PageTitle.Text = page.Title;
        PageSubtitle.Text = page.Subtitle;
        ContentFrame.Navigate(page.Page, null, App.Workspace.Settings.ReducedMotion ? new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo() : new Microsoft.UI.Xaml.Media.Animation.EntranceNavigationTransitionInfo());
    }
    private void OpenTasks(object sender, RoutedEventArgs args) => Navigate("tasks");
}
