using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace AutoComp.Mac;

/// <summary>Meldung bzw. Ja/Nein-Frage – Avalonia hat keine MessageBox.</summary>
static class Dialog
{
    public static Task Show(Window owner, string text, string title = "AutoComp") => Ask(owner, text, title, yesNo: false);

    /// <returns>true = Ja/OK.</returns>
    public static async Task<bool> Ask(Window owner, string text, string title = "AutoComp", bool yesNo = true)
    {
        var ok = new Button { Content = yesNo ? "Ja" : "OK", IsDefault = true, Classes = { "accent" }, Margin = new Thickness(0, 0, 8, 0) };
        var no = new Button { Content = "Nein", IsCancel = true, IsVisible = yesNo };
        var win = new Window
        {
            Title = title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    new SelectableTextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { ok, no } },
                },
            },
        };
        ok.Click += (_, _) => win.Close(true);
        no.Click += (_, _) => win.Close(false);
        return await win.ShowDialog<bool>(owner);
    }
}
