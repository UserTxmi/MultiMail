using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using System.Diagnostics;

namespace MultiMail.Lab;

internal sealed class Program : Application
{
    private static Sample sample = null!;
    private static bool measure;
    private static bool uiCheck;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--check"]) return Checks.Run();
        measure = args.Contains("--measure");
        uiCheck = args.Contains("--check-ui");
        var count = args.Contains("1") ? 1 : args.Contains("31") ? 31 : 100;
        using var data = new Sample(count);
        sample = data;
        var app = AppBuilder.Configure<Program>().UsePlatformDetect();
        if (OperatingSystem.IsLinux() && !args.Contains("--gpu"))
            app.With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software] });
        return app.StartWithClassicDesktopLifetime([]);
    }

    public override void Initialize() => Styles.Add(new FluentTheme());
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new DemoWindow(sample);
            desktop.MainWindow = window;
            if (uiCheck)
            {
                window.Opened += (_, _) => DispatcherTimer.RunOnce(() =>
                {
                    try { window.CheckControls(); }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine(ex);
                        desktop.Shutdown(1);
                        return;
                    }
                    desktop.Shutdown();
                }, TimeSpan.FromMilliseconds(750));
            }
            else if (measure)
            {
                window.Opened += (_, _) => DispatcherTimer.RunOnce(() =>
                {
                    using var process = Process.GetCurrentProcess();
                    Console.WriteLine($"Buzones: {sample.Accounts} | RSS {process.WorkingSet64/1048576.0:F1} MiB | Pico {process.PeakWorkingSet64/1048576.0:F1} MiB | SQLite {sample.Bytes/1048576.0:F2} MiB");
                    window.Close();
                }, TimeSpan.FromSeconds(3));
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
