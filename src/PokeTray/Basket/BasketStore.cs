using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;

namespace PokeTray.Basket;

public sealed class BasketStore
{
    public ObservableCollection<BasketItem> Items { get; } = new();

    public event Action? Changed;

    public bool ContainsSourcePath(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return false;
        string full = Path.GetFullPath(sourcePath);
        return Items.Any(i =>
            string.Equals(i.OriginalSourcePath, full, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(i.FilePath, full, StringComparison.OrdinalIgnoreCase));
    }

    public bool AddCopy(string sessionFilePath, string sourceTag, string? originalSourcePath = null)
    {
        if (!string.IsNullOrWhiteSpace(originalSourcePath))
        {
            string fullOrig = Path.GetFullPath(originalSourcePath);
            var existing = Items.FirstOrDefault(i =>
                string.Equals(i.OriginalSourcePath, fullOrig, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                return false;
            }
        }

        var item = new BasketItem(BasketItemKind.Copy, sessionFilePath, sourceTag, originalSourcePath);
        Items.Insert(0, item);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Adds a real file by reference (no copy). Returns false if it is already in the tray.</summary>
    public bool AddRef(string originalFilePath, string sourceTag = "FILE")
    {
        string full = Path.GetFullPath(originalFilePath);
        if (ContainsSourcePath(full)) return false;
        var item = new BasketItem(BasketItemKind.Ref, full, sourceTag, full);
        Items.Insert(0, item);
        Changed?.Invoke();
        return true;
    }

    public bool AddCutRef(string originalFilePath)
    {
        string fullOrig = Path.GetFullPath(originalFilePath);
        // Avoid duplicate reference to the same path
        var existing = Items.FirstOrDefault(i =>
            string.Equals(i.OriginalSourcePath, fullOrig, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(i.FilePath, fullOrig, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            if (existing.Kind == BasketItemKind.CutRef)
                return false;
            Items.Remove(existing);
        }

        var item = new BasketItem(BasketItemKind.CutRef, fullOrig, "EXPLORER CUT", fullOrig);
        Items.Insert(0, item);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Removes item from the UI drawer.
    /// Per spec §3.5: physical session files for Copy items are NOT deleted immediately on ✕
    /// so in-flight uploads don't fail; they are cleaned up on session exit.
    /// For CutRef items, removing simply cancels the pending cut without touching the original file.
    /// </summary>
    public void RemoveFromDrawer(BasketItem item)
    {
        if (Items.Remove(item))
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Removes several items in one go (one Changed notification). Used by "clear selected".
    /// </summary>
    public void RemoveManyFromDrawer(IEnumerable<BasketItem> items)
    {
        bool any = false;
        foreach (var item in items.ToList())
        {
            any |= Items.Remove(item);
        }
        if (any) Changed?.Invoke();
    }

    /// <summary>
    /// Puts previously removed items back at their original positions (Undo after clearing the tray).
    /// Session files are kept until exit, so restored Copy items still point at valid files.
    /// </summary>
    public void RestoreItems(IEnumerable<(BasketItem Item, int Index)> removed)
    {
        bool any = false;
        foreach (var (item, index) in removed.OrderBy(r => r.Index))
        {
            if (Items.Contains(item)) continue;
            if (item.IsCut && !File.Exists(item.FilePath)) continue;
            Items.Insert(Math.Clamp(index, 0, Items.Count), item);
            any = true;
        }
        if (any) Changed?.Invoke();
    }

    /// <summary>Items changed in place (renamed / missing / resized original): redraw and re-save.</summary>
    public void NotifyItemsChanged() => Changed?.Invoke();

    public void SetPinned(BasketItem item, bool pinned)
    {
        if (!Items.Contains(item) || item.IsPinned == pinned) return;
        item.IsPinned = pinned;
        Changed?.Invoke();
    }

    public void SetPinned(IEnumerable<BasketItem> items, bool pinned)
    {
        bool any = false;
        foreach (var item in items)
        {
            if (!Items.Contains(item) || item.IsPinned == pinned) continue;
            item.IsPinned = pinned;
            any = true;
        }
        if (any) Changed?.Invoke();
    }

    /// <summary>What "Clear tray" removes when nothing is selected: everything that is not pinned.</summary>
    public List<BasketItem> GetClearableItems() => Items.Where(i => !i.IsPinned).ToList();

    /// <summary>Appends items restored from the persisted manifest, keeping their saved order.</summary>
    public void LoadItems(IEnumerable<BasketItem> items)
    {
        bool any = false;
        foreach (var item in items)
        {
            if (Items.Any(i => string.Equals(i.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase))) continue;
            Items.Add(item);
            any = true;
        }
        if (any) Changed?.Invoke();
    }

    public void ClearAllFromDrawer()
    {
        if (Items.Count == 0) return;
        Items.Clear();
        Changed?.Invoke();
    }

    /// <summary>
    /// Called after DragOut finishes to remove any CutRef items whose original file was moved.
    /// </summary>
    public void PruneMovedCutItems(IEnumerable<BasketItem> draggedItems)
    {
        bool anyRemoved = false;
        foreach (var item in draggedItems.ToList())
        {
            if (item.Kind == BasketItemKind.CutRef && !File.Exists(item.FilePath))
            {
                if (Items.Remove(item))
                {
                    anyRemoved = true;
                }
            }
        }

        if (anyRemoved)
        {
            Changed?.Invoke();
        }
    }
}
