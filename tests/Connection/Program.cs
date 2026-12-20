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
        await Profiles(directory.FullName, new LinuxVault());
        await Imap(int.Parse(localPort), false, directory.FullName);
    }
    else if (args.Length == 0)
    {
        await Profiles(directory.FullName, new MemoryVault());
        await Interrupted(directory.FullName);
    }
    else throw new ArgumentException("Unsupported test configuration");
}
finally { directory.Delete(true); }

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
