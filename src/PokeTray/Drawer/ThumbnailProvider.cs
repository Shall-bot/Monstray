using System;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PokeTray.Interop;

namespace PokeTray.Drawer;

/// <summary>
/// Generates lightweight 96x96 frozen BitmapSource thumbnails.
/// Uses DecodePixelWidth = 96 for standard images, or IShellItemImageFactory for other file types (.svg, .pdf, .zip, .url, etc.).
/// </summary>
public static class ThumbnailProvider
{
    private static readonly Guid ShellItemImageFactoryGuid = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    public static BitmapSource? GetThumbnail(string filePath, int pixelSize = 96)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp")
        {
            var bmp = TryLoadDecodedImage(filePath, pixelSize);
            if (bmp != null) return bmp;
        }

        return TryLoadShellThumbnail(filePath, pixelSize);
    }

    private static BitmapSource? TryLoadDecodedImage(string filePath, int pixelSize)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bi.DecodePixelWidth = pixelSize;
            bi.StreamSource = fs;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? TryLoadShellThumbnail(string filePath, int pixelSize)
    {
        IntPtr hBitmap = IntPtr.Zero;
        NativeMethods.IShellItemImageFactory? factory = null;
        try
        {
            int hr = NativeMethods.SHCreateItemFromParsingName(
                filePath,
                IntPtr.Zero,
                ShellItemImageFactoryGuid,
                out factory);

            if (hr != 0 || factory == null)
                return null;

            hr = factory.GetImage(
                new NativeMethods.SIZE(pixelSize, pixelSize),
                NativeMethods.SIIGBF.SIIGBF_RESIZETOFIT,
                out hBitmap);

            if (hr != 0 || hBitmap == IntPtr.Zero)
                return null;

            var bmpSource = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());

            bmpSource.Freeze();
            return bmpSource;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(hBitmap);
            }
            if (factory != null)
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(factory);
            }
        }
    }
}
