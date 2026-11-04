using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PokeTray.Ui;

/// <summary>Builds dark-glass context menus that match the tray (see MenuTheme.xaml).</summary>
internal static class MenuTheme
{
    private static ResourceDictionary? _dict;

    public static ResourceDictionary Resources => _dict ??= new ResourceDictionary
    {
        Source = new Uri("pack://application:,,,/PokeTray;component/Ui/MenuTheme.xaml", UriKind.Absolute)
    };

    public const string GlyphTray = "";
    public const string GlyphPause = "";
    public const string GlyphPlay = "";
    public const string GlyphPosition = "";
    public const string GlyphPower = "";
    public const string GlyphExit = "";
    public const string GlyphClear = "";

    public static ContextMenu CreateMenu()
    {
        var menu = new ContextMenu();
        menu.Resources.MergedDictionaries.Add(Resources);
        menu.Style = (Style)Resources["PtContextMenu"];
        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
        return menu;
    }

    public static MenuItem Item(string glyph, string header, string? trailing = null, Action? onClick = null)
    {
        var item = new MenuItem
        {
            Header = header,
            Icon = new TextBlock { Text = glyph },
            InputGestureText = trailing ?? string.Empty
        };
        System.Windows.Automation.AutomationProperties.SetName(item, header);
        if (onClick != null) item.Click += (_, _) => onClick();
        return item;
    }

    public static MenuItem Toggle(string glyph, string header, bool isChecked, Action<bool> onChanged)
    {
        var item = new MenuItem
        {
            Header = header,
            Icon = new TextBlock { Text = glyph },
            IsCheckable = true,
            IsChecked = isChecked,
            StaysOpenOnClick = true
        };
        System.Windows.Automation.AutomationProperties.SetName(item, header);
        item.Click += (_, _) => onChanged(item.IsChecked);
        return item;
    }
}
