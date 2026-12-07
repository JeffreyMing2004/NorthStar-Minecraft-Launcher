using Microsoft.UI.Xaml;
using NorthStar.WinUI.Services;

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
            Workspace = new ApplicationWorkspace();
            MainWindow = new MainWindow();
            var arguments = Environment.GetCommandLineArgs();
            var verificationIndex = Array.IndexOf(arguments, "--verify-ui");
            MainWindow.Activate();
            if (verificationIndex >= 0 && arguments.Length > verificationIndex + 1)
            {
                MainWindow.DispatcherQueue.TryEnqueue(async () => await Diagnostics.UiVerification.RunAsync(MainWindow, arguments[verificationIndex + 1]));
            }
        }
        catch (Exception error)
        {
            WriteVerificationError(error);
            var failure = new Window { Title = "NorthStar 启动失败", Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "无法加载启动器配置。原文件已保留，请检查配置文件或目录权限。\n\n" + error.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28) } };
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
