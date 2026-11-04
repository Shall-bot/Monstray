using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using PokeTray.Basket;

namespace PokeTray.Drawer;

public static class DragOutService
{
    public static void StartDragOut(DependencyObject dragSource, IReadOnlyList<BasketItem> items, BasketStore store)
    {
        if (items == null || items.Count == 0) return;

        var validItems = items.Where(i => File.Exists(i.FilePath)).ToList();
        if (validItems.Count == 0) return;

        string[] filePaths = validItems.Select(i => i.FilePath).ToArray();
        var dataObj = new DataObject(DataFormats.FileDrop, filePaths);

        // If ALL dragged items are CutRef, allow Move (with Copy fallback for browser uploads that only accept Copy).
        // If any item is Copy, use Copy.
        bool allCut = validItems.All(i => i.Kind == BasketItemKind.CutRef);
        DragDropEffects allowedEffects = allCut
            ? (DragDropEffects.Move | DragDropEffects.Copy)
            : DragDropEffects.Copy;

        // Also set Preferred DropEffect so Windows Explorer knows Move is preferred when allCut is true
        if (allCut)
        {
            byte[] moveEffect = BitConverter.GetBytes((int)DragDropEffects.Move);
            dataObj.SetData("Preferred DropEffect", new MemoryStream(moveEffect));
        }

        try
        {
            DragDrop.DoDragDrop(dragSource, dataObj, allowedEffects);
        }
        finally
        {
            if (allCut)
            {
                // Per spec §3.4: check File.Exists(OriginalPath); if moved by target app, remove from drawer
                store.PruneMovedCutItems(validItems);
            }
        }
    }
}
