using System.Diagnostics.CodeAnalysis;

namespace MultiMail.Core.Scheduling;

// Provider is a stable limit bucket, not necessarily a server hostname.
public sealed record InboxAccount(int Id, string Provider);

// The ticket itself identifies one dispatch; repeating an account ID is not enough.
public sealed class InboxTurn
{
    internal InboxTurn(InboxAccount account, TimeSpan due) => (Account, Due) = (account, due);
    public InboxAccount Account { get; }
    // Periodic slot or manual request time, before capacity and Retry-After delays.
    public TimeSpan Due { get; }
}

// All calls are serialized by one owner. Times are elapsed on the same monotonic
// timeline, not wall-clock timestamps. This class never starts a timer or performs I/O.
public sealed class InboxScheduler
{
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(240);
    public const int MaxActive = 6;
    public const int MaxActivePerProvider = 3;

    // Internal deadlines can exceed the last representable caller timestamp.
    private sealed class Entry(InboxAccount account, Int128 firstSlot)
    {
        public readonly InboxAccount Account = account;
        public Int128 NextSlot = firstSlot;
        public Int128? Requested;
        public Int128 NotBefore;
    }

    private readonly Dictionary<int, Entry> accounts = new();
    private readonly Dictionary<int, (InboxTurn Ticket, Entry Owner)> active = new();
    private static readonly StringComparer ProviderComparer = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, Int128> providerNotBefore = new(ProviderComparer);
    private TimeSpan clock;

    public InboxScheduler(IEnumerable<InboxAccount> accounts, TimeSpan start)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentOutOfRangeException.ThrowIfLessThan(start, TimeSpan.Zero);
        var ordered = accounts.Select(Validate).OrderBy(a => a.Id).ToArray();
        for (int i = 0; i < ordered.Length; i++)
            Add(ordered[i], (Int128)start.Ticks + (Int128)i * Period.Ticks / ordered.Length);
    }

    // An incremental addition (or re-addition) has an explicit first slot;
    // it never moves another account's established cadence.
    public void AddAccount(InboxAccount account, TimeSpan firstDue)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(firstDue, TimeSpan.Zero);
        Add(Validate(account), firstDue.Ticks);
    }

    private static InboxAccount Validate(InboxAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.Provider);
        if (account.Provider.Trim() != account.Provider)
            throw new ArgumentException("Provider key contains surrounding whitespace.", nameof(account));
        return account;
    }

    private void Add(InboxAccount account, Int128 due)
    {
        if (!accounts.TryAdd(account.Id, new Entry(account, due)))
            throw new ArgumentException("Duplicate account ID.", nameof(account));
    }

    // Unstarted work disappears immediately. A dispatched operation still occupies
    // its physical slots until its owner reports completion (including cancellation).
    public bool RemoveAccount(int accountId) => accounts.Remove(accountId);

    // A manual refresh uses normal capacity and backoff without moving the periodic slots.
    public void RequestRefresh(int accountId, TimeSpan now)
    {
        Observe(now);
        if (accounts.TryGetValue(accountId, out var entry) && !active.ContainsKey(accountId) && now.Ticks < entry.NextSlot)
            entry.Requested ??= now.Ticks;
    }

    public bool TryTake(TimeSpan now, [NotNullWhen(true)] out InboxTurn? turn)
    {
        Observe(now);
        turn = null;
        if (active.Count >= MaxActive) return false;

        Entry? best = null;
        Int128 earliest = 0;
        foreach (var entry in accounts.Values)
        {
            var a = entry.Account;
            if (active.ContainsKey(a.Id)) continue;
            if (entry.NotBefore > now.Ticks || providerNotBefore.GetValueOrDefault(a.Provider) > now.Ticks)
                continue;
            var due = entry.Requested ?? entry.NextSlot;
            if (due > now.Ticks || (best is not null &&
                (due > earliest || (due == earliest && a.Id >= best.Account.Id)))) continue;

            // Never reserve a global slot while waiting for provider capacity.
            if (active.Values.Count(v => ProviderComparer.Equals(v.Ticket.Account.Provider, a.Provider))
                >= MaxActivePerProvider) continue;
            best = entry;
            earliest = due;
        }
        if (best is null) return false;
        turn = new InboxTurn(best.Account, TimeSpan.FromTicks((long)earliest));
        active.Add(best.Account.Id, (turn, best));
        return true;
    }

    // Account-scoped Retry-After by default; providerWide extends the floor to
    // every account in the same bucket, including new arrivals. A shorter delay
    // never clears a longer provider delay reported by another operation.
    public bool TryComplete(InboxTurn turn, TimeSpan now, TimeSpan retryAfter = default,
        bool providerWide = false)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var a = turn.Account;
        if (!active.TryGetValue(a.Id, out var dispatched) || !ReferenceEquals(dispatched.Ticket, turn))
            return false;

        if (!accounts.TryGetValue(a.Id, out var entry) || !ReferenceEquals(entry, dispatched.Owner))
        {
            active.Remove(a.Id);
            return false; // Retired generation: free its slot, discard its result and delay.
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(retryAfter, TimeSpan.Zero);
        Observe(now);
        active.Remove(a.Id);
        // Jump directly to the first original slot strictly after completion,
        // even after a long suspend or a delayed retry. No replay and no drift.
        entry.Requested = null;
        if (entry.NextSlot <= now.Ticks)
            entry.NextSlot += ((now.Ticks - entry.NextSlot) / Period.Ticks + 1) * Period.Ticks;
        entry.NotBefore = (Int128)now.Ticks + retryAfter.Ticks;
        if (providerWide && retryAfter > TimeSpan.Zero)
            providerNotBefore[a.Provider] = Int128.Max(providerNotBefore.GetValueOrDefault(a.Provider), entry.NotBefore);
        return true;
    }

    private void Observe(TimeSpan now)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(now, clock);
        clock = now;
        if (providerNotBefore.Count == 0) return;
        foreach (var provider in providerNotBefore.Where(p => p.Value <= now.Ticks).Select(p => p.Key).ToArray())
            providerNotBefore.Remove(provider);
    }
}
