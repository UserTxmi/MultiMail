namespace MultiMail;

internal sealed partial class MainWindow
{
    // Local-only preview. No sample account is registered with the scheduler or vault.
    private void LoadSamples()
    {
        string[] aliases = ["personal", "estudio", "proyectos", "equipo", "compras", "viajes", "trabajo", "eventos", "fotos", "cursos", "noticias", "archivo"];
        string[] senders = ["Clara Mendoza", "Estudio Norte", "Tomás Vidal", "Lucía Herrera", "Club de montaña", "Casa del Libro", "Mara Ríos", "Nicolás Santos"];
        string[] subjects = ["Itinerario del fin de semana", "Nueva propuesta de diseño", "Reunión del viernes", "Fotos del viaje al sur", "Próximas salidas de otoño", "Llegó tu pedido", "Notas de la presentación", "Presupuesto actualizado"];
        var now = DateTimeOffset.Now;
        samples = aliases.Select((name, i) => new Account(new Guid(i, 0, 0, new byte[8]), name + "@example.org", "imap.example.org", 993)).ToArray();
        for (int i = 0; i < samples.Count; i++)
        {
            var a = samples[i];
            cache[a.Id] = Enumerable.Range(0, 8).Select(j => new Letter(a, 1, (uint)j + 1,
                now.AddMinutes(-j * 48 - i * 7 - 3), senders[(i + j) % 8], subjects[(i + j) % 8], j < (3 + 5 * i) % 9)).ToArray();
            states[a.Id] = "Vista previa local · Sin conexión";
        }
    }

    // The check runs against local samples only; opening a tab must not recreate
    // its controls, steal selection, or retain cards for accounts that disappeared.
    private void CheckWorkspaceReuse()
    {
        var preview = new MainWindow(profile, demo: true);
        try
        {
            if (preview.welcome.Content != null || preview.inbox.Content != null || preview.mailTools != null ||
                preview.gallery.Content == null || preview.accountTools == null)
                throw new InvalidOperationException("Demo constructed an inactive page.");

            var initial = preview.tabs.Select(b => b.Content).ToArray();
            var galleryRoot = preview.gallery.Content;
            var first = preview.cards[preview.Items[0]].Button;
            for (int i = 0; i < 8; i++)
            {
                preview.SwitchTo(Section.Unread);
                preview.SwitchTo(Section.Accounts);
            }
            if (!preview.tabs.Select(b => b.Content).SequenceEqual(initial) ||
                preview.gallery.Content != galleryRoot || preview.cards[preview.Items[0]].Button != first)
                throw new InvalidOperationException("Tab or card content was replaced.");

            preview.OpenInbox(preview.Items[0]);
            preview.list.SelectedIndex = 0;
            var rows = preview.list.ItemsSource;
            var message = preview.reader.Children.Last();
            preview.Reload();
            if (preview.list.ItemsSource != rows || preview.reader.Children.Last() != message ||
                message is not Avalonia.Controls.SelectableTextBlock)
                throw new InvalidOperationException("An unchanged inbox lost its reading state.");

            var many = Enumerable.Range(1, 100).Select(i => Account.Create($"local{i:D3}@example.invalid", "fixture.invalid", 993)).ToArray();
            preview.samples = many;
            preview.SwitchTo(Section.Accounts);
            preview.SetAccounts(null);
            if (preview.tiles.Children.Count != 100 || preview.cards.Count != 100 || first.Parent != null)
                throw new InvalidOperationException("Stale cards after roster change.");
            preview.findAccount.Text = "local100";
            preview.Status();
            if (preview.tiles.Children.Count != 1 || preview.Selected != many[99])
                throw new InvalidOperationException("Large gallery filter.");
            preview.samples = [];
            preview.SetAccounts(null);
            if (!preview.welcome.IsVisible || preview.tiles.Children.Count != 0 || preview.cards.Count != 0 ||
                preview.inspector.Children.Count != 0 || preview.Selected != null)
                throw new InvalidOperationException("Removing the last account retained gallery state.");

            var thumb = new Views.CoverThumbnail("cover1.jpg");
            void Size(double width, double height)
            {
                var size = new Avalonia.Size(width, height);
                thumb.Measure(size); thumb.Arrange(new Avalonia.Rect(size));
            }
            Size(40, 40);
            var small = (Avalonia.Media.Imaging.Bitmap)thumb.Source!;
            Size(550, 300);
            if (small.PixelSize.Width != 80 || thumb.Source is not Avalonia.Media.Imaging.Bitmap large ||
                large.PixelSize.Width < 550 || large == small)
                throw new InvalidOperationException("Cover did not adapt to the rendered size.");
            Size(40, 40);
            if (thumb.Source != small) throw new InvalidOperationException("Live thumbnail was not reused.");
            // Reused covers can share a right-sized tile; a unique cover can retain its lazy original.
            thumb.SharedTile = true;
            Size(204, 108);
            if (((Avalonia.Media.Imaging.Bitmap)thumb.Source!).PixelSize.Width != 320)
                throw new InvalidOperationException("Repeated card failed to use its shared tier.");
            thumb.SharedTile = false;
            Size(204, 108);
            if (((Avalonia.Media.Imaging.Bitmap)thumb.Source!).PixelSize.Width <= 320)
                throw new InvalidOperationException("Unique card was unnecessarily decoded into a second tier.");
            var host = new Avalonia.Controls.Window { Width = 120, Height = 100, ShowInTaskbar = false, Content = thumb };
            try
            {
                const double side = 40;
                host.Show(this);
                Size(side, side);
                var scale = host.RenderScaling;
                // Filling a square with a 20:11 cover needs this many source pixels before cropping.
                double deviceWidth = side * (20d / 11) * scale;
                int expectedWidth = deviceWidth <= 80 ? 80 : deviceWidth <= 160 ? 160 : large.PixelSize.Width;
                if (Avalonia.Controls.TopLevel.GetTopLevel(thumb) != host ||
                    thumb.Source is not Avalonia.Media.Imaging.Bitmap attached || attached.PixelSize.Width != expectedWidth)
                    throw new InvalidOperationException(FormattableString.Invariant(
                        $"Attached cover did not resolve to {expectedWidth}px at {scale:G}x."));

                host.Content = null;
                if (thumb.Source != null) throw new InvalidOperationException("Detached thumbnail kept decoded artwork.");
                host.Content = thumb;
                Size(side, side);
                if (Avalonia.Controls.TopLevel.GetTopLevel(thumb) != host ||
                    host.RenderScaling != scale || thumb.Source != attached)
                    throw new InvalidOperationException("Reattached cover did not reacquire its artwork.");
                Console.WriteLine(FormattableString.Invariant(
                    $"Bundle Mail: miniatura a escala efectiva {scale:G}x, {attached.PixelSize.Width}px; liberación y reutilización correctas."));
            }
            finally { host.Close(); }
            Console.WriteLine("Bundle Mail: vistas diferidas, navegación estable, 100 tarjetas y miniaturas correctas.");
        }
        finally { preview.Close(); }
    }

    private static string SampleText(Letter letter) => letter.Subject == "Itinerario del fin de semana"
        ? "Hola,\n\nYa tenemos todo listo para la escapada. Salimos el sábado a las 8 desde la plaza y seguimos el sendero hasta la laguna.\n\nSi el tiempo acompaña, podemos quedarnos a ver el atardecer desde el mirador. Llevá algo de abrigo y la cámara.\n\n¡Nos vemos!\nClara"
        : $"Hola,\n\nTe escribo por el tema de hoy: {letter.Subject.ToLowerInvariant()}. ¿Podemos revisar los detalles esta tarde?\n\nGracias,\n{letter.Sender}";

    internal async Task CheckHistoryAsync()
    {
        // Exercise a second, unopened window. Its scheduler never starts and it has no vault access.
        var a = Account.Create("preview@example.org", "fixture.invalid", 993);
        var path = Path.Combine(profile.ProfileDirectory, "history-check");
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, "accounts.json"),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes([a], ProfileJson.Default.AccountArray));
        using var isolated = new Accounts(path, new OfflineVault());
        var window = new MainWindow(isolated);
        try { await window.VerifyHistoryAsync(a); }
        finally { window.Close(); }
    }

    private sealed class OfflineVault : IVault
    {
        public Task StoreAsync(Guid id, string secret, CancellationToken ct) => throw new InvalidOperationException();
        public Task<string> ReadAsync(Guid id, CancellationToken ct) => throw new InvalidOperationException();
        public Task DeleteAsync(Guid id, CancellationToken ct) => throw new InvalidOperationException();
    }

    private async Task VerifyHistoryAsync(Account a)
    {
        var rows = Enumerable.Range(1, 53).Reverse().Select(i => new Letter(a, 42, (uint)i,
            DateTimeOffset.UnixEpoch.AddMinutes(i), "Prueba", $"Informe {i}", true)).ToArray();
        var ct = closed.Token;
        await profile.Mail.StoreAsync(a, "INBOX", new(42, 53, rows[..50]), 0, ct);
        await profile.Mail.StoreAsync(a, "INBOX", new(42, 53, rows[50..]), 50, ct);
        await profile.Mail.SaveBodyAsync(rows[^1], "Copia sin conexión", ct);
        SetAccounts(a.Id);
        SwitchTo(Section.Inbox);
        await RestoreMailAsync();
        totalsByAccount[a.Id] = 53; UpdateNavigation();
        if (list.ItemCount != 50 || !navigationBar.IsVisible || !next.IsEnabled) throw new InvalidOperationException("Cached inbox");
        search.Text = "Informe";
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        searching?.Cancel();
        await SearchLocalAsync(a, "Informe", []);
        if (!moreHits || list.ItemCount != 50) throw new InvalidOperationException("History page one");
        searchOffset = 50;
        await SearchLocalAsync(a, "Informe", []);
        if (moreHits || list.ItemCount != 3 || list.Items.Cast<Letter>().Last() != rows[^1])
            throw new InvalidOperationException("History page two");
        await ReadAsync(rows[^1]);
        if (reader.Children.Last() is not Avalonia.Controls.SelectableTextBlock { Text: "Copia sin conexión" })
            throw new InvalidOperationException("Cached body");
        string notice = "Información:\nhttps://example.invalid/news <https://redirect.invalid/path?key=" + new string('x', 150) + ">";
        await profile.Mail.SaveBodyAsync(rows[^1], notice, ct);
        await ReadAsync(rows[^1]);
        var body = (Avalonia.Controls.SelectableTextBlock)reader.Children.Last();
        var toggle = (Avalonia.Controls.Button)reader.Children[^2];
        void CheckCompact()
        {
            body.Measure(new Avalonia.Size(265, double.PositiveInfinity));
            body.SelectAll();
            if (body.SelectedText != notice[..notice.IndexOf('?')] + "…>") throw new InvalidOperationException("Compact links");
        }
        CheckCompact();
        toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        if (body.Text != notice) throw new InvalidOperationException("Expanded links");
        toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        CheckCompact();
        Console.WriteLine("Bundle Mail: enlaces compactos, selección y texto completo sin conexión correctos.");
        Console.WriteLine("Bundle Mail: restauración local y búsqueda paginada correctas.");
    }
}
