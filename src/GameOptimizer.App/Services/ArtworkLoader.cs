using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GameOptimizer.App.Services;

/// <summary>
/// Oyun görsellerini arka planda, hedef boyuta göre küçültülmüş (DecodePixelWidth) ve dondurulmuş (Freeze) olarak
/// yükler; 70+ oyunluk listede bellek ve UI iş parçacığı yükü düşük kalır. Dosya kilitlenmez (OnLoad).
/// </summary>
public static class ArtworkLoader
{
    public static ImageSource? LoadImage(string? path, int decodeWidth)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelWidth = decodeWidth;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Seçilen dosyanın gerçekten çözülebilen bir resim olduğunu doğrular.</summary>
    public static bool IsValidImage(string path) => LoadImage(path, 64) is not null;

    public static ImageSource? LoadExeIcon(string? exePath, int size = 128)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return null;
        var hr = SHDefExtractIconW(exePath, 0, 0, out var large, out var small, (uint)((16 << 16) | size));
        try
        {
            if (hr != 0 || large == IntPtr.Zero) return null;
            var src = Imaging.CreateBitmapSourceFromHIcon(large, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            return null;
        }
        finally
        {
            if (large != IntPtr.Zero) DestroyIcon(large);
            if (small != IntPtr.Zero) DestroyIcon(small);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHDefExtractIconW(string iconFile, int iconIndex, uint flags, out IntPtr large, out IntPtr small, uint iconSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
