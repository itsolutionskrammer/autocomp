using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AutoComp.Client;
using Microsoft.AspNetCore.SignalR.Client;

namespace AutoComp.Mac;

/// <summary>Datei-/Ordnerauswahl auf dem Server – die Pfade des Macs sieht der Server nicht.</summary>
public partial class RemoteBrowser : Window
{
    public enum Mode { Folder, Files, File }

    /// <summary>Anzeige-Hülle um <see cref="DirEntry"/>.</summary>
    public record Item(DirEntry Entry)
    {
        public string Icon => Entry.IsDir ? "📁" : "🎞";
        public string Name => Entry.Name;
        public string SizeText => Entry.Size >= 0 ? Stats.Size(Entry.Size) : "";
    }

    readonly ServerConnection _con = null!;
    readonly Mode _mode;
    readonly string? _fileName, _start;
    string _current = "";
    bool _loaded;

    public RemoteBrowser() => InitializeComponent(); // für den XAML-Designer

    RemoteBrowser(ServerConnection con, Mode mode, string title, string? start, string? fileName)
    {
        InitializeComponent();
        _con = con;
        _mode = mode;
        _fileName = fileName;
        _start = start;
        Title = title;
        OkButton.Content = mode == Mode.Folder ? "Diesen Ordner wählen" : "Auswählen";
        List.SelectionMode = mode == Mode.Files ? SelectionMode.Multiple : SelectionMode.Single;
        Hint.Text = mode == Mode.Files ? "Mehrere Einträge anklicken – auch Ordner (werden komplett eingereiht)." : "";
        Opened += async (_, _) => await Open(_start ?? "");
    }

    /// <returns>Gewählte Server-Pfade oder null bei Abbruch.</returns>
    public static Task<List<string>?> Show(Window owner, ServerConnection con, Mode mode, string title, string? start = null, string? fileName = null) =>
        new RemoteBrowser(con, mode, title, start, fileName).ShowDialog<List<string>?>(owner);

    async Task Open(string path)
    {
        try
        {
            var entries = await _con.Hub.InvokeAsync<List<DirEntry>>("ListDir", path);
            if (_mode == Mode.Folder) entries = entries.Where(e => e.IsDir).ToList();
            if (_mode == Mode.File) entries = entries.Where(e => e.IsDir || e.Name.Equals(_fileName, StringComparison.OrdinalIgnoreCase)).ToList();
            _current = path;
            _loaded = true;
            PathBox.Text = path;
            List.ItemsSource = entries.Select(e => new Item(e)).ToList();
            if (_mode != Mode.Files) Hint.Text = path.Length == 0 ? @"Laufwerke des Servers. Netzlaufwerke als UNC-Pfad eingeben (\\server\freigabe)." : "";
        }
        catch (Exception ex)
        {
            if (!_loaded && path.Length > 0) await Open(""); // Startordner gibt es nicht (mehr): Laufwerke zeigen
            Hint.Text = ServerConnection.Clean(ex);
        }
    }

    void OnGo(object? sender, RoutedEventArgs e) => _ = Open(PathBox.Text?.Trim() ?? "");

    void OnPathKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = Open(PathBox.Text?.Trim() ?? "");
    }

    /// <summary>Server-Pfade sind Windows-Pfade – auf dem Mac versteht Path.GetDirectoryName keine Backslashes.</summary>
    void OnUp(object? sender, RoutedEventArgs e)
    {
        if (_current.Length == 0) return;
        var p = _current.TrimEnd('\\');
        var i = p.LastIndexOf('\\');
        var parent = i < 0 || p.StartsWith(@"\\") && p.Count(c => c == '\\') <= 3 ? "" : p[..i]; // Laufwerk/Freigabe → Laufwerksliste
        _ = Open(parent.Length == 2 && parent[1] == ':' ? parent + "\\" : parent);
    }

    void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (List.SelectedItem is not Item { Entry: var d }) return;
        if (d.IsDir) _ = Open(d.Path);
        else OnOk(sender, e);
    }

    void OnSelection(object? sender, SelectionChangedEventArgs e)
    {
        if (_mode != Mode.Files && List.SelectedItem is Item { Entry.IsDir: false } d) Hint.Text = d.Entry.Path;
    }

    void OnOk(object? sender, RoutedEventArgs e)
    {
        var selected = List.SelectedItems?.OfType<Item>().Select(i => i.Entry).ToList() ?? [];
        List<string> result;
        switch (_mode)
        {
            case Mode.Folder:
                var folder = selected.FirstOrDefault()?.Path ?? _current;
                if (folder.Length == 0) return;
                result = [folder];
                break;
            case Mode.File:
                if (selected.FirstOrDefault() is not { IsDir: false } f) return;
                result = [f.Path];
                break;
            default:
                if (selected.Count == 0) return;
                result = selected.Select(s => s.Path).ToList();
                break;
        }
        Close(result);
    }

    void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
