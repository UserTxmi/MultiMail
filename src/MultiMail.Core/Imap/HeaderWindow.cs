namespace MultiMail.Core.Imap;

public readonly record struct MailboxSnapshot(uint UidValidity, uint UidNext, uint Count);
public readonly record struct SyncCursor(uint UidValidity, uint LastProcessedUid);

public abstract record HeaderRequest
{
    // Sequence numbers are one-based and only meaningful in the current SELECT.
    public sealed record Recent(uint FirstSequence, uint LastSequence) : HeaderRequest;
    public sealed record ByUid(uint FirstUid, uint LastUid) : HeaderRequest;
}

public readonly record struct HeaderWindow(bool InvalidateFolder, HeaderRequest? Request)
{
    public const int Capacity = 500;

    // Plans new arrivals only. Flag changes and expunges require reconciliation.
    // Advance a cursor only after the fetched headers are committed to storage.
    public static HeaderWindow Plan(MailboxSnapshot snapshot, SyncCursor? cursor)
    {
        ArgumentOutOfRangeException.ThrowIfZero(snapshot.UidValidity);
        ArgumentOutOfRangeException.ThrowIfZero(snapshot.UidNext);
        if (snapshot.Count >= snapshot.UidNext)
            throw new ArgumentException("Message count exceeds the available UIDs.", nameof(snapshot));
        if (cursor is { UidValidity: 0 }) throw new ArgumentOutOfRangeException(nameof(cursor));

        bool changed = cursor.HasValue && cursor.Value.UidValidity != snapshot.UidValidity;
        if (!changed && cursor?.LastProcessedUid >= snapshot.UidNext)
            throw new InvalidDataException("UIDNEXT regressed without a UIDVALIDITY change.");

        if (snapshot.Count == 0) return new(changed, null);
        if (changed || cursor is null)
        {
            var first = snapshot.Count > Capacity ? snapshot.Count - Capacity + 1 : 1u;
            return new(changed, new HeaderRequest.Recent(first, snapshot.Count));
        }

        uint last = snapshot.UidNext - 1;
        if (cursor.Value.LastProcessedUid == last) return new(false, null);
        // The provider may have gaps. The transport must page actual matches.
        return new(false, new HeaderRequest.ByUid(cursor.Value.LastProcessedUid + 1, last));
    }
}
