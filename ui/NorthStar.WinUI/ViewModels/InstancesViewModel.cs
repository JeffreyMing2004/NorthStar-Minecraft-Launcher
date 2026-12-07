using System.Collections.ObjectModel;
using NorthStar.WinUI.Models;

namespace NorthStar.WinUI.ViewModels;

public sealed class InstancesViewModel
{
    public ObservableCollection<InstanceModel> Filtered { get; } = [];
    public void Refresh(string query, string group)
    {
        Filtered.Clear();
        foreach (var item in App.Workspace.Instances.Where(item =>
            (group == "全部实例" || item.Group == group || (group == "已固定" && item.IsPinned)) &&
            $"{item.Name} {item.Version} {item.Loader}".Contains(query, StringComparison.OrdinalIgnoreCase)).OrderByDescending(item => item.IsPinned)) Filtered.Add(item);
    }
}
