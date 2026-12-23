using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Serilog;

namespace CompassDesk.App.Services;

/// <summary>
/// Loads the active Windows desktop wallpaper (including Spotlight / TranscodedWallpaper),
/// composites it to match WallpaperStyle/TileWallpaper at 1/3 resolution, and applies a
/// fast 3-pass separable box blur (equivalent to a smooth ~30px Gaussian blur at 1080p)
/// so Win10 desktop cards get silky anti-aliased rounded frosted glass with zero square DWM edges.
/// </summary>
public sealed class DesktopWallpaperBackdropService : IDisposable
{
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _debounceCts;
    private BitmapSource? _blurredBackdrop;
    private int _disposed;

    public BitmapSource? BlurredBackdrop
    {
        get
        {
            lock (_lock)
            {
                return _blurredBackdrop;
            }
        }
    }

    public event Action<BitmapSource?>? BackdropChanged;

    public DesktopWallpaperBackdropService(ILogger logger)
    {
        _logger = logger;
        RebuildBackdropSync();
        StartWatcher();
    }

    public void RequestRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        CancellationTokenSource cts;
        lock (_lock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            cts = _debounceCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, cts.Token).ConfigureAwait(false);
                var updated = BuildBlurredWallpaper();
                if (cts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
                lock (_lock)
                {
                    _blurredBackdrop = updated;
                }
                BackdropChanged?.Invoke(updated);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "刷新桌面毛玻璃壁纸缓存失败。");
            }
        }, CancellationToken.None);
    }

    private void RebuildBackdropSync()
    {
        try
        {
            var bmp = BuildBlurredWallpaper();
            lock (_lock)
            {
                _blurredBackdrop = bmp;
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "初始化桌面毛玻璃壁纸缓存失败。");
        }
    }

    private void StartWatcher()
    {
        try
        {
            var themesDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Themes");
            if (!Directory.Exists(themesDir)) return;

            _watcher = new FileSystemWatcher(themesDir)
            {
                Filter = "TranscodedWallpaper*",
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnThemeFileChanged;
            _watcher.Created += OnThemeFileChanged;
            _watcher.Renamed += OnThemeFileChanged;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "无法监听壁纸目录变更。");
        }
    }

    private void OnThemeFileChanged(object sender, FileSystemEventArgs e) => RequestRefresh();

    private BitmapSource? BuildBlurredWallpaper()
    {
        var screenW = Math.Max(320.0, SystemParameters.PrimaryScreenWidth);
        var screenH = Math.Max(200.0, SystemParameters.PrimaryScreenHeight);

        // 1/3 scale keeps memory tiny (~1 MB) and makes 3-pass blur <10ms while looking ultra-smooth.
        var targetW = Math.Clamp((int)Math.Round(screenW / 3.0), 240, 960);
        var targetH = Math.Clamp((int)Math.Round(screenH / 3.0), 150, 540);

        var (wallpaperStyle, tileWallpaper, regWallpaperPath) = ReadDesktopWallpaperRegistry();
        var fallbackColor = ReadDesktopBackgroundColor();

        var source = TryLoadWallpaperBitmap(regWallpaperPath, targetW);
        if (source is null)
        {
            return CreateSolidBitmap(targetW, targetH, fallbackColor);
        }

        var composed = CompositeToTarget(source, targetW, targetH, wallpaperStyle, tileWallpaper, fallbackColor);
        return ApplyThreePassBoxBlur(composed, radius: 10);
    }

    private static BitmapSource? TryLoadWallpaperBitmap(string? regWallpaperPath, int targetW)
    {
        var transcoded = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Themes", "TranscodedWallpaper");

        foreach (var candidate in new[] { transcoded, regWallpaperPath })
        {
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate)) continue;
            try
            {
                byte[] bytes;
                using (var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    bytes = new byte[fs.Length];
                    var totalRead = 0;
                    while (totalRead < bytes.Length)
                    {
                        var read = fs.Read(bytes, totalRead, bytes.Length - totalRead);
                        if (read <= 0) break;
                        totalRead += read;
                    }
                    if (totalRead == 0) continue;
                }

                using var ms = new MemoryStream(bytes, writable: false);
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.DecodePixelWidth = Math.Min(960, Math.Max(640, targetW));
                img.StreamSource = ms;
                img.EndInit();
                img.Freeze();
                return img;
            }
            catch
            {
                // Try next candidate
            }
        }

        return null;
    }

    private static BitmapSource CompositeToTarget(
        BitmapSource source,
        int targetW,
        int targetH,
        int wallpaperStyle,
        bool tileWallpaper,
        Color background)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(background), null, new Rect(0, 0, targetW, targetH));

            double srcW = source.PixelWidth;
            double srcH = source.PixelHeight;
            if (srcW > 0 && srcH > 0)
            {
                if (wallpaperStyle == 0 && tileWallpaper)
                {
                    // Tile
                    var brush = new ImageBrush(source)
                    {
                        TileMode = TileMode.Tile,
                        ViewportUnits = BrushMappingMode.Absolute,
                        Viewport = new Rect(0, 0, srcW, srcH)
                    };
                    dc.DrawRectangle(brush, null, new Rect(0, 0, targetW, targetH));
                }
                else if (wallpaperStyle == 2)
                {
                    // Stretch
                    dc.DrawImage(source, new Rect(0, 0, targetW, targetH));
                }
                else if (wallpaperStyle == 6)
                {
                    // Fit (Uniform)
                    var scale = Math.Min(targetW / srcW, targetH / srcH);
                    var w = srcW * scale;
                    var h = srcH * scale;
                    dc.DrawImage(source, new Rect((targetW - w) / 2.0, (targetH - h) / 2.0, w, h));
                }
                else if (wallpaperStyle == 0)
                {
                    // Center
                    var w = srcW / 3.0;
                    var h = srcH / 3.0;
                    dc.DrawImage(source, new Rect((targetW - w) / 2.0, (targetH - h) / 2.0, w, h));
                }
                else
                {
                    // Fill (10) / Span (22) / default: UniformToFill
                    var scale = Math.Max(targetW / srcW, targetH / srcH);
                    var w = srcW * scale;
                    var h = srcH * scale;
                    dc.DrawImage(source, new Rect((targetW - w) / 2.0, (targetH - h) / 2.0, w, h));
                }
            }
        }

        var rtb = new RenderTargetBitmap(targetW, targetH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        return rtb;
    }

    private static BitmapSource ApplyThreePassBoxBlur(BitmapSource source, int radius)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var stride = width * 4;
        var src = new byte[height * stride];
        var tmp = new byte[height * stride];
        source.CopyPixels(src, stride, 0);

        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlurHorizontal(src, tmp, width, height, radius);
            BoxBlurVertical(tmp, src, width, height, radius);
        }

        var result = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
        result.WritePixels(new Int32Rect(0, 0, width, height), src, stride, 0);
        result.Freeze();
        return result;
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int r)
    {
        var stride = w * 4;
        var iarr = 1.0 / (r + r + 1);
        for (int y = 0; y < h; y++)
        {
            var rowOffset = y * stride;
            int ti = rowOffset;
            int li = rowOffset;
            int ri = rowOffset + Math.Min(r, w - 1) * 4;

            int fvB = src[rowOffset], fvG = src[rowOffset + 1], fvR = src[rowOffset + 2];
            int lvIdx = rowOffset + (w - 1) * 4;
            int lvB = src[lvIdx], lvG = src[lvIdx + 1], lvR = src[lvIdx + 2];

            int valB = (r + 1) * fvB;
            int valG = (r + 1) * fvG;
            int valR = (r + 1) * fvR;

            for (int j = 0; j < r; j++)
            {
                var idx = rowOffset + Math.Min(j, w - 1) * 4;
                valB += src[idx];
                valG += src[idx + 1];
                valR += src[idx + 2];
            }

            for (int j = 0; j <= r && j < w; j++)
            {
                var rIdx = rowOffset + Math.Min(j + r, w - 1) * 4;
                valB += src[rIdx] - fvB;
                valG += src[rIdx + 1] - fvG;
                valR += src[rIdx + 2] - fvR;
                dst[ti] = (byte)Math.Clamp((int)Math.Round(valB * iarr), 0, 255);
                dst[ti + 1] = (byte)Math.Clamp((int)Math.Round(valG * iarr), 0, 255);
                dst[ti + 2] = (byte)Math.Clamp((int)Math.Round(valR * iarr), 0, 255);
                dst[ti + 3] = 255;
                ti += 4;
                ri = rIdx + 4;
            }

            for (int j = r + 1; j < w - r; j++)
            {
                valB += src[ri] - src[li];
                valG += src[ri + 1] - src[li + 1];
                valR += src[ri + 2] - src[li + 2];
                dst[ti] = (byte)Math.Clamp((int)Math.Round(valB * iarr), 0, 255);
                dst[ti + 1] = (byte)Math.Clamp((int)Math.Round(valG * iarr), 0, 255);
                dst[ti + 2] = (byte)Math.Clamp((int)Math.Round(valR * iarr), 0, 255);
                dst[ti + 3] = 255;
                li += 4;
                ri += 4;
                ti += 4;
            }

            for (int j = Math.Max(r + 1, w - r); j < w; j++)
            {
                valB += lvB - src[li];
                valG += lvG - src[li + 1];
                valR += lvR - src[li + 2];
                dst[ti] = (byte)Math.Clamp((int)Math.Round(valB * iarr), 0, 255);
                dst[ti + 1] = (byte)Math.Clamp((int)Math.Round(valG * iarr), 0, 255);
                dst[ti + 2] = (byte)Math.Clamp((int)Math.Round(valR * iarr), 0, 255);
                dst[ti + 3] = 255;
                li += 4;
                ti += 4;
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int r)
    {
        var stride = w * 4;
        var iarr = 1.0 / (r + r + 1);
        for (int x = 0; x < w; x++)
        {
            var colOffset = x * 4;
            int ti = colOffset;
            int li = colOffset;
            int ri = colOffset + Math.Min(r, h - 1) * stride;

            int fvB = src[colOffset], fvG = src[colOffset + 1], fvR = src[colOffset + 2];
            int lvIdx = colOffset + (h - 1) * stride;
            int lvB = src[lvIdx], lvG = src[lvIdx + 1], lvR = src[lvIdx + 2];

            int valB = (r + 1) * fvB;
            int valG = (r + 1) * fvG;
            int valR = (r + 1) * fvR;

            for (int j = 0; j < r; j++)
            {
                var idx = colOffset + Math.Min(j, h - 1) * stride;
                valB += src[idx];
                valG += src[idx + 1];
                valR += src[idx + 2];
            }

            for (int j = 0; j <= r && j < h; j++)
            {
                var rIdx = colOffset + Math.Min(j + r, h - 1) * stride;
                valB += src[rIdx] - fvB;
                valG += src[rIdx + 1] - fvG;
                valR += src[rIdx + 2] - fvR;
                dst[ti] = (byte)Math.Clamp((int)Math.Round(valB * iarr), 0, 255);
                dst[ti + 1] = (byte)Math.Clamp((int)Math.Round(valG * iarr), 0, 255);
                dst[ti + 2] = (byte)Math.Clamp((int)Math.Round(valR * iarr), 0, 255);
                dst[ti + 3] = 255;
                ti += stride;
                ri = rIdx + stride;
            }

            for (int j = r + 1; j < h - r; j++)
            {
                valB += src[ri] - src[li];
                valG += src[ri + 1] - src[li + 1];
                valR += src[ri + 2] - src[li + 2];
                dst[ti] = (byte)Math.Clamp((int)Math.Round(valB * iarr), 0, 255);
                dst[ti + 1] = (byte)Math.Clamp((int)Math.Round(valG * iarr), 0, 255);
                dst[ti + 2] = (byte)Math.Clamp((int)Math.Round(valR * iarr), 0, 255);
                dst[ti + 3] = 255;
                li += stride;
                ri += stride;
                ti += stride;
            }

            for (int j = Math.Max(r + 1, h - r); j < h; j++)
            {
                valB += lvB - src[li];
                valG += lvG - src[li + 1];
                valR += lvR - src[li + 2];
                dst[ti] = (byte)Math.Clamp((int)Math.Round(valB * iarr), 0, 255);
                dst[ti + 1] = (byte)Math.Clamp((int)Math.Round(valG * iarr), 0, 255);
                dst[ti + 2] = (byte)Math.Clamp((int)Math.Round(valR * iarr), 0, 255);
                dst[ti + 3] = 255;
                li += stride;
                ti += stride;
            }
        }
    }

    private static BitmapSource CreateSolidBitmap(int w, int h, Color color)
    {
        var stride = w * 4;
        var pixels = new byte[h * stride];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = 255;
        }
        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }

    private static (int Style, bool Tile, string? WallpaperPath) ReadDesktopWallpaperRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            var styleStr = key?.GetValue("WallpaperStyle")?.ToString();
            var tileStr = key?.GetValue("TileWallpaper")?.ToString();
            var path = key?.GetValue("Wallpaper")?.ToString();
            var style = int.TryParse(styleStr, out var s) ? s : 10;
            var tile = tileStr == "1";
            return (style, tile, path);
        }
        catch
        {
            return (10, false, null);
        }
    }

    private static Color ReadDesktopBackgroundColor()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
            var raw = key?.GetValue("Background")?.ToString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 &&
                    byte.TryParse(parts[0], out var r) &&
                    byte.TryParse(parts[1], out var g) &&
                    byte.TryParse(parts[2], out var b))
                {
                    return Color.FromRgb(r, g, b);
                }
            }
        }
        catch
        {
            // Ignore
        }
        return Color.FromRgb(20, 24, 32);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _watcher?.Dispose(); } catch { }
        _watcher = null;
        lock (_lock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }
    }
}
