using System.Text.Json.Nodes;

namespace NorthStar.Core;

internal static class ContentScopes
{
    internal const string DisabledRoot = ".nscl/disabled";
    internal static bool IsDisabledPath(string relative) => relative.Equals(DisabledRoot, StringComparison.OrdinalIgnoreCase) || relative.StartsWith(DisabledRoot + "/", StringComparison.OrdinalIgnoreCase);
    internal static void ValidateDisabledEntry(string relative, bool isDirectory)
    {
        if (!IsDisabledPath(relative)) return;
        if (relative.Equals(DisabledRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (!isDirectory) throw new InvalidDataException("禁用资源范围必须是目录。");
            return;
        }
        var parts = relative[(DisabledRoot.Length + 1)..].Split('/');
        if (!parts[0].Equals("resourcepacks", StringComparison.OrdinalIgnoreCase) && !parts[0].Equals("shaderpacks", StringComparison.OrdinalIgnoreCase) || parts.Length == 1 && !isDirectory) throw new InvalidDataException("旧内部禁用目录只支持资源包和光影范围。");
    }
    internal static readonly string[] ProtectedRoots = [".nscl", "_northstar", "logs", "crash-reports", "cache", "backups", "trash", "archived-instances", "instances", "versions", "libraries", "assets", "accounts.json", "settings.json", "nscl-accounts.json", "nscl-settings.json", "nscl-instance.json"];
    internal static string[] ValidateExtras(IEnumerable<string>? roots, bool savesOnly = false)
    {
        var values = (roots ?? []).ToArray();
        if (values.Length > 512 || savesOnly && values.Length > 0) throw new InvalidDataException("备份附加根目录数量或范围无效。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in values)
        {
            if (string.IsNullOrWhiteSpace(root) || root.Contains('/') || root.Contains('\\') || ProtectedRoots.Contains(root, StringComparer.OrdinalIgnoreCase) || InstanceStore.ContentDirectories.Concat(InstanceStore.ContentFiles).Contains(root, StringComparer.OrdinalIgnoreCase) || !seen.Add(root)) throw new InvalidDataException("备份附加根目录无效、重复或属于内部目录。");
            Storage.Child(Path.GetTempPath(), root);
        }
        return values.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    internal static string[] DiscoverExtras(string directory)
    {
        var paths = new List<string>();
        var receipt = Storage.Child(directory, ".nscl-pack.json");
        if (File.Exists(receipt)) paths.AddRange(Storage.Read<PackReceipt>(receipt, () => throw new InvalidDataException("整合包记录无效。")).Files.Keys);
        var registry = Storage.Child(directory, ".nscl-content.json");
        if (File.Exists(registry))
        {
            if (new FileInfo(registry).Length > 16 * 1024 * 1024) throw new InvalidDataException("整合包管理记录过大。");
            var record = JsonNode.Parse(File.ReadAllText(registry));
            if (record?["pack"]?["files"] is JsonArray files)
                foreach (var file in files) paths.Add(file is JsonValue ? file.GetValue<string>() : file?["path"]?.GetValue<string>() ?? throw new InvalidDataException("整合包文件路径无效。"));
        }
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var full = Storage.Child(directory, path);
            if (IsDisabledPath(path)) { ValidateDisabledEntry(path, Directory.Exists(full)); continue; }
            var first = path.Split('/')[0];
            if (InstanceStore.ContentDirectories.Concat(InstanceStore.ContentFiles).Contains(first, StringComparer.OrdinalIgnoreCase)) continue;
            roots.Add(first);
        }
        return ValidateExtras(roots);
    }
}
