using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.Themes;

public static class ThemeManager
{
    private const double TransitionDurationMs = 240.0;

    private static ResourceDictionary? _liveThemeDict;
    private static readonly Dictionary<object, Color> _currentColors = new();
    private static readonly List<(object Key, Color From, Color To)> _transitionEntries = new();
    private static readonly Stopwatch _animStopwatch = new();
    private static bool _isAnimating;

    public static AppThemeMode CurrentMode { get; private set; } = AppThemeMode.Dark;

    public static void ApplyTheme(AppThemeMode mode, string? accentHex = null, bool animate = true)
    {
        CurrentMode = mode;

        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        if (app.MainWindow is MainWindow mainWindow)
        {
            mainWindow.ApplyImmersiveDarkMode(mode == AppThemeMode.Dark);
        }

        var dictUri = mode == AppThemeMode.Light
            ? new Uri("Themes/LightTheme.xaml", UriKind.Relative)
            : new Uri("Themes/DarkTheme.xaml", UriKind.Relative);

        var sourceDict = new ResourceDictionary { Source = dictUri };
        var targetColors = new Dictionary<object, Color>();

        foreach (var key in sourceDict.Keys)
        {
            if (sourceDict[key] is SolidColorBrush brush)
            {
                targetColors[key] = brush.Color;
            }
        }

        if (!string.IsNullOrWhiteSpace(accentHex))
        {
            try
            {
                var accentColor = (Color)ColorConverter.ConvertFromString(accentHex);
                targetColors["AccentBrush"] = accentColor;
                targetColors["InfoBrush"] = accentColor;

                if (targetColors.TryGetValue("SurfaceBrush", out var surfaceColor))
                {
                    var ratio = mode == AppThemeMode.Dark ? 0.18 : 0.13;
                    targetColors["AccentSoftBrush"] = BlendColor(surfaceColor, accentColor, ratio);
                }
            }
            catch
            {
                // Ignore invalid color string
            }
        }

        if (_liveThemeDict is null)
        {
            _liveThemeDict = new ResourceDictionary();
            _currentColors.Clear();
            foreach (var (key, color) in targetColors)
            {
                _currentColors[key] = color;
                _liveThemeDict[key] = CreateFrozenBrush(color);
            }

            var merged = app.Resources.MergedDictionaries;
            var existingTheme = merged.FirstOrDefault(d =>
                d.Source is not null &&
                (d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                 d.Source.OriginalString.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)));

            if (existingTheme is not null)
            {
                var idx = merged.IndexOf(existingTheme);
                merged[idx] = _liveThemeDict;
            }
            else
            {
                merged.Insert(0, _liveThemeDict);
            }

            return;
        }

        if (!animate)
        {
            StopAnimation();
            foreach (var (key, color) in targetColors)
            {
                _currentColors[key] = color;
                _liveThemeDict[key] = CreateFrozenBrush(color);
            }
            return;
        }

        _transitionEntries.Clear();
        foreach (var (key, toColor) in targetColors)
        {
            if (!_currentColors.TryGetValue(key, out var fromColor))
            {
                _currentColors[key] = toColor;
                _liveThemeDict[key] = CreateFrozenBrush(toColor);
                continue;
            }

            if (fromColor != toColor)
            {
                _transitionEntries.Add((key, fromColor, toColor));
            }
        }

        if (_transitionEntries.Count == 0)
        {
            StopAnimation();
            return;
        }

        _animStopwatch.Restart();
        if (!_isAnimating)
        {
            _isAnimating = true;
            CompositionTarget.Rendering += OnRendering;
        }
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        if (_liveThemeDict is null || _transitionEntries.Count == 0)
        {
            StopAnimation();
            return;
        }

        var t = Math.Clamp(_animStopwatch.Elapsed.TotalMilliseconds / TransitionDurationMs, 0.0, 1.0);
        // Quadratic ease-out in sRGB space for crisp, evenly paced transitions
        var eased = 1.0 - (1.0 - t) * (1.0 - t);

        if (t >= 1.0)
        {
            foreach (var (key, _, toColor) in _transitionEntries)
            {
                _currentColors[key] = toColor;
                _liveThemeDict[key] = CreateFrozenBrush(toColor);
            }
            StopAnimation();
            return;
        }

        foreach (var (key, fromColor, toColor) in _transitionEntries)
        {
            var c = LerpColor(fromColor, toColor, eased);
            _currentColors[key] = c;
            _liveThemeDict[key] = CreateFrozenBrush(c);
        }
    }

    private static void StopAnimation()
    {
        if (_isAnimating)
        {
            CompositionTarget.Rendering -= OnRendering;
            _isAnimating = false;
        }
        _animStopwatch.Reset();
        _transitionEntries.Clear();
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color LerpColor(Color from, Color to, double t)
    {
        return Color.FromArgb(
            (byte)Math.Clamp(Math.Round(from.A + (to.A - from.A) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(from.R + (to.R - from.R) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(from.G + (to.G - from.G) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(from.B + (to.B - from.B) * t), 0, 255));
    }

    private static Color BlendColor(Color baseColor, Color overlayColor, double ratio)
    {
        var inv = 1.0 - ratio;
        return Color.FromArgb(
            255,
            (byte)Math.Clamp(Math.Round(baseColor.R * inv + overlayColor.R * ratio), 0, 255),
            (byte)Math.Clamp(Math.Round(baseColor.G * inv + overlayColor.G * ratio), 0, 255),
            (byte)Math.Clamp(Math.Round(baseColor.B * inv + overlayColor.B * ratio), 0, 255));
    }
}
