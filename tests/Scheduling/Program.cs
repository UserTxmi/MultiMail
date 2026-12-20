using MultiMail.Core.Scheduling;

namespace MultiMail.Tests.Scheduling;

internal static class Program
{
    private static TimeSpan S(long seconds) => TimeSpan.FromSeconds(seconds);
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static InboxTurn Take(InboxScheduler s, TimeSpan time, int expected)
    {
        if (!s.TryTake(time, out var turn))
            throw new InvalidOperationException($"No dispatch for {expected} at {time}.");
        Check(turn.Account.Id == expected, $"Expected account {expected}, got {turn.Account.Id} at {time}.");
        return turn;
    }

    private static void None(InboxScheduler s, TimeSpan time) =>
        Check(!s.TryTake(time, out var turn) && turn is null, $"Unexpected dispatch at {time}.");

    private static void Finish(InboxScheduler s, InboxTurn turn, TimeSpan time,
        TimeSpan delay = default, bool provider = false) =>
        Check(s.TryComplete(turn, time, delay, provider), $"Completion rejected for {turn.Account.Id}.");

    private static void Stagger(int n)
    {
        const long windowTicks = 240 * TimeSpan.TicksPerSecond;
        var start = S(17);
        var roster = Enumerable.Range(1, n).Reverse().Select(i => new InboxAccount(i, $"p{i % 4}"));
        var s = new InboxScheduler(roster, start);
        for (int round = 0; round < 3; round++)
        for (int i = 0; i < n; i++)
        {
            var due = start + TimeSpan.FromTicks(round * windowTicks + i * windowTicks / n);
            None(s, due - Tick);
            var t = Take(s, due, i + 1);
            Check(t.Due == due, "Spacing or cadence changed.");
            None(s, due);
            Finish(s, t, due);
            None(s, due);
        }
    }

    private static void FairCapacity()
    {
        var s = new InboxScheduler(Enumerable.Range(1, 10)
            .Select(i => new InboxAccount(i, i <= 4 ? "A" : i == 5 ? "a" : i <= 8 ? "B" : "C")), S(0));
        var now = S(240); // All due; A reaches capacity while accounts 4 and 5 still wait.
        var turns = new[] { 1, 2, 3, 6, 7, 8 }.Select(i => Take(s, now, i)).ToArray();
        None(s, now); // Global cap, even though C has free capacity.
        Finish(s, turns[3], now);
        var healthy = Take(s, now, 9); // B freed a slot, but A remains saturated.
        Check(healthy.Account.Provider == "C", "Healthy provider blocked.");
        None(s, now);
        Finish(s, turns[0], now);
        Take(s, now, 4); // Oldest eligible now wins.
        None(s, now);
    }

    private static void ServerDelay()
    {
        var s = new InboxScheduler([new(1, "p"), new(2, "P"), new(3, "q")], S(0));
        var a = Take(s, S(300), 1);
        var b = Take(s, S(300), 2);
        var c = Take(s, S(300), 3);
        Finish(s, a, S(300), S(600), provider: true); // p is paused through t < 900.
        Finish(s, b, S(300), S(10), provider: true);  // Does not shorten p's pause.
        Finish(s, c, S(300));
        s.AddAccount(new(4, "P"), S(350));
        None(s, S(399));
        Finish(s, Take(s, S(400), 3), S(400)); // q continues.
        Finish(s, Take(s, S(899), 3), S(899));
        None(s, S(900) - Tick);
        var resumed = new[] { 2, 4, 1 }.Select(i => Take(s, S(900), i)).ToArray();
        // Once the gate opens, oldest nominal slot first (320, 350, 480).
        foreach (var turn in resumed) Finish(s, turn, S(900));
        None(s, S(900));
        Finish(s, Take(s, S(960), 1), S(960)); // Original phase, not 900+240.
    }

    private static void PerAccountDelay()
    {
        var s = new InboxScheduler([new(1, "P"), new(2, "P")], S(0));
        Finish(s, Take(s, S(0), 1), S(0), S(550));
        Finish(s, Take(s, S(120), 2), S(120));
        Finish(s, Take(s, S(360), 2), S(360));
        None(s, S(550) - Tick);
        var retry = Take(s, S(550), 1);
        Check(retry.Due == S(240), "Retry moved the nominal grid slot.");
        Finish(s, retry, S(550));
        Finish(s, Take(s, S(600), 2), S(600));
        Finish(s, Take(s, S(720), 1), S(720));
    }

    private static void ManualRefresh()
    {
        var s = new InboxScheduler([new(1, "p"), new(2, "p")], S(0));
        Finish(s, Take(s, S(0), 1), S(0), S(45));
        s.RequestRefresh(1, S(10));
        s.RequestRefresh(2, S(10));
        var early = Take(s, S(10), 2);
        s.RequestRefresh(2, S(11));
        Finish(s, early, S(12));
        None(s, S(45) - Tick);
        Finish(s, Take(s, S(45), 1), S(46));
        None(s, S(120) - Tick);
        Finish(s, Take(s, S(120), 2), S(121));
        None(s, S(240) - Tick);
        Take(s, S(240), 1);
    }

    private static void Suspend()
    {
        var s = new InboxScheduler([new(1, "P"), new(2, "Q")], S(0));
        var a = Take(s, S(0), 1);
        var wake = TimeSpan.FromDays(1000); // Exactly on phase 0.
        var b = Take(s, wake, 2);
        None(s, wake);
        Finish(s, a, wake);
        Finish(s, b, wake);
        None(s, wake + S(120) - Tick);
        Finish(s, Take(s, wake + S(120), 2), wake + S(120));
        Finish(s, Take(s, wake + S(240), 1), wake + S(240));
    }

    private static void RevokeAndReadd()
    {
        var s = new InboxScheduler([], S(0));
        for (int i = 1; i <= 7; i++) s.AddAccount(new(i, $"P{i}"), S(0));
        var first = Take(s, S(0), 1);
        for (int i = 2; i <= 6; i++) Take(s, S(0), i);
        Check(s.RemoveAccount(1) && !s.RemoveAccount(1), "Removal was not idempotent.");
        s.AddAccount(new(1, "replacement"), S(0));
        None(s, S(0)); // Removed operation is still physically outstanding.
        Check(!s.TryComplete(first, S(1), S(9999), true), "Retired generation accepted.");
        var fresh = Take(s, S(1), 1);
        Check(fresh.Account.Provider == "replacement", "Old provider retained.");
        Check(!s.TryComplete(first, S(1)), "Late duplicate accepted.");
        None(s, S(1)); // Duplicate cannot free the replacement's slot.
        Finish(s, fresh, S(1));
        Check(s.RemoveAccount(7), "Queued removal failed.");
        None(s, S(1));
    }

    private static void StaleAndForeign()
    {
        var roster = new InboxAccount[] { new(1, "P") };
        var s = new InboxScheduler(roster, S(0));
        var other = new InboxScheduler(roster, S(0));
        var a = Take(s, S(0), 1);
        var foreign = Take(other, S(0), 1);
        Check(!s.TryComplete(foreign, S(0)), "Foreign ticket accepted.");
        None(s, S(240));
        Finish(s, a, S(240));
        None(s, S(480) - Tick);
        var current = Take(s, S(480), 1);
        Check(!s.TryComplete(a, S(480), S(1000), true), "Old result changed live work.");
        None(s, S(480));
        Finish(s, current, S(480));
        Take(s, S(720), 1);
    }

    private static void InputAndTimeLimits()
    {
        var empty = new InboxScheduler([], S(0));
        None(empty, S(9));
        Throws<ArgumentOutOfRangeException>(() => empty.TryTake(S(8), out _));
        Throws<ArgumentException>(() => new InboxScheduler([new(1, "p"), new(1, "q")], S(0)));
        Throws<ArgumentException>(() => empty.AddAccount(new(2, " "), S(0)));
        var edge = new InboxScheduler([new(1, "p"), new(2, "q")], TimeSpan.MaxValue);
        var last = Take(edge, TimeSpan.MaxValue, 1);
        Throws<ArgumentOutOfRangeException>(() => edge.TryComplete(last, TimeSpan.MaxValue, -Tick));
        Finish(edge, last, TimeSpan.MaxValue, TimeSpan.MaxValue, true);
        None(edge, TimeSpan.MaxValue); // Neither first-slot overflow nor fictitious final replay.
    }

    private static int Main()
    {
        (string Name, Action Run)[] cases =
        [
            ("100 accounts, three 240-second windows", () => Stagger(100)),
            ("31 accounts, fractional spacing", () => Stagger(31)),
            ("global / provider / account capacity and fairness", FairCapacity),
            ("provider Retry-After and healthy-provider progress", ServerDelay),
            ("account-scoped Retry-After", PerAccountDelay),
            ("manual refresh preserves backoff and staggered slots", ManualRefresh),
            ("long suspension and coalescing", Suspend),
            ("removal, re-addition, late completion", RevokeAndReadd),
            ("duplicate and foreign tickets", StaleAndForeign),
            ("invalid inputs and timestamp limits", InputAndTimeLimits)
        ];
        int failed = 0;
        foreach (var test in cases)
        {
            try { test.Run(); Console.WriteLine($"PASS {test.Name}"); }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"FAIL {test.Name}: {error.Message}");
            }
        }
        Console.WriteLine($"{cases.Length - failed}/{cases.Length} passed");
        return failed == 0 ? 0 : 1;
    }
}
