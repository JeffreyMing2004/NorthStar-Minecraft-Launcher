using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.WinUI.Models;
using NorthStar.WinUI.Services;

namespace NorthStar.WinUI.Views;

public sealed partial class HomePage : Page
{
    public ApplicationWorkspace Workspace => App.Workspace;
    public HomePage() => InitializeComponent();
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
