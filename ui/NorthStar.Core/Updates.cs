using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NorthStar.Core;

public sealed record LauncherUpdate(string Tag, string Title, Uri Page, string Notes, string? DownloadUrl, string? Hash, long? Size);
public sealed class UpdateService(Downloader downloader)
{
    private const string Repository = "JeffreyMing2004/NorthStar-Minecraft-Launcher";
    public async Task<LauncherUpdate?> CheckAsync(string currentVersion, CancellationToken ct = default)
    {
        var releases = JsonNode.Parse(await downloader.TextAsync($"https://api.github.com/repos/{Repository}/releases?per_page=100", ct))!.AsArray();
        var current = SemanticVersion.Parse(currentVersion);
        var candidates = new List<(SemanticVersion Version, JsonNode Release)>();
        foreach (var release in releases)
        {
            if (release?["draft"]?.GetValue<bool>() == true || !current.IsPrerelease && release?["prerelease"]?.GetValue<bool>() == true) continue;
            var tag = release?["tag_name"]?.GetValue<string>();
            if (tag is null || !SemanticVersion.TryParse(tag, out var version) || version.CompareTo(current) <= 0) continue;
            var page = Downloader.WebUri(release!["html_url"]!.GetValue<string>());
            if (page.Host != "github.com" || !page.AbsolutePath.StartsWith("/" + Repository + "/releases/")) continue;
            candidates.Add((version, release));
        }
        var selected = candidates.OrderByDescending(c => c.Version).FirstOrDefault();
        if (selected.Release is null) return null;
        var item = selected.Release;
        // Only the complete .NET distribution can update WinUI; historical Rust EXEs are excluded.
        var asset = item["assets"]?.AsArray().FirstOrDefault(a => a?["name"]?.GetValue<string>().EndsWith("winui-win-x64.zip", StringComparison.OrdinalIgnoreCase) == true);
        var hash = asset?["digest"]?.GetValue<string>();
        return new(item["tag_name"]!.GetValue<string>(), item["name"]?.GetValue<string>() ?? "NorthStar 更新", Downloader.WebUri(item["html_url"]!.GetValue<string>()), item["body"]?.GetValue<string>() ?? "", asset?["browser_download_url"]?.GetValue<string>(), hash?.StartsWith("sha256:") == true ? hash[7..] : null, asset?["size"]?.GetValue<long>());
    }
    public async Task<string> DownloadAsync(LauncherUpdate update, CancellationToken ct = default)
    {
        if (update.DownloadUrl is null || update.Hash is null || !Regex.IsMatch(update.Hash, "^[a-fA-F0-9]{64}$")) throw new InvalidDataException("此发布未提供可校验的完整 WinUI 分发包，请打开发布页手动下载。");
        var url = Downloader.WebUri(update.DownloadUrl);
        if (url.Host != "github.com" || !url.AbsolutePath.StartsWith("/" + Repository + "/releases/download/")) throw new InvalidDataException("更新包来源无效。");
        var path = Storage.Child(Storage.DefaultDataDirectory, "updates/" + update.Hash + ".zip");
        await downloader.FileAsync(new(url.AbsoluteUri, path, update.Hash, update.Size, "SHA256"), ct);
        return path;
    }
}

public sealed record SemanticVersion(int Major, int Minor, int Patch, string[] Prerelease) : IComparable<SemanticVersion>
{
    public bool IsPrerelease => Prerelease.Length > 0;
    public static bool TryParse(string input, out SemanticVersion version)
    {
        var match = Regex.Match(input, @"^v?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$");
        version = new(0, 0, 0, []);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var major) || !int.TryParse(match.Groups[2].Value, out var minor) || !int.TryParse(match.Groups[3].Value, out var patch)) return false;
        var pre = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : [];
        if (pre.Any(p => p.Length == 0 || p.Length > 1 && p.All(char.IsAsciiDigit) && p[0] == '0')) return false;
        version = new(major, minor, patch, pre); return true;
    }
    public static SemanticVersion Parse(string input) => TryParse(input, out var version) ? version : throw new ArgumentException("版本号格式无效。");
    public int CompareTo(SemanticVersion? other)
    {
        if (other is null) return 1;
        foreach (var compare in new[] { Major.CompareTo(other.Major), Minor.CompareTo(other.Minor), Patch.CompareTo(other.Patch) }) if (compare != 0) return compare;
        if (!IsPrerelease || !other.IsPrerelease) return IsPrerelease == other.IsPrerelease ? 0 : IsPrerelease ? -1 : 1;
        for (var i = 0; i < Math.Min(Prerelease.Length, other.Prerelease.Length); i++)
        {
            var a = Prerelease[i]; var b = other.Prerelease[i];
            var aNumber = a.All(char.IsAsciiDigit); var bNumber = b.All(char.IsAsciiDigit);
            var compare = aNumber && bNumber ? a.Length.CompareTo(b.Length) : aNumber != bNumber ? aNumber ? -1 : 1 : 0;
            if (compare == 0) compare = string.CompareOrdinal(a, b);
            if (compare != 0) return compare;
        }
        return Prerelease.Length.CompareTo(other.Prerelease.Length);
    }
}
