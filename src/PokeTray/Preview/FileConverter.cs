using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace PokeTray.Preview;

public enum ConvertEngine { Image, PdfText, Ocr, Archive, Word, Excel, PowerPoint }

/// <summary>What an image / archive / OCR choice does besides picking a format.</summary>
public enum ConvertOp { Format, Half, MaxEdge1920, MaxEdge1280, Compress, CopyText, Extract }

/// <summary>One "convert to" choice: label shown on the chip, target extension and who does the work.</summary>
public sealed record ConvertTarget(string Label, string Ext, ConvertEngine Engine, bool Available, ConvertOp Op = ConvertOp.Format);

/// <summary>An accordion section in the Convert bubble, e.g. "Image" with PNG / JPG / WebP…</summary>
public sealed record ConvertGroup(string Title, IReadOnlyList<ConvertTarget> Targets, string? Note = null);

/// <summary>
/// File type conversion for the Quick Look preview.
/// Images are converted in-process (WPF codecs, SkiaSharp for WebP, a tiny writer for PDF).
/// Documents are converted by the Office app registered on the PC (Microsoft Office or WPS, started invisibly);
/// PDF → Word / text is built in (<see cref="PdfTextConverter"/>). The result is written next to the original, never over it.
/// </summary>
public static class FileConverter
{
    private static readonly string[] ImageExts = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".ico" };
    private static readonly string[] WordExts = { ".doc", ".docx", ".rtf", ".odt", ".txt", ".md", ".htm", ".html" };
    private static readonly string[] ExcelExts = { ".xls", ".xlsx", ".xlsm", ".csv", ".ods" };
    private static readonly string[] PowerPointExts = { ".ppt", ".pptx", ".odp" };

    private static readonly Lazy<bool> HasWord = new(() => Type.GetTypeFromProgID("Word.Application") != null);
    private static readonly Lazy<bool> HasExcel = new(() => Type.GetTypeFromProgID("Excel.Application") != null);
    private static readonly Lazy<bool> HasPowerPoint = new(() => Type.GetTypeFromProgID("PowerPoint.Application") != null);

    /// <summary>
    /// True when "Word.Application" really starts Microsoft Word (2013 or later can open PDFs). WPS Office
    /// registers itself under the same name but cannot open PDFs through automation.
    /// </summary>
    private static readonly Lazy<bool> HasMicrosoftWord = new(() =>
    {
        try
        {
            using var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\{000209FF-0000-0000-C000-000000000046}\LocalServer32");
            string server = key?.GetValue(null) as string ?? "";
            return server.Contains("WINWORD.EXE", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    });

    public static bool IsImage(string path) => ImageExts.Contains(Ext(path));

    private static string Ext(string path) => Path.GetExtension(path).ToLowerInvariant();

    private static bool SameFormat(string a, string b) =>
        a == b || (a is ".jpg" or ".jpeg" && b is ".jpg" or ".jpeg") || (a is ".tif" or ".tiff" && b is ".tif" or ".tiff");

    /// <summary>The accordion sections for a file or folder; empty when PokéTray cannot do anything with it.</summary>
    public static IReadOnlyList<ConvertGroup> GetOptions(string path)
    {
        var groups = new List<ConvertGroup>();
        var zip = new ConvertTarget("ZIP", ".zip", ConvertEngine.Archive, true);
        if (Directory.Exists(path))
        {
            groups.Add(new ConvertGroup("Archive", new[] { zip }));
            return groups;
        }

        string ext = Ext(path);
        if (ext.Length == 0) return groups;

        ConvertGroup Group(string title, ConvertEngine engine, bool available, string? note, params (string Label, string Ext)[] targets)
        {
            var list = targets.Where(t => !SameFormat(ext, t.Ext))
                              .Select(t => new ConvertTarget(t.Label, t.Ext, engine, available))
                              .ToList();
            return new ConvertGroup(title, list, available ? note : "Needs an Office app (Microsoft Office or WPS)");
        }

        if (ImageExts.Contains(ext))
        {
            groups.Add(Group("Image", ConvertEngine.Image, true, null,
                ("PNG", ".png"), ("JPG", ".jpg"), ("WebP", ".webp"), ("BMP", ".bmp"), ("TIFF", ".tiff"), ("GIF", ".gif")));
            groups.Add(Group("Document", ConvertEngine.Image, true, null, ("PDF", ".pdf")));

            // Same format, smaller (icons are written as PNG)
            string same = ext == ".ico" ? ".png" : ext;
            var resize = new List<ConvertTarget>
            {
                new("50%", same, ConvertEngine.Image, true, ConvertOp.Half),
                new("Max 1920 px", same, ConvertEngine.Image, true, ConvertOp.MaxEdge1920),
                new("Max 1280 px", same, ConvertEngine.Image, true, ConvertOp.MaxEdge1280)
            };
            if (ext is ".jpg" or ".jpeg" or ".webp") resize.Add(new("Compress", same, ConvertEngine.Image, true, ConvertOp.Compress));
            groups.Add(new ConvertGroup("Resize & compress", resize, "Saved as a copy, e.g. photo (1920px).jpg"));

            groups.Add(new ConvertGroup("Text (OCR)", new[]
            {
                new ConvertTarget("Copy text", "", ConvertEngine.Ocr, true, ConvertOp.CopyText),
                new ConvertTarget("Save .txt", ".txt", ConvertEngine.Ocr, true)
            }, "Reads the text in the picture with Windows' own OCR, offline"));
        }
        else if (ext == ".pdf")
        {
            if (HasMicrosoftWord.Value)
            {
                // Microsoft Word's PDF Reflow keeps layout, tables, pictures and fonts as closely as Word can
                groups.Add(Group("Document", ConvertEngine.Word, true, "Converted by Microsoft Word: layout, tables and pictures are kept",
                    ("Word", ".docx"), ("RTF", ".rtf")));
                groups.Add(Group("Text only", ConvertEngine.PdfText, true, "Scanned pages are read with OCR", ("Text", ".txt")));
            }
            else
            {
                // Built in (no Office needed): text and headings; layout, tables and pictures are not kept
                groups.Add(Group("Document", ConvertEngine.PdfText, true,
                    "Text only. For the full layout, PokéTray uses Microsoft Word when it is the registered Office app (not WPS)",
                    ("Word", ".docx"), ("Text", ".txt")));
            }
        }
        else if (WordExts.Contains(ext))
        {
            groups.Add(Group("Document", ConvertEngine.Word, HasWord.Value, null,
                ("PDF", ".pdf"), ("Word", ".docx"), ("RTF", ".rtf"), ("ODT", ".odt"), ("Text", ".txt")));
            groups.Add(Group("Web", ConvertEngine.Word, HasWord.Value, null, ("HTML", ".html")));
        }
        else if (ExcelExts.Contains(ext))
        {
            groups.Add(Group("Document", ConvertEngine.Excel, HasExcel.Value, null, ("PDF", ".pdf")));
            groups.Add(Group("Spreadsheet", ConvertEngine.Excel, HasExcel.Value, null,
                ("Excel", ".xlsx"), ("CSV", ".csv"), ("ODS", ".ods")));
        }
        else if (PowerPointExts.Contains(ext))
        {
            groups.Add(Group("Document", ConvertEngine.PowerPoint, HasPowerPoint.Value, null, ("PDF", ".pdf")));
            groups.Add(Group("Presentation", ConvertEngine.PowerPoint, HasPowerPoint.Value, null,
                ("PowerPoint", ".pptx"), ("ODP", ".odp")));
        }

        // Every file can be zipped; a ZIP can be extracted instead
        groups.Add(ext == ".zip"
            ? new ConvertGroup("Archive", new[] { new ConvertTarget("Extract here", "", ConvertEngine.Archive, true, ConvertOp.Extract) })
            : new ConvertGroup("Archive", new[] { zip }));

        groups.RemoveAll(g => g.Targets.Count == 0);
        return groups;
    }

    private static string Suffix(ConvertOp op) => op switch
    {
        ConvertOp.Half => " (50%)",
        ConvertOp.MaxEdge1920 => " (1920px)",
        ConvertOp.MaxEdge1280 => " (1280px)",
        ConvertOp.Compress => " (small)",
        _ => ""
    };

    /// <summary>"photo.webp", or "photo (1).webp" when that name is taken. Works for folders too (empty extension).</summary>
    public static string UniqueOutputPath(string source, string targetExt, string suffix = "")
    {
        string full = Path.GetFullPath(source).TrimEnd('\\', '/');
        string dir = Path.GetDirectoryName(full) ?? ".";
        string stem = (Directory.Exists(full) ? Path.GetFileName(full) : Path.GetFileNameWithoutExtension(full)) + suffix;
        string candidate = Path.Combine(dir, stem + targetExt);
        for (int n = 1; File.Exists(candidate) || Directory.Exists(candidate); n++)
        {
            candidate = Path.Combine(dir, $"{stem} ({n}){targetExt}");
        }
        return candidate;
    }

    /// <summary>
    /// Converts <paramref name="source"/>. Returns the new file or folder, or, for "Copy text", the recognised text.
    /// </summary>
    public static Task<string> ConvertAsync(string source, ConvertTarget target, CancellationToken ct = default)
    {
        bool isDir = Directory.Exists(source);
        if (!File.Exists(source) && !isDir) throw new FileNotFoundException("The file is no longer there.", source);

        if (target.Op == ConvertOp.CopyText)
        {
            return Task.Run(() => WinPdf.RecognizeImageAsync(source), ct);
        }
        string output = UniqueOutputPath(source, target.Ext, Suffix(target.Op));
        return target.Engine switch
        {
            // WPF imaging (scaling via RenderTargetBitmap) wants an STA thread
            ConvertEngine.Image => RunOnStaThread(() => { ConvertImage(source, output, target.Op); return output; }, TimeSpan.FromMinutes(2)),
            ConvertEngine.PdfText => Task.Run(() => { PdfTextConverter.Convert(source, output); return output; }, ct),
            ConvertEngine.Ocr => Task.Run(async () =>
            {
                string text = await WinPdf.RecognizeImageAsync(source);
                if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("no text was found in this picture.");
                await File.WriteAllTextAsync(output, text.Replace("\n", "\r\n"), new UTF8Encoding(true), ct);
                return output;
            }, ct),
            ConvertEngine.Archive when target.Op == ConvertOp.Extract => Task.Run(() => { ExtractZip(source, output); return output; }, ct),
            ConvertEngine.Archive => Task.Run(() => { ZipPaths(new[] { source }, output); return output; }, ct),
            _ => RunOnStaThread(() => { ConvertWithOffice(source, output, target); return output; }, TimeSpan.FromMinutes(3))
        };
    }

    /// <summary>
    /// The same choice applied to several files. ZIP makes one archive of all of them; "Copy text" returns all the
    /// text; everything else converts each file that offers this choice. Files that don't are counted as skipped.
    /// </summary>
    public static async Task<(List<string> Outputs, int Skipped)> ConvertManyAsync(IReadOnlyList<string> sources, ConvertTarget target, IProgress<int>? progress = null)
    {
        var outputs = new List<string>();
        if (target.Engine == ConvertEngine.Archive && target.Op == ConvertOp.Format)
        {
            var existing = sources.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
            if (existing.Count == 0) return (outputs, sources.Count);
            string first = existing[0];
            string dir = Path.GetDirectoryName(Path.GetFullPath(first).TrimEnd('\\', '/')) ?? ".";
            string name = existing.Count == 1
                ? Path.GetFileNameWithoutExtension(first)
                : $"{Path.GetFileNameWithoutExtension(first.TrimEnd('\\', '/'))} and {existing.Count - 1} more";
            string zipPath = UniqueOutputPath(Path.Combine(dir, name + ".zip"), ".zip");
            await Task.Run(() => ZipPaths(existing, zipPath)).ConfigureAwait(false);
            outputs.Add(zipPath);
            return (outputs, sources.Count - existing.Count);
        }

        int skipped = 0, done = 0;
        var texts = new StringBuilder();
        foreach (string src in sources)
        {
            var match = GetOptions(src).SelectMany(g => g.Targets)
                .FirstOrDefault(t => t.Label == target.Label && t.Op == target.Op && t.Engine == target.Engine && t.Available);
            if (match == null) { skipped++; continue; }
            string result = await ConvertAsync(src, match).ConfigureAwait(false);
            if (target.Op == ConvertOp.CopyText)
            {
                if (texts.Length > 0) texts.Append("\n\n");
                texts.Append("# ").Append(Path.GetFileName(src)).Append('\n').Append(result);
            }
            else
            {
                outputs.Add(result);
            }
            progress?.Report(++done);
        }
        if (target.Op == ConvertOp.CopyText) outputs.Add(texts.ToString());
        return (outputs, skipped);
    }

    // =====================================================================================
    // Archives
    // =====================================================================================

    /// <summary>Files go in at the top; folders keep their name and contents. Duplicate names get " (2)".</summary>
    public static void ZipPaths(IReadOnlyList<string> paths, string zipPath)
    {
        string tmp = zipPath + ".part";
        try
        {
            using (var archive = System.IO.Compression.ZipFile.Open(tmp, System.IO.Compression.ZipArchiveMode.Create))
            {
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string Unique(string name)
                {
                    string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name), n = name;
                    for (int i = 2; !used.Add(n); i++) n = $"{stem} ({i}){ext}";
                    return n;
                }
                foreach (string raw in paths)
                {
                    string p = Path.GetFullPath(raw).TrimEnd('\\', '/');
                    if (Directory.Exists(p))
                    {
                        string root = Unique(Path.GetFileName(p));
                        foreach (string f in Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories))
                        {
                            string rel = Path.GetRelativePath(p, f).Replace('\\', '/');
                            System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive, f, root + "/" + rel, System.IO.Compression.CompressionLevel.Optimal);
                        }
                    }
                    else if (File.Exists(p))
                    {
                        System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive, p, Unique(Path.GetFileName(p)), System.IO.Compression.CompressionLevel.Optimal);
                    }
                }
            }
            File.Move(tmp, zipPath);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>Extracts into a new folder (never into an existing one). .NET refuses entries that point outside it.</summary>
    public static void ExtractZip(string zipPath, string folder)
    {
        string tmp = folder + ".part";
        try
        {
            System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, tmp);
            Directory.Move(tmp, folder);
        }
        catch
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            throw;
        }
    }

    // =====================================================================================
    // Images
    // =====================================================================================

    public static void ConvertImage(string source, string output, ConvertOp op = ConvertOp.Format)
    {
        BitmapSource bmp = LoadImage(source);
        bmp = op switch
        {
            ConvertOp.Half => Scale(bmp, 0.5),
            ConvertOp.MaxEdge1920 => FitEdge(bmp, 1920),
            ConvertOp.MaxEdge1280 => FitEdge(bmp, 1280),
            _ => bmp
        };
        int quality = op == ConvertOp.Compress ? 75 : 92;
        string ext = Ext(output);
        string tmp = output + ".part";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            {
                switch (ext)
                {
                    case ".webp":
                        WriteWebp(bmp, fs, quality == 92 ? 90 : quality);
                        break;
                    case ".pdf":
                        WriteImagePdf(bmp, fs);
                        break;
                    default:
                        BitmapEncoder enc = ext switch
                        {
                            ".png" => new PngBitmapEncoder(),
                            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = quality },
                            ".bmp" => new BmpBitmapEncoder(),
                            ".tif" or ".tiff" => new TiffBitmapEncoder { Compression = TiffCompressOption.Lzw },
                            ".gif" => new GifBitmapEncoder(),
                            _ => throw new NotSupportedException($"Can't write {ext} files.")
                        };
                        // Formats without transparency get a white background instead of black
                        BitmapSource frame = ext is ".jpg" or ".jpeg" or ".bmp" ? FlattenOnWhite(bmp) : bmp;
                        enc.Frames.Add(BitmapFrame.Create(frame));
                        enc.Save(fs);
                        break;
                }
            }
            File.Move(tmp, output);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>Shrinks so the longer side is at most <paramref name="edge"/> px (never enlarges).</summary>
    private static BitmapSource FitEdge(BitmapSource src, int edge)
    {
        int longest = Math.Max(src.PixelWidth, src.PixelHeight);
        return longest <= edge ? src : Scale(src, (double)edge / longest);
    }

    /// <summary>High-quality (Fant) downscale, keeps transparency.</summary>
    public static BitmapSource Scale(BitmapSource src, double factor)
    {
        int w = Math.Max(1, (int)Math.Round(src.PixelWidth * factor)), h = Math.Max(1, (int)Math.Round(src.PixelHeight * factor));
        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.Fant);
        using (var dc = dv.RenderOpen()) dc.DrawImage(src, new Rect(0, 0, w, h));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var straight = new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
        var copy = new WriteableBitmap(straight);
        copy.Freeze();
        return copy;
    }

    /// <summary>Bgra32 copy with transparent pixels on white (for OCR).</summary>
    public static BitmapSource OnWhiteBgra(BitmapSource src)
    {
        var bgra = new FormatConvertedBitmap(FlattenOnWhite(src), PixelFormats.Bgra32, null, 0);
        var copy = new WriteableBitmap(bgra);
        copy.Freeze();
        return copy;
    }

    /// <summary>
    /// Decodes with the Windows codecs (WIC), falling back to SkiaSharp. WebP always goes through SkiaSharp:
    /// the Windows WebP decoder drops the alpha channel.
    /// </summary>
    public static BitmapSource LoadImage(string path)
    {
        if (Ext(path) == ".webp") return LoadWithSkia(path);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var conv = new FormatConvertedBitmap(dec.Frames[0], PixelFormats.Bgra32, null, 0);
            var copy = new WriteableBitmap(conv);
            copy.Freeze();
            return copy;
        }
        catch
        {
            return LoadWithSkia(path);
        }
    }

    private static BitmapSource LoadWithSkia(string path)
    {
        {
            using var sk = SKBitmap.Decode(path) ?? throw new InvalidDataException("This image could not be read.");
            var info = new SKImageInfo(sk.Width, sk.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using var bgra = new SKBitmap(info);
            if (!sk.CopyTo(bgra, SKColorType.Bgra8888)) throw new InvalidDataException("This image could not be read.");
            var src = BitmapSource.Create(info.Width, info.Height, 96, 96, PixelFormats.Bgra32, null, bgra.Bytes, info.RowBytes);
            src.Freeze();
            return src;
        }
    }

    private static byte[] Pixels(BitmapSource bmp, out int stride)
    {
        stride = bmp.PixelWidth * 4;
        var px = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(px, stride, 0);
        return px;
    }

    private static BitmapSource FlattenOnWhite(BitmapSource bgra)
    {
        if (bgra.Format != PixelFormats.Bgra32) bgra = new FormatConvertedBitmap(bgra, PixelFormats.Bgra32, null, 0);
        byte[] px = Pixels(bgra, out int stride);
        int w = bgra.PixelWidth, h = bgra.PixelHeight;
        var rgb = new byte[w * 3 * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * stride + x * 4, o = (y * w + x) * 3;
                int a = px[i + 3];
                rgb[o] = (byte)((px[i] * a + 255 * (255 - a)) / 255);
                rgb[o + 1] = (byte)((px[i + 1] * a + 255 * (255 - a)) / 255);
                rgb[o + 2] = (byte)((px[i + 2] * a + 255 * (255 - a)) / 255);
            }
        }
        var flat = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, rgb, w * 3);
        flat.Freeze();
        return flat;
    }

    private static void WriteWebp(BitmapSource bgra, Stream output, int quality = 90)
    {
        byte[] px = Pixels(bgra, out int stride);
        var info = new SKImageInfo(bgra.PixelWidth, bgra.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var sk = new SKBitmap(info);
        Marshal.Copy(px, 0, sk.GetPixels(), Math.Min(px.Length, sk.ByteCount));
        using var img = SKImage.FromBitmap(sk);
        using var data = img.Encode(SKEncodedImageFormat.Webp, quality) ?? throw new InvalidOperationException("WebP encoding failed.");
        data.SaveTo(output);
    }

    /// <summary>One page, the size of the image (96 dpi), with the picture embedded as JPEG.</summary>
    private static void WriteImagePdf(BitmapSource bgra, Stream output)
    {
        byte[] jpeg;
        using (var ms = new MemoryStream())
        {
            var enc = new JpegBitmapEncoder { QualityLevel = 92 };
            enc.Frames.Add(BitmapFrame.Create(FlattenOnWhite(bgra)));
            enc.Save(ms);
            jpeg = ms.ToArray();
        }
        WritePdfWithJpeg(jpeg, bgra.PixelWidth, bgra.PixelHeight, output);
    }

    internal static void WritePdfWithJpeg(byte[] jpeg, int pxW, int pxH, Stream output)
    {
        var inv = CultureInfo.InvariantCulture;
        string w = (pxW * 0.75).ToString("0.##", inv), h = (pxH * 0.75).ToString("0.##", inv);
        var offsets = new List<long>();
        var latin = Encoding.Latin1;
        void Raw(string s) { byte[] b = latin.GetBytes(s); output.Write(b, 0, b.Length); }
        long start = output.Position;
        void Obj(string body) { offsets.Add(output.Position - start); Raw(body); }

        Raw("%PDF-1.4\n%âãÏÓ\n");
        Obj("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Obj("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        Obj($"3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {w} {h}] /Resources << /XObject << /Im0 4 0 R >> >> /Contents 5 0 R >>\nendobj\n");
        offsets.Add(output.Position - start);
        Raw($"4 0 obj\n<< /Type /XObject /Subtype /Image /Width {pxW} /Height {pxH} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n");
        output.Write(jpeg, 0, jpeg.Length);
        Raw("\nendstream\nendobj\n");
        string content = $"q {w} 0 0 {h} 0 0 cm /Im0 Do Q";
        Obj($"5 0 obj\n<< /Length {content.Length} >>\nstream\n{content}\nendstream\nendobj\n");
        long xref = output.Position - start;
        var sb = new StringBuilder();
        sb.Append("xref\n0 6\n0000000000 65535 f \n");
        foreach (long o in offsets) sb.Append(o.ToString("0000000000", inv)).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n").Append(xref.ToString(inv)).Append("\n%%EOF\n");
        Raw(sb.ToString());
    }

    // =====================================================================================
    // Documents (Microsoft Office, invisible)
    // =====================================================================================

    private static Task<T> RunOnStaThread<T>(Func<T> work, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        })
        { IsBackground = true, Name = "PokeTray Office convert" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return Task.WhenAny(tcs.Task, Task.Delay(timeout)).ContinueWith(t =>
        {
            if (t.Result != tcs.Task) throw new TimeoutException("Office took too long to convert this file.");
            return tcs.Task.GetAwaiter().GetResult();
        }, TaskScheduler.Default);
    }

    private static void ConvertWithOffice(string source, string output, ConvertTarget target)
    {
        string ext = Ext(output);
        object missing = Type.Missing;
        switch (target.Engine)
        {
            case ConvertEngine.Word:
            {
                int format = ext switch
                {
                    ".pdf" => 17,  // wdFormatPDF
                    ".docx" => 16, // wdFormatXMLDocument
                    ".rtf" => 6,   // wdFormatRTF
                    ".odt" => 23,  // wdFormatOpenDocumentText
                    ".txt" => 7,   // wdFormatUnicodeText
                    ".html" => 10, // wdFormatFilteredHTML
                    _ => throw new NotSupportedException()
                };
                dynamic? app = null, doc = null;
                try
                {
                    app = Activator.CreateInstance(Type.GetTypeFromProgID("Word.Application")!)!;
                    app.Visible = false;
                    app.DisplayAlerts = 0; // wdAlertsNone (also skips "Word will now convert your PDF")
                    // Opening a PDF makes Word ask "Word will now convert your PDF…" even with alerts off, and an
                    // invisible Word then gives up: turn that one message off just for this open, then put it back.
                    using (Ext(source) == ".pdf" ? PdfWarningOff((string)app.Version) : null)
                    {
                        // Open(FileName, ConfirmConversions, ReadOnly, AddToRecentFiles, ... Visible)
                        doc = app.Documents.Open(source, false, true, false, missing, missing, missing, missing, missing, missing, missing, false);
                    }
                    if (doc == null) throw new IOException("Word could not open this file.");
                    doc.SaveAs2(output, format);
                }
                finally
                {
                    try { doc?.Close(false); } catch { }
                    QuitIfIdle((object?)app, a => (int)a.Documents.Count, a => a.Quit(false));
                }
                break;
            }
            case ConvertEngine.Excel:
            {
                dynamic? app = null, wb = null;
                try
                {
                    app = Activator.CreateInstance(Type.GetTypeFromProgID("Excel.Application")!)!;
                    app.Visible = false;
                    app.DisplayAlerts = false;
                    wb = app.Workbooks.Open(source, 0, true); // UpdateLinks = 0, ReadOnly
                    if (ext == ".pdf")
                    {
                        wb.ExportAsFixedFormat(0, output); // xlTypePDF
                    }
                    else
                    {
                        int format = ext switch { ".xlsx" => 51, ".csv" => 62, ".ods" => 60, _ => throw new NotSupportedException() };
                        wb.SaveAs(output, format);
                    }
                }
                finally
                {
                    try { wb?.Close(false); } catch { }
                    QuitIfIdle((object?)app, a => (int)a.Workbooks.Count, a => a.Quit());
                }
                break;
            }
            case ConvertEngine.PowerPoint:
            {
                int format = ext switch { ".pdf" => 32, ".pptx" => 24, ".odp" => 35, _ => throw new NotSupportedException() };
                dynamic? app = null, pres = null;
                try
                {
                    app = Activator.CreateInstance(Type.GetTypeFromProgID("PowerPoint.Application")!)!;
                    // Open(FileName, ReadOnly = msoTrue, Untitled = msoFalse, WithWindow = msoFalse)
                    pres = app.Presentations.Open(source, -1, 0, 0);
                    pres.SaveAs(output, format);
                }
                finally
                {
                    try { pres?.Close(); } catch { }
                    QuitIfIdle((object?)app, a => (int)a.Presentations.Count, a => a.Quit());
                }
                break;
            }
        }
        if (!File.Exists(output)) throw new IOException("Office did not produce the file.");
    }

    /// <summary>
    /// Sets Word's "DisableConvertPdfWarning" option for the current user and restores the previous value
    /// (or removes it again) when disposed.
    /// </summary>
    private static IDisposable PdfWarningOff(string wordVersion)
    {
        string keyPath = $@"Software\Microsoft\Office\{wordVersion}\Word\Options";
        const string name = "DisableConvertPdfWarning";
        object? previous = null;
        bool changed = false;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
            previous = key.GetValue(name);
            key.SetValue(name, 1, Microsoft.Win32.RegistryValueKind.DWord);
            changed = true;
        }
        catch { }
        return new Restore(() =>
        {
            if (!changed) return;
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
                if (key == null) return;
                if (previous == null) key.DeleteValue(name, throwOnMissingValue: false);
                else key.SetValue(name, previous, Microsoft.Win32.RegistryValueKind.DWord);
            }
            catch { }
        });
    }

    private sealed class Restore : IDisposable
    {
        private Action? _undo;
        public Restore(Action undo) => _undo = undo;
        public void Dispose() { _undo?.Invoke(); _undo = null; }
    }

    /// <summary>
    /// Office may hand us the instance the user already works in (PowerPoint always does): only quit
    /// when nothing else is open, so the user's own documents are never closed.
    /// </summary>
    private static void QuitIfIdle(object? app, Func<dynamic, int> openCount, Action<dynamic> quit)
    {
        if (app == null) return;
        try
        {
            if (openCount(app!) == 0) quit(app!);
        }
        catch { }
        try { Marshal.FinalReleaseComObject(app); } catch { }
    }
}
