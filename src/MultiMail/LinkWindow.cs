using Avalonia;
using Avalonia.Controls;
using static MultiMail.Views;

namespace MultiMail;

internal sealed class LinkWindow : Window
{
    private readonly ComboBox provider = new() { ItemsSource = new[] { "Yahoo Mail", "Otro servidor IMAP" }, SelectedIndex = 0, Width = 225 };
    private readonly TextBox user = new() { PlaceholderText = "Correo o usuario", PlaceholderForeground = Muted, MaxLength = 320 };
    private readonly TextBox host = new() { Text = "imap.mail.yahoo.com", IsEnabled = false, Width = 300, MaxLength = 253 };
    private readonly TextBox port = new() { Text = "993", IsEnabled = false, Width = 76, MaxLength = 5 };
    private readonly TextBox secret = new() { PasswordChar = '●', MaxLength = 1024, PlaceholderText = "Contraseña de aplicación", PlaceholderForeground = Muted };
    private readonly TextBlock info = Label("");
    private readonly Button link;
    private readonly Accounts accounts;
    private readonly ImapReader imap;
    private readonly Account? current;
    private CancellationTokenSource? operation;
    public MailPage? Page { get; private set; }
    public Account? Added { get; private set; }

    public LinkWindow(Accounts accounts, ImapReader imap, Account? current = null)
    {
        this.accounts = accounts;
        this.imap = imap;
        this.current = current;
        Title = current == null ? "Vincular una cuenta" : "Actualizar contraseña de aplicación";
        Icon = AppIcon;
        Background = Surface;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 478; Height = 640; MinWidth = 460; MinHeight = 460;
        link = ActionButton("Validar y guardar", LockPath, () => _ = LinkAsync(), true);
        provider.SelectionChanged += (_, _) =>
        {
            bool custom = provider.SelectedIndex == 1;
            host.IsEnabled = port.IsEnabled = custom;
            host.Text = custom ? "" : "imap.mail.yahoo.com";
            port.Text = "993";
            secret.Clear();
        };
        if (current != null)
        {
            provider.SelectedIndex = current.Host == "imap.mail.yahoo.com" && current.Port == 993 ? 0 : 1;
            user.Text = current.User; host.Text = current.Host; port.Text = current.Port.ToString();
            provider.IsEnabled = user.IsEnabled = host.IsEnabled = port.IsEnabled = false;
        }
        var logo = Picture("carbon-logo-dark.png"); logo.Width = 145; logo.Height = 39;
        logo.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        info.Foreground = Warning;
        Content = new ScrollViewer { Background = Surface, Content = new StackPanel { Margin = new Thickness(28, 22), Spacing = 11, Children =
        {
            logo, Label(Title!, 22, true), provider,
            Label("Correo o usuario", 13, true), user,
            Label("Servidor IMAP y puerto · TLS implícito", 13, true), Row(host, port),
            Label("Contraseña de aplicación", 13, true), secret,
            Frame(Tone("Verificá el servidor. La clave se guarda en el llavero de Linux. Las cabeceras y el texto que abras se guardan sin cifrar en tu perfil local.", Muted), PanelFill, new Thickness(12)),
            Tone("Gmail y Outlook con OAuth aún no están disponibles.", Muted, 12),
            Row(link, Button("Cancelar", Close)), info
        }}};
        Closing += (_, e) => { if (operation != null) { e.Cancel = true; operation.Cancel(); } };
        Closed += (_, _) => secret.Clear();
    }

    private async Task LinkAsync()
    {
        if (operation != null) return;
        Account account;
        var password = secret.Text ?? "";
        if (!int.TryParse(port.Text, out var number) || password.Length == 0 || password.IndexOfAny(['\r','\n','\0']) >= 0)
        { info.Text = "Revisá el puerto y la contraseña de aplicación."; return; }
        try { account = current ?? Account.Create(user.Text ?? "", host.Text ?? "", number); }
        catch (ArgumentException) { info.Text = "Revisá el usuario, el servidor y el puerto."; return; }
        if (current == null && accounts.Items.Any(account.SameEndpoint)) { info.Text = "Esta cuenta ya figura en la lista."; return; }
        if (current == null && accounts.Items.Count >= 100) { info.Text = "Se alcanzó el límite de 100 cuentas."; return; }
        using var cts = new CancellationTokenSource();
        operation = cts;
        info.Text = "Verificando conexión segura y acceso a Recibidos…";
        link.IsEnabled = user.IsEnabled = secret.IsEnabled = host.IsEnabled = port.IsEnabled = provider.IsEnabled = false;
        secret.Clear();
        try
        {
            var page = await Task.Run(() => imap.PageAsync(account, password, "INBOX", 0, cts.Token));
            cts.Token.ThrowIfCancellationRequested();
            if (current == null) await accounts.AddAsync(account, password, cts.Token);
            else await accounts.ReplacePasswordAsync(account, password, cts.Token);
            Page = page;
            Added = account;
        }
        catch (Exception ex) { info.Text = Error(ex); }
        finally
        {
            operation = null;
            link.IsEnabled = secret.IsEnabled = true;
            user.IsEnabled = provider.IsEnabled = current == null;
            host.IsEnabled = port.IsEnabled = current == null && provider.SelectedIndex == 1;
        }
        if (Added != null || cts.IsCancellationRequested) Close();
    }
}
