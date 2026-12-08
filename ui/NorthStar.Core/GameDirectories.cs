namespace NorthStar.Core;

public static class GameDirectories
{
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请填写游戏目录的绝对路径。");
        path = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("游戏目录必须为绝对路径。");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // Match Rust: selecting a launcher folder containing .minecraft selects that game root.
        if (!Path.GetFileName(full).Equals(".minecraft", StringComparison.OrdinalIgnoreCase))
        {
            var nested = Storage.Child(full, ".minecraft");
            if (Directory.Exists(nested)) full = nested;
        }
        Storage.Child(full, ".nscl-path-check"); // Reject links in existing ancestors without writing anything.
        if (File.Exists(full)) throw new IOException("游戏目录不能是文件。");
        return full;
    }
    public static IReadOnlyList<string> List(LauncherSettings settings) =>
        settings.GameDirectories.Append(settings.GameDirectory).Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    public static bool Same(string left, string right) => string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
    internal static string Key(string path) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Normalize(path).ToUpperInvariant())));
}
