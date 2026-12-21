using MultiMail;

static void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}

static async Task Profiles(string directory, IVault vault)
{
    var ct = CancellationToken.None;
    var a = Account.Create("reader@example.org", "imap.example.org", 993);
    var b = Account.Create("reader@example.org", "other.example.org", 993);
    const string first = " sample-only-1 ";
    const string second = "sample-only-2";
    using (var profile = new Accounts(directory, vault))
    {
        await profile.AddAsync(a, first, ct);
        await profile.AddAsync(b, second, ct);
        await Reject<InvalidOperationException>(() => profile.AddAsync(a with { Id = Guid.NewGuid() }, second, ct));
        Check(profile.Items.Count == 2, "Duplicate account");
    }
    var data = Path.Combine(directory, "accounts.json");
    var file = File.ReadAllText(data);
    if (OperatingSystem.IsLinux()) Check(File.GetUnixFileMode(data) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Profile permissions");
    Check(!file.Contains("sample-only"), "Password in profile");
    File.WriteAllText(data, file.Replace(a.Host, "redirect.example.org"));
    using (var changed = new Accounts(directory, vault))
        await Reject<VaultException>(() => changed.PasswordAsync(changed.Items[0], ct));
    File.WriteAllText(data, file);
    using (var reopened = new Accounts(directory, vault))
    {
        Check(reopened.Items.SequenceEqual([a,b]), "Reopen");
        Check(await reopened.PasswordAsync(a, ct) == first, "Changed secret");
        Check(await reopened.PasswordAsync(b, ct) == second, "Cross-account error");
        await reopened.ReplacePasswordAsync(a, "new-demo", ct);
        Check(await reopened.PasswordAsync(a, ct) == "new-demo", "Password replacement");
        await reopened.RemoveAsync(a, ct);
        await Reject<VaultException>(() => reopened.PasswordAsync(a, ct));
        Check(await reopened.PasswordAsync(b, ct) == second, "Removal affected another account");
        await reopened.RemoveAsync(b, ct);
    }
    using var empty = new Accounts(directory, vault);
    Check(empty.Items.Count == 0, "Removed account returned");
    Console.WriteLine("PASS restart, endpoint binding, exact secrets, duplicate protection and removal");
}

static void Personalization(string directory)
{
    var a = Account.Create("reader@example.org", "imap.example.org", 993);
    var b = Account.Create("other@example.org", "imap.example.org", 993);
    var p = new Preferences { View = Section.Unread, Filter = a.Id, Inspected = b.Id, TileWidth = 300,
        OldestFirst = true, ByName = true };
    p.Styles[a.Id] = new Appearance("Oficina", 11, true);
    Check(p.Save(directory), "Save preferences");
    var file = Path.Combine(directory, "preferences.json");
    if (OperatingSystem.IsLinux()) Check(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Private preferences");
    Check(!File.ReadAllText(file).Contains(a.User), "Login in preferences");
    var saved = Preferences.Load(directory, [a, b]);
    Check(saved.View == Section.Unread && saved.Filter == a.Id && saved.Inspected == b.Id && saved.TileWidth == 300 &&
        saved.OldestFirst && saved.ByName && saved.For(a) == p.For(a) && saved.For(b) == Appearance.Default(b.Id), "Restore preferences");
    var removed = Preferences.Load(directory, [b]);
    Check(removed.Filter == null && removed.Styles.Count == 0 && removed.Inspected == b.Id, "Stale preferences");
    p.Styles[a.Id] = new Appearance("Bad", 12, false);
    Check(p.Save(directory) && Preferences.Load(directory, [a]).Styles.Count == 0, "Invalid cover");
    File.WriteAllText(file, "{invalid");
    Check(Preferences.Load(directory, [a]).View == Section.Inbox, "Malformed preferences");
    Console.WriteLine("PASS local aliases, covers, favorites, restored view, removal and invalid settings");
}

static async Task LocalHistory(string directory)
{
    using var isolated = new TemporaryProfile(directory);
    var vault = new MemoryVault();
    var a = Account.Create("cache@example.org", "imap.example.org", 993);
    var b = a with { Id = Guid.NewGuid(), User = "other@example.org" };
    var ct = CancellationToken.None;
    var rows = Enumerable.Range(1, 54).Reverse().Select(i => new Letter(a, 42, (uint)i, DateTimeOffset.UnixEpoch.AddMinutes(i),
        "Remitente", $"Asunto {i} %_", true)).ToArray();
    var archived = rows[^1] with { Folder = "Archive" };
    var second = rows[^1] with { Account = b };
    using (var profile = new Accounts(isolated.Path, vault))
    {
        await profile.AddAsync(a, "sample-1", ct);
        await profile.AddAsync(b, "sample-2", ct);
        var mail = profile.Mail;
        await Reject<InvalidDataException>(() => mail.StoreAsync(a, "INBOX", new(42, 1, [second]), 0, ct));
        await mail.StoreAsync(a, "INBOX", new(42, 54, rows[..50]), 0, ct);
        await mail.StoreAsync(a, "INBOX", new(42, 54, rows[50..]), 50, ct);
        await mail.StoreAsync(a, "Archive", new(42, 1, [archived]), 0, ct);
        await mail.StoreAsync(b, "INBOX", new(42, 1, [second]), 0, ct);
        await mail.SaveBodyAsync(rows[^1], "Recibidos", ct);
        await mail.SaveBodyAsync(archived, "Archivo", ct);
        await mail.SaveBodyAsync(second, "Otra cuenta", ct);
        await mail.SaveBodyAsync(rows[1], "Borrado en servidor", ct);
    }
    var db = Path.Combine(isolated.Path, "mail.sqlite");
    if (OperatingSystem.IsLinux()) Check(File.GetUnixFileMode(db) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Private cache");
    using (var profile = new Accounts(isolated.Path, vault))
    {
        var mail = profile.Mail;
        Check((await mail.FindAsync(profile.Items, a, "INBOX", "%_", true, 50, 50, ct)).SequenceEqual(rows[50..]), "Historical search");
        Check(await mail.BodyAsync(rows[^1], ct) == "Recibidos" && await mail.BodyAsync(archived, ct) == "Archivo" &&
            await mail.BodyAsync(second, ct) == "Otra cuenta", "Body isolation");
        Check(await mail.BodyAsync(archived with { Account = a with { Host = "changed.example.org" } }, ct) == null, "Endpoint isolation");
        await mail.StoreAsync(a, "INBOX", new(42, 53, [rows[0], ..rows[2..51]]), 0, ct);
        Check(await mail.BodyAsync(rows[1], ct) == null && await mail.BodyAsync(rows[^1], ct) == "Recibidos", "Window reconciliation");
        await mail.StoreAsync(a, "INBOX", new(42, 0, []), 0, ct);
        Check(await mail.BodyAsync(rows[^1], ct) == null && await mail.BodyAsync(archived, ct) == "Archivo", "Empty mailbox");
        await profile.RemoveAsync(a, ct);
        await mail.StoreAsync(a, "Archive", new(42, 1, [archived]), 0, ct);
        Check(await mail.BodyAsync(second, ct) == "Otra cuenta", "Other account removed");
    }
    using var reopened = new LocalMail(isolated.Path, [a,b]);
    Check((await reopened.FindAsync([a,b], a, "Archive", "", false, 50, 0, ct)).Length == 0, "Removed mail reappeared");
    Console.WriteLine("PASS offline history, private SQLite, stale endpoint, partial/empty window, removal and late write");
}

static async Task Interrupted(string directory)
{
    var ct = CancellationToken.None;
    var vault = new MemoryVault();
    var a = Account.Create("reader@example.org", "imap.example.org", 993);
    using (var profile = new Accounts(directory, vault))
    {
        vault.Fail = true;
        await Reject<VaultException>(() => profile.AddAsync(a, "fake", ct));
        Check(profile.Items.All(x => x.Removing), "Unverified account activated");
        vault.Fail = false;
        foreach (var pending in profile.Items) await profile.RemoveAsync(pending, ct);
        await profile.AddAsync(a, "fake", ct);
        vault.Fail = true;
        await Reject<VaultException>(() => profile.RemoveAsync(a, ct));
    }
    using var reopened = new Accounts(directory, vault);
    Check(reopened.Items.Single().Removing, "Failed deletion not recoverable");
    vault.Fail = false;
    await reopened.RemoveAsync(reopened.Items.Single(), ct);
    Check(reopened.Items.Count == 0 && vault.Secrets.Count == 0, "Cleanup failed");
    Console.WriteLine("PASS unavailable vault, recovery after interrupted removal");
}

static async Task Imap(int port, bool untrusted, string directory)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var ct = deadline.Token;
    var account = Account.Create("reader@example.org", "127.0.0.1", port);
    var reader = new ImapReader();
    const string password = "demo-pass";
    if (untrusted)
    {
        await Reject<MailKit.Security.SslHandshakeException>(() => reader.RecentAsync(account, password, ct));
        Console.WriteLine("PASS untrusted certificate rejected");
        return;
    }
    await Reject<MailKit.Security.AuthenticationException>(() => reader.RecentAsync(account, "incorrect", ct));
    var messages = await reader.RecentAsync(account, password, ct);
    var vault = new LinuxVault();
    using (var first = new Accounts(directory, vault)) await first.AddAsync(account, password, ct);
    using var reopened = new Accounts(directory, vault);
    var restored = reopened.Items.Single();
    var saved = await reopened.PasswordAsync(restored, ct);
    Check((await reader.RecentAsync(restored, saved, ct)).SequenceEqual(messages), "Restart changed inbox");
    Check(messages.Length is > 0 and <= 50, "Recent limit");
    var letter = messages.Single(m => m.Uid == 7 && m.Unread);
    Check(letter.Validity == 42 && letter.Uid > 0, "UID state");
    await Reject<InvalidDataException>(() => reader.ReadAsync(letter with { Validity = 41 }, password, ct));
    var body = await reader.ReadAsync(letter, saved, ct);
    Check(body.Contains("MultiMail test"), "Unexpected plain text");
    var archived = letter with { Folder = "Archive" };
    var folders = await reader.FoldersAsync(restored, saved, ct);
    Check(folders.Count == 2 && folders.Any(f => f.Name == "Archive" && f.Role == MultiMail.Core.Imap.FolderRole.Archive), "LIST");
    var recent = await reader.PageAsync(restored, saved, "Archive", 0, ct);
    var older = await reader.PageAsync(restored, saved, "Archive", 50, ct);
    Check(recent.Total == 54 && recent.Letters.Length == 50 && older.Letters.Length == 4 &&
        recent.Letters.Concat(older.Letters).Select(m => m.Uid).SequenceEqual(Enumerable.Range(0,54).Select(i => (uint)(107 - 2*i))), "Sparse pages");
    var mixed = recent.Letters[0];
    var preview = await reader.ViewAsync(mixed, saved, ct);
    Check(preview.Text.Trim() == "Safe & sound", "HTML fallback");
    var file = preview.Attachments.Single();
    Check(file.FileName == "sample.bin", "Unsafe attachment filename");
    await Reject<InvalidDataException>(() => reader.SaveAsync(mixed, saved, file with { PartSpecifier = "1" }, directory, ct));
    await Reject<InvalidDataException>(() => reader.SaveAsync(mixed with { Validity = 43 }, saved, file, directory, ct));
    await Reject<OperationCanceledException>(() => reader.SaveAsync(mixed, saved, file, directory, new CancellationToken(true)));
    var target = Path.Combine(directory, file.FileName);
    Check(!File.Exists(target) && !Directory.EnumerateFiles(directory, ".bundle-*").Any(), "Partial file");
    await reader.SaveAsync(mixed, saved, file, directory, ct);
    await Reject<IOException>(() => reader.SaveAsync(mixed, saved, file, directory, ct));
    Check(File.ReadAllBytes(target).SequenceEqual(new byte[]{0,1,2,255}), "Attachment bytes");
    Console.WriteLine("PASS TLS folder listing, sparse pages, HTML fallback, selective attachment, cancellation, no overwrite");
    var archivedBody = await reader.ReadAsync(archived, saved, ct);
    Check(archivedBody.Trim() == "Archived message 7.", "Cross-folder UID collision");
    await Reject<MailKit.FolderNotFoundException>(() => reader.ReadAsync(archived with { Folder = "archive" }, saved, ct));
    await Reject<InvalidDataException>(() => reader.ReadAsync(archived with { Validity = 43 }, saved, ct));
    Check(await reader.ReadAsync(letter, saved, ct) == body, "Original inbox changed after reading another folder");
    Console.WriteLine("PASS same UID and validity isolated by exact folder name");
    Check((await reader.RecentAsync(account, password, ct)).SequenceEqual(messages), "Changed flags");
    await reopened.RemoveAsync(restored, ct);
    await Reject<VaultException>(() => reopened.PasswordAsync(restored, ct));
    Console.WriteLine("PASS IMAP TLS, authentication failure, restart with Secret Service, validity, text, unchanged flags and removal");
}

var directory = Directory.CreateTempSubdirectory("multimail-profile-");
try
{
    if (args is ["--imap", var port, "untrusted"]) await Imap(int.Parse(port), true, directory.FullName);
    else if (args is ["--isolated-vault", var localPort] && Environment.GetEnvironmentVariable("MM_ISOLATED_KEYRING") == "yes")
    {
        await BrowserTests.IsolatedAsync(directory.FullName);
        await Profiles(directory.FullName, new LinuxVault());
        await Imap(int.Parse(localPort), false, directory.FullName);
    }
    else if (args.Length == 0)
    {
        await BrowserTests.RunAsync(directory.FullName);
        Personalization(directory.FullName);
        await LocalHistory(directory.FullName);
        await Profiles(directory.FullName, new MemoryVault());
        await Interrupted(directory.FullName);
    }
    else throw new ArgumentException("Unsupported test configuration");
}
finally { directory.Delete(true); }

internal sealed class TemporaryProfile(string directory) : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(directory, "history");
    public void Dispose() => Directory.Delete(Path, true);
}

internal sealed class MemoryVault : IVault
{
    public bool Fail;
    public Dictionary<Guid, string> Secrets { get; } = new();
    public Task StoreAsync(Guid id, string secret, CancellationToken ct)
    {
        if (Fail) throw new IOException();
        Secrets[id] = secret;
        return Task.CompletedTask;
    }

    public Task<string> ReadAsync(Guid id, CancellationToken ct) => Task.FromResult(Secrets[id]);

    public Task DeleteAsync(Guid id, CancellationToken ct)
    {
        if (Fail) throw new IOException();
        Secrets.Remove(id);
        return Task.CompletedTask;
    }
}
