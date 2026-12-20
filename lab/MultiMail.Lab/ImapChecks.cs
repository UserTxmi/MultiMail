using MultiMail.Core.Imap;

namespace MultiMail.Lab;

internal static class ImapChecks
{
    public static void Run()
    {
        Expect(new(4, 1, 0), null, new(false, null));
        Expect(new(4, 42, 3), null, new(false, new HeaderRequest.Recent(1, 3)));
        Expect(new(4, 6000, 501), null, new(false, new HeaderRequest.Recent(2, 501)));
        Expect(new(4, 6000, 501), new(4, 5999), new(false, null));
        Expect(new(4, 6000, 501), new(4, 5730), new(false, new HeaderRequest.ByUid(5731, 5999)));
        Expect(new(5, 20, 3), new(4, 5999), new(true, new HeaderRequest.Recent(1, 3)));
        Expect(new(5, 1, 0), new(4, 5999), new(true, null));
        Expect(new(4, uint.MaxValue, 2), new(4, uint.MaxValue - 2),
            new(false, new HeaderRequest.ByUid(uint.MaxValue - 1, uint.MaxValue - 1)));
        Expect(new(4, uint.MaxValue, 1), new(4, uint.MaxValue - 1), new(false, null));
        Reject<InvalidDataException>(new(4, 1, 0), new(4, uint.MaxValue));
        Reject<ArgumentException>(new(4, 500, 500), null);
        Reject<ArgumentOutOfRangeException>(new(0, 1, 0), null);
        Reject<ArgumentOutOfRangeException>(new(4, 0, 0), null);
        Reject<ArgumentOutOfRangeException>(new(4, 1, 0), new(0, 0));
        Console.WriteLine("IMAP: ventana inicial, altas, cambio de UIDVALIDITY y límites correctos.");
    }

    private static void Expect(MailboxSnapshot snapshot, SyncCursor? cursor, HeaderWindow expected)
    {
        var result = HeaderWindow.Plan(snapshot, cursor);
        if (result != expected) throw new Exception($"Expected {expected}, got {result}");
    }

    private static void Reject<T>(MailboxSnapshot snapshot, SyncCursor? cursor) where T : Exception
    {
        try { HeaderWindow.Plan(snapshot, cursor); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }
}
