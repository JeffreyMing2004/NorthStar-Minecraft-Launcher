using System.Text.RegularExpressions;

namespace NorthStar.Core;

public sealed class AppearanceSettings
{
    public string BannerStyle { get; set; } = "Builtin";
    public string ImagePath { get; set; } = "";
    public string Color { get; set; } = "#1D3A30";
    public string Accent { get; set; } = "#B1EDC7";
    public bool UseAccent { get; set; }
    public void Validate()
    {
        if (BannerStyle is not ("Builtin" or "Image" or "Solid")) throw new ArgumentException("横幅样式无效。");
        ValidateColor(Color); ValidateColor(Accent);
        if (ImagePath.Length > 0 && !Path.IsPathFullyQualified(ImagePath)) throw new ArgumentException("横幅图片必须为本地绝对路径。");
    }
    public static void ValidateColor(string value)
    {
        if (!Regex.IsMatch(value, "^#[0-9a-fA-F]{6}$")) throw new ArgumentException("颜色须使用 #RRGGBB 格式。");
    }
}
