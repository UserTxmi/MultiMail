using MailKit;
using MailKit.Net.Imap;
using MailFolders.Tests;
using MultiMail.Core.Imap;
using MultiMail.Folders;

var ct = CancellationToken.None;
int passed = 0, total = 0;

await Run("catalog, namespaces, Unicode, flags, exclusions", async () =>
{
    using var s = new FolderSession();
    await s.ConnectAsync();
    var items = await FolderReader.ListAsync(s.Client, ct);
    Equal("catalog", items.OrderBy(f => f.Name, StringComparer.Ordinal),
        new RemoteFolder[] {
            new("INBOX", FolderRole.Inbox), new("Enviados/日本語", FolderRole.Sent),
            new("Shared/Team", FolderRole.Other), new("Papeles", FolderRole.Trash),
            new("Trash", FolderRole.Other), new("trash", FolderRole.Other), new("Conflicting", FolderRole.Other),
            new("DraftBox", FolderRole.Drafts), new("Historical", FolderRole.Archive), new("SpamBox", FolderRole.Junk)
        }.OrderBy(f => f.Name, StringComparer.Ordinal));
    Is(s.Wire.Fetches.Count == 0, "LIST must not select or fetch messages");
});

await Run("explicit LIST exclusion overrides cached Inbox", async () =>
{
    using var s = new FolderSession();
    await s.ConnectAsync();
    Is((s.Client.Inbox.Attributes & FolderAttributes.NoSelect) == 0, "fixture cached inbox");
    s.Wire.UnselectableInbox = true;
    var items = await FolderReader.ListAsync(s.Client, ct);
    Is(!items.Any(f => f.Name.Equals("INBOX", StringComparison.OrdinalIgnoreCase)), "stale selectable Inbox");
});

await Run("first / previous / end pages and header metadata", async () =>
{
    using var s = new FolderSession();
    var folder = await s.SelectAsync();
    s.Wire.ExtraSummary = true; // unsolicited, complete summary at index zero
    var page = await FolderReader.PageAsync(folder, 0, 2, ct);
    Is(page.Total == 5 && page.Validity == 42, "selection snapshot");
    Equal("first", page.Headers.Select(h => h.Uid), [32u, 17u]);
    Is(page.Headers[0].Subject == "Header 32" && page.Headers[0].Sender.Contains("sender@example.invalid") &&
       page.Headers[0].Date == new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) &&
       !page.Headers[0].Unread && page.Headers[1].Unread, "projected envelope, flags and date");
    Equal("previous", (await FolderReader.PageAsync(folder, 2, 2, ct)).Headers.Select(h => h.Uid), [8u, 5u]);
    Equal("last short page", (await FolderReader.PageAsync(folder, 4, 50, ct)).Headers.Select(h => h.Uid), [2u]);
    Is((await FolderReader.PageAsync(folder, 5, 1, ct)).Headers.Count == 0, "end");
    Is((await FolderReader.PageAsync(folder, int.MaxValue, 50, ct)).Headers.Count == 0, "large skip");
    Equal("one-based wire ranges", s.Wire.Fetches, ["4:5", "2:3", "1:1"]);
});

await Run("empty mailbox", async () =>
{
    using var s = new FolderSession();
    s.Wire.Uids = [];
    s.Wire.UidNext = 1;
    var folder = await s.SelectAsync();
    var page = await FolderReader.PageAsync(folder, 0, 50, ct);
    var delta = await FolderReader.AdditionsAsync(folder, new(42, 0), 50, ct);
    Is(page.Total == 0 && page.Validity == 42 && page.Headers.Count == 0 &&
       !delta.HasMore && delta.ScannedThrough == 0 && delta.Headers.Count == 0 && s.Wire.Fetches.Count == 0,
       "empty without fetch");
});

await Run("bounded additions across sparse UIDs", async () =>
{
    using var s = new FolderSession();
    var folder = await s.SelectAsync();
    s.Wire.ExtraSummary = true;
    var a = await FolderReader.AdditionsAsync(folder, new(42, 5), 5, ct);
    Is(a.Validity == 42 && a.ScannedThrough == 10 && a.HasMore, "first scan bound");
    Equal("first arrivals", a.Headers.Select(h => h.Uid), [8u]);
    var b = await FolderReader.AdditionsAsync(folder, new(42, a.ScannedThrough), 5, ct);
    Is(b.Headers.Count == 0 && b.ScannedThrough == 15 && b.HasMore, "hole-only interval");
    var c = await FolderReader.AdditionsAsync(folder, new(42, b.ScannedThrough), 50, ct);
    Equal("last arrivals", c.Headers.Select(h => h.Uid), [32u, 17u]);
    Is(c.ScannedThrough == 32 && !c.HasMore, "last scan bound");
    var d = await FolderReader.AdditionsAsync(folder, new(42, c.ScannedThrough), 50, ct);
    Is(!d.HasMore && d.Headers.Count == 0 && d.ScannedThrough == 32, "up to date");
    Equal("no unbounded UID search", s.Wire.Fetches, ["UID 6:10", "UID 11:15", "UID 16:32"]);
});

await Run("UID arithmetic near uint.MaxValue", async () =>
{
    using var s = new FolderSession();
    s.Wire.UidNext = uint.MaxValue;
    s.Wire.Uids = [uint.MaxValue - 1];
    var folder = await s.SelectAsync();
    var a = await FolderReader.AdditionsAsync(folder, new(42, uint.MaxValue - 3), 50, ct);
    Equal("large uid", a.Headers.Select(h => h.Uid), [uint.MaxValue - 1]);
    Is(a.ScannedThrough == uint.MaxValue - 1 && !a.HasMore, "overflow");
    await Throws<InvalidDataException>(() => FolderReader.AdditionsAsync(folder, new(42, uint.MaxValue), 1, ct));
});

await Run("duplicate UID suppression", async () =>
{
    using var s = new FolderSession();
    s.Wire.Uids = [5, 5];
    var folder = await s.SelectAsync();
    Equal("duplicate", (await FolderReader.PageAsync(folder, 0, 2, ct)).Headers.Select(h => h.Uid), [5u]);
});

await Run("invalid limits, stale and impossible cursor", async () =>
{
    using var s = new FolderSession();
    var f = await s.SelectAsync();
    await Throws<ArgumentOutOfRangeException>(() => FolderReader.PageAsync(f, -1, 1, ct));
    await Throws<ArgumentOutOfRangeException>(() => FolderReader.PageAsync(f, 0, 0, ct));
    await Throws<ArgumentOutOfRangeException>(() => FolderReader.PageAsync(f, 0, 51, ct));
    await Throws<ArgumentOutOfRangeException>(() => FolderReader.AdditionsAsync(f, new(42, 1), 51, ct));
    await Throws<InvalidDataException>(() => FolderReader.AdditionsAsync(f, new(41, 1), 1, ct));
    await Throws<InvalidDataException>(() => FolderReader.AdditionsAsync(f, new(42, 33), 1, ct));
    Is(s.Wire.Fetches.Count == 0, "invalid input sent fetch");
});

await Run("unauthenticated, unselected and nonselectable", async () =>
{
    using var s = new FolderSession();
    await Throws<InvalidOperationException>(() => FolderReader.ListAsync(s.Client, ct));
    await s.ConnectAsync();
    await Throws<InvalidOperationException>(() => FolderReader.PageAsync(s.Client.Inbox, 0, 1, ct));
    await FolderReader.ListAsync(s.Client, ct);
    var f = await s.Client.GetFolderAsync("Container", ct);
    Is((f.Attributes & FolderAttributes.NoSelect) != 0, "fixture noselect");
    await Throws<InvalidOperationException>(() => FolderReader.PageAsync(f, 0, 1, ct));
    Is(s.Wire.Fetches.Count == 0, "invalid folder sent fetch");
});

await Run("reject read-write selection", async () =>
{
    using var s = new FolderSession();
    var f = await s.SelectAsync(FolderAccess.ReadWrite);
    await Throws<InvalidOperationException>(() => FolderReader.PageAsync(f, 0, 1, ct));
    Is(s.Wire.Fetches.Count == 0, "unexpected fetch");
});

await Run("reject unknown UIDVALIDITY", async () =>
{
    using var s = new FolderSession();
    s.Wire.Validity = null;
    var f = await s.SelectAsync();
    Is(f.UidValidity == 0, "fixture validity");
    await Throws<InvalidDataException>(() => FolderReader.PageAsync(f, 0, 1, ct));
    Is(s.Wire.Fetches.Count == 0, "unknown validity sent fetch");
});

foreach (bool byUid in new[] { false, true })
{
    await Run("UIDVALIDITY changes during " + (byUid ? "UID FETCH" : "FETCH"), async () =>
    {
        using var s = new FolderSession();
        var f = await s.SelectAsync();
        s.Wire.ChangeValidity = 43;
        await Throws<InvalidDataException>(async () =>
        {
            if (byUid) await FolderReader.AdditionsAsync(f, new(42, 0), 10, ct);
            else await FolderReader.PageAsync(f, 0, 2, ct);
        });
        Is(f.UidValidity == 43 && s.Wire.Fetches.Count == 1, "change during fetch was not observed");
    });
}

await Run("pre-cancelled calls issue no fetch", async () =>
{
    using var s = new FolderSession();
    var f = await s.SelectAsync();
    var cancelled = new CancellationToken(true);
    await Throws<OperationCanceledException>(() => FolderReader.ListAsync(s.Client, cancelled));
    await Throws<OperationCanceledException>(() => FolderReader.PageAsync(f, 0, 2, cancelled));
    await Throws<OperationCanceledException>(() => FolderReader.AdditionsAsync(f, new(42, 1), 2, cancelled));
    Is(s.Wire.Fetches.Count == 0, "cancelled fetch");
});

await Run("cancel during fetch rejects partial result", async () =>
{
    using var s = new FolderSession();
    using var cancel = new CancellationTokenSource();
    var f = await s.SelectAsync();
    s.Wire.OnFetch = cancel.Cancel;
    await Throws<OperationCanceledException>(() => FolderReader.PageAsync(f, 0, 1, cancel.Token));
    Is(s.Wire.Fetches.Count == 1, "fixture did not cancel during fetch");
});

Console.WriteLine($"{passed}/{total} passed");
return passed == total ? 0 : 1;

async Task Run(string name, Func<Task> test)
{
    total++;
    try { await test(); passed++; Console.WriteLine($"PASS {name}"); }
    catch (Exception e) { Console.Error.WriteLine($"FAIL {name}: {e.GetType().Name}: {e.Message}"); }
}
static void Is(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException(what);
}
static void Equal<T>(string what, IEnumerable<T> actual, IEnumerable<T> expected)
{
    if (!actual.SequenceEqual(expected))
        throw new InvalidOperationException($"{what}: got [{string.Join(", ", actual)}], wanted [{string.Join(", ", expected)}]");
}
static async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
