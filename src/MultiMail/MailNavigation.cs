using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using MultiMail.MessageContent;
using static MultiMail.Views;

namespace MultiMail;

internal sealed partial class MainWindow
{
    private readonly Dictionary<Guid, int> totalsByAccount = new();
    private CancellationTokenSource? navigating, searching, downloading;
    private string folderName = "INBOX";
    private MailPage? otherPage;
    private int skip, searchOffset;
    private bool moreHits, cacheIssue;
    private Control navigationBar = null!;
    private Button folders = null!, previous = null!, next = null!;
    private readonly TextBlock position = Single("", 12, color: Muted);

    private Control Navigation()
    {
        folders = Button("", () => _ = ListFoldersAsync());
        folders.HorizontalAlignment = HorizontalAlignment.Stretch;
        previous = Button("‹", () => ChangePage(-1));
        next = Button("›", () => ChangePage(1));
        ToolTip.SetTip(previous, "Página anterior"); ToolTip.SetTip(next, "Página siguiente");
        var bar = Columns("*,Auto,Auto,Auto", folders, position, previous, next);
        bar.ColumnSpacing = 6; bar.Margin = new Thickness(0, 0, 0, 7);
        return navigationBar = bar;
    }

    private void UpdateNavigation()
    {
        bool local = !string.IsNullOrWhiteSpace(search.Text);
        bool single = InboxFilter is { Removing: false };
        navigationBar.IsVisible = samples == null && (single || local);
        if (!navigationBar.IsVisible) return;
        var name = !single ? "Todas las cuentas" : folderName == "INBOX" ? "Recibidos" : folderName;
        folders.Content = Single(single ? "▾  " + name : name, 13, true);
        folders.IsEnabled = single && navigating == null;
        ToolTip.SetTip(folders, single ? $"Carpetas · {name}" : name);
        int total = otherPage?.Total ?? totalsByAccount.GetValueOrDefault(InboxFilter?.Id ?? Guid.Empty);
        position.Text = navigating != null ? "Consultando…" : local ? $"Local · {searchOffset / 50 + 1}" :
            total == 0 ? "" : $"{skip + 1}–{Math.Min((long)skip + 50, total)} / {total}";
        previous.IsEnabled = navigating == null && (local ? searchOffset : skip) > 0;
        next.IsEnabled = navigating == null && (local ? moreHits && searching == null : (long)skip + 50 < total);
    }

    private void ResetFolder()
    {
        navigating?.Cancel(); navigating = null;
        folders.ContextMenu?.Close(); folders.ContextMenu = null;
        downloading?.Cancel();
        folderName = "INBOX"; otherPage = null; skip = searchOffset = 0; moreHits = false;
    }

    private IEnumerable<Letter> VisibleLetters()
    {
        if (otherPage != null) return otherPage.Letters;
        var filter = InboxFilter;
        return cache.Where(e => filter == null || e.Key == filter.Id).SelectMany(e => e.Value);
    }

    private void ChangePage(int direction)
    {
        if (!string.IsNullOrWhiteSpace(search.Text))
        {
            searchOffset = Math.Max(0, searchOffset + direction * 50);
            Reload();
        }
        else if (InboxFilter is { } a) _ = NavigateAsync(a, folderName, Math.Max(0, skip + direction * 50));
    }

    private async Task ListFoldersAsync()
    {
        if (InboxFilter is not { Removing: false } a || navigating != null || samples != null) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        navigating = stop; UpdateNavigation();
        try
        {
            var password = await profile.PasswordAsync(a, stop.Token);
            var names = await Task.Run(() => imap.FoldersAsync(a, password, stop.Token));
            if (stop.IsCancellationRequested || InboxFilter != a) return;
            var menu = new ContextMenu();
            foreach (var item in names.Where(f => !f.Name.Any(char.IsControl)).OrderBy(f => f.Name != "INBOX").ThenBy(f => f.Name))
            {
                var choice = new MenuItem { Header = item.Name == "INBOX" ? "Recibidos · INBOX" : item.Name };
                choice.Click += (_, _) => { if (InboxFilter == a) _ = NavigateAsync(a, item.Name, 0); };
                menu.Items.Add(choice);
            }
            navigating = null; UpdateNavigation();
            folders.ContextMenu = menu;
            menu.Open(folders);
        }
        catch (Exception ex) { if (!stop.IsCancellationRequested) status.Text = Error(ex); }
        finally { if (navigating == stop) { navigating = null; UpdateNavigation(); } }
    }

    private async Task NavigateAsync(Account a, string name, int offset)
    {
        if (managing || samples != null || a.Removing || navigating != null || InboxFilter != a) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        navigating = stop; UpdateNavigation();
        try
        {
            var password = await profile.PasswordAsync(a, stop.Token);
            var page = await Task.Run(() => imap.PageAsync(a, password, name, offset, stop.Token));
            if (stop.IsCancellationRequested || InboxFilter != a) return;
            if (offset > 0 && (page.Total != (otherPage?.Total ?? totalsByAccount.GetValueOrDefault(a.Id)) ||
                page.Validity != VisibleLetters().FirstOrDefault()?.Validity))
            {
                navigating = null;
                await NavigateAsync(a, name, 0);
                return;
            }
            await RememberAsync(a, name, page, offset, stop.Token);
            if (stop.IsCancellationRequested || InboxFilter != a) return;
            if (name == "INBOX" && offset == 0) { cache[a.Id] = page.Letters; totalsByAccount[a.Id] = page.Total; }
            otherPage = name == "INBOX" && offset == 0 ? null : page;
            folderName = name; skip = offset;
            search.Clear(); list.SelectedItem = null;
            SwitchTo(section);
        }
        catch (Exception ex) { if (!stop.IsCancellationRequested) status.Text = Error(ex); }
        finally { if (navigating == stop) { navigating = null; UpdateNavigation(); } }
    }

    private async Task RememberAsync(Account a, string folder, MailPage page, int offset, CancellationToken ct)
    {
        try { await profile.Mail.StoreAsync(a, folder, page, offset, ct); cacheIssue = false; }
        catch (Exception) { if (!ct.IsCancellationRequested) cacheIssue = true; }
    }

    private async Task RestoreMailAsync()
    {
        var accounts = Items.Where(a => !a.Removing).ToArray();
        if (accounts.Length == 0) return;
        try
        {
            foreach (var a in accounts)
            {
                var rows = await profile.Mail.FindAsync([a], a, "INBOX", "", false, 50, 0, closed.Token);
                if (rows.Length > 0 && Items.Contains(a) && cache.TryAdd(a.Id, rows))
                    states.TryAdd(a.Id, "Copia local · Pendiente de actualización.");
            }
        }
        catch (Exception) { if (!closed.IsCancellationRequested) cacheIssue = true; }
        if (!closed.IsCancellationRequested) Reload();
    }

    private async Task SearchLocalAsync(Account? filter, string query, List<Letter> fallback)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        searching = stop; moreHits = false; UpdateNavigation();
        try
        {
            await Task.Delay(180, stop.Token);
            var hits = await profile.Mail.FindAsync(Items, filter, folderName, query, section == Section.Unread, 51, searchOffset, stop.Token);
            if (stop.IsCancellationRequested) return;
            moreHits = hits.Length > 50;
            ShowRows(hits.Take(50).ToList(), filter, query);
        }
        catch (Exception) { if (!stop.IsCancellationRequested) { cacheIssue = true; ShowRows(fallback, filter, query); } }
        finally { if (searching == stop) { searching = null; UpdateNavigation(); } }
    }

    private Button DownloadButton(Letter letter, AttachmentInfo file)
    {
        var button = Button("", () => _ = DownloadAsync(letter, file));
        button.Content = Single($"Guardar · {file.FileName}", 13, true);
        ToolTip.SetTip(button, $"{file.FileName} · {file.MimeType} · Máximo 8 MiB decodificados");
        return button;
    }

    private async Task DownloadAsync(Letter letter, AttachmentInfo file)
    {
        if (downloading != null || list.SelectedItem as Letter != letter || samples != null) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        downloading = stop;
        try
        {
            var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"Guardar {file.FileName} en…" });
            using var folder = selected.FirstOrDefault();
            if (folder == null || stop.IsCancellationRequested || !Items.Contains(letter.Account)) return;
            var directory = folder.TryGetLocalPath() ?? throw new IOException();
            status.Text = "Descargando adjunto…";
            var password = await profile.PasswordAsync(letter.Account, stop.Token);
            await Task.Run(() => imap.SaveAsync(letter, password, file, directory, stop.Token));
            status.Text = $"Guardado: {file.FileName}";
        }
        catch (Exception) { if (!stop.IsCancellationRequested) status.Text = "No se guardó el adjunto. Revisá la conexión, el límite de 8 MiB y si el nombre ya existe."; }
        finally { downloading = null; }
    }
}
