using MultiMail.Core.Gmail;
using MultiMail.Core.Graph;
using MultiMail.MessageContent;

namespace MultiMail.OAuth;

internal sealed class GoogleInbox(GmailReader reader) : ICloudReader
{
    // Serialize only first-page scans. Reads and pagination still get a turn between GETs.
    private sealed class Inbox(Account account, GmailSnapshot? snapshot = null)
    {
        public readonly Account Account = account;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public GmailSnapshot? Snapshot = snapshot;
    }

    private readonly Dictionary<Guid, Inbox> inboxes = [];

    public void Forget(Guid id) { lock (inboxes) inboxes.Remove(id); }

    public void Linked(Account account, GmailSnapshot snapshot)
    {
        lock (inboxes) inboxes[account.Id] = new(account, snapshot);
    }

    public async Task<(MailPage Page, GmailSnapshot Snapshot)> InitialAsync(Account account, string access, CancellationToken ct)
    {
        var snapshot = await reader.SyncInboxAsync(access, null, ct);
        return (ConvertPage(account, snapshot.Page), snapshot);
    }

    public Task<string> AddressAsync(string access, CancellationToken ct) => reader.AddressAsync(access, ct);

    public async Task<MailPage> InboxAsync(Account account, string access, string? cursor, CancellationToken ct)
    {
        if (account.Provider != Service.Google) throw new InvalidOperationException();
        var page = await reader.InboxAsync(access, 50, cursor, ct);
        return ConvertPage(account, page);
    }

    public async Task<MailPage> ReadPageAsync(Account account, IGmailRequests requests, string? cursor, CancellationToken ct)
    {
        if (account.Provider != Service.Google) throw new InvalidOperationException();
        if (cursor != null) return ConvertPage(account, await reader.ReadPageAsync(requests, 50, cursor, ct));
        Inbox inbox;
        lock (inboxes)
        {
            if (!inboxes.TryGetValue(account.Id, out var found) || found.Account != account)
                inboxes[account.Id] = found = new(account);
            inbox = found;
        }
        await inbox.Gate.WaitAsync(ct);
        try
        {
            lock (inboxes) EnsureCurrent();
            var snapshot = await reader.SyncInboxAsync(requests, inbox.Snapshot, ct);
            var page = ConvertPage(account, snapshot.Page);
            lock (inboxes)
            {
                EnsureCurrent();
                inbox.Snapshot = snapshot;
            }
            return page;
        }
        finally { inbox.Gate.Release(); }

        void EnsureCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (inboxes.GetValueOrDefault(account.Id) != inbox) throw new OperationCanceledException();
        }
    }

    private static MailPage ConvertPage(Account account, MultiMail.Core.Gmail.CloudPage page)
    {
        return new MailPage(1, page.Headers.Count, page.Headers.Select(h => new Letter(account, 1, 0,
            h.Date, h.Sender, h.Subject, h.Unread, RemoteId: h.Id)).ToArray(), page.NextCursor);
    }

    public async Task<CloudContent> BodyAsync(string access, string id, CancellationToken ct)
    {
        var body = await reader.BodyAsync(access, id, ct);
        if (!body.Incomplete) return new(body.Text, body.IsHtml);
        if (body.CanReadOriginal)
        {
            try
            {
                var original = await reader.OriginalAsync(access, id, ct);
                var text = SafeContent.ReadOriginal(original, ct);
                if (!string.IsNullOrWhiteSpace(text)) return new(text, false);
            }
            catch (GmailReadException ex) when (ex.StatusCode == null && ex.RetryAfter == null)
            {
                return new(body.Text, false, "No se pudo recuperar el original de Gmail.");
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or ArgumentException or IOException or NotSupportedException)
            {
                return new(body.Text, false, "El formato del original no se pudo interpretar.");
            }
            return new(body.Text, false, "El original no contiene texto legible dentro de los límites de lectura.");
        }
        return new(body.Text, false, body.Issue switch
        {
            BodyIssue.External => "Gmail entrega el contenido por separado.",
            BodyIssue.Headers => "No se pudo identificar el formato del mensaje.",
            BodyIssue.Encoding => "No se pudo decodificar el texto.",
            BodyIssue.TooLarge => "El texto supera el límite de 512 KiB.",
            BodyIssue.Malformed => "Los datos del cuerpo son inconsistentes.",
            _ => "Gmail no devolvió texto legible en el cuerpo."
        });
    }

    public void Dispose()
    {
        lock (inboxes) inboxes.Clear();
        reader.Dispose();
    }
}

internal sealed class MicrosoftInbox(GraphReader reader) : ICloudReader
{
    public Task<string> AddressAsync(string access, CancellationToken ct) => reader.AddressAsync(access, ct);

    public async Task<MailPage> InboxAsync(Account account, string access, string? cursor, CancellationToken ct)
    {
        if (account.Provider != Service.Microsoft) throw new InvalidOperationException();
        var page = await reader.InboxAsync(access, 50, cursor, ct);
        return new MailPage(1, page.Headers.Count, page.Headers.Select(h => new Letter(account, 1, 0,
            h.Date, h.Sender, h.Subject, h.Unread, RemoteId: h.Id)).ToArray(), page.NextCursor);
    }

    public async Task<CloudContent> BodyAsync(string access, string id, CancellationToken ct)
    {
        var body = await reader.BodyAsync(access, id, ct);
        return new(body.Text, body.IsHtml);
    }

    public void Dispose() => reader.Dispose();
}
