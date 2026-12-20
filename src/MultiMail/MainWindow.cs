using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MultiMail.Core.Scheduling;
using System.Diagnostics;
using static MultiMail.Views;

namespace MultiMail;

internal sealed class MainWindow : Window
{
    private readonly Accounts profile;
    private readonly ImapReader imap = new();
    private readonly ComboBox account = new() { Width = 310, MaxDropDownHeight = 350 };
    private readonly TextBox search = new() { Width = 215, PlaceholderText = "Buscar asunto o remitente", MaxLength = 100 };
    private readonly CheckBox unread = new() { Content = "Sin leer" };
    private readonly TextBlock status = Label("", 13);
    private readonly TextBlock count = Label("", 13);
    private readonly ListBox list = new() { ItemTemplate = new FuncDataTemplate<Letter>((m, _) => m == null ? null : MessageRow(m)) };
    private readonly StackPanel reader = new() { Margin = new Thickness(22), Spacing = 14 };
    private readonly Button remove, refresh, repair;
    private readonly CancellationTokenSource closed = new();
    private readonly Dictionary<Guid, Letter[]> cache = new();
    private readonly Dictionary<Guid, string> states = new();
    private readonly HashSet<Guid> delayed = new();
    private readonly Dictionary<int, Account> roster = new();
    private readonly Dictionary<Guid, CancellationTokenSource> running = new();
    private readonly HashSet<Guid> paused = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly InboxScheduler queue;
    private CancellationTokenSource? reading;
    private Account? Selected => account.SelectedIndex > 0 && account.SelectedIndex <= profile.Items.Count
        ? profile.Items[account.SelectedIndex - 1] : null;
    private int lastId;
    private bool managing;

    public MainWindow(Accounts profile)
    {
        this.profile = profile;
        Title = "MultiMail · Recibidos";
        Width = 1120; Height = 720; MinWidth = 930; MinHeight = 510;
        foreach (var a in profile.Items.Where(a => !a.Removing)) roster.Add(++lastId, a);
        queue = new InboxScheduler(roster.Select(e => new InboxAccount(e.Key, e.Value.Host)), TimeSpan.Zero);
        remove = Button("Desvincular", () => _ = RemoveAsync());
        refresh = Button("Actualizar", Refresh);
        repair = Button("Cambiar clave", () => _ = LinkAsync(Selected));
        var root = new DockPanel();
        var name = Label("MultiMail", 23, true); name.Foreground = Brushes.White;
        var mode = Label("RECIBIDOS    /    Solo lectura", 13); mode.Foreground = Brush.Parse("#BBDCD8");
        var banner = new Border { Background = Brush.Parse("#11343D"), Padding = new Thickness(22, 16), Child = Row(name, mode) };
        DockPanel.SetDock(banner, Dock.Top); root.Children.Add(banner);
        var controls = Row(account, Button("Agregar cuenta", () => _ = LinkAsync()), refresh, repair, remove);
        controls.Margin = new Thickness(14, 12);
        var bar = new ScrollViewer { Content = controls, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        DockPanel.SetDock(bar, Dock.Top); root.Children.Add(bar);
        var filters = Row(search, unread);
        filters.Margin = new Thickness(14, 0, 14, 10);
        DockPanel.SetDock(filters, Dock.Top); root.Children.Add(filters);
        var footer = new DockPanel { Margin = new Thickness(18, 12) };
        DockPanel.SetDock(count, Dock.Right); footer.Children.Add(count); footer.Children.Add(status);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("5*,6*") };
        grid.Children.Add(list);
        var detail = new ScrollViewer { Content = reader };
        Grid.SetColumn(detail, 1); grid.Children.Add(detail); root.Children.Add(grid);
        Content = root;
        account.SelectionChanged += (_, _) => Reload();
        search.TextChanged += (_, _) => Reload();
        unread.IsCheckedChanged += (_, _) => Reload();
        list.SelectionChanged += (_, _) => _ = ReadAsync(list.SelectedItem as Letter);
        timer.Tick += (_, _) => Dispatch();
        Opened += (_, _) => { timer.Start(); Dispatch(); };
        Closed += (_, _) => { timer.Stop(); closed.Cancel(); };
        SetAccounts(null);
    }

    private void SetAccounts(Guid? selected)
    {
        account.ItemsSource = profile.Items.Select(a => (a.Removing ? "Limpieza pendiente · " : "") + a.Display)
            .Prepend($"Todas las cuentas ({profile.Items.Count})").ToArray();
        account.SelectedIndex = profile.Items.ToList().FindIndex(a => a.Id == selected) + 1;
        Reload();
    }

    private static Control MessageRow(Letter m)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(6, 4) };
        foreach (var text in new[] { Label((m.Unread ? "●  " : "") + m.Sender, 14, m.Unread),
            Label(m.Subject, 14, m.Unread), Label($"{m.Date.LocalDateTime:dd/MM HH:mm}   ·   {m.Account.User}", 12) })
        {
            text.TextWrapping = TextWrapping.NoWrap;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            panel.Children.Add(text);
        }
        return panel;
    }

    private void Reload()
    {
        var filter = Selected;
        var query = search.Text?.Trim() ?? "";
        var rows = cache.Where(e => filter == null || e.Key == filter.Id).SelectMany(e => e.Value)
            .Where(m => (unread.IsChecked != true || m.Unread) && (m.Subject.Contains(query, StringComparison.OrdinalIgnoreCase)
                || m.Sender.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(m => m.Date).ThenByDescending(m => m.Uid).ToList();
        var current = list.SelectedItem as Letter;
        if (current != null && !rows.Contains(current))
        {
            list.SelectedItem = null;
        }
        if (current == null && reader.Children.Count == 0) _ = ReadAsync(null);
        rebinding = true;
        try { list.ItemsSource = rows; list.SelectedItem = rows.Find(m => m == current); }
        finally { rebinding = false; }
        count.Text = $"{rows.Count} mensajes";
        remove.IsEnabled = filter != null;
        repair.IsEnabled = refresh.IsEnabled = filter is { Removing: false } && !running.ContainsKey(filter.Id);
        Status();
    }

    private bool rebinding;

    private void Status()
    {
        if (Selected is { } a)
            status.Text = a.Removing ? "Limpieza pendiente. Desvinculá de nuevo para reintentar." :
                running.ContainsKey(a.Id) ? "Consultando Recibidos…" : states.GetValueOrDefault(a.Id, "En espera de la primera revisión.");
        else
            status.Text = profile.Items.Count == 0 ? "Agregá una cuenta IMAP para empezar." :
                $"{cache.Count} cuentas con datos · {running.Count} en consulta · {paused.Count} en pausa · {delayed.Count} con demora · Elegí una cuenta para ver su estado.";
    }

    private async Task LinkAsync(Account? current = null)
    {
        if (managing) return;
        managing = true;
        try
        {
            var dialog = new LinkWindow(profile, imap, current);
            await dialog.ShowDialog(this);
            if (dialog.Added is { } a)
            {
                if (current != null)
                {
                    var oldId = roster.Single(e => e.Value.Id == a.Id).Key;
                    queue.RemoveAccount(oldId);
                    roster.Remove(oldId);
                    running.GetValueOrDefault(a.Id)?.Cancel();
                    paused.Remove(a.Id); delayed.Remove(a.Id);
                }
                roster.Add(++lastId, a);
                queue.AddAccount(new(lastId, a.Host), clock.Elapsed + InboxScheduler.Period);
                cache[a.Id] = dialog.Letters!;
                states[a.Id] = $"Actualizada a las {DateTime.Now:HH:mm:ss}.";
            }
            list.SelectedItem = null;
            reader.Children.Clear();
            SetAccounts(dialog.Added?.Id ?? Selected?.Id);
        }
        finally { managing = false; }
    }

    private async Task RemoveAsync()
    {
        if (managing || Selected is not { } a) return;
        managing = true;
        try
        {
            var confirm = new Window { Title = "Desvincular cuenta", Width = 455, Height = 235,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            confirm.Content = new StackPanel { Margin = new Thickness(22), Spacing = 14, Children =
            {
                Label(a.Display, 16, true), Label("Se quitarán los datos locales y la clave del llavero. Los mensajes del servidor se conservarán."),
                Row(Button("Cancelar", () => confirm.Close(false)), Button("Desvincular", () => confirm.Close(true)))
            }};
            if (!await confirm.ShowDialog<bool>(this)) return;
            int id = roster.FirstOrDefault(e => e.Value.Id == a.Id).Key;
            queue.RemoveAccount(id); roster.Remove(id);
            running.GetValueOrDefault(a.Id)?.Cancel();
            reading?.Cancel(); cache.Remove(a.Id); states.Remove(a.Id); paused.Remove(a.Id); delayed.Remove(a.Id);
            Reload();
            await profile.RemoveAsync(a, closed.Token);
            reader.Children.Clear();
            SetAccounts(null);
        }
        catch (Exception ex) { SetAccounts(a.Id); status.Text = "No se terminó de desvincular. " + Error(ex); }
        finally { managing = false; }
    }

    private void Refresh()
    {
        if (managing || Selected is not { Removing: false } a || running.ContainsKey(a.Id)) return;
        int id = roster.FirstOrDefault(e => e.Value.Id == a.Id).Key;
        if (id == 0) return;
        paused.Remove(a.Id);
        queue.RemoveAccount(id);
        queue.AddAccount(new(id, a.Host), clock.Elapsed);
        Dispatch();
    }

    private void Dispatch()
    {
        if (closed.IsCancellationRequested) return;
        while (queue.TryTake(clock.Elapsed, out var turn)) _ = SyncAsync(turn, roster[turn.Account.Id]);
    }

    private async Task SyncAsync(InboxTurn turn, Account a)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        running.Add(a.Id, stop);
        if (Selected == a) repair.IsEnabled = refresh.IsEnabled = false;
        Status();
        Letter[]? batch = null;
        Exception? error = null;
        try
        {
            var password = await profile.PasswordAsync(a, stop.Token);
            batch = await Task.Run(() => imap.RecentAsync(a, password, stop.Token));
        }
        catch (Exception ex) { error = ex; }
        running.Remove(a.Id);
        if (!queue.TryComplete(turn, clock.Elapsed) || stop.IsCancellationRequested)
        {
            if (!closed.IsCancellationRequested) Reload();
            return;
        }
        delayed.Remove(a.Id);
        if (batch != null)
        {
            var changed = !cache.TryGetValue(a.Id, out var previous) || !batch.SequenceEqual(previous);
            cache[a.Id] = batch;
            states[a.Id] = $"Actualizada a las {DateTime.Now:HH:mm:ss} · Últimos 50 mensajes.";
            if (!changed || (Selected != null && Selected != a))
            {
                if (Selected == a) repair.IsEnabled = refresh.IsEnabled = true;
                Status();
                return;
            }
        }
        else
        {
            bool pause = error is VaultException or MailKit.Security.AuthenticationException or MailKit.Security.SslHandshakeException;
            if (pause) { paused.Add(a.Id); queue.RemoveAccount(turn.Account.Id); }
            else delayed.Add(a.Id);
            states[a.Id] = Error(error!) + (pause ? " En pausa. Pulsá Actualizar para reintentar." : " Se reintentará automáticamente.");
        }
        Reload();
    }

    private async Task ReadAsync(Letter? letter)
    {
        if (rebinding) return;
        reading?.Cancel(); reading = null;
        reader.Children.Clear();
        if (letter == null)
        {
            reader.Children.Add(Label(profile.Items.Count == 0 ? "Tu bandeja unificada" : "Seleccioná un mensaje", 22, true));
            reader.Children.Add(Label("Se consultan los últimos 50 correos de cada cuenta. El texto se descarga al abrirlos, sin marcarlos como leídos."));
            return;
        }
        reader.Children.Add(Label(letter.Subject, 21, true));
        reader.Children.Add(Label($"De: {letter.Sender}\nCuenta: {letter.Account.User}\n{letter.Date.LocalDateTime:g}"));
        reader.Children.Add(new Separator());
        var text = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15, Text = "Abriendo mensaje…" };
        reader.Children.Add(text);
        using var token = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        reading = token;
        try
        {
            var password = await profile.PasswordAsync(letter.Account, token.Token);
            var body = await Task.Run(() => imap.ReadAsync(letter, password, token.Token));
            if (!token.IsCancellationRequested) text.Text = body;
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) text.Text = Error(ex); }
        finally { if (reading == token) reading = null; }
    }

    internal void CheckUi()
    {
        if (profile.Items.Count != 0 || remove.IsEnabled || refresh.IsEnabled) throw new InvalidOperationException();
        var dialog = new LinkWindow(profile, imap);
        dialog.Show(this);
        dialog.Close();
        Console.WriteLine("Interfaz de vinculación: correcta.");
    }
}
