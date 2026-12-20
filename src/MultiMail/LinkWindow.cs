using Avalonia;
using Avalonia.Controls;
using MultiMail.OAuth;
using static MultiMail.Views;

namespace MultiMail;

internal sealed class LinkWindow : Window
{
    private readonly ComboBox provider = new() { ItemsSource = new[] { "Gmail", "Outlook / Hotmail", "Yahoo Mail", "Otro servidor IMAP" }, Width = 260 };
    private readonly StackPanel form = new() { Spacing = 11 };
    private readonly TextBlock consent = Label("");
    private readonly Button authorize;
    private Service? SelectedService => provider.SelectedIndex switch { 0 => Service.Google, 1 => Service.Microsoft, _ => null };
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
        Title = current == null ? "Vincular una cuenta" : current.Provider != null ? "Volver a autorizar" : "Actualizar contraseña de aplicación";
        Icon = AppIcon;
        Background = Surface;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 478; Height = 640; MinWidth = 460; MinHeight = 460;
        link = ActionButton("Validar y guardar", LockPath, () => _ = LinkAsync(), true);
        authorize = ActionButton("Continuar en el navegador", LockPath, () => _ = AuthorizeAsync(), true);
        provider.SelectionChanged += (_, _) => UpdateProvider();
        provider.SelectedIndex = current?.Provider switch
        {
            Service.Google => 0, Service.Microsoft => 1, _ when current == null => accounts.Cloud == null ? 2 : 0,
            _ => current.Host == "imap.mail.yahoo.com" && current.Port == 993 ? 2 : 3
        };
        UpdateProvider();
        if (current != null)
        {
            user.Text = current.User; host.Text = current.Host; port.Text = current.Port.ToString();
            provider.IsEnabled = user.IsEnabled = host.IsEnabled = port.IsEnabled = false;
        }
        var logo = Picture("carbon-logo-dark.png"); logo.Width = 145; logo.Height = 39;
        logo.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        info.Foreground = Warning;
        form.Children.AddRange([Label("Correo o usuario", 13, true), user,
            Label("Servidor IMAP y puerto · TLS implícito", 13, true), Row(host, port),
            Label("Contraseña de aplicación", 13, true), secret]);
        Content = new ScrollViewer { Background = Surface, Content = new StackPanel { Margin = new Thickness(28, 22), Spacing = 11, Children =
        {
            logo, Label(Title!, 22, true), provider,
            form, consent,
            Frame(Tone("Las credenciales se guardan en el llavero de Linux. Las cabeceras y el texto que abras se guardan sin cifrar en tu perfil local.", Muted), PanelFill, new Thickness(12)),
            Row(link, authorize, Button("Cancelar", Close)), info
        }}};
        Closing += (_, e) => { if (operation != null) { e.Cancel = true; operation.Cancel(); } };
        Closed += (_, _) => secret.Clear();
    }

    private void UpdateProvider()
    {
        secret.Clear(); info.Text = "";
        form.IsVisible = link.IsVisible = SelectedService == null;
        authorize.IsVisible = consent.IsVisible = SelectedService != null;
        if (SelectedService is { } service)
        {
            var permissions = service == Service.Google ? "leer Gmail" : "leer tu perfil y tu correo de Microsoft personal";
            consent.Text = $"En el navegador, elegí {current?.User ?? "tu cuenta"} y autorizá a Bundle Mail a {permissions}. " +
                "El acceso se renueva mientras el proveedor lo permita. Podés revocarlo desde tu cuenta.";
            authorize.IsEnabled = false;
            if (accounts.Cloud == null) info.Text = "El acceso con navegador aún no está habilitado en esta compilación.";
            else try
            {
                CloudMail.Registration(accounts.ProfileDirectory, service, current);
                authorize.IsEnabled = true;
            }
            catch (OAuthException ex) { info.Text = Error(ex); }
            return;
        }
        bool custom = provider.SelectedIndex == 3;
        host.IsEnabled = port.IsEnabled = custom && current == null;
        host.Text = current?.Host ?? (custom ? "" : "imap.mail.yahoo.com");
        port.Text = current?.Port.ToString() ?? "993";
        if (custom) info.Text = "Verificá el servidor con tu proveedor antes de ingresar la clave.";
    }

    internal void CheckProviders()
    {
        foreach (int index in new[] { 0, 1, 2, 3 })
        {
            provider.SelectedIndex = index;
            if (form.IsVisible != (index >= 2) || authorize.IsVisible != (index < 2) || authorize.IsEnabled && index < 2 ||
                index == 2 && (host.Text != "imap.mail.yahoo.com" || host.IsEnabled) || index == 3 && !host.IsEnabled)
                throw new InvalidOperationException("Selector de proveedor");
        }
    }

    private async Task AuthorizeAsync()
    {
        if (operation != null || SelectedService is not { } service || accounts.Cloud == null) return;
        if (current == null && accounts.Items.Count >= 100) { info.Text = "Se alcanzó el límite de 100 cuentas."; return; }
        using var cts = new CancellationTokenSource();
        operation = cts;
        provider.IsEnabled = authorize.IsEnabled = false;
        info.Text = "Completá el inicio de sesión en el navegador. Tenés tres minutos.";
        try { (Added, Page) = await accounts.Cloud.LinkAsync(accounts, imap.Budget, service, current, cts.Token); }
        catch (Exception ex) { info.Text = Error(ex); }
        finally { operation = null; provider.IsEnabled = current == null; authorize.IsEnabled = true; }
        if (Added != null || cts.IsCancellationRequested) Close();
    }

    private async Task LinkAsync()
    {
        if (operation != null || SelectedService != null) return;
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
            host.IsEnabled = port.IsEnabled = current == null && provider.SelectedIndex == 3;
        }
        if (Added != null || cts.IsCancellationRequested) Close();
    }
}
