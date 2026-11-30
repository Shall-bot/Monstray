using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;

namespace Monstray.Basket;

/// <summary>
/// Watches the folders of referenced originals (Ref / Cut items) so the tray reacts immediately:
/// - renamed in place → the item follows the new name;
/// - deleted or moved to another folder → the card shows "File not found";
/// - put back (undo delete, moved back) → the card is normal again;
/// - edited → the size is refreshed.
/// FileSystemWatcher events arrive on thread-pool threads; all store updates are marshalled to the
/// UI dispatcher and coalesced (one Changed per burst of events).
/// </summary>
public sealed class OriginalFileWatcher : IDisposable
{
    private readonly BasketStore _store;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _coalesce;
    private bool _pendingNotify;
    private bool _disposed;

    public OriginalFileWatcher(BasketStore store, Dispatcher dispatcher)
    {
        _store = store;
        _dispatcher = dispatcher;
        _coalesce = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => Flush(), dispatcher);
        _coalesce.Stop();
        _store.Changed += SyncWatchers;
        SyncWatchers();
    }

    /// <summary>Watch exactly the folders that hold referenced originals.</summary>
    private void SyncWatchers()
    {
        if (_disposed) return;
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _store.Items.Where(i => i.IsReference))
        {
            string? dir = SafeDir(item.FilePath);
            if (dir != null && Directory.Exists(dir)) wanted.Add(dir);
        }

        foreach (string dir in _watchers.Keys.Where(d => !wanted.Contains(d)).ToList())
        {
            _watchers[dir].Dispose();
            _watchers.Remove(dir);
        }

        foreach (string dir in wanted.Where(d => !_watchers.ContainsKey(d)))
        {
            try
            {
                var w = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
                };
                w.Renamed += (_, e) => Post(() => OnRenamed(e.OldFullPath, e.FullPath));
                w.Deleted += (_, _) => Post(MarkDirty);
                w.Created += (_, _) => Post(MarkDirty);
                w.Changed += (_, e) => Post(() => OnChanged(e.FullPath));
                w.EnableRaisingEvents = true;
                _watchers[dir] = w;
            }
            catch
            {
                // Folder not watchable (network share without notifications, permissions): skip it
            }
        }
    }

    private void Post(Action action)
    {
        if (_disposed) return;
        _dispatcher.BeginInvoke(action);
    }

    private void OnRenamed(string oldPath, string newPath)
    {
        foreach (var item in _store.Items.Where(i => i.IsReference))
        {
            if (string.Equals(item.FilePath, oldPath, StringComparison.OrdinalIgnoreCase))
            {
                item.Relocate(newPath);
            }
        }
        MarkDirty();
    }

    private void OnChanged(string path)
    {
        foreach (var item in _store.Items.Where(i => i.IsReference &&
                     string.Equals(i.FilePath, path, StringComparison.OrdinalIgnoreCase)))
        {
            item.RefreshSize();
        }
        MarkDirty();
    }

    private void MarkDirty()
    {
        _pendingNotify = true;
        _coalesce.Stop();
        _coalesce.Start();
    }

    private void Flush()
    {
        _coalesce.Stop();
        if (!_pendingNotify || _disposed) return;
        _pendingNotify = false;
        _store.NotifyItemsChanged(); // redraws cards (missing / renamed / size) and re-saves tray.json
    }

    private static string? SafeDir(string path)
    {
        try { return Path.GetDirectoryName(path); } catch { return null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _store.Changed -= SyncWatchers;
        _coalesce.Stop();
        foreach (var w in _watchers.Values) w.Dispose();
        _watchers.Clear();
    }
}
