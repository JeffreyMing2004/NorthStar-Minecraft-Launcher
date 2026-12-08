using System.Text.Json.Serialization;

namespace NorthStar.Core;

public sealed class LaunchOptions
{
    public static LaunchOptions Effective(LauncherSettings settings, GameInstance instance)
    {
        var options = instance.Launch ?? settings.Launch;
        options.Validate();
        return options;
    }
    [JsonPropertyName("jvm_args")] public string[] JvmArguments { get; set; } = [];
    [JsonPropertyName("game_args")] public string[] GameArguments { get; set; } = [];
    [JsonPropertyName("custom_resolution")] public bool CustomResolution { get; set; }
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    public bool Fullscreen { get; set; }
    public void Validate()
    {
        if (Width is < 320 or > 16384 || Height is < 240 or > 16384) throw new ArgumentException("游戏窗口尺寸无效。");
        foreach (var args in new[] { JvmArguments, GameArguments })
            if (args.Length > 128 || args.Any(a => a.Length is < 1 or > 8192 || a.Any(char.IsControl))) throw new ArgumentException("附加参数每行一项，最多 128 项，每项不超过 8192 字符。");
        string[] reserved = ["--accessToken", "--uuid", "--username", "--gameDir", "--clientId", "--xuid"];
        if (GameArguments.Any(a => reserved.Any(flag => a.Equals(flag, StringComparison.OrdinalIgnoreCase) || a.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase)))) throw new ArgumentException("账号身份与游戏目录不能通过附加参数覆盖。");
    }
}
