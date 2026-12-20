using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("MultiMail.ConnectionTests")]

namespace MultiMail;

internal sealed class Program : Application
{
    private static bool check;

    [STAThread]
    public static int Main(string[] args)
    {
        check = args is ["--check-ui"];
        return AppBuilder.Configure<Program>().UsePlatformDetect()
            .With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software] })
            .StartWithClassicDesktopLifetime([]);
    }

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                var path = check ? Directory.CreateTempSubdirectory("multimail-ui-").FullName :
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                        Environment.SpecialFolderOption.Create), "MultiMail");
                var accounts = new Accounts(path, new LinuxVault());
                var window = new MainWindow(accounts);
                desktop.MainWindow = window;
                desktop.Exit += (_, _) => { accounts.Dispose(); if (check) Directory.Delete(path, true); };
                if (check) window.Opened += (_, _) => DispatcherTimer.RunOnce(() =>
                {
                    try { window.CheckUi(); desktop.Shutdown(0); }
                    catch { desktop.Shutdown(1); }
                }, TimeSpan.FromMilliseconds(750));
            }
            catch
            {
                if (check) throw;
                desktop.MainWindow = new Window { Title = "MultiMail", Width = 450, Height = 150,
                    Content = new TextBlock { Margin = new Thickness(24), TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Text = "No se pudo abrir el perfil. Verificá que MultiMail no esté abierto en otra ventana y que tengas acceso a la carpeta de datos de Linux." } };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
