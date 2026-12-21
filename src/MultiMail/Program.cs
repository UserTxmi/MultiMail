using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Styling;
using Avalonia.Threading;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("MultiMail.ConnectionTests")]

namespace MultiMail;

internal sealed class Program : Application
{
    private static bool check;
    private static bool demo;

    [STAThread]
    public static int Main(string[] args)
    {
        check = args is ["--check-ui"];
        demo = args is ["--demo"];
        return AppBuilder.Configure<Program>().UsePlatformDetect()
            .With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software] })
            .StartWithClassicDesktopLifetime([]);
    }

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        var theme = new FluentTheme();
        theme.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Views.Lime.Color };
        Styles.Add(theme);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                var path = check || demo ? Directory.CreateTempSubdirectory("bundle-mail-ui-").FullName :
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                        Environment.SpecialFolderOption.Create), "MultiMail");
                var vault = new LinuxVault();
                var accounts = new Accounts(path, vault, check || demo ? null : OAuth.CloudMail.Create(vault));
                var window = new MainWindow(accounts, demo);
                desktop.MainWindow = window;
                desktop.Exit += (_, _) => { accounts.Dispose(); if (check || demo) Directory.Delete(path, true); };
                if (check) window.Opened += (_, _) => DispatcherTimer.RunOnce(async () =>
                {
                    try { window.CheckUi(); await window.CheckHistoryAsync(); desktop.Shutdown(0); }
                    catch (Exception ex) { Console.Error.WriteLine(ex); desktop.Shutdown(1); }
                }, TimeSpan.FromMilliseconds(750));
            }
            catch
            {
                if (check) throw;
                desktop.MainWindow = new Window { Title = "Bundle Mail", Icon = Views.AppIcon, Width = 450, Height = 150,
                    Content = new TextBlock { Margin = new Thickness(24), TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Text = "No se pudo abrir el perfil. Verificá que Bundle Mail no esté abierto en otra ventana y que tengas acceso a la carpeta de datos de Linux." } };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
