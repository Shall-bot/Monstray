using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Monstray.Timers;

namespace Monstray.Notes;

/// <summary>
/// The text of a note below its title: free text and checklist items, mixed in any order.
/// Stored as plain text, so the .txt stays readable anywhere: an item is a line "- [ ] task" or "- [x] task".
///
/// Editing: free text is a normal multi-line box. Typing "[] " (or "- [ ] ") at the start of a line turns it into an
/// item. In an item: Enter adds the next item (Enter on an empty item ends the list), Backspace at the start joins it
/// to the item above (or turns it back into text), ↑ / ↓ move between lines. The round box ticks it off.
/// </summary>
internal sealed class NoteBodyEditor : Grid
{
    private static readonly Regex ItemRx = new(@"^\s*[-*]\s\[( |x|X)\]\s?(.*)$", RegexOptions.Compiled);
    private static readonly Regex ShortcutRx = new(@"^\s*\[\s?\]\s(.*)$", RegexOptions.Compiled);   // "[] task" / "[ ] task"
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly Brush DoneInk = Pill.Frozen(0xFF71_717A);
    private static readonly Brush RingBrush = Pill.Frozen(0xFF6B_6B74);

    private abstract class Block { public TextBox Box = null!; }
    private sealed class TextBlk : Block { }
    private sealed class ItemBlk : Block { public bool Done; public Border Ring = null!; public TextBlock Tick = null!; public FrameworkElement Row = null!; }

    private readonly List<Block> _blocks = new();
    private readonly StackPanel _stack = new();
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _hint;
    private readonly FrameworkElement _addRow;
    private readonly double _fontSize;
    private Brush _ink;
    private bool _syncing;

    /// <summary>The text changed (typing, ticking, adding or removing an item).</summary>
    public event Action? Changed;

    /// <summary>↑ or Backspace at the very start: the owner moves the caret into the title.</summary>
    public event Action? TopReached;

    public NoteBodyEditor(double fontSize, Brush ink, string placeholder, Thickness padding)
    {
        _fontSize = fontSize;
        _ink = ink;
        _hint = new TextBlock { Text = placeholder, Foreground = Pill.Frozen(0x66FF_FFFF), FontSize = fontSize, IsHitTestVisible = false, Margin = new Thickness(padding.Left, padding.Top, 0, 0) };

        var addText = new TextBlock { Text = "Add an item", FontSize = fontSize, Foreground = DoneInk, VerticalAlignment = VerticalAlignment.Center };
        var addPlus = new TextBlock { Text = "", FontFamily = IconFont, FontSize = fontSize - 2, Foreground = DoneInk, Width = 24, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(2, 0, 0, 0) };
        _addRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2), Cursor = Cursors.IBeam, Background = Brushes.Transparent, Children = { addPlus, addText } };
        _addRow.MouseLeftButtonDown += (_, e) => { AddItem(); e.Handled = true; };

        _stack.Margin = padding;
        _scroll = new ScrollViewer
        {
            Content = new StackPanel { Children = { _stack } },
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        };
        // A click on the empty space below the text puts the caret at the end
        _scroll.Background = Brushes.Transparent;
        _scroll.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource == _scroll || e.OriginalSource is StackPanel) { FocusEnd(); e.Handled = true; } };
        Children.Add(_hint);
        Children.Add(_scroll);
        SetText("");
    }

    // =====================================================================================
    // Text <-> blocks
    // =====================================================================================

    public string Text => string.Join("\r\n", _blocks.SelectMany(LinesOf));

    private static IEnumerable<string> LinesOf(Block b) => b is ItemBlk it
        ? new[] { (it.Done ? "- [x] " : "- [ ] ") + it.Box.Text }
        : b.Box.Text.Replace("\r\n", "\n").Split('\n');

    public static bool IsItem(string line) => ItemRx.IsMatch(line);

    /// <summary>Done / total checklist items in a note's text (0 / 0 when it has none).</summary>
    public static (int Done, int Total) Progress(string text)
    {
        int done = 0, total = 0;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var m = ItemRx.Match(line);
            if (!m.Success) continue;
            total++;
            if (m.Groups[1].Value != " ") done++;
        }
        return (done, total);
    }

    /// <summary>Text without the "- [ ] " markers (blank check, word count).</summary>
    public static string Plain(string text) =>
        string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(l => { var m = ItemRx.Match(l); return m.Success ? m.Groups[2].Value : l; }));

    /// <summary>Shows <paramref name="body"/>; the caret stays on the same line and column if it was in here.</summary>
    public void SetText(string body)
    {
        if (_blocks.Count > 0 && Text == body) return;
        var pos = FocusPosition();
        Build(body);
        if (pos is var (line, col)) FocusLine(line, col);
    }

    public void SetInk(Brush ink)
    {
        _ink = ink;
        foreach (var b in _blocks) StyleBox(b);
    }

    private void Build(string body)
    {
        _syncing = true;
        _blocks.Clear();
        _stack.Children.Clear();
        var pending = new List<string>();
        void FlushText()
        {
            if (pending.Count == 0) return;
            AddBlock(NewText(string.Join("\r\n", pending)), -1);
            pending.Clear();
        }
        foreach (var line in body.Replace("\r\n", "\n").Split('\n'))
        {
            var m = ItemRx.Match(line);
            if (m.Success)
            {
                FlushText();
                AddBlock(NewItem(m.Groups[2].Value, m.Groups[1].Value != " "), -1);
            }
            else pending.Add(line);
        }
        FlushText();
        if (_blocks.Count == 0) AddBlock(NewText(""), -1);
        _syncing = false;
        Refresh();
    }

    private void AddBlock(Block b, int index)
    {
        if (index < 0 || index > _blocks.Count) index = _blocks.Count;
        _blocks.Insert(index, b);
        _stack.Children.Insert(index, b is ItemBlk it ? it.Row : b.Box);
    }

    private void RemoveBlock(Block b)
    {
        int i = _blocks.IndexOf(b);
        if (i < 0) return;
        _blocks.RemoveAt(i);
        _stack.Children.RemoveAt(i);
    }

    /// <summary>Hint when empty; "Add an item" under the last item of a list.</summary>
    private void Refresh()
    {
        _hint.Visibility = _blocks.Count == 1 && _blocks[0] is TextBlk && _blocks[0].Box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _stack.Children.Remove(_addRow);
        int lastItem = _blocks.FindLastIndex(b => b is ItemBlk);
        if (lastItem >= 0) _stack.Children.Insert(lastItem + 1, _addRow);
    }

    private void Raise()
    {
        if (_syncing) return;
        Refresh();
        Changed?.Invoke();
    }

    // =====================================================================================
    // Blocks
    // =====================================================================================

    private TextBox NewBox(bool multiLine)
    {
        var box = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            FontSize = _fontSize,
            CaretBrush = Pill.Blue,
            SelectionBrush = Pill.Blue,
            AcceptsReturn = multiLine,
            AcceptsTab = false,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null
        };
        // Keep the caret visible inside the outer scroll area
        box.SelectionChanged += (_, _) =>
        {
            if (!box.IsKeyboardFocused) return;
            try
            {
                var r = box.GetRectFromCharacterIndex(box.CaretIndex);
                if (!r.IsEmpty) box.BringIntoView(new Rect(r.X, r.Y - 4, 1, r.Height + 8));
            }
            catch { }
        };
        return box;
    }

    private TextBlk NewText(string text)
    {
        var b = new TextBlk { Box = NewBox(multiLine: true) };
        b.Box.Text = text;
        StyleBox(b);
        b.Box.TextChanged += (_, _) => { if (!_syncing) OnTextBlockChanged(b); };
        b.Box.PreviewKeyDown += (_, e) => OnTextKey(b, e);
        return b;
    }

    private ItemBlk NewItem(string text, bool done)
    {
        var b = new ItemBlk { Box = NewBox(multiLine: false), Done = done };
        b.Box.Text = text;
        b.Tick = new TextBlock { Text = "", FontFamily = IconFont, FontSize = 9, FontWeight = FontWeights.Bold, Foreground = Pill.Frozen(0xFF0C_2A14), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        b.Ring = new Border { Width = 15, Height = 15, CornerRadius = new CornerRadius(7.5), BorderThickness = new Thickness(1.5), Child = b.Tick };
        var hit = new Border { Width = 24, Background = Brushes.Transparent, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(0, Math.Max(0, (_fontSize * 1.33 - 15) / 2), 0, 0), Child = b.Ring };
        hit.ToolTip = new ToolTip { Content = "Tick off" };
        ToolTipService.SetInitialShowDelay(hit, 600);
        hit.MouseLeftButtonDown += (_, e) =>
        {
            b.Done = !b.Done;
            StyleBox(b);
            Raise();
            e.Handled = true;
        };
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(b.Box, 1);
        row.Children.Add(hit);
        row.Children.Add(b.Box);
        b.Row = row;
        StyleBox(b);
        b.Box.TextChanged += (_, _) => Raise();
        b.Box.PreviewKeyDown += (_, e) => OnItemKey(b, e);
        return b;
    }

    private void StyleBox(Block b)
    {
        if (b is ItemBlk it)
        {
            it.Box.Foreground = it.Done ? DoneInk : _ink;
            it.Box.TextDecorations = it.Done ? TextDecorations.Strikethrough : null;
            it.Ring.Background = it.Done ? Pill.Green : Brushes.Transparent;
            it.Ring.BorderBrush = it.Done ? Pill.Green : RingBrush;
            it.Tick.Visibility = it.Done ? Visibility.Visible : Visibility.Hidden;
        }
        else
        {
            b.Box.Foreground = _ink;
        }
    }

    // =====================================================================================
    // Typing
    // =====================================================================================

    /// <summary>"[] task" / "- [ ] task" typed at the start of a line becomes an item.</summary>
    private void OnTextBlockChanged(TextBlk b)
    {
        var lines = b.Box.Text.Replace("\r\n", "\n").Split('\n');
        int convert = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            var s = ShortcutRx.Match(lines[i]);
            if (s.Success) { lines[i] = "- [ ] " + s.Groups[1].Value; convert = i; break; }
            if (ItemRx.IsMatch(lines[i])) { convert = i; break; }
        }
        if (convert < 0) { Raise(); return; }

        // Rebuild with the new item and put the caret at the end of it
        int firstLine = LineOfBlock(b);
        _syncing = true;
        b.Box.Text = string.Join("\r\n", lines);
        _syncing = false;
        string all = Text;
        Build(all);
        Changed?.Invoke();
        FocusLine(firstLine + convert, int.MaxValue);
    }

    private void OnTextKey(TextBlk b, KeyEventArgs e)
    {
        var box = b.Box;
        int i = _blocks.IndexOf(b);
        if (e.Key == Key.Up && box.GetLineIndexFromCharacterIndex(box.CaretIndex) <= 0)
        {
            if (i > 0) { FocusBlock(_blocks[i - 1], atEnd: true); e.Handled = true; }
            else { TopReached?.Invoke(); e.Handled = TopReached != null; }
        }
        else if (e.Key == Key.Down && box.GetLineIndexFromCharacterIndex(box.CaretIndex) >= box.LineCount - 1 && i < _blocks.Count - 1)
        {
            FocusBlock(_blocks[i + 1], atEnd: false);
            e.Handled = true;
        }
        else if (e.Key == Key.Back && box.CaretIndex == 0 && box.SelectionLength == 0)
        {
            if (i == 0) { TopReached?.Invoke(); e.Handled = TopReached != null; }
            else if (box.Text.Length == 0) { RemoveBlock(b); FocusBlock(_blocks[i - 1], atEnd: true); Raise(); e.Handled = true; }
            else { FocusBlock(_blocks[i - 1], atEnd: true); e.Handled = true; }
        }
    }

    private void OnItemKey(ItemBlk b, KeyEventArgs e)
    {
        var box = b.Box;
        int i = _blocks.IndexOf(b);
        switch (e.Key)
        {
            case Key.Enter when Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift:
            {
                if (box.Text.Length == 0)
                {
                    // Enter on an empty item ends the list: it becomes a text line
                    var t = NewText("");
                    RemoveBlock(b);
                    AddBlock(t, i);
                    Raise();
                    FocusBlock(t, atEnd: false);
                }
                else
                {
                    int caret = box.CaretIndex;
                    string rest = box.Text[caret..];
                    _syncing = true;
                    box.Text = box.Text[..caret];
                    _syncing = false;
                    var next = NewItem(rest, false);
                    AddBlock(next, i + 1);
                    Raise();
                    FocusBlock(next, atEnd: false);
                }
                e.Handled = true;
                break;
            }
            case Key.Back when box.CaretIndex == 0 && box.SelectionLength == 0:
            {
                if (i > 0 && _blocks[i - 1] is ItemBlk prev)
                {
                    int join = prev.Box.Text.Length;
                    _syncing = true;
                    prev.Box.Text += box.Text;
                    _syncing = false;
                    RemoveBlock(b);
                    Raise();
                    prev.Box.Focus();
                    prev.Box.CaretIndex = join;
                }
                else
                {
                    // First item (or after text): back to a plain line
                    var t = NewText(box.Text);
                    RemoveBlock(b);
                    AddBlock(t, i);
                    Raise();
                    FocusBlock(t, atEnd: false);
                }
                e.Handled = true;
                break;
            }
            case Key.Delete when box.CaretIndex == box.Text.Length && box.SelectionLength == 0 && i < _blocks.Count - 1 && _blocks[i + 1] is ItemBlk nextItem:
            {
                int at = box.Text.Length;
                _syncing = true;
                box.Text += nextItem.Box.Text;
                _syncing = false;
                RemoveBlock(nextItem);
                Raise();
                box.CaretIndex = at;
                e.Handled = true;
                break;
            }
            case Key.Up when box.GetLineIndexFromCharacterIndex(box.CaretIndex) <= 0:
                if (i > 0) FocusBlock(_blocks[i - 1], atEnd: true); else TopReached?.Invoke();
                e.Handled = true;
                break;
            case Key.Down when box.GetLineIndexFromCharacterIndex(box.CaretIndex) >= box.LineCount - 1:
                if (i < _blocks.Count - 1) { FocusBlock(_blocks[i + 1], atEnd: false); e.Handled = true; }
                break;
        }
    }

    // =====================================================================================
    // Focus
    // =====================================================================================

    /// <summary>Adds an empty item after the last item (or at the end) and puts the caret in it.</summary>
    public void AddItem()
    {
        int lastItem = _blocks.FindLastIndex(b => b is ItemBlk);
        int at = lastItem >= 0 ? lastItem + 1 : _blocks.Count;
        // An empty text block at the end is replaced instead of leaving a blank line above the list
        if (lastItem < 0 && _blocks.Count > 0 && _blocks[^1] is TextBlk tail && tail.Box.Text.Length == 0)
        {
            RemoveBlock(tail);
            at = _blocks.Count;
        }
        var item = NewItem("", false);
        AddBlock(item, at);
        Raise();
        FocusBlock(item, atEnd: true);
    }

    public void FocusStart() => FocusBlock(_blocks[0], atEnd: false);

    public void FocusEnd() => FocusBlock(_blocks[^1], atEnd: true);

    public bool HasFocus => _blocks.Any(b => b.Box.IsKeyboardFocused);

    private void FocusBlock(Block b, bool atEnd)
    {
        Dispatcher.BeginInvoke(() =>
        {
            b.Box.Focus();
            b.Box.CaretIndex = atEnd ? b.Box.Text.Length : 0;
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private int LineOfBlock(Block target)
    {
        int line = 0;
        foreach (var b in _blocks)
        {
            if (ReferenceEquals(b, target)) return line;
            line += LinesOf(b).Count();
        }
        return line;
    }

    /// <summary>(line, column) of the caret in the whole text, or null when the caret is elsewhere.</summary>
    private (int Line, int Col)? FocusPosition()
    {
        int line = 0;
        foreach (var b in _blocks)
        {
            if (b.Box.IsKeyboardFocused)
            {
                if (b is ItemBlk) return (line, b.Box.CaretIndex);
                string before = b.Box.Text[..Math.Min(b.Box.CaretIndex, b.Box.Text.Length)].Replace("\r\n", "\n");
                int nl = before.LastIndexOf('\n');
                return (line + before.Count(c => c == '\n'), nl < 0 ? before.Length : before.Length - nl - 1);
            }
            line += LinesOf(b).Count();
        }
        return null;
    }

    private void FocusLine(int line, int col)
    {
        int start = 0;
        foreach (var b in _blocks)
        {
            int n = LinesOf(b).Count();
            if (line < start + n)
            {
                int caret;
                if (b is ItemBlk) caret = Math.Min(col, b.Box.Text.Length);
                else
                {
                    var lines = b.Box.Text.Replace("\r\n", "\n").Split('\n');
                    int idx = line - start, offset = 0;
                    for (int k = 0; k < idx; k++) offset += lines[k].Length + (b.Box.Text.Contains("\r\n") ? 2 : 1);
                    caret = offset + Math.Min(col, lines[idx].Length);
                }
                var box = b.Box;
                Dispatcher.BeginInvoke(() => { box.Focus(); box.CaretIndex = Math.Min(caret, box.Text.Length); }, System.Windows.Threading.DispatcherPriority.Input);
                return;
            }
            start += n;
        }
        FocusEnd();
    }
}
