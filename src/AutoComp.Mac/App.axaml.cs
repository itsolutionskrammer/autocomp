using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using AutoComp.Client;

namespace AutoComp.Mac;

/// <summary>Ablauf: ohne gültige Anmeldung erst <see cref="ConnectWindow"/>, dann <see cref="MainWindow"/>. Abmelden führt zurück.</summary>
public class App : Application
{
    IClassicDesktopStyleApplicationLifetime _desktop = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return; // XAML-Designer
        _desktop = desktop;
        var config = ClientConfig.Load();
        ApplyTheme(config.Theme);
        _ = Start(config, relogin: false);
    }

    /// <summary>Anmelden (falls nötig), Hauptfenster; „Abmelden“/„Neu anmelden“ führt zurück zur Anmeldung, Schließen beendet die App.</summary>
    async Task Start(ClientConfig config, bool relogin)
    {
        while (true)
        {
            if (relogin || config.Token is null)
            {
                var connect = new ConnectWindow(config, relogin);
                await ShowUntilClosed(connect);
                if (!connect.Done) break;
            }
            var main = new MainWindow(new ServerConnection(config));
            await ShowUntilClosed(main);
            if (!main.WantsRelogin) break;
            relogin = true;
        }
        _desktop.Shutdown();
    }

    Task ShowUntilClosed(Window window)
    {
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        _desktop.MainWindow = window;
        window.Show();
        return closed.Task;
    }

    public static void ApplyTheme(AppTheme theme) =>
        Current!.RequestedThemeVariant = theme switch { AppTheme.Hell => ThemeVariant.Light, AppTheme.Dunkel => ThemeVariant.Dark, _ => ThemeVariant.Default };
}
