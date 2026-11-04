using System;
using System.IO;

namespace PokeTray.Basket;

public enum BasketItemKind
{
    Copy,
    CutRef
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
    public DateTime AddedAt { get; } = DateTime.Now;

    public bool IsCut => Kind == BasketItemKind.CutRef;
    public string ModeBadge => IsCut ? "✂ CUT" : "COPY";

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
