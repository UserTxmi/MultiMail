using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MultiMail.Core.Scheduling;
using MultiMail.MessageContent;
using MultiMail.OAuth;
using System.Diagnostics;
using static MultiMail.Views;

namespace MultiMail;

internal sealed partial class MainWindow : Window
{
    private readonly Accounts profile;
    private readonly ImapReader imap = new();
    private readonly ComboBox account = new() { MaxDropDownHeight = 350, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox search = SearchBox("Buscar asunto o remitente");
    private readonly TextBlock status = Single("", 12, color: Muted);
    private readonly TextBlock count = Single("", 12, color: Muted);
    private readonly ListBox list = new() { Background = Brushes.Transparent, BorderThickness = default };
    private readonly StackPanel reader = new() { Margin = new Thickness(26), Spacing = 16 };
    private readonly Button remove, refresh, repair, add;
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
    private IReadOnlyList<Account>? samples;
    private IReadOnlyList<Account> Items => samples ?? profile.Items;
    private Account? InboxFilter => account.SelectedIndex > 0 && account.SelectedIndex <= Items.Count
        ? Items[account.SelectedIndex - 1] : null;
    private Account? inspected;
    private Preferences preferences;
    private Account? Selected => section == Section.Accounts ? inspected : InboxFilter;
    private int lastId;
    private bool managing;

    public MainWindow(Accounts profile, bool demo = false)
    {
        this.profile = profile;
        Title = demo ? "Bundle Mail · Demostración local" : "Bundle Mail";
        Icon = AppIcon; Background = Surface;
        Width = 1260; Height = 790; MinWidth = 900; MinHeight = 530;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (demo) LoadSamples();
        preferences = Preferences.Load(profile.ProfileDirectory, Items);
        inspected = Items.FirstOrDefault(a => a.Id == preferences.Inspected);
        tileWidth = preferences.TileWidth;
        oldestFirst = preferences.OldestFirst;
        byName = preferences.ByName;
        list.ItemTemplate = new FuncDataTemplate<Letter>((m, _) => m == null ? null : MessageRow(m));
        foreach (var a in profile.Items.Where(a => !a.Removing)) roster.Add(++lastId, a);
        queue = new InboxScheduler(roster.Select(e => new InboxAccount(e.Key, e.Value.Host)), TimeSpan.Zero);
        remove = ActionButton("Desvincular", ClosePath, () => _ = RemoveAsync());
        refresh = ActionButton("Actualizar", RefreshPath, Refresh);
        repair = ActionButton("Cambiar clave", LockPath, () => _ = LinkAsync(Selected));
        add = ActionButton("Agregar cuenta", AddPath, () => _ = LinkAsync());
        Content = BuildWorkspace();
        account.SelectionChanged += (_, _) =>
        {
            ResetFolder();
            list.ItemsSource = null;
            SwitchTo(section);
        };
        search.TextChanged += (_, _) => { searchOffset = 0; Reload(); };
        list.SelectionChanged += (_, _) => _ = ReadAsync(list.SelectedItem as Letter);
        timer.Tick += (_, _) => Dispatch();
        Opened += (_, _) => { if (samples == null) { _ = RestoreMailAsync(); timer.Start(); Dispatch(); } };
        Closing += (_, _) => SavePreferences();
        Closed += (_, _) => { timer.Stop(); closed.Cancel(); };
        section = demo ? Section.Accounts : preferences.View;
        SetAccounts(preferences.Filter);
        SwitchTo(section);
    }

    private void SavePreferences()
    {
        if (samples != null) return;
        preferences = (preferences with { View = section, Filter = InboxFilter?.Id, Inspected = inspected?.Id,
            TileWidth = tileWidth, OldestFirst = oldestFirst, ByName = byName }).ForAccounts(Items);
        if (!preferences.Save(profile.ProfileDirectory)) status.Text = "No se pudieron guardar las preferencias locales.";
    }

    private string Caption(Account a) => preferences.For(a).Alias is { Length: > 0 } name ? name : a.User;
    private string WithAlias(Account a, string text) => preferences.For(a).Alias is { Length: > 0 } name ? $"{name} · {text}" : text;
    private Image Cover(Account? a, bool thumbnail = false)
    {
        string name = $"cover{(a == null ? 0 : preferences.For(a).Cover)}.jpg";
        return thumbnail ? new CoverThumbnail(name) : Picture(name, Stretch.UniformToFill);
    }

    private void SetAccounts(Guid? selected)
    {
        // A roster or appearance update invalidates the sorted/filter projection.
        galleryKey = null;
        galleryMatches = [];
        inspected = Items.FirstOrDefault(a => a.Id == inspected?.Id);
        Array.Clear(coverUses);
        foreach (var a in Items) coverUses[preferences.For(a).Cover]++;
        var present = Items.ToHashSet();
        foreach (var a in cards.Keys.Where(a => !present.Contains(a) || cards[a].Style != preferences.For(a)).ToArray())
        {
            tiles.Children.Remove(cards[a].Button);
            cards.Remove(a);
        }
        foreach (var card in cards.Values) card.Cover.SharedTile = coverUses[card.Style.Cover] > 1;
        inspector.Children.Clear();
        inspectorState = null;
        account.ItemsSource = Items.Select(a => (a.Removing ? "Limpieza pendiente · " : "") + WithAlias(a, a.Display))
            .Prepend($"Todas las cuentas ({Items.Count})").ToArray();
        account.SelectedIndex = Items.ToList().FindIndex(a => a.Id == selected) + 1;
        Reload();
    }

    private Control MessageRow(Letter m)
    {
        var who = Columns("*,Auto", Single(m.Sender, 14, m.Unread), Single($"{m.Date.LocalDateTime:dd/MM  HH:mm}", 12, color: Muted));
        who.ColumnSpacing = 12;
        var panel = new StackPanel { Spacing = 4, Children = { who, Single(m.Subject, 14, m.Unread),
            Single(WithAlias(m.Account, m.Account.User), 12, color: Muted) } };
        var cover = Frame(Cover(m.Account, thumbnail: true), PanelFill, default, 6);
        cover.Width = cover.Height = 40;
        var row = Columns("9,40,*", Dot(m.Unread ? Lime : Brushes.Transparent), cover, panel);
        row.ColumnSpacing = 10; row.Margin = new Thickness(0, 6, 4, 6);
        return row;
    }

    private void Reload()
    {
        searching?.Cancel();
        searching = null;
        if (section == Section.Accounts) { Status(); return; }
        var filter = InboxFilter;
        var query = search.Text?.Trim() ?? "";
        var rows = VisibleLetters()
            .Where(m => (section != Section.Unread || m.Unread) && (m.Subject.Contains(query, StringComparison.OrdinalIgnoreCase)
                || m.Sender.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(m => m.Date).ThenByDescending(m => m.Uid).ToList();
        if (samples == null && query.Length != 0 && Items.Count > 0 && !cacheIssue)
        {
            if (list.SelectedItem is Letter selected && (selected.Folder != folderName ||
                filter != null && filter != selected.Account || !Items.Contains(selected.Account))) list.SelectedItem = null;
            _ = SearchLocalAsync(filter, query, rows);
            Status();
        }
        else { moreHits = false; ShowRows(rows, filter, query); }
    }

    private void ShowRows(List<Letter> rows, Account? filter, string query)
    {
        if (oldestFirst) rows.Reverse();
        var current = list.SelectedItem as Letter;
        if (current != null && !rows.Contains(current))
        {
            list.SelectedItem = null;
        }
        if (Items.Count != 0 && current == null && (reader.Children.Count == 0 || placeholderAccount != filter)) _ = ReadAsync(null);
        if (list.ItemsSource is not List<Letter> shown || !rows.SequenceEqual(shown))
        {
            rebinding = true;
            try { list.ItemsSource = rows; list.SelectedItem = rows.Find(m => m == current); }
            finally { rebinding = false; }
        }
        emptyList.IsVisible = rows.Count == 0;
        emptyList.Text = query.Length > 0 ? "Sin resultados para esta búsqueda" :
            section == Section.Unread ? "No hay mensajes sin leer" : "Sin mensajes en esta vista";
        count.Text = $"{rows.Count} mensajes";
        Status();
    }

    private bool rebinding;

    private void Status()
    {
        UpdateWorkspace();
        status.Text = Selected is { } a ? AccountState(a) : Items.Count == 0 ? "Sin cuentas vinculadas" :
            $"{cache.Count} cuentas con datos   ·   {running.Count} en consulta   ·   {paused.Count} en pausa   ·   {delayed.Count} con demora";
        if (cacheIssue) status.Text = "Caché local con errores · " + status.Text;
        ToolTip.SetTip(status, status.Text);
    }

    private async Task LinkAsync(Account? current = null)
    {
        if (managing || samples != null) return;
        managing = true;
        try
        {
            var dialog = new LinkWindow(profile, imap, current);
            var previousItems = Items;
            var filter = InboxFilter?.Id;
            await dialog.ShowDialog(this);
            if (dialog.Added == null && previousItems == Items) return;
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
                cache[a.Id] = dialog.Page!.Letters;
                SetFirstPage(a, dialog.Page);
                states[a.Id] = $"Actualizada a las {DateTime.Now:HH:mm:ss}.";
                await RememberAsync(a, "INBOX", dialog.Page, 0, closed.Token);
            }
            list.SelectedItem = null;
            reader.Children.Clear();
            SetAccounts(dialog.Added?.Id ?? filter);
            if (dialog.Added != null) { search.Clear(); SwitchTo(Section.Inbox); }
        }
        finally { managing = false; }
    }

    private async Task RemoveAsync()
    {
        if (managing || samples != null || Selected is not { } a) return;
        var filter = InboxFilter?.Id;
        managing = true;
        try
        {
            var confirm = new Window { Title = "Desvincular cuenta", Icon = AppIcon, Background = Surface, Width = 455, Height = 235,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            confirm.Content = new ScrollViewer { Content = new StackPanel { Margin = new Thickness(22), Spacing = 14, Children =
            {
                Label(a.Display, 16, true), Label("Se quitarán los datos locales y la credencial del llavero. Los mensajes del servidor se conservarán."),
                Row(Button("Cancelar", () => confirm.Close(false)), Button("Desvincular", () => confirm.Close(true)))
            }}};
            if (!await confirm.ShowDialog<bool>(this)) return;
            int id = roster.FirstOrDefault(e => e.Value.Id == a.Id).Key;
            queue.RemoveAccount(id); roster.Remove(id);
            running.GetValueOrDefault(a.Id)?.Cancel();
            ResetFolder();
            totalsByAccount.Remove(a.Id);
            firstCursors.Remove(a.Id);
            if (list.SelectedItem is Letter letter && letter.Account.Id == a.Id) list.SelectedItem = null;
            cache.Remove(a.Id); states.Remove(a.Id); paused.Remove(a.Id); delayed.Remove(a.Id);
            Reload();
            await profile.RemoveAsync(a, closed.Token);
            SetAccounts(filter);
            SwitchTo(Section.Accounts);
            SavePreferences();
        }
        catch (Exception ex) { SetAccounts(filter); status.Text = "No se terminó de desvincular. " + Error(ex); }
        finally { managing = false; }
    }

    private void Refresh()
    {
        if (managing || samples != null) return;
        if (section != Section.Accounts && Selected is { } selected && (folderName != "INBOX" || skip > 0))
        {
            _ = NavigateAsync(selected, folderName, 0);
            return;
        }
        if (Selected == null)
        {
            if (section == Section.Accounts) return;
            foreach (var key in roster.Keys) queue.RequestRefresh(key, clock.Elapsed);
            Dispatch();
            return;
        }
        if (Selected is not { Removing: false } a || running.ContainsKey(a.Id)) return;
        int id = roster.FirstOrDefault(e => e.Value.Id == a.Id).Key;
        if (id == 0) return;
        if (paused.Remove(a.Id)) queue.AddAccount(new(id, a.Host), clock.Elapsed);
        else queue.RequestRefresh(id, clock.Elapsed);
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
        Status();
        MailPage? page = null;
        Exception? error = null;
        try
        {
            page = await FetchPageAsync(a, "INBOX", 0, null, stop.Token);
            await RememberAsync(a, "INBOX", page, 0, stop.Token);
        }
        catch (Exception ex) { error = ex; }
        running.Remove(a.Id);
        if (!queue.TryComplete(turn, clock.Elapsed, CloudMail.RetryAfter(error)) || stop.IsCancellationRequested)
        {
            if (!closed.IsCancellationRequested) Reload();
            return;
        }
        delayed.Remove(a.Id);
        if (page != null)
        {
            var batch = page.Letters;
            SetFirstPage(a, page);
            var reset = a.Provider == null && InboxFilter == a && folderName == "INBOX" && skip > 0 &&
                (page.Validity != otherPage?.Validity || page.Total != otherPage.Total);
            if (reset) ResetFolder();
            var changed = reset || !cache.TryGetValue(a.Id, out var previous) || !batch.SequenceEqual(previous);
            cache[a.Id] = batch;
            states[a.Id] = $"Actualizada a las {DateTime.Now:HH:mm:ss} · Últimos 50 mensajes.";
            if (!changed || (Selected != null && Selected != a))
            {
                Status();
                return;
            }
        }
        else
        {
            bool pause = error is VaultException or MailKit.Security.AuthenticationException or MailKit.Security.SslHandshakeException
                or OAuthException { Reason: OAuthError.Relink or OAuthError.Configuration or OAuthError.Denied };
            if (pause) { paused.Add(a.Id); queue.RemoveAccount(turn.Account.Id); }
            else delayed.Add(a.Id);
            states[a.Id] = Error(error!) + (pause ? " En pausa. Pulsá Actualizar para reintentar." : " Se reintentará automáticamente.");
        }
        Reload();
    }

    private Account? placeholderAccount;

    private void DisplayBody(SelectableTextBlock text, string body, string subject)
    {
        var parts = ReadingText.Format(body, subject);
        if (parts.All(p => p.Style == ReadingText.Style.Normal)) { text.Text = body; return; }

        void Show(bool expanded)
        {
            text.ClearSelection();
            text.Inlines!.Clear();
            text.Text = null;
            if (expanded) { text.Text = body; return; }
            foreach (var part in parts)
            {
                var run = new Run(part.Text);
                switch (part.Style)
                {
                    case ReadingText.Style.Heading:
                        run.FontWeight = FontWeight.SemiBold; run.FontSize = 18; run.Foreground = Brushes.White;
                        break;
                    case ReadingText.Style.Address: run.Foreground = Lime; break;
                    case ReadingText.Style.Shortened: run.Foreground = Muted; run.FontSize = 13; break;
                }
                text.Inlines.Add(run);
            }
        }
        Show(false);
        if (parts.Any(p => p.Style == ReadingText.Style.Shortened))
        {
            var toggle = new Button { Content = "Mostrar enlaces completos", FontSize = 13 };
            bool expanded = false;
            toggle.Click += (_, _) =>
            {
                expanded = !expanded;
                Show(expanded);
                toggle.Content = expanded ? "Volver a la vista de lectura" : "Mostrar enlaces completos";
            };
            reader.Children.Insert(reader.Children.IndexOf(text), toggle);
        }
    }

    private async Task ReadAsync(Letter? letter, bool online = false)
    {
        if (rebinding) return;
        downloading?.Cancel();
        reading?.Cancel(); reading = null;
        readerScroll.Offset = default;
        reader.Children.Clear();
        if (letter == null)
        {
            placeholderAccount = InboxFilter;
            if (Items.Count != 0 && section != Section.Accounts) reader.Children.Add(ReaderPlaceholder());
            return;
        }
        reader.Children.Add(Row(Glyph(MailPath, Lime), Tone(letter.Unread ? "SIN LEER" : "LEÍDO", Lime, 12, true)));
        reader.Children.Add(Label(letter.Subject, 23, true));
        reader.Children.Add(Frame(new StackPanel { Spacing = 6, Children = { Label(letter.Sender, 14, true),
            Tone($"Para: {letter.Account.User}   ·   {letter.Date.LocalDateTime:g}", Muted) } }, PanelFill, new Thickness(14)));
        reader.Children.Add(new Separator());
        var text = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 16, LineSpacing = 4,
            Foreground = Brush.Parse("#DFE5EC"), Text = "Abriendo mensaje…" };
        reader.Children.Add(text);
        if (samples != null) { DisplayBody(text, SampleText(letter), letter.Subject); return; }
        void Retry() => reader.Children.Add(Button("Reintentar lectura", () => _ = ReadAsync(letter, true)));
        using var token = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        reading = token;
        try
        {
            if (!online)
            {
                string? cached = null;
                try { cached = await profile.Mail.BodyAsync(letter, token.Token); }
                catch (Exception) when (!token.IsCancellationRequested) { cacheIssue = true; }
                if (token.IsCancellationRequested) return;
                if (cached != null)
                {
                    DisplayBody(text, cached, letter.Subject);
                    if (letter.Account.Provider == null)
                        reader.Children.Insert(4, Button("Consultar adjuntos en el servidor", () => _ = ReadAsync(letter, true)));
                    return;
                }
            }
            MessageView view;
            if (letter.Account.Provider != null)
                view = await Task.Run(() => Cloud.ViewAsync(profile.ProfileDirectory, imap.Budget, letter, token.Token));
            else
            {
                var password = await profile.PasswordAsync(letter.Account, token.Token);
                view = await Task.Run(() => imap.ViewAsync(letter, password, token.Token));
            }
            if (token.IsCancellationRequested) return;
            if (view.PreviewReason is { } reason)
            {
                reader.Children.Insert(4, Tone("Vista previa · " + reason, Warning, 14, true));
                Retry();
            }
            DisplayBody(text, view.Text, letter.Subject);
            foreach (var file in view.Attachments.Reverse()) reader.Children.Insert(4, DownloadButton(letter, file));
            if (view.Cacheable)
            {
                try { await profile.Mail.SaveBodyAsync(letter, view.Text, token.Token); }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* Uncacheable or evicted. */ }
                catch (Exception) when (!token.IsCancellationRequested) { cacheIssue = true; Status(); }
            }
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            text.Text = Error(ex);
            if (ex is HttpRequestException or OperationCanceledException or IOException or OAuthException { Reason: OAuthError.Unavailable })
                Retry();
        }
        finally { if (reading == token) reading = null; }
    }

    internal void CheckUi()
    {
        if (profile.Items.Count != 0 || remove.IsEnabled || refresh.IsEnabled || !welcome.IsVisible ||
            welcome.Content == null || inbox.Content != null || gallery.Content != null ||
            mailTools != null || accountTools != null || reader.Children.Count != 0)
            throw new InvalidOperationException("Empty startup constructed a hidden view.");
        var dialog = new LinkWindow(profile, imap);
        dialog.Show(this);
        dialog.CheckProviders();
        dialog.Close();
        LoadSamples();
        SetAccounts(null);
        SwitchTo(Section.Accounts);
        if (tiles.Children.Count != 12 || Selected == null) throw new InvalidOperationException();
        var first = tiles.Children[0];
        Status();
        if (tiles.Children[0] != first) throw new InvalidOperationException();
        var editor = new AppearanceWindow(Items[1], preferences.For(Items[1]));
        editor.Show(this); editor.Close();
        ApplyAppearance(Items[1], new Appearance("Oficina", 8, true));
        findAccount.Text = "oficina";
        Status();
        if (tiles.Children.Count != 1 || Selected != Items[1] || Caption(Items[1]) != "Oficina") throw new InvalidOperationException();
        findAccount.Clear(); Status();
        if (tiles.Children[0] != cards[Items[1]].Button) throw new InvalidOperationException();
        findAccount.Text = "estudio";
        Status();
        if (tiles.Children.Count != 1 || Selected != Items[1]) throw new InvalidOperationException();
        SwitchTo(Section.Inbox);
        if (Selected != null || list.ItemCount != 96) throw new InvalidOperationException();
        SwitchTo(Section.Accounts);
        OpenInbox(Items[1]);
        if (Selected != Items[1] || list.ItemCount != 8) throw new InvalidOperationException();
        account.SelectedIndex = 1;
        SwitchTo(Section.Unread);
        if (list.ItemCount == 0 || list.Items.Cast<Letter>().Any(m => !m.Unread || m.Account != Selected)) throw new InvalidOperationException();
        list.SelectedIndex = 0;
        if (reader.Children.Last() is not SelectableTextBlock) throw new InvalidOperationException();
        search.Text = "sin coincidencia alguna";
        Reload();
        if (list.ItemCount != 0) throw new InvalidOperationException();
        CheckWorkspaceReuse();
        Console.WriteLine("Bundle Mail: inicio, vinculación, cuentas, filtros y lectura correctos.");
    }
}
