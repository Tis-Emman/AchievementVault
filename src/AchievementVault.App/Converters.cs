using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace AchievementVault.App;

/// <summary>Turns a remote image URL into a locally cached bitmap (downloads happen in the engine).</summary>
public sealed class CachedImageConverter : IValueConverter
{
    private static readonly Dictionary<string, BitmapImage> Memory = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string url || App.Engine is null) return null;
        var local = App.Engine.Catalog.CachedImagePath(url);
        if (local is null)
        {
            // Not cached yet: let WPF stream it from the web now, and cache it for next time.
            _ = App.Engine.Catalog.CacheImageAsync(url);
            try
            {
                var remote = new BitmapImage();
                remote.BeginInit();
                remote.UriSource = new Uri(url);
                if (parameter is string pw && int.TryParse(pw, out var rpx)) remote.DecodePixelWidth = rpx;
                remote.EndInit();
                return remote;
            }
            catch { return null; }
        }
        lock (Memory)
        {
            if (Memory.TryGetValue(local, out var bmp)) return bmp;
            try
            {
                bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(local);
                if (parameter is string w && int.TryParse(w, out var px)) bmp.DecodePixelWidth = px;
                bmp.EndInit();
                bmp.Freeze();
                Memory[local] = bmp;
                return bmp;
            }
            catch { return null; }
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class BoolToVisibility : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool b = value switch { bool x => x, string s => s.Length > 0, null => false, int i => i != 0, _ => true };
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class UnlockedOpacity : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? 1.0 : 0.55;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
