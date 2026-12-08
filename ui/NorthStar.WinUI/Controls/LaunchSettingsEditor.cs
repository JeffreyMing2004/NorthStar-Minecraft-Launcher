using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.Core;

namespace NorthStar.WinUI.Controls;

public sealed class LaunchSettingsEditor : UserControl
{
    private readonly TextBox jvm = new() { Header = "附加 JVM 参数（每行一项）", AcceptsReturn = true, MaxHeight = 110 };
    private readonly TextBox game = new() { Header = "附加游戏参数（每行一项）", AcceptsReturn = true, MaxHeight = 110 };
    private readonly CheckBox custom = new() { Content = "自定义游戏分辨率" };
    private readonly NumberBox width = new() { Header = "宽度", Minimum = 320, Maximum = 16384 };
    private readonly NumberBox height = new() { Header = "高度", Minimum = 240, Maximum = 16384 };
    private readonly CheckBox fullscreen = new() { Content = "全屏启动" };
    public LaunchSettingsEditor() => Content = Views.Ui.Stack(jvm, game, custom, width, height, fullscreen);
    public void Load(LaunchOptions options)
    {
        jvm.Text = string.Join('\n', options.JvmArguments); game.Text = string.Join('\n', options.GameArguments);
        custom.IsChecked = options.CustomResolution; width.Value = options.Width; height.Value = options.Height; fullscreen.IsChecked = options.Fullscreen;
    }
    public LaunchOptions Read()
    {
        var options = new LaunchOptions
        {
            JvmArguments = jvm.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            GameArguments = game.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            CustomResolution = custom.IsChecked == true, Width = double.IsFinite(width.Value) ? (int)width.Value : 0,
            Height = double.IsFinite(height.Value) ? (int)height.Value : 0, Fullscreen = fullscreen.IsChecked == true
        };
        options.Validate(); return options;
    }
}
