using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using MultiMail.Core.Scheduling;

namespace MultiMail;

internal sealed record Letter(Account Account, uint Validity, uint Uid, DateTimeOffset Date,
    string Sender, string Subject, bool Unread, string Folder = "INBOX");

internal sealed class ImapReader
{
    private const int TextLimit = 1024 * 1024;
    private const MessageSummaryItems Summary = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags |
        MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate;

    // Manual reads and link validation share the scheduled checks' network budget.
    private readonly SemaphoreSlim global = new(InboxScheduler.MaxActive);
    private readonly Dictionary<string, SemaphoreSlim> providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, SemaphoreSlim> accounts = new();

    private async Task<T> SessionAsync<T>(Account account, string password,
        Func<ImapClient, CancellationToken, Task<T>> read, CancellationToken cancellation)
    {
        SemaphoreSlim individual, provider;
        var host = account.Host.TrimEnd('.');
        lock (providers)
        {
            if (!accounts.ContainsKey(account.Id)) accounts.Add(account.Id, new(1));
            if (!providers.ContainsKey(host)) providers.Add(host, new(InboxScheduler.MaxActivePerProvider));
            individual = accounts[account.Id];
            provider = providers[host];
        }
        SemaphoreSlim[] limits = [individual, provider, global];
        int acquired = 0;
        try
        {
            foreach (var limit in limits)
            {
                await limit.WaitAsync(cancellation);
                acquired++;
            }
            return await ConnectAsync(account, password, read, cancellation);
        }
        finally
        {
            while (acquired > 0) limits[--acquired].Release();
        }
    }

    private static async Task<T> ConnectAsync<T>(Account account, string password,
        Func<ImapClient, CancellationToken, Task<T>> read, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        using var client = new ImapClient { Timeout = 20000 };
        await client.ConnectAsync(account.Host, account.Port, SecureSocketOptions.SslOnConnect, ct);
        await client.AuthenticateAsync(account.User, password, ct);
        var result = await read(client, ct);
        try { await client.DisconnectAsync(true, ct); }
        catch (IOException) { /* The completed read is still valid. */ }
        return result;
    }

    private Task<T> AccessAsync<T>(Account account, string password, string name,
        Func<IMailFolder, CancellationToken, Task<T>> read, CancellationToken cancellation)
    {
        if (string.IsNullOrEmpty(name) || name.Any(char.IsControl)) throw new InvalidDataException();
        return SessionAsync(account, password, async (client, ct) =>
        {
            var inbox = name.Equals("INBOX", StringComparison.OrdinalIgnoreCase);
            var folder = inbox ? client.Inbox : await client.GetFolderAsync(name, ct);
            if (!inbox && folder.FullName != name) throw new InvalidDataException();
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            if (folder.Access != FolderAccess.ReadOnly || folder.UidValidity == 0) throw new InvalidDataException();
            var validity = folder.UidValidity;
            var result = await read(folder, ct);
            if (folder.UidValidity != validity || (!inbox && folder.FullName != name)) throw new InvalidDataException();
            return result;
        }, cancellation);
    }

    private static string Line(string? text, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        return new string(text.Take(320).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
    }

    public Task<Letter[]> RecentAsync(Account account, string password, CancellationToken ct) =>
        AccessAsync(account, password, "INBOX", async (folder, token) =>
        {
            var count = folder.Count;
            if (count == 0) return Array.Empty<Letter>();
            var validity = folder.UidValidity;
            var request = new FetchRequest(Summary);
            var rows = await folder.FetchAsync(Math.Max(0, count - 50), count - 1, request, token);
            if (folder.UidValidity != validity) throw new InvalidDataException();
            return rows.Where(r => r.UniqueId.IsValid && r.Envelope != null)
                .DistinctBy(r => r.UniqueId.Id).TakeLast(50)
                .Select(r => new Letter(account, validity, r.UniqueId.Id,
                    r.InternalDate ?? r.Envelope!.Date ?? DateTimeOffset.UnixEpoch,
                    Line(r.Envelope!.From?.ToString(), "Sin remitente"), Line(r.Envelope.Subject, "Sin asunto"),
                    (r.Flags & MessageFlags.Seen) == 0)).ToArray();
        }, ct);

    public Task<string> ReadAsync(Letter letter, string password, CancellationToken ct) =>
        AccessAsync(letter.Account, password, letter.Folder, async (folder, token) =>
        {
            if (folder.UidValidity != letter.Validity) throw new InvalidDataException();
            var uid = new UniqueId(letter.Validity, letter.Uid);
            var parts = await folder.FetchAsync(new[] { uid },
                new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure), token);
            var match = parts.FirstOrDefault(p => p.UniqueId.Id == letter.Uid);
            if (match == null || folder.UidValidity != letter.Validity) throw new InvalidDataException();
            var part = match.TextBody;
            if (part is null || part.IsAttachment) return "Este correo no incluye una versión en texto plano.";
            if (part.Octets > TextLimit) return "El texto supera el límite de lectura de 1 MiB.";
            using var entity = await folder.GetBodyPartAsync(uid, part, token, new Limit());
            if (folder.UidValidity != letter.Validity) throw new InvalidDataException();
            if (entity is not TextPart { IsPlain: true } text || entity.IsAttachment)
                return "No se encontró una parte de texto plano.";
            var content = text.Text;
            return content.Length > 100_000 ? content[..100_000] + "\n[…] Vista parcial" : content;
        }, ct);

    private sealed class Limit : ITransferProgress
    {
        public void Report(long bytesTransferred, long totalSize) => Report(Math.Max(bytesTransferred, totalSize));
        public void Report(long bytesTransferred)
        {
            if (bytesTransferred > TextLimit + 65536) throw new InvalidDataException();
        }
    }
}
