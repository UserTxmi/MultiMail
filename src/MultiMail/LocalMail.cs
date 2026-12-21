using System.Security.Cryptography;
using System.Text;
using MultiMail.Core.Cache;

namespace MultiMail;

// A single SQLite owner per profile. All queries and commits run off the UI thread.
internal sealed class LocalMail : IDisposable
{
    private readonly object gate = new();
    private readonly HashSet<Guid> removed = new();
    private readonly string path;
    private readonly Guid[] initial;
    private MailCache? db;
    private bool disposed;

    public LocalMail(string directory, IReadOnlyList<Account> accounts)
    {
        path = Path.Combine(directory, "mail.sqlite");
        initial = accounts.Where(a => !a.Removing).Select(Id).ToArray();
    }

    // A changed login, host or port must never inherit another endpoint's cached messages.
    private static Guid Id(Account a) => new(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{a.Id:D}\t{a.Host}\t{a.Port}\t{a.User}" + (a.ClientId == null ? "" : $"\t{a.ClientId}"))).AsSpan(0,16));

    private static CacheKey Key(Guid accountId, Letter m) => new(accountId, m.Folder, m.Validity, m.Uid, m.RemoteId);

    private MailCache Open()
    {
        if (db != null) return db;
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (new FileInfo(path).LinkTarget != null) throw new IOException();
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(path, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite,
            UnixCreateMode = mode })) File.SetUnixFileMode(file.SafeFileHandle, mode);
        var opened = new MailCache(path);
        try { opened.RetainAccounts(initial); }
        catch { opened.Dispose(); throw; }
        return db = opened;
    }

    private Task<T> Run<T>(Func<MailCache,T> work, CancellationToken ct) => Task.Run(() =>
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            return work(Open());
        }
    }, ct);

    public Task StoreAsync(Account a, string folder, MailPage page, int skip, CancellationToken ct) => Run(cache =>
    {
        if (removed.Contains(a.Id) || a.Removing) return false;
        if (page.Letters.Any(m => m.Account != a)) throw new InvalidDataException();
        var id = Id(a);
        CachedHeader Header(Letter m) => new(Key(id, m), m.Date, m.Sender, m.Subject, m.Unread);
        if (a.Provider != null)
        {
            if (folder != "INBOX" || page.Letters.Length > 50 || page.Letters.Any(m => m.RemoteId == null))
                throw new InvalidDataException();
            // API cursors are opaque and pages may shrink while listing. Never prune by UID range.
            cache.StorePage(id, folder, page.Validity, page.Letters.Select(Header).ToArray());
            return true;
        }
        if (skip < 0 || page.Letters.Length != Math.Clamp(page.Total - skip, 0, 50)) throw new InvalidDataException();
        if (skip > 0 && page.Letters.Length == 0) return false;
        var headers = page.Letters.Select(Header).ToArray();
        cache.StoreWindow(id, folder, page.Validity, headers, skip == 0, skip + headers.Length == page.Total);
        return true;
    }, ct);

    public Task<Letter[]> FindAsync(IReadOnlyList<Account> accounts, Account? only, string folder, string query,
        bool unread, int limit, int offset, CancellationToken ct) => Run(cache =>
    {
        var map = accounts.Where(a => !a.Removing && !removed.Contains(a.Id)).ToDictionary(Id);
        return cache.Search(only == null ? null : Id(only), folder, query, unread, limit, offset)
            .Where(h => map.ContainsKey(h.Key.AccountId)).Select(h => new Letter(map[h.Key.AccountId], h.Key.Validity,
                h.Key.Uid, h.Date, h.Sender, h.Subject, h.Unread, h.Key.Folder, h.Key.RemoteId)).ToArray();
    }, ct);

    public Task<string?> BodyAsync(Letter m, CancellationToken ct) => Run(cache =>
        removed.Contains(m.Account.Id) ? null : cache.GetBody(Key(Id(m.Account), m)), ct);

    public Task SaveBodyAsync(Letter m, string body, CancellationToken ct) => Run(cache =>
    {
        if (!removed.Contains(m.Account.Id)) cache.PutBody(Key(Id(m.Account), m), body);
        return true;
    }, ct);

    public Task RemoveAsync(Account account, CancellationToken ct) => Run(cache =>
    {
        removed.Add(account.Id);
        cache.RemoveAccount(Id(account));
        return true;
    }, ct);

    public void Dispose()
    {
        lock (gate) { disposed = true; db?.Dispose(); }
    }
}
