using System.Windows;
using System.Windows.Controls;

namespace FocusApp;

/// The "New view" row, named and drawn the same in every menu (controls review, batch E): the view menu, the tab menu's
/// Move to view, the tray. The pill's list and the drop strips use the same text and the same Add glyph (E710).
static class NewViewItem
{
    public const string Text = "New view";

    /// A menu row "New view" with the Add glyph. The caller adds the click.
    public static MenuItem Make()
    {
        var glyph = new TextBlock
        {
            Text = ((char)0xE710).ToString(), FontSize = 12, FontFamily = (System.Windows.Media.FontFamily)Application.Current.FindResource("Glyphs"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        return new MenuItem { Header = Text, Icon = glyph };
    }
}
