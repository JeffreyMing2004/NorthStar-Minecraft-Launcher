using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace NorthStar.WinUI.Views;

internal static class Ui
{
    internal static ContentDialog? ActiveDialog { get; private set; }
    internal static bool IsDialogOpen => ActiveDialog is not null;
    public static async Task ExplainAsync(string title, string message)
    {
        var dialog = Dialog(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 });
        dialog.PrimaryButtonText = "";
        dialog.CloseButtonText = "知道了";
        await dialog.ShowAsync();
    }
    public static ContentDialog Dialog(string title, object content, string primary = "确认")
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primary,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = App.MainWindow.Content.XamlRoot,
            RequestedTheme = ((FrameworkElement)App.MainWindow.Content).RequestedTheme
        };
        dialog.Opened += (_, _) => ActiveDialog = dialog;
        dialog.Closed += (_, _) => { if (ReferenceEquals(ActiveDialog, dialog)) ActiveDialog = null; };
        return dialog;
    }
    public static TextBlock Text(string text, double size = 14) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
    public static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = 12 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }
    public static Border Card(UIElement child) => new() { Style = (Style)Application.Current.Resources["CardStyle"], Child = child };
    public static Button Button(string text, RoutedEventHandler handler)
    {
        var button = new Button { Content = text };
        button.Click += handler;
        return button;
    }
    public static FrameworkElement Empty(string glyph, string title, string subtitle)
    {
        var panel = Stack(new FontIcon { Glyph = glyph, FontSize = 38, Opacity = 0.6, Margin = new Thickness(0, 0, 0, 10) }, Text(title, 19), Text(subtitle, 13));
        panel.HorizontalAlignment = HorizontalAlignment.Center;
        panel.VerticalAlignment = VerticalAlignment.Center;
        foreach (var text in panel.Children.OfType<TextBlock>()) { text.TextAlignment = TextAlignment.Center; text.MaxWidth = 440; }
        panel.Margin = new Thickness(20, 46, 20, 46);
        return panel;
    }
}
