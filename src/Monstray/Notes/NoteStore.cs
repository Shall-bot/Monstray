using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Monstray.Notes;

/// <summary>One note. The text is its own .txt file; everything else lives in notes.json.</summary>
public sealed class Note
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Text { get; internal set; } = "";
    public bool Pinned { get; set; }
    public string Color { get; set; } = "blue";
    public DateTime Modified { get; internal set; } = DateTime.Now;

    // Sticky note on the desktop (position and size in DIPs)
    public bool Sticky { get; set; }
    public double X { get; set; } = double.NaN;
    public double Y { get; set; } = double.NaN;
    public double W { get; set; } = 250;
    public double H { get; set; } = 190;
    public bool Collapsed { get; set; }

    /// <summary>First non-empty line, like Notes on a phone.</summary>
    public string Title
    {
        get
        {
            foreach (var line in Lines())
            {
                return line.Length > 60 ? line[..60] : line;
            }
            return "New note";
        }
    }

    /// <summary>The line after the title (for the list).</summary>
    public string Snippet => NoteBodyEditor.Plain(string.Join("\n", Lines().Skip(1).Take(1)));

    public bool IsBlank => string.IsNullOrWhiteSpace(NoteBodyEditor.Plain(Text));   // empty checklist items count as blank

    /// <summary>The editors show the first line as a separate title field and the rest as the body.</summary>
    public static (string Title, string Body) Split(string text)
    {
        int i = text.IndexOf('\n');
        return i < 0 ? (text.TrimEnd('\r'), "") : (text[..i].TrimEnd('\r'), text[(i + 1)..]);
    }

    public static string Join(string title, string body) => body.Length == 0 ? title : title + "\r\n" + body;

    public int Words => NoteBodyEditor.Plain(Text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>Ticked / all checklist items (0 / 0: not a checklist).</summary>
    public (int Done, int Total) Progress => NoteBodyEditor.Progress(Text);

    private IEnumerable<string> Lines() =>
        Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
}

/// <summary>
/// Notes that stay until the user deletes them: %LOCALAPPDATA%\Monstray\notes\&lt;id&gt;.txt plus notes.json for pin,
/// colour and sticky-note placement. Not part of the tray's session files, so "Clear all", quitting and restarts never
/// touch them. Text edits are written 0.5 s after typing stops (and on exit); deleting goes to the Recycle Bin.
/// All calls come from the UI thread; only the delayed file writes run on the thread pool.
/// </summary>
public sealed class NoteStore
{
    public static string DefaultDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray", "notes");

    private static NoteStore? _current;
    /// <summary>The app's notes (created on first use).</summary>
    public static NoteStore Current => _current ??= new NoteStore(DefaultDir);

    /// <summary>Tests: work in a scratch folder instead of the user's notes.</summary>
    internal static void UseForTests(NoteStore store) => _current = store;

    private readonly string _dir;
    private readonly List<Note> _notes = new();
    private readonly HashSet<string> _dirtyText = new();
    private bool _dirtyMeta;
    private readonly Timer _saveTimer;
    private readonly object _ioLock = new();

    /// <summary>Raised after a change. Note = the changed note (null: the list itself changed); source = who changed it.</summary>
    public event Action<Note?, object?>? Changed;

    /// <summary>Tests: delete for good instead of the Recycle Bin.</summary>
    public bool UseRecycleBin { get; set; } = true;

    public NoteStore(string dir)
    {
        _dir = dir;
        _saveTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        Load();
    }

    public string Directory => _dir;

    /// <summary>Pinned first, then most recently edited.</summary>
    public IReadOnlyList<Note> Notes =>
        _notes.OrderByDescending(n => n.Pinned).ThenByDescending(n => n.Modified).ToList();

    public Note? Find(string id) => _notes.FirstOrDefault(n => n.Id == id);

    public string PathOf(Note n) => Path.Combine(_dir, n.Id + ".txt");

    public Note Create(string text = "")
    {
        var n = new Note { Text = text };
        _notes.Add(n);
        lock (_ioLock) { _dirtyText.Add(n.Id); _dirtyMeta = true; }
        ScheduleSave();
        Changed?.Invoke(null, null);
        return n;
    }

    public void SetText(Note n, string text, object? source)
    {
        if (n.Text == text) return;
        n.Text = text;
        n.Modified = DateTime.Now;
        lock (_ioLock) { _dirtyText.Add(n.Id); _dirtyMeta = true; }
        ScheduleSave();
        Changed?.Invoke(n, source);
    }

    /// <summary>Pin, colour, sticky state or placement changed.</summary>
    public void Touch(Note n, object? source = null, bool notify = true)
    {
        lock (_ioLock) _dirtyMeta = true;
        ScheduleSave();
        if (notify) Changed?.Invoke(n, source);
    }

    /// <summary>Removes the note. Blank notes (or tests) are deleted for good, others go to the Recycle Bin.</summary>
    public void Delete(Note n)
    {
        if (!_notes.Remove(n)) return;
        string path = PathOf(n);
        bool recycle = UseRecycleBin && !n.IsBlank;
        lock (_ioLock)
        {
            _dirtyText.Remove(n.Id);
            _dirtyMeta = true;
            try
            {
                if (File.Exists(path))
                {
                    if (recycle)
                    {
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    }
                    else
                    {
                        File.Delete(path);
                    }
                }
            }
            catch { }
        }
        ScheduleSave();
        Changed?.Invoke(null, null);
    }

    private void ScheduleSave() => _saveTimer.Change(500, Timeout.Infinite);

    /// <summary>Writes everything pending now (also called on exit).</summary>
    public void Flush()
    {
        lock (_ioLock)
        {
            try
            {
                System.IO.Directory.CreateDirectory(_dir);
                foreach (var id in _dirtyText.ToList())
                {
                    var n = _notes.FirstOrDefault(x => x.Id == id);
                    if (n == null) continue;
                    WriteAtomic(PathOf(n), n.Text);
                }
                _dirtyText.Clear();
                if (_dirtyMeta)
                {
                    var meta = _notes.Select(n => new NoteMeta
                    {
                        Id = n.Id, Pinned = n.Pinned, Color = n.Color, Modified = n.Modified,
                        Sticky = n.Sticky, X = Num(n.X), Y = Num(n.Y), W = n.W, H = n.H, Collapsed = n.Collapsed
                    }).ToList();
                    WriteAtomic(Path.Combine(_dir, "notes.json"), JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
                    _dirtyMeta = false;
                }
            }
            catch { }
        }
    }

    private static double? Num(double v) => double.IsNaN(v) ? null : v;

    private static void WriteAtomic(string path, string text)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private void Load()
    {
        try
        {
            System.IO.Directory.CreateDirectory(_dir);
            var metaById = new Dictionary<string, NoteMeta>();
            string metaPath = Path.Combine(_dir, "notes.json");
            if (File.Exists(metaPath))
            {
                foreach (var m in JsonSerializer.Deserialize<List<NoteMeta>>(File.ReadAllText(metaPath)) ?? new())
                {
                    if (!string.IsNullOrEmpty(m.Id)) metaById[m.Id] = m;
                }
            }
            // Every .txt in the folder is a note, even one copied in by hand
            foreach (var file in System.IO.Directory.EnumerateFiles(_dir, "*.txt"))
            {
                string id = Path.GetFileNameWithoutExtension(file);
                string text;
                try { text = File.ReadAllText(file); } catch { continue; }
                var n = new Note { Id = id, Text = text, Modified = File.GetLastWriteTime(file) };
                if (metaById.TryGetValue(id, out var m))
                {
                    n.Pinned = m.Pinned;
                    n.Color = string.IsNullOrEmpty(m.Color) ? "blue" : m.Color;
                    n.Modified = m.Modified == default ? n.Modified : m.Modified;
                    n.Sticky = m.Sticky;
                    n.X = m.X ?? double.NaN;
                    n.Y = m.Y ?? double.NaN;
                    n.W = m.W > 0 ? m.W : 250;
                    n.H = m.H > 0 ? m.H : 190;
                    n.Collapsed = m.Collapsed;
                }
                _notes.Add(n);
            }
        }
        catch { }
    }

    private sealed class NoteMeta
    {
        public string Id { get; set; } = "";
        public bool Pinned { get; set; }
        public string? Color { get; set; }
        public DateTime Modified { get; set; }
        public bool Sticky { get; set; }
        public double? X { get; set; }
        public double? Y { get; set; }
        public double W { get; set; }
        public double H { get; set; }
        public bool Collapsed { get; set; }
    }
}
