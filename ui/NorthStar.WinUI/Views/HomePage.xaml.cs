using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.WinUI.Models;
using NorthStar.WinUI.Services;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace NorthStar.WinUI.Views;

public sealed partial class HomePage : Page
{
    public ApplicationWorkspace Workspace => App.Workspace;
    public HomePage() { InitializeComponent(); ApplyBanner(); }
    internal void ApplyBanner()
    {
        var appearance = Workspace.Settings.Appearance;
        BannerBackground.Background = new SolidColorBrush(AppearanceUi.Color(appearance.Color));
        if (appearance.BannerStyle == "Builtin") BannerBackground.Background = new ImageBrush { ImageSource = new SvgImageSource(new Uri("ms-appx:///Assets/Landscape.svg")), Stretch = Stretch.UniformToFill };
        else if (appearance.BannerStyle == "Image" && File.Exists(appearance.ImagePath))
        {
            var image = new BitmapImage();
            var brush = new ImageBrush { ImageSource = image, Stretch = Stretch.UniformToFill };
            image.ImageFailed += (_, _) => { if (ReferenceEquals(BannerBackground.Background, brush)) BannerBackground.Background = new SolidColorBrush(AppearanceUi.Color(appearance.Color)); };
            BannerBackground.Background = brush;
            image.UriSource = new Uri(appearance.ImagePath);
        }
    }
    private void HomeSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (PlayerCard is null) return;
        var showCompanion = args.NewSize.Width >= 850;
        PlayerColumn.Width = new GridLength(showCompanion ? 290 : 0);
        PlayerCard.Visibility = showCompanion ? Visibility.Visible : Visibility.Collapsed;
        HomeGrid.ColumnSpacing = showCompanion ? 20 : 0;
    }
    private void ManageInstances(object sender, RoutedEventArgs args) => App.MainWindow.Navigate("instances");
    private void SwitchAccount(object sender, RoutedEventArgs args) => App.MainWindow.Navigate("accounts");
    private void SelectRecent(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: InstanceModel instance }) { Workspace.SelectedInstance = instance; App.MainWindow.Navigate("instances"); }
    }
    private async void LaunchPreview(object sender, RoutedEventArgs args) => await Workspace.LaunchAsync();
}
