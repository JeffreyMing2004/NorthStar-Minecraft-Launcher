using System.Collections.Specialized;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NorthStar.Core;

namespace NorthStar.WinUI.Views;

public sealed partial class LogsPage : Page
{
    public LogsPage()
    {
        InitializeComponent(); Refresh();
        Loaded += (_, _) => App.Workspace.Logs.CollectionChanged += LogsChanged;
        Unloaded += (_, _) => App.Workspace.Logs.CollectionChanged -= LogsChanged;
    }
    private void LogsChanged(object? sender, NotifyCollectionChangedEventArgs args) => Refresh();
    private void SearchChanged(object sender, TextChangedEventArgs args) => Refresh();
    private void Refresh()
    {
        if (LogList is not null) LogList.ItemsSource = App.Workspace.Logs.Where(line => line.Contains(Query.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
    }
    private async void ExportDiagnostics(object sender, RoutedEventArgs args)
    {
        try
        {
            var directory = Path.Combine(App.Workspace.Core.DataDirectory, "diagnostics"); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "NorthStar-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("environment.txt");
                using (var writer = new StreamWriter(entry.Open())) await writer.WriteAsync($"NorthStar WinUI 3\n{RuntimeInformation.OSDescription}\n{RuntimeInformation.FrameworkDescription}\n{RuntimeInformation.ProcessArchitecture}\n");
                entry = archive.CreateEntry("session.log");
                using var logs = new StreamWriter(entry.Open());
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                foreach (var line in App.Workspace.Logs)
                {
                    var redacted = line.Replace(home, "[user]", StringComparison.OrdinalIgnoreCase).Replace(App.Workspace.Settings.GameDirectory, "[game]", StringComparison.OrdinalIgnoreCase);
                    redacted = Regex.Replace(redacted, @"(?i)(access[_-]?token|refresh[_-]?token|authorization|password|owner_token)[\s=:""']+[^\s,""']+", "$1=[redacted]");
                    await logs.WriteLineAsync(redacted);
                }
            }
            await Ui.ExplainAsync("诊断包已导出", path);
        }
        catch (Exception error) { await Ui.ExplainAsync("导出失败", error.Message); }
    }
}
