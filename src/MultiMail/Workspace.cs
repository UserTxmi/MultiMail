using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Input;
using static MultiMail.Views;

namespace MultiMail;

internal sealed partial class MainWindow
{
    private Section section;
    private readonly Button[] tabs = new Button[3];
    private readonly TextBlock[] totals = new TextBlock[3];
    private readonly TextBlock health = Label("", 12);
    private readonly TextBlock emptyList = Tone("", Muted);
    private readonly TextBox findAccount = SearchBox("Buscar cuenta o servidor");
    private readonly WrapPanel tiles = new() { ItemSpacing = 10, LineSpacing = 10 };
    private sealed record AccountCard(Button Button, Border Outline, Border Indicator, TextBlock Unread);
    private readonly Dictionary<Account, AccountCard> cards = new();
    private (Account Account, string State, int Total, int Unread)? inspectorState;
    private readonly ScrollViewer readerScroll = new();
    private readonly StackPanel inspector = new() { Margin = new Thickness(18), Spacing = 14 };
    private readonly ContentControl welcome = new(), inbox = new(), gallery = new();
    private Grid mailTools = null!, accountTools = null!;
    private Border toolbarFrame = null!, indicators = null!;
    private readonly TextBlock emptyAccounts = Tone("No se encontraron cuentas", Muted);
    private readonly TextBlock sortLabel = Label("Más recientes", 13);
    private readonly TextBlock orderLabel = Label("Original", 13);
    private bool oldestFirst, byName;
    private int tileWidth = 212;

    private Control BuildWorkspace()
    {
        var logo = Picture("carbon-logo-dark.png"); logo.Width = 146; logo.Height = 39;
        var nav = Row(); nav.Spacing = 4; nav.VerticalAlignment = VerticalAlignment.Bottom;
        foreach (var target in Enum.GetValues<Section>())
        {
            int index = (int)target;
            var button = Button("", () => SwitchTo(target));
            button.CornerRadius = new CornerRadius(6, 6, 0, 0);
            button.Height = 39; button.Padding = new Thickness(12, 0);
            tabs[index] = button; totals[index] = Label("", 12, true);
            nav.Children.Add(button);
        }
        indicators = Frame(health, Field, new Thickness(10, 5));
        indicators.VerticalAlignment = VerticalAlignment.Center;
        SizeChanged += (_, _) => indicators.IsVisible = Bounds.Width >= 1020 || samples != null;
        var commands = Row(indicators, add);
        commands.VerticalAlignment = VerticalAlignment.Center;
        var header = Columns("Auto,Auto,*,Auto", logo, nav, new Border(), commands);
        header.ColumnSpacing = 22; header.Height = 54;
        var bar = new Border { Background = Bar, BorderBrush = Lime, BorderThickness = new Thickness(0, 0, 0, 2),
            Child = header, Padding = new Thickness(16, 0) };

        sortLabel.Text = oldestFirst ? "Más antiguos" : "Más recientes";
        orderLabel.Text = byName ? "Por nombre" : "Original";
        var sortMail = Button("", () => { oldestFirst = !oldestFirst; sortLabel.Text = oldestFirst ? "Más antiguos" : "Más recientes"; Reload(); });
        sortMail.Content = Row(Glyph(SortPath), sortLabel);
        mailTools = Columns("5*,4*,Auto", search, account, sortMail); mailTools.ColumnSpacing = 10;

        var order = Button("", () => { byName = !byName; orderLabel.Text = byName ? "Por nombre" : "Original"; UpdateGallery(); });
        order.Content = Row(Glyph(SortPath), orderLabel);
        var sizes = Row(); sizes.Spacing = 2;
        foreach (var (name, width) in new[] { ("S", 158), ("M", 212), ("L", 300) })
        {
            var size = Button(name, () =>
            {
                tileWidth = width;
                foreach (var b in sizes.Children.Cast<Button>()) b.Foreground = Equals(b.Content, name) ? Lime : Muted;
                FitTiles();
            });
            size.Foreground = tileWidth == width ? Lime : Muted;
            ToolTip.SetTip(size, $"Tamaño de tarjetas: {name}");
            sizes.Children.Add(size);
        }
        accountTools = Columns("*,Auto,Auto", findAccount, order, sizes); accountTools.ColumnSpacing = 10;
        findAccount.TextChanged += (_, _) => { if (section == Section.Accounts) Status(); };
        var modeTools = new Grid { Children = { mailTools, accountTools } };
        var toolbar = Columns("*,Auto", modeTools, refresh); toolbar.ColumnSpacing = 10;
        toolbarFrame = new Border { Padding = new Thickness(15, 10), BorderBrush = Stroke, BorderThickness = new Thickness(0, 0, 0, 1), Child = toolbar };

        emptyList.HorizontalAlignment = emptyAccounts.HorizontalAlignment = HorizontalAlignment.Center;
        list.Resources["SystemControlHighlightListAccentLowBrush"] = Brush.Parse("#354337");
        list.Resources["SystemControlHighlightListAccentMediumBrush"] = Brush.Parse("#40513E");
        list.Resources["SystemControlHighlightListAccentHighBrush"] = Brush.Parse("#495D42");
        list.Resources["ListBoxItemPadding"] = new Thickness(8, 5);
        list.Background = Brush.Parse("#20252C");
        readerScroll.Content = reader;
        var navigation = Navigation();
        DockPanel.SetDock(navigation, Dock.Top);
        var left = new DockPanel { Margin = new Thickness(8), Children = { navigation, new Grid { Children = { list, emptyList } } } };
        var divider = new GridSplitter { Width = 4, Background = Stroke, ResizeDirection = GridResizeDirection.Columns };
        var split = Columns("5*,4,6*", left, divider, readerScroll);
        split.ColumnDefinitions[0].MinWidth = 330; split.ColumnDefinitions[2].MinWidth = 300;
        inbox.Content = split;
        var scroller = new ScrollViewer { Content = tiles, Padding = new Thickness(14) };
        tiles.SizeChanged += (_, _) => FitTiles();
        var grid = new Grid { Background = Brush.Parse("#21262D"), Children = { scroller, emptyAccounts } };
        gallery.Content = Columns("*,1,332", grid, new Border { Background = Stroke }, new ScrollViewer { Content = inspector });
        welcome.Content = WelcomePanel();
        foreach (var page in new[] { gallery, inbox, welcome })
        {
            page.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            page.VerticalContentAlignment = VerticalAlignment.Stretch;
        }
        var pages = new Grid { Children = { inbox, gallery, welcome } };
        var foot = Columns("*,Auto,Auto", status, count, Row(Glyph(LockPath, Muted, 14), Tone("Solo lectura", Muted, 12)));
        foot.ColumnSpacing = 24;
        var footer = new Border { Child = foot, Background = Bar, Padding = new Thickness(16, 7),
            BorderBrush = Stroke, BorderThickness = new Thickness(0, 1, 0, 0) };
        var root = new DockPanel { Background = Surface, Children = { bar, footer, toolbarFrame, pages } };
        DockPanel.SetDock(bar, Dock.Top); DockPanel.SetDock(footer, Dock.Bottom); DockPanel.SetDock(toolbarFrame, Dock.Top);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control && Items.Count > 0)
            {
                var field = section == Section.Accounts ? findAccount : search;
                field.Focus(); field.SelectAll(); e.Handled = true;
            }
            if (e.Key == Key.F5 && refresh.IsEnabled) { Refresh(); e.Handled = true; }
        };
        return root;
    }

    private void SwitchTo(Section next)
    {
        searchOffset = 0;
        if (next == Section.Accounts) { navigating?.Cancel(); downloading?.Cancel(); }
        section = next;
        for (var i = 0; i < tabs.Length; i++)
        {
            bool active = (int)section == i;
            var color = active ? Ink : Brushes.White;
            var (title, icon) = i switch { 0 => (folderName == "INBOX" ? "Recibidos" : "Carpeta", InboxPath), 1 => ("Sin leer", MailPath), _ => ("Cuentas", GridPath) };
            tabs[i].Background = active ? Lime : PanelFill;
            tabs[i].Resources["ButtonBackgroundPointerOver"] = active ? Brush.Parse("#D7FF93") : Stroke;
            tabs[i].Resources["ButtonBackgroundPressed"] = active ? Lime : PanelFill;
            tabs[i].BorderBrush = active ? Lime : Stroke;
            totals[i] = Tone("", active ? Ink : Muted, 12, true);
            tabs[i].Content = Row(Glyph(icon, color, 17), Tone(title, color, 14, true), totals[i]);
        }
        Reload();
    }

    private string AccountState(Account a) => a.Removing ? "Limpieza pendiente. Volvé a desvincular para reintentar." :
        running.ContainsKey(a.Id) ? "Consultando Recibidos…" : states.GetValueOrDefault(a.Id, "Esperando la primera revisión.");

    private void UpdateWorkspace()
    {
        welcome.IsVisible = Items.Count == 0;
        inbox.IsVisible = !welcome.IsVisible && section != Section.Accounts;
        gallery.IsVisible = !welcome.IsVisible && section == Section.Accounts;
        accountTools.IsVisible = gallery.IsVisible; mailTools.IsVisible = inbox.IsVisible;
        toolbarFrame.IsVisible = !welcome.IsVisible;
        if (gallery.IsVisible) UpdateGallery();
        var a = Selected;
        refresh.IsVisible = samples == null;
        add.IsVisible = samples == null;
        indicators.IsVisible = Bounds.Width >= 1020 || samples != null;
        remove.IsEnabled = samples == null && a != null;
        repair.IsEnabled = samples == null && a is { Removing: false } && !running.ContainsKey(a.Id);
        refresh.IsEnabled = repair.IsEnabled || samples == null && inbox.IsVisible && a == null && roster.Count > paused.Count;
        UpdateNavigation();
        var rows = VisibleLetters();
        totals[0].Text = rows.Count().ToString(); totals[1].Text = rows.Count(m => m.Unread).ToString();
        totals[2].Text = Items.Count.ToString();
        var issues = paused.Count + delayed.Count + Items.Count(x => x.Removing);
        health.Text = samples != null ? "Demostración local" : running.Count > 0 ? $"Consultando {running.Count}…" :
            issues > 0 ? $"{issues} con incidencias" : Items.Count == 0 ? "Sin cuentas" : "Cada 4 min";
        health.Foreground = issues > 0 ? Warning : Lime;
    }

    private void FitTiles()
    {
        var width = tiles.Bounds.Width;
        if (width < 1) return;
        int columns = Math.Max(1, (int)Math.Round((width + 10) / (tileWidth + 10), MidpointRounding.AwayFromZero));
        tiles.ItemWidth = Math.Floor((width + 10) / columns) - 10;
        tiles.ItemHeight = Math.Round(tiles.ItemWidth * .56);
    }

    private void UpdateGallery()
    {
        if (section != Section.Accounts || Items.Count == 0) return;
        var query = findAccount.Text?.Trim() ?? "";
        var visible = Items.Where(a => WithAlias(a, a.Display).Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => preferences.For(a).Favorite);
        if (byName) visible = visible.ThenBy(Caption, StringComparer.OrdinalIgnoreCase);
        var matches = visible.ToArray();
        if (inspected == null || !matches.Contains(inspected)) inspected = matches.FirstOrDefault();
        var buttons = new List<Button>(matches.Length);
        foreach (var a in matches)
        {
            if (!cards.TryGetValue(a, out var card)) cards[a] = card = Tile(a);
            card.Outline.BorderBrush = inspected == a ? Lime : card.Button.IsPointerOver ? Muted : Stroke;
            card.Indicator.Background = paused.Contains(a.Id) || delayed.Contains(a.Id) || a.Removing ? Warning : Lime;
            card.Unread.Text = cache.TryGetValue(a.Id, out var letters) ? letters.Count(m => m.Unread).ToString() : "–";
            ToolTip.SetTip(card.Button, a.Display + "\n" + AccountState(a));
            buttons.Add(card.Button);
        }
        if (!tiles.Children.SequenceEqual<Control>(buttons))
        {
            tiles.Children.Clear();
            tiles.Children.AddRange(buttons);
            FitTiles();
        }
        emptyAccounts.IsVisible = matches.Length == 0;
        count.Text = $"{matches.Length} de {Items.Count} cuentas";
        if (inspected is not { } current)
        {
            inspector.Children.Clear(); inspectorState = null;
            return;
        }
        var batch = cache.GetValueOrDefault(current.Id, []);
        var unread = batch.Count(m => m.Unread);
        var state = (current, AccountState(current), batch.Length, unread);
        if (inspectorState == state) return;
        inspectorState = state;
        inspector.Children.Clear();
        var cover = Frame(Cover(current), PanelFill, default); cover.Height = 164;
        var open = ActionButton("Abrir Recibidos", InboxPath, () => OpenInbox(current), true);
        open.HorizontalAlignment = HorizontalAlignment.Stretch; open.IsEnabled = !current.Removing;
        var problem = paused.Contains(current.Id) || delayed.Contains(current.Id) || current.Removing;
        var info = new StackPanel { Spacing = 10, Children =
        {
            Row(Glyph(LockPath, Muted, 16), Label(current.Provider == null ? "IMAP · TLS" : "OAuth · Solo lectura", 13, true)),
            Tone(current.Endpoint, Muted),
            new Separator(),
            Row(Glyph(ClockPath, Muted, 16), Label("Sincronización", 13, true)),
            Tone(AccountState(current), problem ? Warning : Muted),
        }};
        inspector.Children.Add(cover);
        inspector.Children.Add(Label(Caption(current), 17, true));
        if (preferences.For(current).Alias.Length > 0) inspector.Children.Add(Tone(current.User, Muted));
        inspector.Children.Add(Row(Dot(Lime), Label($"{unread} sin leer", 13), Tone($"·   {batch.Length} mensajes", Muted)));
        inspector.Children.Add(open);
        var edit = ActionButton("Personalizar", EditPath, () => _ = CustomizeAsync(current));
        edit.HorizontalAlignment = HorizontalAlignment.Stretch;
        inspector.Children.Add(edit);
        inspector.Children.Add(Frame(info, PanelFill, new Thickness(14)));
        if (samples == null)
        {
            var action = current.Provider == null ? "Cambiar clave" : "Volver a autorizar";
            repair.Content = Row(Glyph(LockPath, Brushes.White, 16), Tone(action, Brushes.White, 13, true));
            Avalonia.Automation.AutomationProperties.SetName(repair, action);
            repair.HorizontalAlignment = remove.HorizontalAlignment = HorizontalAlignment.Stretch;
            inspector.Children.Add(repair); inspector.Children.Add(remove);
        }
        else inspector.Children.Add(Tone("Datos de ejemplo. Esta vista funciona sin conexión y no utiliza el llavero.", Muted));
    }

    private void OpenInbox(Account a)
    {
        if (a.Removing) return;
        ResetFolder();
        account.SelectedIndex = Items.ToList().IndexOf(a) + 1;
        search.Clear();
        SwitchTo(Section.Inbox);
    }

    private AccountCard Tile(Account a)
    {
        var button = Button("", () => { inspected = a; Status(); });
        button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = button.VerticalContentAlignment = VerticalAlignment.Stretch;
        button.Padding = default; button.BorderThickness = default;
        var shade = new LinearGradientBrush { StartPoint = RelativePoint.TopLeft, EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new(Color.Parse("#00091016"), 0.35), new(Color.Parse("#ED090F17"), 1) } };
        var name = Single(Caption(a), 13, true); name.VerticalAlignment = VerticalAlignment.Bottom; name.Margin = new Thickness(11, 9);
        var dot = Dot(Lime);
        var unread = Label("", 12, true);
        var badge = Frame(Columns("Auto,Auto", new Border { Child = dot, Margin = new Thickness(0, 0, 6, 0) }, unread),
            Brush.Parse("#DC111821"), new Thickness(7, 3), 4);
        badge.HorizontalAlignment = HorizontalAlignment.Right; badge.VerticalAlignment = VerticalAlignment.Top; badge.Margin = new Thickness(8);
        var content = new Grid { Children = { Cover(a), new Border { Background = shade }, name, badge } };
        if (preferences.For(a).Favorite)
        {
            var star = Frame(Glyph(StarPath, Lime, 15), Field, new Thickness(4));
            star.HorizontalAlignment = HorizontalAlignment.Left; star.VerticalAlignment = VerticalAlignment.Top;
            star.Margin = new Thickness(8); content.Children.Add(star);
        }
        var frame = Frame(content, Field, default);
        frame.BorderThickness = new Thickness(2); frame.BorderBrush = Selected == a ? Lime : Stroke;
        button.Content = frame;
        button.PointerEntered += (_, _) => frame.BorderBrush = Selected == a ? Lime : Muted;
        button.PointerExited += (_, _) => frame.BorderBrush = Selected == a ? Lime : Stroke;
        button.DoubleTapped += (_, _) => OpenInbox(a);
        Avalonia.Automation.AutomationProperties.SetName(button, a.Display);
        return new AccountCard(button, frame, dot, unread);
    }

    private Control WelcomePanel()
    {
        var start = ActionButton("Agregar cuenta", AddPath, () => _ = LinkAsync(), true);
        start.HorizontalAlignment = HorizontalAlignment.Stretch; start.Height = 40;
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(32), Spacing = 17, Children =
        {
            Tone("BUNDLE MAIL", Lime, 12, true), Label("Todas tus cuentas en una bandeja", 27, true),
            Tone("Conectá tu primera cuenta para leer tus correos desde acá. Podés agregar más cuentas cuando quieras.", Muted, 14),
            start, Row(Glyph(LockPath, Muted, 15), Tone("Clave protegida por el llavero de Linux", Muted, 12))
        }};
        var card = Frame(Columns("*,370", Cover(null), copy), PanelFill, default, 10);
        card.MaxWidth = 920; card.Height = 374; card.Margin = new Thickness(30, 12);
        card.VerticalAlignment = VerticalAlignment.Center;
        return card;
    }

    private Control ReaderPlaceholder()
    {
        var art = Frame(Cover(InboxFilter), PanelFill, default, 8); art.Height = 186;
        return new StackPanel { Spacing = 14, Children = { art, Label("Seleccioná un mensaje", 22, true),
            Tone("El texto se descarga al abrir el correo. El mensaje conserva su estado de lectura en el servidor.", Muted, 14) } };
    }
}
