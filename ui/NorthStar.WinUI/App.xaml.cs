using Microsoft.UI.Xaml;
using NorthStar.WinUI.Services;
using NorthStar.Core;

namespace NorthStar.WinUI;

public partial class App : Application
{
    public static MainWindow MainWindow { get; private set; } = null!;
    public static ApplicationWorkspace Workspace { get; private set; } = null!;

    public App()
    {
        UnhandledException += (_, args) => WriteVerificationError(args.Exception);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
            var verificationIndex = Array.IndexOf(arguments, "--verify-ui");
            var startup = verificationIndex >= 0 ? new ShortcutStartup() : ShortcutStartup.Parse(arguments);
            Workspace = new ApplicationWorkspace();
            MainWindow = new MainWindow();
            if (startup.InstanceId is not null)
            {
                RoutedEventHandler? loaded = null;
                loaded = async (_, _) =>
                {
                    MainWindow.LayoutRoot.Loaded -= loaded;
                    try { await Workspace.LaunchShortcutAsync(startup); }
                    catch (Exception error) { await Views.Ui.ExplainAsync("快捷启动失败", error.Message); }
                };
                MainWindow.LayoutRoot.Loaded += loaded;
            }
            MainWindow.Activate();
            if (verificationIndex >= 0 && arguments.Length > verificationIndex + 1)
            {
                MainWindow.DispatcherQueue.TryEnqueue(async () => await Diagnostics.UiVerification.RunAsync(MainWindow, arguments[verificationIndex + 1]));
            }
        }
        catch (Exception error)
        {
            WriteVerificationError(error);
            var failure = new Window { Title = "NorthStar 启动失败", Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "无法处理启动参数或加载配置。请检查快捷方式、配置文件及目录权限。\n\n" + error.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28) } };
            failure.Activate();
        }
    }
    private static void WriteVerificationError(Exception error)
    {
        var arguments = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(arguments, "--verify-ui");
        if (index < 0 || arguments.Length <= index + 1) return;
        try
        {
            Directory.CreateDirectory(arguments[index + 1]);
            File.WriteAllText(Path.Combine(arguments[index + 1], "startup-error.txt"), error.ToString());
        }
        catch (Exception) { /* Diagnostics must not hide the original exception. */ }
    }
}
