using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Monstray.Basket;

/// <summary>
/// Keeps the tray across restarts, updates and crashes.
///
/// - Every change to the store is written to a small JSON manifest (atomic replace).
/// - On start-up, before stale session folders are cleaned, items from the manifest are restored:
///   Copy files are moved from the old (dead) session folder into the new one; Cut references are
///   restored if the original file still exists. Folders of a still-running instance are never touched.
/// - On exit, the current session folder keeps the files that are still in the tray and only
///   deletes orphans (items that were removed or cleared).
/// </summary>
public sealed class TrayPersistence
{
    private sealed record Entry(string Kind, string FilePath, string SourceTag, string? OriginalSourcePath,
        bool Pinned = false, DateTime? AddedAt = null);

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly SessionManager _session;
    private readonly BasketStore _store;
    private bool _attached;

    public string ManifestPath { get; }

    public TrayPersistence(SessionManager session, BasketStore store, string? manifestPath = null)
    {
        _session = session;
        _store = store;
        ManifestPath = manifestPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray", "tray.json");
    }

    /// <summary>Restores the tray from the manifest. Call before cleaning stale session folders.</summary>
    public int Restore()
    {
        List<Entry>? entries;
        try
        {
            if (!File.Exists(ManifestPath)) return 0;
            entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(ManifestPath));
        }
        catch
        {
            return 0; // corrupt manifest: start empty rather than crash
        }
        if (entries == null || entries.Count == 0) return 0;

        Directory.CreateDirectory(_session.CurrentSessionDir);
        var restored = new List<BasketItem>();

        foreach (var e in entries)
        {
            try
            {
                if (string.Equals(e.Kind, nameof(BasketItemKind.Ref), StringComparison.Ordinal))
                {
                    // Referenced original: restore in place; drop it if the file is gone.
                    if (File.Exists(e.FilePath))
                    {
                        restored.Add(Hydrate(new BasketItem(BasketItemKind.Ref, e.FilePath, e.SourceTag, e.OriginalSourcePath), e));
                    }
                    continue;
                }

                if (string.Equals(e.Kind, nameof(BasketItemKind.CutRef), StringComparison.Ordinal))
                {
                    if (File.Exists(e.FilePath))
                    {
                        restored.Add(Hydrate(new BasketItem(BasketItemKind.CutRef, e.FilePath, e.SourceTag, e.OriginalSourcePath), e));
                    }
                    continue;
                }

                // Legacy copy of a real file that still exists on disk: keep a reference to the
                // original instead (no duplicate). The old session copy becomes an orphan.
                if (!string.IsNullOrEmpty(e.OriginalSourcePath) &&
                    !string.Equals(e.OriginalSourcePath, e.FilePath, StringComparison.OrdinalIgnoreCase) &&
                    IsRealDiskFile(e.OriginalSourcePath))
                {
                    restored.Add(Hydrate(new BasketItem(BasketItemKind.Ref, Path.GetFullPath(e.OriginalSourcePath), "FILE", e.OriginalSourcePath), e));
                    continue;
                }

                if (!File.Exists(e.FilePath)) continue;

                string path = e.FilePath;
                string? ownerDir = GetSessionDirOf(path);
                if (ownerDir != null && !IsCurrentSession(ownerDir))
                {
                    // File belongs to another instance that is still running: leave it alone.
                    if (SessionManager.IsOwnedByLiveInstance(ownerDir)) continue;

                    string target = _session.AllocateUniqueFilePath(Path.GetFileName(path));
                    File.Move(path, target);
                    path = target;
                }

                restored.Add(Hydrate(new BasketItem(BasketItemKind.Copy, path, e.SourceTag, e.OriginalSourcePath), e));
            }
            catch
            {
                // Skip any single item that cannot be restored
            }
        }

        _store.LoadItems(restored);
        return restored.Count;
    }

    /// <summary>Carries the per-item state (pin, time added) from the manifest onto a restored item.</summary>
    private static BasketItem Hydrate(BasketItem item, Entry e)
    {
        item.IsPinned = e.Pinned;
        if (e.AddedAt is DateTime added) item.AddedAt = added;
        return item;
    }

    /// <summary>
    /// Session folders the manifest currently points at. Read-only, so it is safe for test/tool runs,
    /// which must protect these folders from stale-session cleanup without touching the manifest.
    /// </summary>
    public IReadOnlyCollection<string> ReadReferencedSessionDirs()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(ManifestPath)) return dirs;
            var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(ManifestPath));
            foreach (var e in entries ?? new List<Entry>())
            {
                string? dir = GetSessionDirOf(e.FilePath);
                if (dir != null) dirs.Add(dir);
            }
        }
        catch
        {
            // Unreadable manifest: protect nothing extra (live instances are still protected)
        }
        return dirs;
    }

    /// <summary>An existing file outside Temp, browser caches and Monstray's own session folders.</summary>
    private bool IsRealDiskFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            string full = Path.GetFullPath(path);
            string temp = Path.GetFullPath(Path.GetTempPath());
            string inetCache = Environment.GetFolderPath(Environment.SpecialFolder.InternetCache);
            if (full.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(inetCache) && full.StartsWith(inetCache, StringComparison.OrdinalIgnoreCase)) return false;
            if (full.StartsWith(Path.GetFullPath(_session.RootSessionDir), StringComparison.OrdinalIgnoreCase)) return false;
            if (full.Contains(@"\AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase) ||
                full.Contains(@"\Cache\", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Saves the manifest now and after every store change.</summary>
    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        _store.Changed += Save;
        Save();
    }

    public void Save()
    {
        try
        {
            var entries = _store.Items
                .Select(i => new Entry(i.Kind.ToString(), i.FilePath, i.SourceTag, i.OriginalSourcePath, i.IsPinned, i.AddedAt))
                .ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(ManifestPath)!);
            string tmp = ManifestPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries, JsonOpts));
            File.Move(tmp, ManifestPath, overwrite: true);
        }
        catch
        {
            // Persistence is best effort; never break the UI for it
        }
    }

    /// <summary>
    /// On exit: persist, then delete files in the current session folder that are no longer in the tray.
    /// The folder itself stays so the next start can restore from it.
    /// </summary>
    public int CleanupOrphansOnExit()
    {
        Save();
        int deleted = 0;
        try
        {
            if (!Directory.Exists(_session.CurrentSessionDir)) return 0;
            var keep = new HashSet<string>(
                _store.Items.Where(i => i.Kind == BasketItemKind.Copy).Select(i => Path.GetFullPath(i.FilePath)),
                StringComparer.OrdinalIgnoreCase);

            foreach (string file in Directory.GetFiles(_session.CurrentSessionDir, "*", SearchOption.AllDirectories))
            {
                if (keep.Contains(Path.GetFullPath(file))) continue;
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch { }
            }

            if (keep.Count == 0)
            {
                try { Directory.Delete(_session.CurrentSessionDir, recursive: true); } catch { }
            }
        }
        catch { }
        return deleted;
    }

    private string? GetSessionDirOf(string filePath)
    {
        try
        {
            string root = Path.GetFullPath(_session.RootSessionDir).TrimEnd('\\') + "\\";
            string full = Path.GetFullPath(filePath);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            string rest = full[root.Length..];
            int slash = rest.IndexOf('\\');
            return slash <= 0 ? null : Path.Combine(root, rest[..slash]);
        }
        catch
        {
            return null;
        }
    }

    private bool IsCurrentSession(string dir) =>
        string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(_session.CurrentSessionDir).TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);
}
