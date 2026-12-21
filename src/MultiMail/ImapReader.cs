using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using MultiMail.Core.Scheduling;
using MultiMail.Core.Imap;
using MultiMail.Folders;
using MultiMail.MessageContent;
using MultiMail.OAuth;

namespace MultiMail;

internal sealed record Letter(Account Account, uint Validity, uint Uid, DateTimeOffset Date,
    string Sender, string Subject, bool Unread, string Folder = "INBOX", string? RemoteId = null);

internal sealed record MailPage(uint Validity, int Total, Letter[] Letters, string? NextCursor = null);
internal sealed record MessageView(string Text, AttachmentInfo[] Attachments, bool Cacheable, string? PreviewReason = null);

internal sealed class NetworkBudget(TimeProvider? time = null)
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly Dictionary<Guid, (long Start, TimeSpan Delay)> deferred = new();
    // Manual reads and link validation share the scheduled checks' network budget.
    private readonly SemaphoreSlim global = new(InboxScheduler.MaxActive);
    private readonly Dictionary<string, SemaphoreSlim> providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, SemaphoreSlim> accounts = new();

    public async Task<T> RunAsync<T>(Account account, Func<Task<T>> run, CancellationToken cancellation)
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
            cancellation.ThrowIfCancellationRequested();
            // A page turn or message open must respect a delay returned by a background sync and vice versa.
            lock (providers)
            {
                if (deferred.TryGetValue(account.Id, out var wait))
                {
                    var remaining = wait.Delay - clock.GetElapsedTime(wait.Start);
                    if (remaining > TimeSpan.Zero) throw new OAuthException(OAuthError.Unavailable, retryAfter: remaining);
                    deferred.Remove(account.Id);
                }
            }
            try { return await run(); }
            catch (Exception error)
            {
                var delay = CloudMail.RetryAfter(error);
                if (delay > TimeSpan.Zero) lock (providers) deferred[account.Id] = (clock.GetTimestamp(), delay);
                throw;
            }
        }
        finally
        {
            while (acquired > 0) limits[--acquired].Release();
        }
    }
}

internal sealed class ImapReader
{
    private const int TextLimit = 1024 * 1024;
    internal const int AttachmentLimit = 8 * 1024 * 1024;
    private const int EncodedLimit = 12 * 1024 * 1024;
    public NetworkBudget Budget { get; } = new();

    private Task<T> SessionAsync<T>(Account account, string password,
        Func<ImapClient, CancellationToken, Task<T>> read, CancellationToken cancellation)
    {
        if (account.Provider != null) throw new InvalidOperationException();
        return Budget.RunAsync(account, () => ConnectAsync(account, password, read, cancellation), cancellation);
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

    public Task<IReadOnlyList<RemoteFolder>> FoldersAsync(Account account, string password, CancellationToken ct) =>
        SessionAsync(account, password, FolderReader.ListAsync, ct);

    public Task<MailPage> PageAsync(Account account, string password, string name, int skip, CancellationToken ct) =>
        AccessAsync(account, password, name, async (folder, token) =>
        {
            var page = await FolderReader.PageAsync(folder, skip, 50, token);
            if (page.Headers.Count != Math.Clamp(page.Total - skip, 0, 50)) throw new InvalidDataException();
            return new MailPage(page.Validity, page.Total, page.Headers.Select(h =>
                new Letter(account, page.Validity, h.Uid, h.Date, h.Sender, h.Subject, h.Unread, name)).ToArray());
        }, ct);

    public async Task<Letter[]> RecentAsync(Account account, string password, CancellationToken ct) =>
        (await PageAsync(account, password, "INBOX", 0, ct)).Letters;

    private static async Task<IMessageSummary> StructureAsync(IMailFolder folder, UniqueId uid, CancellationToken ct)
    {
        if (folder.UidValidity != uid.Validity) throw new InvalidDataException();
        var parts = await folder.FetchAsync(new[] { uid },
            new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure), ct);
        var match = parts.FirstOrDefault(p => p.UniqueId.Id == uid.Id);
        if (match == null || folder.UidValidity != uid.Validity) throw new InvalidDataException();
        return match;
    }

    public async Task<string> ReadAsync(Letter letter, string password, CancellationToken ct) =>
        (await ViewAsync(letter, password, ct)).Text;

    public Task<MessageView> ViewAsync(Letter letter, string password, CancellationToken ct) =>
        AccessAsync(letter.Account, password, letter.Folder, async (folder, token) =>
        {
            var uid = new UniqueId(letter.Validity, letter.Uid);
            var match = await StructureAsync(folder, uid, token);
            var files = AttachmentCatalog.FromSummary(match).Take(100).ToArray();
            var candidates = new[] { match.TextBody, match.HtmlBody }.OfType<BodyPartText>()
                .Where(p => !p.IsAttachment && p.FileName == null).ToArray();
            var part = candidates.FirstOrDefault(p => p.Octets <= TextLimit);
            if (part == null) return new MessageView(candidates.Length == 0 ? "Sin texto disponible." :
                "El texto supera el límite de lectura de 1 MiB.", files, false);
            using var entity = await folder.GetBodyPartAsync(uid, part, token, new Limit(TextLimit));
            if (folder.UidValidity != letter.Validity) throw new InvalidDataException();
            var body = entity is TextPart text ? SafeContent.ReadText(text) : "";
            return new MessageView(body.Length == 0 ? "Sin texto disponible." : body, files, body.Length > 0);
        }, ct);

    public async Task SaveAsync(Letter letter, string password, AttachmentInfo file, string directory, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var target = Path.Combine(directory, SafeContent.SafeFileName(file.FileName));
        if (File.Exists(target)) throw new IOException();
        var temp = Path.Combine(directory, $".bundle-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            await using (var output = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew,
                Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            {
                created = true;
                await AccessAsync(letter.Account, password, letter.Folder, async (folder, token) =>
                {
                    var uid = new UniqueId(letter.Validity, letter.Uid);
                    var summary = await StructureAsync(folder, uid, token);
                    if (file.EncodedOctets > EncodedLimit || !AttachmentCatalog.FromSummary(summary).Contains(file))
                        throw new InvalidDataException();
                    var part = summary.BodyParts.Single(p => p.PartSpecifier == file.PartSpecifier);
                    using var entity = await folder.GetBodyPartAsync(uid, part, token, new Limit(EncodedLimit));
                    if (folder.UidValidity != letter.Validity || entity is not MimePart mime) throw new InvalidDataException();
                    return await SafeContent.CopyAttachmentAsync(mime, output, AttachmentLimit, token);
                }, ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite: false);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }

    private sealed class Limit(int max) : ITransferProgress
    {
        public void Report(long bytesTransferred, long totalSize) => Report(Math.Max(bytesTransferred, totalSize));
        public void Report(long bytesTransferred)
        {
            if (bytesTransferred > max + 65536) throw new InvalidDataException();
        }
    }
}
