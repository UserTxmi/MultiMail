using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MultiMail;

internal static class Views
{
    public static TextBlock Label(string text, double size = 14, bool bold = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center
    };

    public static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    public static Button Button(string text, Action action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => action();
        return button;
    }

    public static string Error(Exception error) => error switch
    {
        VaultException => "Verificá que el llavero de Linux esté desbloqueado y secret-tool instalado.",
        MailKit.Security.AuthenticationException => "El servidor rechazó el acceso. Verificá el usuario y la contraseña de aplicación.",
        MailKit.Security.SslHandshakeException or System.Security.Authentication.AuthenticationException =>
            "No se pudo validar la conexión TLS. Verificá el servidor, puerto y certificado.",
        InvalidDataException => "El mensaje cambió o no se pudo leer de forma segura. Actualizá la bandeja.",
        OperationCanceledException => "Se agotó el tiempo de conexión.",
        System.Net.Sockets.SocketException or IOException => "Falló la conexión o el acceso a los datos locales.",
        _ => "No se pudo completar la operación. Revisá la configuración del servidor IMAP."
    };
}
