using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace Monstray.Preview;

/// <summary>
/// PDF → Word / text without Office, fully offline: PdfPig reads the text blocks of each page in reading order,
/// OpenXML writes them as paragraphs (bigger text becomes bold headings, one Word page per PDF page).
/// Layout, tables and pictures are not reproduced; scanned PDFs (no text layer) are read with Windows' OCR.
/// </summary>
internal static class PdfTextConverter
{
    private sealed record Para(string Text, double FontSize);

    public static void Convert(string source, string output)
    {
        var pages = ReadPages(source);
        if (pages.All(p => p.Count == 0))
        {
            // A scan: no text layer. Let Windows' OCR read the rendered pages instead (offline).
            pages = Task.Run(() => WinPdf.RecognizePdfAsync(source)).GetAwaiter().GetResult() // off the caller's thread: never deadlocks a UI caller
                .Select(text => text.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => new Para(l.Trim(), 11)).ToList())
                .ToList();
            if (pages.All(p => p.Count == 0))
            {
                throw new InvalidDataException("no text was found in this PDF, not even with OCR.");
            }
        }

        string tmp = output + ".part";
        try
        {
            if (output.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                var sb = new StringBuilder();
                for (int i = 0; i < pages.Count; i++)
                {
                    if (i > 0) sb.Append("\r\n\r\n");
                    sb.Append(string.Join("\r\n\r\n", pages[i].Select(p => p.Text)));
                }
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }
            else
            {
                WriteDocx(tmp, pages);
            }
            File.Move(tmp, output);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static List<List<Para>> ReadPages(string source)
    {
        var result = new List<List<Para>>();
        using var pdf = PdfDocument.Open(source);
        foreach (var page in pdf.GetPages())
        {
            var paras = new List<Para>();
            var words = page.GetWords(NearestNeighbourWordExtractor.Instance).ToList();
            if (words.Count > 0)
            {
                var blocks = DocstrumBoundingBoxes.Instance.GetBlocks(words);
                foreach (var block in UnsupervisedReadingOrderDetector.Instance.Get(blocks))
                {
                    string text = JoinLines(block.TextLines.Select(l => l.Text));
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    double size = block.TextLines.SelectMany(l => l.Words).SelectMany(w => w.Letters)
                                       .Select(l => l.PointSize).DefaultIfEmpty(11).Average();
                    paras.Add(new Para(text, size));
                }
            }
            result.Add(paras);
        }
        return result;
    }

    /// <summary>Lines of one block become one paragraph; a word split with a hyphen at the line end is re-joined.</summary>
    internal static string JoinLines(IEnumerable<string> lines)
    {
        var sb = new StringBuilder();
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (sb.Length > 0)
            {
                if (sb[^1] == '-' && sb.Length > 1 && char.IsLetter(sb[^2]) && char.IsLower(line[0])) sb.Length--;
                else sb.Append(' ');
            }
            sb.Append(line);
        }
        return sb.ToString();
    }

    /// <summary>Short all-caps lines ("SURAT KESEPAKATAN BERSAMA") are titles even at body size.</summary>
    internal static bool IsShouting(string text)
    {
        int letters = text.Count(char.IsLetter);
        return letters >= 8 && text.Contains(' ') && text.Count(char.IsUpper) >= letters * 0.85;
    }

    private static void WriteDocx(string path, List<List<Para>> pages)
    {
        double body = pages.SelectMany(p => p).Select(p => p.FontSize).DefaultIfEmpty(11).OrderBy(s => s).ElementAt(pages.SelectMany(p => p).Count() / 2);

        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var bodyEl = new W.Body();
        main.Document = new W.Document(bodyEl);

        for (int i = 0; i < pages.Count; i++)
        {
            if (i > 0) bodyEl.Append(new W.Paragraph(new W.Run(new W.Break { Type = W.BreakValues.Page })));
            foreach (var p in pages[i])
            {
                bool heading = p.Text.Length < 160 && (p.FontSize >= body * 1.25 || IsShouting(p.Text));
                var run = new W.Run(new W.Text(p.Text) { Space = SpaceProcessingModeValues.Preserve });
                if (heading)
                {
                    int halfPoints = (int)Math.Round(Math.Clamp(p.FontSize, 12, 36) * 2);
                    run.PrependChild(new W.RunProperties(new W.Bold(), new W.FontSize { Val = halfPoints.ToString() }));
                }
                bodyEl.Append(new W.Paragraph(run));
            }
        }
        bodyEl.Append(new W.SectionProperties());
        main.Document.Save();
    }
}
