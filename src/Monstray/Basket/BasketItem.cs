using System;
using System.IO;

namespace Monstray.Basket;

public enum BasketItemKind
{
    /// <summary>Content Monstray had to write itself (virtual files, web images, links, text, temp files).</summary>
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
    public string FilePath { get; private set; }
    public string? OriginalSourcePath { get; private set; }
    public string DisplayName { get; private set; }
    public string SourceTag { get; }
    public long FileSizeBytes { get; private set; }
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
        RefreshSize();
    }

    /// <summary>The referenced original was renamed in place: follow it.</summary>
    internal void Relocate(string newPath)
    {
        if (OriginalSourcePath == null || string.Equals(OriginalSourcePath, FilePath, StringComparison.OrdinalIgnoreCase))
        {
            OriginalSourcePath = newPath;
        }
        FilePath = newPath;
        DisplayName = Path.GetFileName(newPath);
        RefreshSize();
    }

    internal void RefreshSize()
    {
        try
        {
            FileSizeBytes = File.Exists(FilePath) ? new FileInfo(FilePath).Length : FileSizeBytes;
        }
        catch
        {
            // keep the last known size
        }
    }
}
