using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Monstray.Preview;

/// <summary>
/// Windows' own PDF renderer (Windows.Data.Pdf) and OCR engine (Windows.Media.Ocr). Both run on this PC,
/// offline. Used for OCR of pictures and of scanned PDFs (PDF pages are rendered, then read).
/// </summary>
internal static class WinPdf
{
    public static async Task<PdfDocument> OpenAsync(string path)
    {
        StorageFile file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask().ConfigureAwait(false);
        return await PdfDocument.LoadFromFileAsync(file).AsTask().ConfigureAwait(false);
    }

    /// <summary>Renders one page as a frozen WPF bitmap, <paramref name="width"/> pixels wide, on white.</summary>
    public static async Task<BitmapSource> RenderPageAsync(PdfDocument doc, uint index, uint width)
    {
        using PdfPage page = doc.GetPage(index);
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, new PdfPageRenderOptions { DestinationWidth = width, BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255) });
        stream.Seek(0);
        var bi = new BitmapImage();
        using (Stream s = stream.AsStreamForRead())
        {
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = s;
            bi.EndInit();
        }
        bi.Freeze();
        return bi;
    }

    // =====================================================================================
    // OCR
    // =====================================================================================

    private static OcrEngine CreateEngine() =>
        OcrEngine.TryCreateFromUserProfileLanguages()
        ?? throw new InvalidOperationException(
            "no text-recognition (OCR) language is installed in Windows. Add one in Settings > Time & language > Language & region.");

    /// <summary>Text of a picture (any format Monstray can read), one line per recognised line.</summary>
    public static async Task<string> RecognizeImageAsync(string path)
    {
        var engine = CreateEngine();
        BitmapSource bmp = FileConverter.LoadImage(path);
        using SoftwareBitmap sb = ToSoftwareBitmap(bmp, OcrEngine.MaxImageDimension);
        return Lines(await engine.RecognizeAsync(sb));
    }

    /// <summary>OCR of every page of a scanned PDF; one string per page.</summary>
    public static async Task<List<string>> RecognizePdfAsync(string path)
    {
        var engine = CreateEngine();
        PdfDocument doc = await OpenAsync(path);
        var pages = new List<string>();
        for (uint i = 0; i < doc.PageCount; i++)
        {
            using PdfPage page = doc.GetPage(i);
            uint width = (uint)Math.Min(OcrEngine.MaxImageDimension, Math.Max(1200, page.Size.Width * 200 / 72));
            using var stream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream, new PdfPageRenderOptions { DestinationWidth = width, BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255) });
            stream.Seek(0);
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            using SoftwareBitmap sb = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            pages.Add(Lines(await engine.RecognizeAsync(sb)));
        }
        return pages;
    }

    private static string Lines(OcrResult result) => string.Join("\n", result.Lines.Select(l => l.Text));

    private static SoftwareBitmap ToSoftwareBitmap(BitmapSource src, uint maxEdge)
    {
        // Transparent pixels become white (OCR reads dark text on light paper best), and huge pictures shrink
        BitmapSource bgra = FileConverter.OnWhiteBgra(src);
        double scale = Math.Min(1.0, (double)maxEdge / Math.Max(bgra.PixelWidth, bgra.PixelHeight));
        if (scale < 1.0)
        {
            var t = new TransformedBitmap(bgra, new System.Windows.Media.ScaleTransform(scale, scale));
            bgra = new FormatConvertedBitmap(t, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        }
        int stride = bgra.PixelWidth * 4;
        var px = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(px, stride, 0);
        var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, bgra.PixelWidth, bgra.PixelHeight, BitmapAlphaMode.Premultiplied);
        sb.CopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(px));
        return sb;
    }
}
