using System;
using System.IO;

namespace PokeTray.Basket;

public enum BasketItemKind
{
    /// <summary>Content PokéTray had to write itself (virtual files, web images, links, text, temp files).</summary>
    Copy,
    /// <summary>Shift-drop: the original is moved when dragged out.</summary>
    CutRef,
    /// <summary>A real file on disk, referenced in place: no copy is made; dragging out copies the original.</summary>
    Ref
}

public sealed class BasketItem
{
    public Guid Id { get; } = Guid.NewGuid();
    public BasketItemKind Kind { get; }
    public string FilePath { get; }
    public string? OriginalSourcePath { get; }
    public string DisplayName { get; }
    public string SourceTag { get; }
    public long FileSizeBytes { get; }
    public DateTime AddedAt { get; internal set; } = DateTime.Now;

    /// <summary>Pinned items stay at the front and survive "Clear tray".</summary>
    public bool IsPinned { get; internal set; }

    public bool IsCut => Kind == BasketItemKind.CutRef;
    public bool IsReference => Kind is BasketItemKind.Ref or BasketItemKind.CutRef;
    public bool IsMissing => !File.Exists(FilePath);
    public string ModeBadge => Kind switch
    {
        BasketItemKind.CutRef => "✂ CUT",
        BasketItemKind.Ref => "LINK",
        _ => "COPY"
    };

    public string SizeFormatted
    {
        get
        {
            if (FileSizeBytes < 1024) return $"{FileSizeBytes} B";
            if (FileSizeBytes < 1024 * 1024) return $"{FileSizeBytes / 1024.0:F1} KB";
            return $"{FileSizeBytes / (1024.0 * 1024.0):F2} MB";
        }
    }

    public BasketItem(BasketItemKind kind, string filePath, string sourceTag, string? originalSourcePath = null)
    {
        Kind = kind;
        FilePath = filePath;
        OriginalSourcePath = originalSourcePath ?? filePath;
        DisplayName = Path.GetFileName(filePath);
        SourceTag = sourceTag;

        try
        {
            if (File.Exists(filePath))
            {
                FileSizeBytes = new FileInfo(filePath).Length;
            }
        }
        catch
        {
            FileSizeBytes = 0;
        }
    }
}
