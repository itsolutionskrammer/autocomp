using System.IO;
using System.Windows;
using System.Windows.Input;
using AutoComp.Server;
using Microsoft.AspNetCore.SignalR.Client;

namespace AutoComp.Client;

/// <summary>Datei-/Ordnerauswahl auf dem Server (ersetzt OpenFileDialog/OpenFolderDialog – die sähen nur den Client-PC).</summary>
public partial class RemoteBrowser
{
    public enum Mode { Folder, Files, File }

    readonly ServerConnection _con;
    readonly Mode _mode;
    readonly string? _fileName;
    string _current = "";

    /// <summary>Gewählte Server-Pfade.</summary>
    public List<string> Result { get; } = [];

    /// <param name="fileName">Bei <see cref="Mode.File"/>: nur Dateien mit genau diesem Namen (z.B. ffmpeg.exe).</param>
    RemoteBrowser(ServerConnection con, Mode mode, string title, string? start, string? fileName)
    {
        InitializeComponent();
        _con = con;
        _mode = mode;
        _fileName = fileName;
        Title = TitleBarControl.Title = title;
        OkButton.Content = mode == Mode.Folder ? "Diesen Ordner wählen" : "Auswählen";
        List.SelectionMode = mode == Mode.Files ? System.Windows.Controls.SelectionMode.Extended : System.Windows.Controls.SelectionMode.Single;
        Hint.Text = mode == Mode.Files ? "Mehrfachauswahl mit Strg/Umschalt – auch Ordner (werden komplett eingereiht)." : "";
        Loaded += async (_, _) => await Open(start ?? "");
    }

    public static List<string>? Show(Window owner, ServerConnection con, Mode mode, string title, string? start = null, string? fileName = null)
    {
        var dlg = new RemoteBrowser(con, mode, title, start, fileName) { Owner = owner };
        return dlg.ShowDialog() == true ? dlg.Result : null;
    }

    async Task Open(string path)
    {
        try
        {
            var entries = await _con.Hub.InvokeAsync<List<DirEntry>>(nameof(AutoCompHub.ListDir), path);
            if (_mode == Mode.Folder) entries = entries.Where(e => e.IsDir).ToList();
            if (_mode == Mode.File) entries = entries.Where(e => e.IsDir || e.Name.Equals(_fileName, StringComparison.OrdinalIgnoreCase)).ToList();
            _current = path;
            PathBox.Text = path;
            List.ItemsSource = entries;
            if (_mode != Mode.Files) Hint.Text = path.Length == 0 ? @"Laufwerke des Servers. Netzlaufwerke als UNC-Pfad eingeben (\\server\freigabe)." : "";
        }
        catch (Exception ex)
        {
            if (List.ItemsSource is null && path.Length > 0) await Open(""); // Startordner gibt es nicht (mehr): Laufwerke zeigen
            Hint.Text = ServerConnection.Clean(ex);
        }
    }

    void OnGo(object sender, RoutedEventArgs e) => _ = Open(PathBox.Text.Trim());

    void OnPathKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = Open(PathBox.Text.Trim());
    }

    void OnUp(object sender, RoutedEventArgs e)
    {
        if (_current.Length == 0) return;
        _ = Open(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_current)) ?? ""); // Laufwerk/Freigabe → Laufwerksliste
    }

    void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (List.SelectedItem is not DirEntry d) return;
        if (d.IsDir) _ = Open(d.Path);
        else OnOk(sender, e);
    }

    void OnSelection(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_mode != Mode.Files && List.SelectedItem is DirEntry { IsDir: false } d) Hint.Text = d.Path;
    }

    void OnOk(object sender, RoutedEventArgs e)
    {
        var selected = List.SelectedItems.OfType<DirEntry>().ToList();
        switch (_mode)
        {
            case Mode.Folder:
                var folder = selected.FirstOrDefault()?.Path ?? _current;
                if (folder.Length == 0) return;
                Result.Add(folder);
                break;
            case Mode.File:
                if (selected.FirstOrDefault() is not { IsDir: false } f) return;
                Result.Add(f.Path);
                break;
            default:
                if (selected.Count == 0) return;
                Result.AddRange(selected.Select(s => s.Path));
                break;
        }
        DialogResult = true;
    }
}
