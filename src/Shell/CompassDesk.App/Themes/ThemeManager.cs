using System.Windows;
using System.Windows.Media;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.Themes;

public static class ThemeManager
{
    public static void ApplyTheme(AppThemeMode mode, string? accentHex = null)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        var dictUri = mode == AppThemeMode.Light
            ? new Uri("Themes/LightTheme.xaml", UriKind.Relative)
            : new Uri("Themes/DarkTheme.xaml", UriKind.Relative);

        var merged = app.Resources.MergedDictionaries;
        var existingTheme = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var newDict = new ResourceDictionary { Source = dictUri };
        if (!string.IsNullOrWhiteSpace(accentHex))
        {
            try
            {
                var color = (Color)ColorConverter.ConvertFromString(accentHex);
                newDict["AccentBrush"] = new SolidColorBrush(color);
            }
            catch
            {
                // 忽略非法颜色字符串
            }
        }

        if (existingTheme is not null)
        {
            var idx = merged.IndexOf(existingTheme);
            merged[idx] = newDict;
        }
        else
        {
            merged.Insert(0, newDict);
        }
    }
}
