using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MultiMail.Core.Imap;

namespace MultiMail.Folders;

public sealed record FolderHeader(uint Uid, DateTimeOffset Date, string Sender, string Subject, bool Unread);
public sealed record FolderPage(uint Validity, int Total, IReadOnlyList<FolderHeader> Headers);

// ScannedThrough is the end of a successfully scanned numeric UID interval, not an assigned UID.
// Persist it only after consuming this batch. This cursor discovers arrivals, not flag changes or expunges.
public sealed record FolderAdditions(uint Validity, uint ScannedThrough, bool HasMore,
    IReadOnlyList<FolderHeader> Headers);

public static class FolderReader
{
    private const int MaxPage = 50;
    private const MessageSummaryItems Metadata = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags |
        MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate;

    public static async Task<IReadOnlyList<RemoteFolder>> ListAsync(ImapClient client, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ct.ThrowIfCancellationRequested();
        if (!client.IsAuthenticated) throw new InvalidOperationException("An authenticated IMAP session is required.");

        var entries = new List<RemoteFolder>();
        bool listedInbox = false;
        var namespaces = client.PersonalNamespaces.Concat(client.SharedNamespaces).Concat(client.OtherNamespaces)
            .DistinctBy(ns => (ns.Path, ns.DirectorySeparator));
        foreach (var ns in namespaces)
        {
            var folders = await client.GetFoldersAsync(ns, StatusItems.None, false, ct).ConfigureAwait(false);
            foreach (var folder in folders)
            {
                ct.ThrowIfCancellationRequested();
                if (folder.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) listedInbox = true;
                Add(folder);
            }
        }

        ct.ThrowIfCancellationRequested();
        // Some namespace listings omit INBOX. Never override an explicit nonselectable LIST result.
        if (!listedInbox) Add(client.Inbox);
        return FolderCatalog.Normalize(entries);

        void Add(IMailFolder folder)
        {
            if (!Selectable(folder)) return;
            var attrs = folder.Attributes;
            // Emit each role separately so Normalize can resolve contradictions, even within one LIST row.
            bool any = false;
            Role(FolderAttributes.Inbox, FolderRole.Inbox);
            Role(FolderAttributes.Sent, FolderRole.Sent);
            Role(FolderAttributes.Drafts, FolderRole.Drafts);
            Role(FolderAttributes.Trash, FolderRole.Trash);
            Role(FolderAttributes.Archive, FolderRole.Archive);
            Role(FolderAttributes.Junk, FolderRole.Junk);
            if (!any) entries.Add(new(folder.FullName, FolderRole.Other));
            void Role(FolderAttributes flag, FolderRole role)
            {
                if ((attrs & flag) == 0) return;
                any = true;
                entries.Add(new(folder.FullName, role));
            }
        }
    }

    // Offsets are temporary positions in the current selection. A later page is not a
    // reconciliation of intervening expunges, even when the two counts happen to match.
    public static async Task<FolderPage> PageAsync(IMailFolder folder, int skip, int size, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        CheckSize(size);
        var validity = CheckSelection(folder, ct);
        var total = folder.Count;
        ArgumentOutOfRangeException.ThrowIfNegative(total);
        if (skip >= total) return new(validity, total, Array.Empty<FolderHeader>());

        int end = total - skip - 1;
        int start = Math.Max(0, end - size + 1);
        var rows = await folder.FetchAsync(start, end, new FetchRequest(Metadata), ct).ConfigureAwait(false);
        CheckStable(folder, validity, ct);
        if (folder.Count != total) throw new InvalidDataException("Mailbox size changed; refresh the page.");
        return new(validity, total, Headers(rows, validity, row => row.Index >= start && row.Index <= end, ct));
    }

    // Scan at most size (1..50) UID *values*, so even a sparse or very large mailbox needs no unbounded SEARCH.
    // An empty batch may still have HasMore; the next call resumes after ScannedThrough.
    public static async Task<FolderAdditions> AdditionsAsync(IMailFolder folder, SyncCursor cursor, int size,
        CancellationToken ct)
    {
        CheckSize(size);
        var validity = CheckSelection(folder, ct);
        if (cursor.UidValidity != validity) throw new InvalidDataException("UIDVALIDITY changed; reset the cursor.");
        var next = folder.UidNext;
        if (next is not { IsValid: true } || (next.Value.Validity != 0 && next.Value.Validity != validity))
            throw new InvalidDataException("UIDNEXT is unknown for this selection.");
        uint last = next.Value.Id - 1;
        if (cursor.LastProcessedUid > last) throw new InvalidDataException("UIDNEXT regressed; reset the cursor.");
        if (cursor.LastProcessedUid == last) return new(validity, last, false, Array.Empty<FolderHeader>());

        uint first = cursor.LastProcessedUid + 1;
        uint end = cursor.LastProcessedUid + Math.Min(last - cursor.LastProcessedUid, (uint)size);
        var range = new UniqueIdRange(new UniqueId(validity, first), new UniqueId(validity, end));
        var rows = await folder.FetchAsync(range, new FetchRequest(Metadata), ct).ConfigureAwait(false);
        CheckStable(folder, validity, ct);
        return new(validity, end, end < last, Headers(rows, validity,
            row => row.UniqueId.IsValid && row.UniqueId.Id >= first && row.UniqueId.Id <= end, ct));
    }

    private static bool Selectable(IMailFolder folder) => folder.Exists &&
        (folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0;

    private static uint CheckSelection(IMailFolder folder, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ct.ThrowIfCancellationRequested();
        if (!Selectable(folder) || !folder.IsOpen || folder.Access != FolderAccess.ReadOnly)
            throw new InvalidOperationException("A selectable folder already open read-only is required.");
        uint validity = folder.UidValidity;
        if (validity == 0) throw new InvalidDataException("The selected folder has no UIDVALIDITY.");
        return validity;
    }

    private static void CheckStable(IMailFolder folder, uint validity, CancellationToken ct)
    {
        if (CheckSelection(folder, ct) != validity)
            throw new InvalidDataException("UIDVALIDITY changed during the read.");
    }

    private static void CheckSize(int size)
    {
        if (size is < 1 or > MaxPage) throw new ArgumentOutOfRangeException(nameof(size));
    }

    private static FolderHeader[] Headers(IEnumerable<IMessageSummary> rows, uint validity,
        Func<IMessageSummary, bool> requested, CancellationToken ct)
    {
        var result = new Dictionary<uint, FolderHeader>();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!requested(row)) continue; // FETCH can include unsolicited updates outside the request.
            var uid = row.UniqueId;
            if (!uid.IsValid || (uid.Validity != 0 && uid.Validity != validity) ||
                row.Envelope is null || row.Flags is not { } flags)
                throw new InvalidDataException("Incomplete or inconsistent IMAP header.");
            result[uid.Id] = new(uid.Id, row.InternalDate ?? row.Envelope.Date ?? DateTimeOffset.UnixEpoch,
                Display(row.Envelope.From?.ToString(), "Sin remitente"), Display(row.Envelope.Subject, "Sin asunto"),
                (flags & MessageFlags.Seen) == 0);
        }
        ct.ThrowIfCancellationRequested();
        return result.Values.OrderByDescending(h => h.Uid).ToArray();
    }

    // Bound each display value to 320 Unicode scalars, without splitting surrogate pairs.
    private static string Display(string? text, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var line = new StringBuilder(Math.Min(text.Length, 320));
        int left = 320;
        foreach (var rune in text.EnumerateRunes())
        {
            if (left-- == 0) break;
            line.Append(Rune.IsControl(rune) ? " " : rune.ToString());
        }
        return line.ToString();
    }
}
