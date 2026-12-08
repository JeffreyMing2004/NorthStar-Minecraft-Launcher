using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NorthStar.Core;

public static partial class Storage
{
    public static JsonSerializerOptions Json { get; } = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    public static string DefaultDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NorthStar", "Launcher");
    public static string Child(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains(':') || relative.Contains('\\') || relative.Split('/').Any(p => p is ".." or "." or "") || Path.IsPathRooted(relative))
            throw new InvalidDataException("文件路径不合法。");
        if (relative.Split('/').Any(part => part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(['<', '>', '"', '|', '?', '*', '\0']) >= 0 || ReservedName().IsMatch(part)))
            throw new InvalidDataException("文件路径包含 Windows 保留名称或非法字符。");
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("路径超出目标目录。");
        for (var cursor = fullPath; cursor is not null; cursor = Path.GetDirectoryName(cursor))
        {
            if ((Directory.Exists(cursor) || File.Exists(cursor)) && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("目标路径包含链接，无法安全写入。");
        }
        return fullPath;
    }
    public static IEnumerable<string> Files(string root)
    {
        if (!Directory.Exists(root)) yield break;
        var pending = new Stack<string>(); pending.Push(Path.GetFullPath(root));
        while (pending.TryPop(out var directory))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException("目录包含链接，操作已停止。");
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("文件包含链接，操作已停止。");
                yield return file;
            }
            foreach (var child in Directory.EnumerateDirectories(directory)) pending.Push(child);
        }
    }
    public static string Id(string value)
    {
        if (!SafeId().IsMatch(value) || value.EndsWith('.') || value is "." or ".." || ReservedName().IsMatch(value)) throw new InvalidDataException("无效的版本或实例 ID。");
        return value;
    }
    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.+\-]{0,127}$")]
    private static partial Regex SafeId();
    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedName();
    public static T Read<T>(string path, Func<T> fallback)
    {
        if (!File.Exists(path)) return fallback();
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? throw new InvalidDataException($"配置文件为空：{Path.GetFileName(path)}");
    }
    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public static string OfflineUuid(string name)
    {
        if (!Regex.IsMatch(name, "^[A-Za-z0-9_]{3,16}$")) throw new ArgumentException("玩家名必须为 3–16 位字母、数字或下划线。");
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return Convert.ToHexStringLower(bytes);
    }
}

public sealed class LauncherSettings
{
    public string Theme { get; set; } = "Dark";
    public AppearanceSettings Appearance { get; set; } = new();
    public bool HideMultiplayer { get; set; }
    public bool AutoJava { get; set; } = true;
    public bool AutoMemory { get; set; } = true;
    public double MemoryGiB { get; set; } = 4;
    public double DownloadThreads { get; set; } = 8;
    public string GameDirectory { get; set; } = Path.Combine(Storage.DefaultDataDirectory, "games");
    public List<string> GameDirectories { get; set; } = [];
    public Dictionary<string, string> SelectedInstancesByDirectory { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string JavaPath { get; set; } = "";
    public int SourceIndex { get; set; }
    public string CustomSource { get; set; } = "";
    public bool ReducedMotion { get; set; }
    public bool AutomaticBackup { get; set; } = true;
    public string DefaultIsolation { get; set; } = "isolated";
    public LaunchOptions Launch { get; set; } = new();
    public BackupPolicy BackupPolicy { get; set; } = new();
    public string BackupDirectory { get; set; } = "";
    public bool LittleSkinSkins { get; set; } = true;
    public string MicrosoftClientId { get; set; } = "0c342b6c-38ee-414d-8f83-8df917817e2b";
    public string? SelectedInstance { get; set; }
    public string? SelectedAccount { get; set; }
}
