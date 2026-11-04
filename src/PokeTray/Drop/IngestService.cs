using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using PokeTray.Basket;

namespace PokeTray.Drop;

public sealed class IngestService
{
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(4)
    };
    private readonly SessionManager _session;
    private readonly BasketStore _store;

    public IngestService(SessionManager session, BasketStore store)
    {
        _session = session;
        _store = store;
    }

    public bool CanCutFromDataObject(IDataObject data, bool shiftPressed)
    {
        if (!shiftPressed) return false;
        if (!data.GetDataPresent(DataFormats.FileDrop)) return false;

        if (data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return false;

        // Cut is strictly allowed only for real Explorer files that exist and are NOT in Temp/Cache/Session
        return files.All(IsEligibleForCut);
    }

    public bool IsEligibleForCut(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (!File.Exists(path)) return false;

            string full = Path.GetFullPath(path);
            string tempDir = Path.GetFullPath(Path.GetTempPath());
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string inetCache = Environment.GetFolderPath(Environment.SpecialFolder.InternetCache);

            if (full.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrEmpty(inetCache) && full.StartsWith(inetCache, StringComparison.OrdinalIgnoreCase))
                return false;
            if (full.StartsWith(_session.RootSessionDir, StringComparison.OrdinalIgnoreCase))
                return false;
            if (full.Contains(@"\AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase) ||
                full.Contains(@"\Cache\", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads OLE data on the STA UI thread immediately (since COM IDataObject is invalidated after Drop returns),
    /// then offloads heavy file I/O to a background Task if needed.
    /// Returns number of ingested items.
    /// </summary>
    public async Task<int> IngestDropAsync(IDataObject data, bool shiftPressed)
    {
        // Priority 0: Check if text/plain contains PokéTray Figma 1:1 Bundle JSON (multi-item or fallback)
        if (TryExtractFigmaBundleFromText(data, out var bundleEntries) && bundleEntries.Count > 0)
        {
            return await SaveVirtualEntriesAsync(bundleEntries, "FIGMA 1:1");
        }

        // Priority 1: FileDrop (CF_HDROP)
        if (data.GetDataPresent(DataFormats.FileDrop) &&
            data.GetData(DataFormats.FileDrop) is string[] droppedPaths &&
            droppedPaths.Length > 0)
        {
            // Check if a dropped file is a .poketray-bundle.json from DownloadURL
            if (droppedPaths.Length == 1 &&
                droppedPaths[0].EndsWith(".poketray-bundle.json", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(droppedPaths[0]))
            {
                string json = await File.ReadAllTextAsync(droppedPaths[0]);
                if (TryParseFigmaBundleJson(json, out var fileBundleEntries) && fileBundleEntries.Count > 0)
                {
                    return await SaveVirtualEntriesAsync(fileBundleEntries, "FIGMA 1:1");
                }
            }

            // Deduplicate input array itself (e.g. if Explorer multi-tab COM returns the same path twice)
            var distinctPaths = droppedPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (shiftPressed && distinctPaths.All(IsEligibleForCut))
            {
                int cutCount = 0;
                foreach (string p in distinctPaths)
                {
                    if (_store.AddCutRef(p))
                    {
                        cutCount++;
                    }
                }
                return cutCount;
            }

            // Filter out files that are already present in the basket so the same file is never duplicated
            var newSourcePaths = distinctPaths
                .Where(p => !_store.ContainsSourcePath(p))
                .ToArray();

            if (newSourcePaths.Length == 0)
            {
                return 0;
            }

            // Real files on disk are kept by reference (no duplicate on disk). Only files that may
            // vanish on their own (Temp / browser cache / app drop folders) are copied.
            int addedRefCount = 0;
            foreach (string src in newSourcePaths.Where(IsEligibleForCut))
            {
                if (_store.AddRef(src, "FILE"))
                {
                    addedRefCount++;
                }
            }
            newSourcePaths = newSourcePaths.Where(p => !IsEligibleForCut(p)).ToArray();

            var copiedPaths = await Task.Run(() =>
            {
                var list = new List<(string DestPath, string Tag, string OrigPath)>();
                foreach (string src in newSourcePaths)
                {
                    if (File.Exists(src))
                    {
                        string dest = _session.AllocateUniqueFilePath(Path.GetFileName(src));
                        File.Copy(src, dest, overwrite: true);
                        string tag = src.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase) ? "APP DROP" : "FILE COPY";
                        list.Add((dest, tag, src));
                    }
                }
                return list;
            });

            int addedCopyCount = addedRefCount;
            foreach (var (destPath, tag, origPath) in copiedPaths)
            {
                if (_store.AddCopy(destPath, tag, origPath))
                {
                    addedCopyCount++;
                }
            }
            return addedCopyCount;
        }

        // Priority 2: FileGroupDescriptorW + FileContents (COM lindex multi-file)
        if (data.GetDataPresent("FileGroupDescriptorW") || data.GetDataPresent("FileGroupDescriptor"))
        {
            var virtualFiles = FileContentsReader.ReadVirtualFiles(data);
            if (virtualFiles.Count > 0)
            {
                // Check if virtual file is a .poketray-bundle.json
                if (virtualFiles.Count == 1 &&
                    virtualFiles[0].FileName.EndsWith(".poketray-bundle.json", StringComparison.OrdinalIgnoreCase))
                {
                    string json = Encoding.UTF8.GetString(virtualFiles[0].Bytes);
                    if (TryParseFigmaBundleJson(json, out var vBundle) && vBundle.Count > 0)
                    {
                        return await SaveVirtualEntriesAsync(vBundle, "FIGMA 1:1");
                    }
                }

                return await SaveVirtualEntriesAsync(virtualFiles, "STREAM 1:1");
            }
        }

        // Priority 3: Raw PNG / SVG stream or BitmapSource / CF_DIB (from Chrome, Figma, etc.)
        byte[]? rawPngBytes = TryReadFormatBytes(data, "PNG") ?? TryReadFormatBytes(data, "image/png");
        if (rawPngBytes != null && rawPngBytes.Length > 0)
        {
            string dest = _session.AllocateUniqueFilePath($"image_{DateTime.Now:HHmmss}.png");
            await File.WriteAllBytesAsync(dest, rawPngBytes);
            _store.AddCopy(dest, "PNG STREAM");
            return 1;
        }

        byte[]? rawSvgBytes = TryReadFormatBytes(data, "image/svg+xml");
        if (rawSvgBytes != null && rawSvgBytes.Length > 0)
        {
            string dest = _session.AllocateUniqueFilePath($"vector_{DateTime.Now:HHmmss}.svg");
            await File.WriteAllBytesAsync(dest, rawSvgBytes);
            _store.AddCopy(dest, "SVG VECTOR");
            return 1;
        }

        if (data.GetDataPresent(DataFormats.Bitmap) || data.GetDataPresent(DataFormats.Dib))
        {
            BitmapSource? bmp = null;
            try
            {
                if (data.GetDataPresent(DataFormats.Bitmap))
                {
                    bmp = data.GetData(DataFormats.Bitmap, autoConvert: true) as BitmapSource;
                }
            }
            catch { }

            if (bmp != null)
            {
                string dest = _session.AllocateUniqueFilePath($"bitmap_{DateTime.Now:HHmmss}.png");
                using (var fs = new FileStream(dest, FileMode.Create, FileAccess.Write))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bmp));
                    encoder.Save(fs);
                }
                _store.AddCopy(dest, "BITMAP");
                return 1;
            }

            // Fallback: decode CF_DIB (Device Independent Bitmap from Chromium/Figma) by prepending 14-byte BMP file header
            byte[]? dibBytes = TryReadFormatBytes(data, DataFormats.Dib);
            if (dibBytes != null && dibBytes.Length > 40 && TrySaveDibAsPng(dibBytes, out string dibDestPath))
            {
                _store.AddCopy(dibDestPath, "BITMAP");
                return 1;
            }
        }

        // Pre-read HTML, URL, and Text synchronously on STA thread BEFORE any async await so COM IDataObject never expires mid-flight
        string? preReadHtml = null;
        try
        {
            if (data.GetDataPresent(DataFormats.Html)) preReadHtml = data.GetData(DataFormats.Html) as string;
            else if (data.GetDataPresent("HTML Format")) preReadHtml = data.GetData("HTML Format") as string;
        }
        catch { }

        string? preReadUrl = null;
        try
        {
            if (data.GetDataPresent("UniformResourceLocatorW") || data.GetDataPresent("UniformResourceLocator"))
            {
                preReadUrl = TryExtractUrlString(data);
            }
        }
        catch { }

        string? preReadText = null;
        try
        {
            if (data.GetDataPresent(DataFormats.UnicodeText)) preReadText = data.GetData(DataFormats.UnicodeText) as string;
            else if (data.GetDataPresent(DataFormats.Text)) preReadText = data.GetData(DataFormats.Text) as string;
        }
        catch { }

        // Priority 3.5: Check HTML Format for <img src="..."> dragged from Chrome (e.g. Google Images data:image/... or CDN https image)
        if (!string.IsNullOrWhiteSpace(preReadHtml) &&
            TryExtractImgSrcFromHtml(preReadHtml, out string? imgSrc) &&
            !string.IsNullOrWhiteSpace(imgSrc))
        {
            int imgSaved = await TrySaveDataUriOrImageUrlAsync(imgSrc, forceTreatAsImage: true);
            if (imgSaved > 0) return imgSaved;
        }

        // Priority 4: UniformResourceLocatorW (URL link or dragged image URL from browser)
        if (!string.IsNullOrWhiteSpace(preReadUrl))
        {
            int imgFromUrlSaved = await TrySaveDataUriOrImageUrlAsync(preReadUrl, forceTreatAsImage: false);
            if (imgFromUrlSaved > 0) return imgFromUrlSaved;

            string host = "link";
            if (Uri.TryCreate(preReadUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                host = uri.Host.Replace('.', '_');
            }
            string dest = _session.AllocateUniqueFilePath($"{host}_{DateTime.Now:HHmmss}.url");
            string urlFileContent = $"[InternetShortcut]\r\nURL={preReadUrl.Trim()}\r\n";
            await File.WriteAllTextAsync(dest, urlFileContent, Encoding.UTF8);
            _store.AddCopy(dest, "WEB LINK");
            return 1;
        }

        // Priority 5: UnicodeText (including inline SVG from Figma or data:image URI)
        if (!string.IsNullOrWhiteSpace(preReadText))
        {
            string trimmed = preReadText.Trim();
            if (trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                int dataImgSaved = await TrySaveDataUriOrImageUrlAsync(trimmed, forceTreatAsImage: true);
                if (dataImgSaved > 0) return dataImgSaved;
            }

            if (trimmed.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) && trimmed.Contains("</svg>", StringComparison.OrdinalIgnoreCase))
            {
                string svgDest = _session.AllocateUniqueFilePath($"figma_vector_{DateTime.Now:HHmmss}.svg");
                await File.WriteAllTextAsync(svgDest, trimmed, Encoding.UTF8);
                _store.AddCopy(svgDest, "SVG VECTOR");
                return 1;
            }

            string dest = _session.AllocateUniqueFilePath($"note_{DateTime.Now:HHmmss}.txt");
            await File.WriteAllTextAsync(dest, preReadText, Encoding.UTF8);
            _store.AddCopy(dest, "TEXT");
            return 1;
        }

        return 0;
    }

    private static byte[]? TryReadFormatBytes(IDataObject data, string format)
    {
        try
        {
            if (!data.GetDataPresent(format)) return null;
            object? obj = data.GetData(format);
            if (obj is MemoryStream ms) return ms.ToArray();
            if (obj is byte[] arr) return arr;
            if (obj is string str) return Encoding.UTF8.GetBytes(str);
        }
        catch { }
        return null;
    }

    private bool TrySaveDibAsPng(byte[] dibBytes, out string destPath)
    {
        destPath = string.Empty;
        try
        {
            int headerSize = BitConverter.ToInt32(dibBytes, 0);
            int bitCount = BitConverter.ToUInt16(dibBytes, 14);
            int clrUsed = BitConverter.ToInt32(dibBytes, 32);
            int colorTableSize = 0;
            if (bitCount <= 8)
            {
                colorTableSize = (clrUsed == 0 ? (1 << bitCount) : clrUsed) * 4;
            }
            int pixelOffset = 14 + headerSize + colorTableSize;
            int fileSize = 14 + dibBytes.Length;

            byte[] bmpBytes = new byte[fileSize];
            bmpBytes[0] = (byte)'B';
            bmpBytes[1] = (byte)'M';
            BitConverter.GetBytes(fileSize).CopyTo(bmpBytes, 2);
            BitConverter.GetBytes(pixelOffset).CopyTo(bmpBytes, 10);
            Buffer.BlockCopy(dibBytes, 0, bmpBytes, 14, dibBytes.Length);

            using var ms = new MemoryStream(bmpBytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return false;

            destPath = _session.AllocateUniqueFilePath($"bitmap_{DateTime.Now:HHmmss}.png");
            using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(decoder.Frames[0]);
            encoder.Save(fs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryExtractImgSrcFromHtml(string html, out string? src)
    {
        src = null;
        var match = Regex.Match(html, @"<img[^>]+src\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            src = System.Net.WebUtility.HtmlDecode(match.Groups[1].Value);
            return !string.IsNullOrWhiteSpace(src);
        }
        return false;
    }

    private async Task<int> TrySaveDataUriOrImageUrlAsync(string uriOrUrl, bool forceTreatAsImage = false)
    {
        try
        {
            string s = uriOrUrl.Trim();
            if (s.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                int commaIdx = s.IndexOf(',');
                if (commaIdx > 11)
                {
                    string meta = s[11..commaIdx].ToLowerInvariant();
                    string payload = s[(commaIdx + 1)..];
                    string ext = ".png";
                    if (meta.StartsWith("jpeg") || meta.StartsWith("jpg")) ext = ".jpg";
                    else if (meta.StartsWith("gif")) ext = ".gif";
                    else if (meta.StartsWith("webp")) ext = ".webp";
                    else if (meta.StartsWith("svg")) ext = ".svg";

                    byte[] bytes = meta.Contains("base64")
                        ? Convert.FromBase64String(payload)
                        : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));

                    if (bytes.Length > 0)
                    {
                        string dest = _session.AllocateUniqueFilePath($"web_image_{DateTime.Now:HHmmss}{ext}");
                        await File.WriteAllBytesAsync(dest, bytes);
                        _store.AddCopy(dest, "WEB IMAGE");
                        return 1;
                    }
                }
            }
            else if (Uri.TryCreate(s, UriKind.Absolute, out var uri) &&
                     (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                string pathLower = uri.AbsolutePath.ToLowerInvariant();
                bool isDirectImageUrl = forceTreatAsImage ||
                                        pathLower.EndsWith(".png") ||
                                        pathLower.EndsWith(".jpg") ||
                                        pathLower.EndsWith(".jpeg") ||
                                        pathLower.EndsWith(".gif") ||
                                        pathLower.EndsWith(".webp") ||
                                        pathLower.EndsWith(".svg");

                if (isDirectImageUrl)
                {
                    using var resp = await SharedHttpClient.GetAsync(uri);
                    if (resp.IsSuccessStatusCode)
                    {
                        string? mediaType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                        byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
                        if (bytes.Length > 0)
                        {
                            string ext = ".png";
                            if (mediaType != null)
                            {
                                if (mediaType.Contains("jpeg") || mediaType.Contains("jpg")) ext = ".jpg";
                                else if (mediaType.Contains("gif")) ext = ".gif";
                                else if (mediaType.Contains("webp")) ext = ".webp";
                                else if (mediaType.Contains("svg")) ext = ".svg";
                            }
                            string fileName = Path.GetFileName(uri.LocalPath);
                            if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrEmpty(Path.GetExtension(fileName)))
                            {
                                fileName = $"web_image_{DateTime.Now:HHmmss}{ext}";
                            }
                            string dest = _session.AllocateUniqueFilePath(fileName);
                            await File.WriteAllBytesAsync(dest, bytes);
                            _store.AddCopy(dest, "WEB IMAGE");
                            return 1;
                        }
                    }
                }
            }
        }
        catch { }
        return 0;
    }

    private async Task<int> SaveVirtualEntriesAsync(List<FileContentsReader.VirtualFileEntry> entries, string tag)
    {
        var saved = await Task.Run(() =>
        {
            var paths = new List<string>();
            foreach (var entry in entries)
            {
                string dest = _session.AllocateUniqueFilePath(entry.FileName);
                File.WriteAllBytes(dest, entry.Bytes);
                paths.Add(dest);
            }
            return paths;
        });

        foreach (string path in saved)
        {
            _store.AddCopy(path, tag);
        }

        return saved.Count;
    }

    private static bool TryExtractFigmaBundleFromText(IDataObject data, out List<FileContentsReader.VirtualFileEntry> entries)
    {
        entries = new List<FileContentsReader.VirtualFileEntry>();
        if (!data.GetDataPresent(DataFormats.UnicodeText)) return false;

        if (data.GetData(DataFormats.UnicodeText) is not string text) return false;
        if (!text.Contains("\"poketray-figma-bundle-v1\"", StringComparison.Ordinal)) return false;

        return TryParseFigmaBundleJson(text, out entries);
    }

    private static bool TryParseFigmaBundleJson(string json, out List<FileContentsReader.VirtualFileEntry> entries)
    {
        entries = new List<FileContentsReader.VirtualFileEntry>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp) ||
                typeProp.GetString() != "poketray-figma-bundle-v1")
            {
                return false;
            }

            if (!root.TryGetProperty("items", out var itemsProp) || itemsProp.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var el in itemsProp.EnumerateArray())
            {
                string fileName = el.TryGetProperty("fileName", out var fn) ? (fn.GetString() ?? "layer.bin") : "layer.bin";
                string? b64 = el.TryGetProperty("base64", out var b) ? b.GetString() : null;
                if (!string.IsNullOrEmpty(b64))
                {
                    byte[] bytes = Convert.FromBase64String(b64);
                    entries.Add(new FileContentsReader.VirtualFileEntry(fileName, bytes));
                }
            }

            return entries.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryExtractUrlString(IDataObject data)
    {
        if (data.GetDataPresent("UniformResourceLocatorW") && data.GetData("UniformResourceLocatorW") is MemoryStream msW)
        {
            string s = Encoding.Unicode.GetString(msW.ToArray());
            int nullIdx = s.IndexOf('\0');
            return nullIdx >= 0 ? s[..nullIdx] : s;
        }

        if (data.GetDataPresent("UniformResourceLocator") && data.GetData("UniformResourceLocator") is MemoryStream msA)
        {
            string s = Encoding.ASCII.GetString(msA.ToArray());
            int nullIdx = s.IndexOf('\0');
            return nullIdx >= 0 ? s[..nullIdx] : s;
        }

        if (data.GetDataPresent(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string txt &&
            (txt.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || txt.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return txt.Trim();
        }

        return null;
    }
}
