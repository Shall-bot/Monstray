using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Monstray.Interop;
using Monstray.Timers;

namespace Monstray.Notes;

/// <summary>
/// Body of the tray's Notes tab.
/// Left: a search field and the list, grouped "Pinned" / "Notes" (newest first). Each row shows the title, when it was
/// edited and the next line; a colour dot only for non-default colours, a small mark for notes that are on the desktop.
/// Click selects, Ctrl+click / Shift+click select several. Dragging a row out of the tray turns it (or the whole
/// selection) into sticky notes under the pointer.
/// Right: the note as a title field + body (typing saves by itself) with pin / desktop / copy / ··· in the corner, or,
/// with several notes selected, "Put on desktop" and "Delete" for all of them.
/// <see cref="ToolBar"/> ("New note") goes into the tray header next to the close button.
/// </summary>
internal sealed class NotesView : Grid
{
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly Brush Faint = Pill.Frozen(0xFF71_717A);
    private static readonly Brush SubText = Pill.Frozen(0xFF8E_8E96);
    private static readonly Brush RowSelected = Pill.Frozen(0x14FF_FFFF);
    private static readonly Brush RowHover = Pill.Frozen(0x0AFF_FFFF);
    private static string? _lastSelectedId;   // the tray comes back to the note you were on

    private readonly NoteStore _store;
    private readonly Action<string> _toast;
    private readonly Action<Note> _addToFiles;

    // list
    private readonly TextBox _search;
    private readonly TextBlock _searchHint;
    private readonly StackPanel _list = new();
    private readonly ScrollViewer _listScroll;
    private readonly Border _listPane;
    private readonly Dictionary<string, RowParts> _rows = new();
    private List<Note> _visible = new();

    // single-note editor
    private readonly Grid _editorPane;
    private readonly TextBox _title;
    private readonly NoteBodyEditor _body;
    private readonly TextBlock _titleHint;
    private readonly TextBlock _meta;
    private readonly Button _pinBtn;
    private readonly Button _deskBtn;

    // several selected
    private readonly StackPanel _multiPane;
    private readonly TextBlock _multiText;

    private readonly FrameworkElement _emptyState;

    private readonly List<Note> _selection = new();
    private Note? _primary;
    private bool _syncing;
    private Point _downPt;
    private Note? _downNote;
    private bool _downWasInSelection;

    private sealed record RowParts(Border Back, Rectangle Bar, TextBlock Title, TextBlock Time, TextBlock Sub, Ellipse Dot, TextBlock Mark, TextBlock ListIcon, Grid Meter, Border MeterFill);

    public FrameworkElement ToolBar { get; }

    public NotesView(NoteStore store, Action<string> toast, Action<Note> addToFiles)
    {
        _store = store;
        _toast = toast;
        _addToFiles = addToFiles;
        var styles = Drawer.DrawerWindow.SharedStyles.Value;

        // ---- Header: New note -----------------------------------------------------------------------
        Button HeaderButton(string glyph, string text)
        {
            return new Button
            {
                Style = (Style)styles["PtTextButton"],
                FontSize = 12,
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                Margin = new Thickness(0, 0, 2, 0),
                Focusable = false,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                        new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
        }
        var newBtn = HeaderButton("", "New note");
        Tip(newBtn, "New note (Ctrl+N)");
        newBtn.Click += (_, _) => NewNote();
        var listBtn = HeaderButton("", "New list");
        Tip(listBtn, "New checklist (Ctrl+Shift+N)");
        listBtn.Click += (_, _) => NewList();
        ToolBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 4, 0), Children = { newBtn, listBtn } };

        // ---- Left: search + list ------------------------------------------------------------------------
        _search = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Pill.Text,
            CaretBrush = Pill.Blue,
            FontSize = 11.5,
            Padding = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FocusVisualStyle = null
        };
        _searchHint = new TextBlock { Foreground = Faint, FontSize = 11.5, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
        _search.TextChanged += (_, _) =>
        {
            _searchHint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Rebuild();
        };
        _search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _search.Text.Length > 0) { _search.Text = ""; e.Handled = true; }
            else if (e.Key is Key.Enter or Key.Down && _visible.Count > 0) { SelectOnly(_visible[0]); FocusBody(); e.Handled = true; }
        };
        var searchBox = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(7),
            Background = Pill.Frozen(0x0FFF_FFFF),
            Margin = new Thickness(2, 0, 2, 4),
            Padding = new Thickness(9, 0, 8, 0),
            Child = new DockPanel
            {
                Children =
                {
                    new TextBlock { Text = "", FontFamily = IconFont, FontSize = 11, Foreground = Faint, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) },
                    new Grid { Children = { _searchHint, _search } }
                }
            }
        };
        _listScroll = new ScrollViewer
        {
            Content = _list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        };
        var left = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(searchBox, Dock.Top);
        left.Children.Add(searchBox);
        left.Children.Add(_listScroll);
        _listPane = new Border
        {
            Width = 190,
            Padding = new Thickness(0, 0, 6, 0),
            BorderBrush = Pill.Frozen(0x12FF_FFFF),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = left
        };

        // ---- Right: one note --------------------------------------------------------------------------
        _title = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Pill.Text,
            CaretBrush = Pill.Blue,
            SelectionBrush = Pill.Blue,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(0),
            AcceptsReturn = false,
            FocusVisualStyle = null
        };
        _titleHint = Hint("Title", 16, FontWeights.SemiBold);
        _body = new NoteBodyEditor(12.5, Pill.Frozen(0xFFD4_D4D8), "Write something, or type [] for a checklist", new Thickness(0, 0, 4, 6));
        _title.TextChanged += (_, _) => { _titleHint.Visibility = _title.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Commit(); };
        _body.Changed += Commit;
        _title.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Down)
            {
                _body.FocusStart();
                e.Handled = true;
            }
        };
        // Backspace / ↑ at the very start goes back up into the title
        _body.TopReached += () => { _title.Focus(); _title.CaretIndex = _title.Text.Length; };
        _meta = new TextBlock { Foreground = Faint, FontSize = 11, Margin = new Thickness(0, 1, 0, 0) };

        _pinBtn = GhostButton("", "Pin");
        _pinBtn.Click += (_, _) =>
        {
            if (_primary == null) return;
            _primary.Pinned = !_primary.Pinned;
            _store.Touch(_primary, this);
            Rebuild();
            UpdateEditorChrome();
        };
        _deskBtn = GhostButton("", "Put on the desktop");
        _deskBtn.Click += (_, _) =>
        {
            if (_primary == null || _primary.IsBlank) return;
            if (StickyNotes.IsOpen(_primary)) StickyNotes.Dock(_primary);
            else StickyNotes.Show(_primary, null, dragNow: false);
            Rebuild();
            UpdateEditorChrome();
        };
        var copyBtn = GhostButton("", "Copy text");
        copyBtn.Click += (_, _) =>
        {
            if (_primary == null) return;
            try { Clipboard.SetText(_primary.Text); _toast("Note copied"); } catch { }
        };
        var moreBtn = GhostButton("", "More");
        moreBtn.Click += (_, _) => ShowMoreMenu(moreBtn);
        var checkBtn = GhostButton("", "Add a checklist item");
        checkBtn.Click += (_, _) => _body.AddItem();
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Children = { checkBtn, _pinBtn, _deskBtn, copyBtn, moreBtn } };

        var titleStack = new StackPanel { Children = { new Grid { Children = { _titleHint, _title } }, _meta } };
        var head = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(tools, 1);
        head.Children.Add(titleStack);
        head.Children.Add(tools);

        _editorPane = new Grid { Margin = new Thickness(14, 0, 2, 0) };
        _editorPane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _editorPane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_body, 1);
        _editorPane.Children.Add(head);
        _editorPane.Children.Add(_body);

        // ---- Right: several notes ---------------------------------------------------------------------
        _multiText = new TextBlock { Foreground = Pill.Text, FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        var deskAll = Pill.Chip("Put on desktop", true);
        deskAll.Click += (_, _) => PutSelectionOnDesktop();
        var deleteAll = Pill.Chip("Delete", false);
        deleteAll.Click += (_, _) => DeleteSelection();
        _multiPane = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Children =
            {
                _multiText,
                new TextBlock { Text = "Drag them out of the list to stick them all on the desktop", Foreground = Faint, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 10) },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Children = { deskAll, deleteAll } }
            }
        };

        // ---- Empty state --------------------------------------------------------------------------
        var startBtn = Pill.Chip("New note", true);
        startBtn.Margin = new Thickness(0, 10, 0, 0);
        startBtn.HorizontalAlignment = HorizontalAlignment.Center;
        startBtn.Click += (_, _) => NewNote();
        _emptyState = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "", FontFamily = IconFont, FontSize = 22, Foreground = Pill.Muted, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = "Start a note", Foreground = Pill.Text, FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) },
                new TextBlock { Text = "Kept until you delete it. Drag it out to stick it on the desktop.", Foreground = Pill.Muted, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) },
                startBtn
            }
        };

        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_editorPane, 1);
        Grid.SetColumn(_multiPane, 1);
        Grid.SetColumnSpan(_emptyState, 2);
        Children.Add(_listPane);
        Children.Add(_editorPane);
        Children.Add(_multiPane);
        Children.Add(_emptyState);

        _store.Changed += OnStoreChanged;
        Unloaded += (_, _) => _store.Changed -= OnStoreChanged;
        Loaded += (_, _) => { _store.Changed -= OnStoreChanged; _store.Changed += OnStoreChanged; };

        Rebuild();
        var first = _store.Find(_lastSelectedId ?? "") ?? _store.Notes.FirstOrDefault();
        if (first != null) SelectOnly(first); else ShowPanes();
    }

    // =====================================================================================
    // Public
    // =====================================================================================

    /// <summary>Puts the caret in the note (when the Notes tab is shown).</summary>
    public void FocusEditor()
    {
        if (_primary == null || _selection.Count > 1) return;
        if (_title.Text.Length == 0) FocusTitle(); else FocusBody();
    }

    public void NewNote()
    {
        if (_primary is { IsBlank: true } && !StickyNotes.IsOpen(_primary) && _selection.Count == 1)
        {
            FocusTitle();   // already on an empty one
            return;
        }
        if (_search.Text.Length > 0) _search.Text = "";
        var n = _store.Create();
        Rebuild();
        SelectOnly(n);
        FocusTitle();
    }

    /// <summary>A new checklist: type its title, Enter goes to the first item.</summary>
    public void NewList()
    {
        if (_search.Text.Length > 0) _search.Text = "";
        if (_primary is { IsBlank: true } && !StickyNotes.IsOpen(_primary) && _selection.Count == 1 && _primary.Progress.Total == 0)
        {
            _store.SetText(_primary, Note.Join(_title.Text, "- [ ] "), null);   // turn the empty note into a list
            LoadEditor();
            FocusTitle();
            return;
        }
        var n = _store.Create(Note.Join("", "- [ ] "));
        Rebuild();
        SelectOnly(n);
        FocusTitle();
    }

    /// <summary>The tray is closing / switching tab: an untouched new note isn't kept.</summary>
    public void DropBlankSelection()
    {
        if (_primary is { IsBlank: true } blank && !StickyNotes.IsOpen(blank))
        {
            _selection.Remove(blank);
            _primary = null;
            _store.Delete(blank);
        }
    }

    // =====================================================================================
    // Selection
    // =====================================================================================

    private void SelectOnly(Note n)
    {
        if (!ReferenceEquals(n, _primary)) DropBlankSelection();
        if (_store.Find(n.Id) == null) return;
        _selection.Clear();
        _selection.Add(n);
        _primary = n;
        _lastSelectedId = n.Id;
        LoadEditor();
        ShowPanes();
        UpdateRowVisuals();
    }

    private void ToggleInSelection(Note n)
    {
        if (_selection.Contains(n))
        {
            if (_selection.Count == 1) return;
            _selection.Remove(n);
            if (ReferenceEquals(_primary, n)) _primary = _selection[^1];
        }
        else
        {
            DropBlankSelection();
            _selection.Add(n);
            _primary = n;
        }
        _lastSelectedId = _primary?.Id;
        LoadEditor();
        ShowPanes();
        UpdateRowVisuals();
    }

    private void SelectRange(Note to)
    {
        int a = _primary != null ? _visible.IndexOf(_primary) : -1;
        int b = _visible.IndexOf(to);
        if (a < 0 || b < 0) { SelectOnly(to); return; }
        _selection.Clear();
        for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++) _selection.Add(_visible[i]);
        _primary = to;
        LoadEditor();
        ShowPanes();
        UpdateRowVisuals();
    }

    private void ShowPanes()
    {
        bool any = _store.Notes.Count > 0;
        _listPane.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        _emptyState.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        bool multi = _selection.Count > 1;
        _editorPane.Visibility = any && !multi && _primary != null ? Visibility.Visible : Visibility.Collapsed;
        _multiPane.Visibility = any && multi ? Visibility.Visible : Visibility.Collapsed;
        _multiText.Text = $"{_selection.Count} notes selected";
        _searchHint.Text = _store.Notes.Count == 1 ? "Search 1 note" : $"Search {_store.Notes.Count} notes";
    }

    // =====================================================================================
    // Editor
    // =====================================================================================

    private void LoadEditor()
    {
        _syncing = true;
        var (t, b) = Note.Split(_primary?.Text ?? "");
        _title.Text = t;
        _body.SetText(b);
        _syncing = false;
        _titleHint.Visibility = t.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateEditorChrome();
    }

    private void Commit()
    {
        if (_syncing || _primary == null) return;
        _store.SetText(_primary, Note.Join(_title.Text, _body.Text), this);
        UpdateRow(_primary);
        UpdateEditorChrome();
    }

    private void UpdateEditorChrome()
    {
        if (_primary == null) return;
        int w = _primary.Words;
        var (done, total) = _primary.Progress;
        string what = total > 0 ? (done == total ? "all done" : $"{done} of {total} done") : (w == 1 ? "1 word" : $"{w} words");
        _meta.Text = $"Edited {Relative(_primary.Modified, sentence: true)} · {what}";
        ((TextBlock)_pinBtn.Content).Text = _primary.Pinned ? "" : "";
        _pinBtn.Foreground = _primary.Pinned ? Pill.Blue : Pill.Frozen(0xFFA1_A1AA);
        SetTip(_pinBtn, _primary.Pinned ? "Unpin" : "Pin to the top");
        bool onDesk = StickyNotes.IsOpen(_primary);
        ((TextBlock)_deskBtn.Content).Text = onDesk ? "" : "";
        _deskBtn.Foreground = onDesk ? Pill.Blue : Pill.Frozen(0xFFA1_A1AA);
        SetTip(_deskBtn, onDesk ? "Take it off the desktop" : "Put on the desktop (or drag it out of the list)");
    }

    private void FocusTitle() => Dispatcher.BeginInvoke(() => { _title.Focus(); _title.CaretIndex = _title.Text.Length; }, System.Windows.Threading.DispatcherPriority.Input);

    private void FocusBody() => _body.FocusEnd();

    private void ShowMoreMenu(FrameworkElement anchor)
    {
        if (_primary == null) return;
        var n = _primary;
        var menu = Ui.MenuTheme.CreateMenu();
        menu.PlacementTarget = anchor;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.Items.Add(Ui.MenuTheme.Item("", "Add to Files as .txt", null, () => { if (!n.IsBlank) _addToFiles(n); }));
        var colour = Ui.MenuTheme.Item("", "Colour", Cap(n.Color));
        colour.StaysOpenOnClick = true;
        colour.Click += (_, _) =>
        {
            n.Color = NoteColors.Next(n.Color);
            _store.Touch(n, this);
            colour.InputGestureText = Cap(n.Color);
            UpdateRow(n);
        };
        menu.Items.Add(colour);
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.MenuTheme.Item("", "Delete", "Recycle Bin", DeleteSelection));
        menu.IsOpen = true;
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    // =====================================================================================
    // Actions on the selection
    // =====================================================================================

    private void PutSelectionOnDesktop()
    {
        foreach (var n in _selection.Where(n => !n.IsBlank).ToList())
        {
            StickyNotes.Show(n, null, dragNow: false, activate: false);
        }
        Rebuild();
        UpdateEditorChrome();
    }

    private void DeleteSelection()
    {
        var doomed = _selection.ToList();
        if (doomed.Count == 0) return;
        int at = _visible.IndexOf(doomed[0]);
        int withText = doomed.Count(n => !n.IsBlank);
        _selection.Clear();
        _primary = null;
        foreach (var n in doomed) _store.Delete(n);   // also closes their sticky windows
        Rebuild();
        if (_visible.Count > 0) SelectOnly(_visible[Math.Clamp(at, 0, _visible.Count - 1)]);
        else ShowPanes();
        if (withText > 0) _toast(withText == 1 ? "Note moved to the Recycle Bin" : $"{withText} notes moved to the Recycle Bin");
    }

    /// <summary>Dragged out of the list: the note(s) become sticky notes; the one you hold follows the pointer.</summary>
    private void PullOut(Note held)
    {
        var notes = (_selection.Contains(held) ? _selection.ToList() : new List<Note> { held })
            .Where(n => !n.IsBlank).ToList();
        if (notes.Count == 0) return;
        Mouse.Capture(null);
        NativeMethods.GetCursorPos(out var pt);
        var dpi = VisualTreeHelper.GetDpi(this);
        var p = new Point(pt.X / dpi.DpiScaleX, pt.Y / dpi.DpiScaleY);
        StickyNotes.PullOut(notes, notes.Contains(held) ? held : notes[0], p);
        if (IsLoaded)
        {
            Rebuild();
            UpdateEditorChrome();
        }
    }

    // =====================================================================================
    // List
    // =====================================================================================

    private void OnStoreChanged(Note? n, object? source)
    {
        if (ReferenceEquals(source, this)) return;
        if (n == null)
        {
            _selection.RemoveAll(x => _store.Find(x.Id) == null);
            if (_primary != null && _store.Find(_primary.Id) == null) _primary = _selection.LastOrDefault();
            Rebuild();
            if (_primary == null && _visible.Count > 0) SelectOnly(_visible[0]);
            else { LoadEditor(); ShowPanes(); }
            return;
        }
        UpdateRow(n);
        if (ReferenceEquals(n, _primary) && Note.Join(_title.Text, _body.Text) != n.Text)
        {
            // Edited on its sticky note: follow along, keep the caret where it was
            var (t, b) = Note.Split(n.Text);
            _syncing = true;
            int ct = _title.CaretIndex;
            _title.Text = t;
            _title.CaretIndex = Math.Min(ct, t.Length);
            _body.SetText(b);   // keeps the caret on its line
            _syncing = false;
        }
        if (ReferenceEquals(n, _primary)) UpdateEditorChrome();
    }

    private void Rebuild()
    {
        _list.Children.Clear();
        _rows.Clear();
        string q = _search.Text.Trim();
        var all = _store.Notes;
        _visible = q.Length == 0 ? all.ToList() : all.Where(n => n.Text.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        bool anyPinned = _visible.Any(n => n.Pinned);
        bool captionDone = false, pinnedCaption = false;
        foreach (var n in _visible)
        {
            if (anyPinned && n.Pinned && !pinnedCaption) { _list.Children.Add(Caption("Pinned")); pinnedCaption = true; }
            if (anyPinned && !n.Pinned && !captionDone) { _list.Children.Add(Caption("Notes")); captionDone = true; }
            _list.Children.Add(BuildRow(n));
        }
        if (_visible.Count == 0 && all.Count > 0)
        {
            _list.Children.Add(new TextBlock { Text = "No notes match", Foreground = Faint, FontSize = 11.5, Margin = new Thickness(12, 8, 0, 0) });
        }
        ShowPanes();
        UpdateRowVisuals();
    }

    private static TextBlock Caption(string text) =>
        new() { Text = text, Foreground = Faint, FontSize = 10.5, Margin = new Thickness(12, 6, 0, 3) };

    private FrameworkElement BuildRow(Note n)
    {
        var title = new TextBlock { Foreground = Pill.Text, FontSize = 12, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var time = new TextBlock { Foreground = Faint, FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        var mark = new TextBlock { Text = "", FontFamily = IconFont, FontSize = 9.5, Foreground = Faint, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
        var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        var sub = new TextBlock { Foreground = SubText, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var listIcon = new TextBlock { Text = "", FontFamily = IconFont, FontSize = 11, Foreground = Pill.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        var meterFill = new Border { CornerRadius = new CornerRadius(2), Background = Pill.Green, HorizontalAlignment = HorizontalAlignment.Left };
        var meter = new Grid
        {
            Width = 64,
            Height = 4,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new Border { CornerRadius = new CornerRadius(2), Background = Pill.Frozen(0x14FF_FFFF) }, meterFill }
        };
        var subRow = new DockPanel { Margin = new Thickness(0, 2, 0, 0), LastChildFill = true };
        DockPanel.SetDock(meter, Dock.Left);
        subRow.Children.Add(meter);
        subRow.Children.Add(sub);
        var top = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(dot, Dock.Left);
        DockPanel.SetDock(listIcon, Dock.Left);
        DockPanel.SetDock(time, Dock.Right);
        DockPanel.SetDock(mark, Dock.Right);
        top.Children.Add(dot);
        top.Children.Add(listIcon);
        top.Children.Add(time);
        top.Children.Add(mark);
        top.Children.Add(title);

        var bar = new Rectangle { Width = 2, RadiusX = 1, RadiusY = 1, Fill = Pill.Blue, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3, 9, 0, 9), Visibility = Visibility.Hidden };
        var back = new Border { CornerRadius = new CornerRadius(7), Background = Brushes.Transparent };
        var row = new Grid
        {
            Margin = new Thickness(0, 0, 0, 1),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Children = { back, bar, new StackPanel { Margin = new Thickness(12, 6, 10, 6), Children = { top, subRow } } }
        };
        Tip(row, "Click to open · Ctrl / Shift+click to pick several · drag out to stick on the desktop");
        row.MouseEnter += (_, _) => { if (!_selection.Contains(n)) back.Background = RowHover; };
        row.MouseLeave += (_, _) => { if (!_selection.Contains(n)) back.Background = Brushes.Transparent; };
        row.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _downPt = e.GetPosition(this);
            _downNote = n;
            var mods = Keyboard.Modifiers;
            _downWasInSelection = _selection.Contains(n) && _selection.Count > 1;
            if ((mods & ModifierKeys.Control) != 0) ToggleInSelection(n);
            else if ((mods & ModifierKeys.Shift) != 0) SelectRange(n);
            else if (!_downWasInSelection) SelectOnly(n);   // keep a multi-selection so it can be dragged out
            e.Handled = true;
        };
        row.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (ReferenceEquals(_downNote, n) && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (_downWasInSelection) SelectOnly(n);
                FocusEditor();
            }
            _downNote = null;
        };
        row.PreviewMouseMove += (_, e) =>
        {
            if (_downNote == null || !ReferenceEquals(_downNote, n) || e.LeftButton != MouseButtonState.Pressed) return;
            if ((e.GetPosition(this) - _downPt).Length < 12) return;
            _downNote = null;
            PullOut(n);
        };
        _rows[n.Id] = new RowParts(back, bar, title, time, sub, dot, mark, listIcon, meter, meterFill);
        UpdateRow(n);
        return row;
    }

    private void UpdateRow(Note n)
    {
        if (!_rows.TryGetValue(n.Id, out var r)) return;
        r.Title.Text = NoteBodyEditor.IsItem(n.Title) ? NoteBodyEditor.Plain(n.Title) : n.Title;
        r.Time.Text = Relative(n.Modified, sentence: false);
        var (done, total) = n.Progress;
        bool list = total > 0;
        r.ListIcon.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        r.Meter.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        if (list)
        {
            r.MeterFill.Width = 64.0 * done / total;
            r.Sub.Text = done == total ? "all done" : $"{done} of {total}";
            r.Sub.Foreground = SubText;
        }
        else
        {
            r.Sub.Text = n.Snippet.Length > 0 ? n.Snippet : "No more text";
            r.Sub.Foreground = n.Snippet.Length > 0 ? SubText : Faint;
        }
        r.Dot.Fill = NoteColors.Of(n.Color);
        r.Dot.Visibility = n.Color == "blue" ? Visibility.Collapsed : Visibility.Visible;
        r.Mark.Visibility = StickyNotes.IsOpen(n) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateRowVisuals()
    {
        foreach (var (id, r) in _rows)
        {
            bool on = _selection.Any(s => s.Id == id);
            r.Back.Background = on ? RowSelected : Brushes.Transparent;
            r.Bar.Visibility = on && _primary?.Id == id ? Visibility.Visible : Visibility.Hidden;
        }
    }

    // =====================================================================================
    // Helpers
    // =====================================================================================

    private static string Relative(DateTime t, bool sentence)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (t.Date == DateTime.Today) return sentence ? "at " + t.ToString("HH:mm") : t.ToString("HH:mm");
        if (t.Date == DateTime.Today.AddDays(-1)) return "yesterday";
        if (d.TotalDays < 7) return sentence ? "on " + t.ToString("dddd") : t.ToString("ddd");
        return (sentence ? "on " : "") + t.ToString(t.Year == DateTime.Now.Year ? "d MMM" : "d MMM yyyy");
    }

    private static TextBlock Hint(string text, double size, FontWeight weight) => new()
    {
        Text = text,
        Foreground = Pill.Frozen(0xFF5A_5A62),
        FontSize = size,
        FontWeight = weight,
        IsHitTestVisible = false
    };

    private static Button GhostButton(string glyph, string tip)
    {
        var b = Pill.Make(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 13 }, 26, 7, new Thickness(0), 13);
        b.Width = 26;
        b.Focusable = false;
        b.Foreground = Pill.Frozen(0xFFA1_A1AA);
        Tip(b, tip);
        return b;
    }

    private static void Tip(FrameworkElement fe, string text)
    {
        fe.ToolTip = new ToolTip { Content = text };
        ToolTipService.SetInitialShowDelay(fe, 450);
        System.Windows.Automation.AutomationProperties.SetName(fe, text);
    }

    private static void SetTip(FrameworkElement fe, string text)
    {
        if (fe.ToolTip is ToolTip t) t.Content = text;
        System.Windows.Automation.AutomationProperties.SetName(fe, text);
    }
}
