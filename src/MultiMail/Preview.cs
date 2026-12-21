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
