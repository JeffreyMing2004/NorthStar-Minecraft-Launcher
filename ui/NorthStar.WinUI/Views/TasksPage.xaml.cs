using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.WinUI.Models;
using NorthStar.WinUI.Services;

namespace NorthStar.WinUI.Views;

public sealed partial class TasksPage : Page
{
    public ApplicationWorkspace Workspace => App.Workspace;
    public TasksPage() { InitializeComponent(); Refresh(); Loaded += (_, _) => Workspace.Tasks.CollectionChanged += TasksChanged; Unloaded += (_, _) => Workspace.Tasks.CollectionChanged -= TasksChanged; }
    private void TasksChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) => Refresh();
    private void Refresh()
    {
        EmptyPanel.Visibility = Workspace.Tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TaskCount.Text = $"{Workspace.Tasks.Count} 个任务";
    }
    private void OpenDownloads(object sender, RoutedEventArgs args) => App.MainWindow.Navigate("downloads");
    private void PauseTask(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: DownloadTaskModel task } && task.IsRunning) task.Cancellation.Cancel();
    }
    private void RemoveTask(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: DownloadTaskModel task }) { Workspace.RemoveTask(task); Refresh(); }
    }
    private async void RetryTask(object sender, RoutedEventArgs args) { if (sender is Button { Tag: DownloadTaskModel task }) await Workspace.RetryAsync(task); }
    private void PauseDownloads(object sender, RoutedEventArgs args)
    {
        if (Workspace.Core.Downloader.IsPaused) Workspace.Core.Downloader.Resume(); else Workspace.Core.Downloader.Pause();
        if (sender is Button button) button.Content = Workspace.Core.Downloader.IsPaused ? "继续下载" : "暂停下载";
    }
}
