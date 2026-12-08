using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using NorthStar.Core;

namespace NorthStar.WinUI.Services;

internal static class AppearanceUi
{
    internal static Windows.UI.Color Color(string value)
    {
        AppearanceSettings.ValidateColor(value);
        return Windows.UI.Color.FromArgb(255, Convert.ToByte(value.Substring(1, 2), 16), Convert.ToByte(value.Substring(3, 2), 16), Convert.ToByte(value.Substring(5, 2), 16));
    }
    internal static void ApplyAccent(AppearanceSettings settings)
    {
        // Leave Windows high contrast dictionaries entirely under system control.
        foreach (var theme in new[] { "Dark", "Light" })
        {
            var dictionary = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme];
            var accent = Color(settings.UseAccent ? settings.Accent : theme == "Dark" ? "#B1EDC7" : "#286B45");
            var luminance = (.2126 * accent.R + .7152 * accent.G + .0722 * accent.B) / 255;
            ((SolidColorBrush)dictionary["BrandBrush"]).Color = accent;
            ((SolidColorBrush)dictionary["BrandForegroundBrush"]).Color = Color(luminance > .55 ? "#142D20" : "#FFFFFF");
        }
    }
}
