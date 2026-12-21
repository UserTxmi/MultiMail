using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using MultiMail.Core.Sessions;

// Synthetic values only. No HTTP, keyring, user accounts, timers that control ordering, or file I/O.
internal static class Program
{
    private static readonly CancellationToken None = CancellationToken.None;
    private const string Canary = "SYNTH-PRIVATE-MARKER";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static async Task<int> Main()
    {
        (string Name, Func<Task> Run)[] groups =
        [
            ("100 isolated accounts and parallel refresh", ManyAccounts),
            ("single flight, expiry edge and queued cancellation", SingleFlight),
            ("reopen, rotation commit, omitted refresh and 401", Rotation),
            ("safe failure taxonomy and relinking", Failures),
            ("cancelled refresh and concurrent removal", CancellationAndRemove),
            ("exact identity, IMAP and corrupt vault records", Binding),
            ("UTF-8 limits, invalid input and redaction", Limits)
        ];
        foreach (var group in groups)
        {
            try { await group.Run().WaitAsync(Timeout); Console.WriteLine("PASS " + group.Name); }
            catch { Console.Error.WriteLine("FAIL " + group.Name); return 1; }
        }
        return 0;
    }

    private static void Check(bool condition)
    {
        // No actual or expected values in failures: some assertions handle fake secrets.
        if (!condition) throw new InvalidOperationException("Test assertion failed.");
    }

    private static async Task Expect(SessionError expected, Func<Task> action)
    {
        try { await action(); }
        catch (SessionException ex)
        {
            Check(ex.Error == expected && ex.InnerException is null &&
                !ex.Message.Contains(Canary) && !ex.ToString().Contains(Canary));
            return;
        }
        throw new InvalidOperationException("Expected a session error.");
    }

    private static async Task Cancelled(Func<Task> action, CancellationToken token)
    {
        try { await action(); }
        catch (OperationCanceledException ex)
        {
            Check(ex.CancellationToken == token && !ex.ToString().Contains(Canary) && ex.InnerException is null);
            return;
        }
        throw new InvalidOperationException("Expected cancellation.");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public SessionTokens Tokens(string access, string? refresh) => new(access, refresh, Now.AddHours(1));
    }

    private sealed class Vault(ConcurrentDictionary<Guid,string>? backing = null) : ITokenVault
    {
        public readonly ConcurrentDictionary<Guid,string> Values = backing ?? new();
        public Func<Guid,string,CancellationToken,Task>? BeforeStore;
        public Exception? ReadFailure, WriteFailure, DeleteFailure;
        public int Reads, Stores, Deletes;

        public Task<string> ReadAsync(Guid id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Reads);
            if (ReadFailure is not null) throw ReadFailure;
            return Values.TryGetValue(id, out var s) ? Task.FromResult(s) : throw new KeyNotFoundException(Canary);
        }
        public async Task StoreAsync(Guid id, string secret, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Stores);
            if (BeforeStore is not null) await BeforeStore(id, secret, ct);
            ct.ThrowIfCancellationRequested();
            if (WriteFailure is not null) throw WriteFailure;
            Values[id] = secret;
        }
        public Task DeleteAsync(Guid id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Deletes);
            if (DeleteFailure is not null) throw DeleteFailure;
            if (!Values.TryRemove(id, out _)) throw new KeyNotFoundException(Canary);
            return Task.CompletedTask;
        }
    }

    private static SessionKey Key(int n = 1) => new(new Guid(n, 0, 0, new byte[8]),
        n % 2 == 1 ? "google" : "microsoft", "fake-client-" + n, $"fake{n}@example.invalid");
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task<SessionTokens> Never(string _, CancellationToken __) =>
        throw new InvalidOperationException("Unexpected callback.");

    private static async Task ManyAccounts()
    {
        var clock = new Clock(); var vault = new Vault(); var sessions = new TokenSessions(vault, clock);
        var keys = Enumerable.Range(1, 100).Select(i => Key(i)).ToArray();
        await Task.WhenAll(keys.Select((k, i) => sessions.LinkAsync(k, clock.Tokens("access-" + i, "refresh-" + i), None)));
        Check(vault.Values.Count == 100 && vault.Stores == 100);
        var entered = 0; var all = Signal();
        clock.Now = clock.Now.AddHours(1);
        await Task.WhenAll(keys.Select(async (k, i) =>
        {
            var a = await sessions.AccessAsync(k, async (r, ct) =>
            {
                Check(r == "refresh-" + i && ct == None);
                if (Interlocked.Increment(ref entered) == 100) all.TrySetResult();
                await all.Task.WaitAsync(Timeout);
                return clock.Tokens("next-" + i, null);
            }, None);
            Check(a == "next-" + i && await sessions.AccessAsync(k, Never, None) == a);
        }));
        Check(entered == 100 && vault.Stores == 100 && vault.Deletes == 0);
    }

    private static async Task SingleFlight()
    {
        var clock = new Clock(); var vault = new Vault(); var sessions = new TokenSessions(vault, clock); var k = Key();
        await sessions.LinkAsync(k, clock.Tokens("old", "persisted"), None);
        clock.Now = clock.Now.AddMinutes(59).AddTicks(-1);
        Check(await sessions.AccessAsync(k, Never, None) == "old" && vault.Reads == 1);
        clock.Now = clock.Now.AddTicks(1); // Exactly one minute before expiry must refresh.
        var entered = Signal(); var release = Signal(); var calls = 0;
        async Task<SessionTokens> Refresh(string r, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            Check(r == "persisted"); entered.TrySetResult(); await release.Task.WaitAsync(ct);
            return clock.Tokens("fresh", null);
        }
        var first = sessions.AccessAsync(k, Refresh, None);
        await entered.Task;
        var waiters = Enumerable.Range(0, 40).Select(_ => sessions.AccessAsync(k, Refresh, None)).ToArray();
        using var cancel = new CancellationTokenSource();
        var cancelled = sessions.AccessAsync(k, Refresh, cancel.Token);
        cancel.Cancel(); await Cancelled(() => cancelled, cancel.Token);
        Check(calls == 1 && waiters.All(t => !t.IsCompleted));
        release.TrySetResult();
        Check(await first == "fresh" && (await Task.WhenAll(waiters)).All(s => s == "fresh") && calls == 1);
    }

    private static async Task Rotation()
    {
        var clock = new Clock(); var vault = new Vault(); var first = new TokenSessions(vault, clock); var k = Key();
        var a = Canary + "-access"; var r = Canary + "-refresh"; var newer = Canary + "-rotated";
        await first.LinkAsync(k, clock.Tokens(a, r), None);
        var original = vault.Values[k.AccountId];
        Check(!original.Contains(a) && original.Contains(r) && await first.AccessAsync(k, Never, None) == a);
        var reopened = new TokenSessions(vault, clock);
        var storing = Signal(); var permit = Signal();
        vault.BeforeStore = async (_, _, ct) => { storing.TrySetResult(); await permit.Task.WaitAsync(ct); };
        var pending = reopened.AccessAsync(k, (s, _) =>
        {
            Check(s == r); return Task.FromResult(clock.Tokens("access-after", newer));
        }, None);
        await storing.Task; Check(!pending.IsCompleted && vault.Values[k.AccountId] == original);
        permit.TrySetResult(); Check(await pending == "access-after");
        var rotated = vault.Values[k.AccountId];
        Check(rotated != original && !rotated.Contains("access-after") && !rotated.Contains(r));
        var counts = (vault.Reads, vault.Stores, vault.Deletes);
        await reopened.InvalidateAccessAsync(k, None);
        Check(counts == (vault.Reads, vault.Stores, vault.Deletes));
        Check(await reopened.AccessAsync(k, (s, _) =>
        {
            Check(s == newer); return Task.FromResult(clock.Tokens("after-401", null));
        }, None) == "after-401");
        Check(vault.Values[k.AccountId] == rotated && vault.Stores == counts.Stores);
        var newAdapter = new TokenSessions(new Vault(vault.Values), clock);
        Check(await newAdapter.AccessAsync(k, (s, _) =>
        {
            Check(s == newer); return Task.FromResult(clock.Tokens("after-restart", null));
        }, None) == "after-restart");
    }

    private static async Task Failures()
    {
        var clock = new Clock(); var vault = new Vault(); var sessions = new TokenSessions(vault, clock); var k = Key();
        var transient = new IOException("invalid_grant " + Canary);
        vault.ReadFailure = transient;
        await Expect(SessionError.VaultUnavailable, () => sessions.LinkAsync(k, clock.Tokens("a", "r"), None));
        Check(vault.Stores == 0);
        vault.ReadFailure = null;
        await sessions.LinkAsync(k, clock.Tokens("a", "r"), None);
        var original = vault.Values[k.AccountId];
        await sessions.InvalidateAccessAsync(k, None);
        await Expect(SessionError.RefreshUnavailable, () => sessions.AccessAsync(k,
            (_, _) => throw transient, None));
        await Expect(SessionError.RefreshUnavailable, () => sessions.AccessAsync(k,
            (_, _) => throw new OperationCanceledException(Canary), None));
        await Expect(SessionError.RefreshUnavailable, () => sessions.AccessAsync(k,
            (_, _) => Task.FromResult(new SessionTokens("expired", null, clock.Now)), None));
        Check(vault.Values[k.AccountId] == original && vault.Deletes == 0);
        vault.WriteFailure = transient;
        await Expect(SessionError.VaultUnavailable, () => sessions.AccessAsync(k,
            (_, _) => Task.FromResult(clock.Tokens("forbidden", "would-rotate")), None));
        Check(vault.Values[k.AccountId] == original);
        vault.WriteFailure = null;
        Check(await sessions.AccessAsync(k, (r, _) =>
        {
            Check(r == "r"); return Task.FromResult(clock.Tokens("retry", null));
        }, None) == "retry");
        vault.DeleteFailure = transient;
        await Expect(SessionError.VaultUnavailable, () => sessions.RemoveAsync(k, None));
        Check(vault.Values[k.AccountId] == original);
        vault.DeleteFailure = null;
        await Expect(SessionError.RelinkRequired, () => sessions.AccessAsync(k,
            (_, _) => throw new InvalidGrantException(), None));
        await Expect(SessionError.RelinkRequired, () => sessions.AccessAsync(k, Never, None));
        Check(vault.Values[k.AccountId] == original);
        await sessions.LinkAsync(k, clock.Tokens("relinked", "new-r"), None);
        Check(await sessions.AccessAsync(k, Never, None) == "relinked");
    }

    private static async Task CancellationAndRemove()
    {
        var c = new Clock(); var v = new Vault(); var sessions = new TokenSessions(v, c); var k = Key();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Cancelled(() => sessions.LinkAsync(k, c.Tokens("a", "r"), cancelled.Token), cancelled.Token);
        await Cancelled(() => sessions.AccessAsync(k, Never, cancelled.Token), cancelled.Token);
        await Cancelled(() => sessions.RemoveAsync(k, cancelled.Token), cancelled.Token);
        Check(v.Reads == 0 && v.Stores == 0 && v.Deletes == 0);

        await sessions.LinkAsync(k, c.Tokens("a", "r"), None);
        await sessions.InvalidateAccessAsync(k, None);
        var before = v.Values[k.AccountId]; var entered = Signal();
        using var cancel = new CancellationTokenSource();
        var pending = sessions.AccessAsync(k, async (_, ct) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) { throw new OperationCanceledException(Canary, null, ct); }
            throw new InvalidOperationException();
        }, cancel.Token);
        await entered.Task; cancel.Cancel(); await Cancelled(() => pending, cancel.Token);
        Check(v.Values[k.AccountId] == before && v.Stores == 1);

        var refreshing = Signal(); var finish = Signal();
        var refresh = sessions.AccessAsync(k, async (r, ct) =>
        {
            Check(r == "r"); refreshing.TrySetResult(); await finish.Task.WaitAsync(ct);
            return c.Tokens("rotated-access", "rotated-refresh");
        }, None);
        await refreshing.Task;
        var otherManager = new TokenSessions(v, c);
        var deletion = otherManager.RemoveAsync(k, None);
        Check(!deletion.IsCompleted && v.Deletes == 0);
        finish.TrySetResult(); Check(await refresh == "rotated-access"); await deletion;
        Check(v.Stores == 2 && v.Deletes == 1 && !v.Values.ContainsKey(k.AccountId));
        await Expect(SessionError.RelinkRequired, () => sessions.AccessAsync(k, Never, None));
        await otherManager.RemoveAsync(k, None); // idempotent, never deletes an absent entry
        Check(v.Deletes == 1);
    }

    private static async Task Binding()
    {
        var c = new Clock(); var v = new Vault(); var sessions = new TokenSessions(v, c); var k = Key();
        await sessions.LinkAsync(k, c.Tokens("a", "original"), None);
        var original = v.Values[k.AccountId];
        var wrong = new[] { k with { Provider = "microsoft" }, k with { ClientId = k.ClientId + "x" },
            k with { Address = k.Address.ToUpperInvariant() } };
        foreach (var w in wrong)
        {
            await Expect(SessionError.InvalidBinding, () => sessions.AccessAsync(w, Never, None));
            await Expect(SessionError.InvalidBinding, () => sessions.RemoveAsync(w, None));
            await Expect(SessionError.InvalidBinding, () => sessions.InvalidateAccessAsync(w, None));
            await Expect(SessionError.InvalidBinding, () => sessions.LinkAsync(w, c.Tokens("bad", "bad-r"), None));
            // A fresh adapter deliberately has no live gate or RAM cache: verify the persisted binding too.
            var fresh = new TokenSessions(new Vault(v.Values), c);
            await Expect(SessionError.InvalidBinding, () => fresh.AccessAsync(w, Never, None));
            await Expect(SessionError.InvalidBinding, () => fresh.RemoveAsync(w, None));
            await Expect(SessionError.InvalidBinding, () => fresh.LinkAsync(w, c.Tokens("bad", "bad-r"), None));
            Check(v.Values[k.AccountId] == original);
        }
        var other = k with { AccountId = Key(2).AccountId };
        await Expect(SessionError.RelinkRequired, () => sessions.AccessAsync(other, Never, None));
        v.Values[other.AccountId] = original;
        await Expect(SessionError.InvalidBinding, () => sessions.AccessAsync(other, Never, None));
        await Expect(SessionError.InvalidBinding, () => sessions.RemoveAsync(other, None));
        Check(v.Values[other.AccountId] == original);

        var corruptions = new[] { "", "v1\tmail.example.invalid\t993\tuser\t" + Canary,
            "oauth:v2\t[]", "oauth:v1\t{}", original + "[]", original + "\n", original.Replace("original", "bad\\nvalue"),
            original.Replace("original", "\\uD800"), original.Replace("\"original\"", "42"),
            original.Replace("\"original\"", "\"original\",\"extra\""), original.Replace("original", new string('é', 4300)),
            new string('a', 8193), "oauth:v1\t[[" };
        foreach (var bad in corruptions)
        {
            var vv = new Vault(); vv.Values[k.AccountId] = bad; var fresh = new TokenSessions(vv, c);
            await Expect(SessionError.InvalidBinding, () => fresh.AccessAsync(k, Never, None));
            await Expect(SessionError.InvalidBinding, () => fresh.RemoveAsync(k, None));
            await Expect(SessionError.InvalidBinding, () => fresh.LinkAsync(k, c.Tokens("replacement", "x"), None));
            Check(vv.Values[k.AccountId] == bad && vv.Stores == 0 && vv.Deletes == 0);
        }
    }

    private static async Task Limits()
    {
        var c = new Clock(); var v = new Vault(); var sessions = new TokenSessions(v, c); var k = Key();
        foreach (var key in new[] { k with { AccountId = Guid.Empty }, k with { Provider = "Google" },
            k with { Provider = " MICROSOFT" }, k with { ClientId = "" }, k with { Address = "a\0b" },
            k with { ClientId = "a\nb" }, k with { Address = "a\rb" }, k with { ClientId = "\uD800" } })
            await Expect(SessionError.InvalidInput, () => sessions.LinkAsync(key, c.Tokens("a", "r"), None));
        foreach (var invalid in new string?[] { null, "", "x\ny", "x\ry", "x\0y", "\uD800", new string('x', 8193) })
            await Expect(SessionError.InvalidInput, () => sessions.LinkAsync(k, c.Tokens("a", invalid), None));
        await Expect(SessionError.InvalidInput, () => sessions.LinkAsync(k, c.Tokens("a\nb", "r"), None));
        Check(v.Reads == 0 && v.Stores == 0);
        await sessions.LinkAsync(k, c.Tokens("a", "r"), None);
        var baseSize = Encoding.UTF8.GetByteCount(v.Values[k.AccountId]) - 1;
        var largest = new string('x', 8192 - baseSize);
        await sessions.LinkAsync(k, c.Tokens("a", largest), None);
        var boundary = v.Values[k.AccountId];
        Check(Encoding.UTF8.GetByteCount(boundary) == 8192 && !boundary.AsSpan().ContainsAny('\r', '\n', '\0'));
        await Expect(SessionError.InvalidInput, () => sessions.LinkAsync(k, c.Tokens("a", largest + "x"), None));
        Check(v.Values[k.AccountId] == boundary);
        var reopen = new TokenSessions(v, c);
        Check(await reopen.AccessAsync(k, (s, _) =>
        {
            Check(s == largest); return Task.FromResult(c.Tokens("next", null));
        }, None) == "next");

        // Raw input may contain unescaped UTF-8 (including a surrogate pair in .NET).
        // Two records of similar character count straddle the exact UTF-8 byte boundary.
        var unicode = new string('é', (8192 - baseSize - 4) / 2) + "🍋";
        var raw = boundary.Replace(largest, unicode);
        if (Encoding.UTF8.GetByteCount(raw) == 8191) { unicode += "z"; raw = boundary.Replace(largest, unicode); }
        Check(Encoding.UTF8.GetByteCount(raw) == 8192);
        var freshVault = new Vault(); freshVault.Values[k.AccountId] = raw;
        var unicodeSessions = new TokenSessions(freshVault, c);
        Check(await unicodeSessions.AccessAsync(k, (s, _) =>
        {
            Check(s == unicode); return Task.FromResult(c.Tokens("ok", null));
        }, None) == "ok");
        freshVault.Values[k.AccountId] = raw.Replace(unicode, unicode + "x");
        await unicodeSessions.InvalidateAccessAsync(k, None);
        await Expect(SessionError.InvalidBinding, () => unicodeSessions.AccessAsync(k, Never, None));

        var markedKey = k with { ClientId = Canary, Address = Canary + "@example.invalid" };
        var markedTokens = c.Tokens(Canary + "-a", Canary + "-r");
        Check(!markedKey.ToString().Contains(Canary) && !markedTokens.ToString().Contains(Canary));
        var opaqueKey = Key(3) with { ClientId = "marca-🍋", Address = "a\tb@example.invalid" };
        var opaque = "\tlimón🍋\\\"";
        await sessions.LinkAsync(opaqueKey, c.Tokens("a3", opaque), None);
        var text = v.Values[opaqueKey.AccountId];
        Check(!text.AsSpan().ContainsAny('\r', '\n', '\0'));
        Check(await new TokenSessions(new Vault(v.Values), c).AccessAsync(opaqueKey, (s, _) =>
        {
            Check(s == opaque); return Task.FromResult(c.Tokens("opaque-ok", null));
        }, None) == "opaque-ok");
    }
}
