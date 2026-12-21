using System.Globalization;
using System.Net;
using System.Text.Json;

namespace MultiMail.Core.Gmail;

/// <summary>First inbox page and a checkpoint for the same account. Contains no credential.</summary>
public sealed class GmailSnapshot
{
    internal GmailSnapshot(CloudPage page, string historyId) => (Page, HistoryId) = (page, historyId);
    public CloudPage Page { get; }
    public string HistoryId { get; }
    public override string ToString() => nameof(GmailSnapshot);
}

public sealed partial class GmailReader
{
    private const int WindowSize = 50, WindowAttempts = 2;
    private const int HistoryBytes = 256 * 1024, HistoryPages = 8, RecordsPerPage = 100;
    private const int ChangeEntries = 2048, ChangedIds = 512;
    // Do not filter by label: removing INBOX and deleting a message must be observable too.
    private const string HistoryFields = "&fields=historyId,nextPageToken,history(id,messages(id)," +
        "messagesAdded(message(id)),messagesDeleted(message(id)),labelsAdded(message(id),labelIds)," +
        "labelsRemoved(message(id),labelIds))";

    /// <summary>Synchronizes the first 50 inbox headers. The caller owns and partitions snapshots
    /// by account (not by access token) and replaces one only after successful completion.</summary>
    public Task<GmailSnapshot> SyncInboxAsync(string accessToken, GmailSnapshot? previous, CancellationToken ct) =>
        SyncInboxAsync(new FixedAccess(accessToken), previous, ct);

    public async Task<GmailSnapshot> SyncInboxAsync(IGmailRequests requests, GmailSnapshot? previous, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (previous is not null)
        {
            var changes = await ReadHistoryAsync(requests, previous.HistoryId, ct).ConfigureAwait(false);
            if (changes is not null)
            {
                CloudPage current = changes.HasRecords
                    ? await ReadWindowAsync(requests, previous.Page, changes, ct).ConfigureAwait(false)
                    : previous.Page;
                ct.ThrowIfCancellationRequested();
                return ReferenceEquals(current, previous.Page) && changes.Checkpoint == previous.HistoryId
                    ? previous : new GmailSnapshot(current, changes.Checkpoint);
            }
        }

        // Capture the watermark BEFORE the list. Changes during the scan may already be visible;
        // they remain eligible for replay. Never stamp a stale first page with a newer profile ID.
        string baseline = await GetAsync("profile?fields=historyId", requests, ProfileLimit,
            (root, _) => HistoryNumber(root, "historyId").Text, ct).ConfigureAwait(false);
        if (previous is not null && Number(baseline) < Number(previous.HistoryId)) throw InvalidResponse();
        var first = await ReadWindowAsync(requests, null, null, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new GmailSnapshot(first, baseline);
    }

    private async Task<HistoryDelta?> ReadHistoryAsync(IGmailRequests requests, string start, CancellationToken ct)
    {
        var changes = new HistoryDelta(start);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string route = "history?startHistoryId=" + Uri.EscapeDataString(start) + "&maxResults=" +
            RecordsPerPage.ToString(CultureInfo.InvariantCulture) + HistoryFields;
        string? next = null;
        for (int n = 0; n < HistoryPages; n++)
        {
            string request = route + (next is null ? "" : "&pageToken=" + Uri.EscapeDataString(next));
            (bool usable, string? following) page;
            try
            {
                page = await GetAsync(request, requests, HistoryBytes, changes.AddPage, ct).ConfigureAwait(false);
            }
            catch (GmailReadException e) when (e.StatusCode == HttpStatusCode.NotFound && e.RetryAfter is null)
            {
                return null; // expired checkpoint, not a blanket HTTP retry
            }
            if (!page.usable) return null;
            next = page.following;
            if (next is null) return changes;
            if (!tokens.Add(next)) return null;
        }
        return null; // Never commit a partially exhausted history stream.
    }

    private async Task<CloudPage> ReadWindowAsync(IGmailRequests requests, CloudPage? previous, HistoryDelta? changes,
        CancellationToken ct)
    {
        var known = new Dictionary<string, CloudHeader>(StringComparer.Ordinal);
        if (previous is not null && changes is not null)
            foreach (var header in previous.Headers)
            {
                var effect = changes.EffectFor(header.Id);
                if (effect.HasFlag(Effect.Reload)) continue;
                bool unread = effect switch { Effect.Read => false, Effect.Unread => true, _ => header.Unread };
                known.Add(header.Id, unread == header.Unread ? header : header with { Unread = unread });
            }

        // The provider's first-page list decides membership, tie order and continuation together.
        // At most one relist if a listed item vanished/was archived during metadata retrieval.
        for (int attempt = 0; attempt < WindowAttempts; attempt++)
        {
            var (ids, next) = await ListInboxIdsAsync(requests, WindowSize, null, true, ct).ConfigureAwait(false);
            var result = new List<CloudHeader>(ids.Length);
            foreach (string id in ids)
            {
                ct.ThrowIfCancellationRequested();
                if (!known.TryGetValue(id, out var h))
                {
                    try { h = await MetadataAsync(requests, id, true, ct).ConfigureAwait(false); }
                    catch (GmailReadException e) when (e.StatusCode == HttpStatusCode.NotFound && e.RetryAfter is null)
                    { break; }
                    if (h is null) break;
                    known.Add(id, h);
                }
                result.Add(h);
            }
            if (result.Count == ids.Length)
                return new CloudPage(Array.AsReadOnly(result.OrderByDescending(h => h.Date).ToArray()), next);
        }
        throw InvalidResponse(); // Do not return a short page or an advanced checkpoint for it.
    }

    private static ulong Number(string text) =>
        text.Length is > 0 and <= 20 && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture,
            out var n) && n != 0 ? n : throw InvalidResponse();

    private static (string Text, ulong Value) HistoryNumber(JsonElement obj, string key)
    {
        string s = Field(obj, key, 20);
        return (s, Number(s));
    }

    [Flags]
    private enum Effect { None = 0, Read = 1, Unread = 2, Reload = 4 }

    private sealed class HistoryDelta(string start)
    {
        private ulong lastRecord = Number(start), lastMailbox = Number(start);
        private int entries;
        private readonly Dictionary<string, Effect> effects = new(StringComparer.Ordinal);
        internal string Checkpoint { get; private set; } = start;
        internal bool HasRecords { get; private set; }
        internal Effect EffectFor(string id) => effects.GetValueOrDefault(id);

        internal (bool, string?) AddPage(JsonElement root, CancellationToken ct)
        {
            var (tip, high) = HistoryNumber(root, "historyId");
            if (high < lastMailbox) return (false, null);
            lastMailbox = high;
            string? next = null;
            if (root.TryGetProperty("nextPageToken", out var t))
            {
                next = t.GetString();
                if (!Opaque(next, MaxCursor)) throw InvalidResponse();
            }
            bool hasHistory = root.TryGetProperty("history", out var history);
            if (!hasHistory && next is not null) return (false, null);
            if (hasHistory)
            {
                if (history.ValueKind != JsonValueKind.Array) throw InvalidResponse();
                int count = history.GetArrayLength();
                if (count > RecordsPerPage || (next is not null && count == 0)) return (false, null);
                foreach (var record in history.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    var (_, id) = HistoryNumber(record, "id");
                    if (id <= lastRecord || id > high || !AddRecord(record, ct)) return (false, null);
                    lastRecord = id;
                    HasRecords = true;
                }
            }
            Checkpoint = tip; // Published only after a valid page without nextPageToken.
            return (true, next);
        }

        private bool AddRecord(JsonElement record, CancellationToken ct)
        {
            var local = new Dictionary<string, Effect>(StringComparer.Ordinal);
            foreach (string key in EventFields)
            {
                if (!record.TryGetProperty(key, out var events)) continue;
                if (events.ValueKind != JsonValueKind.Array) throw InvalidResponse();
                foreach (var item in events.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (++entries > ChangeEntries) return false;
                    bool generic = key == "messages";
                    string id = Field(generic ? item : item.GetProperty("message"), "id", MaxId);
                    if (!ValidId(id)) throw InvalidResponse();
                    // Gmail also lists the same message in 'messages'. Use that unspecific entry
                    // only when the typed events did not account for this particular ID.
                    if (generic && local.ContainsKey(id)) continue;
                    Effect update = Effect.Reload;
                    if (key is "labelsAdded" or "labelsRemoved")
                        update = ChangesUnread(item) ? (key == "labelsAdded" ? Effect.Unread : Effect.Read) : Effect.None;
                    local[id] = local.GetValueOrDefault(id) | update;
                    if (local.Count > ChangedIds) return false;
                }
            }
            if (local.Count == 0) return false; // Cannot attribute the record: rebuild from a new baseline.
            foreach (var (id, value) in local)
            {
                // Opposite changes within one record have no defined relative order. A metadata
                // refresh is safe in that case, and for an addition/deletion or untyped change.
                var update = value == (Effect.Read | Effect.Unread) || value.HasFlag(Effect.Reload)
                    ? Effect.Reload : value;
                if (update != Effect.None && EffectFor(id) != Effect.Reload) effects[id] = update;
                if (effects.Count > ChangedIds) return false;
            }
            return true;
        }

        private static bool ChangesUnread(JsonElement item)
        {
            var labels = item.GetProperty("labelIds");
            if (labels.ValueKind != JsonValueKind.Array || labels.GetArrayLength() is < 1 or > 512)
                throw InvalidResponse();
            bool unread = false;
            foreach (var label in labels.EnumerateArray())
            {
                string? v = label.GetString();
                if (!Clean(v, 256, false)) throw InvalidResponse();
                unread |= v == "UNREAD";
            }
            return unread;
        }

        // Specific events must be processed before 'messages'; order within each group is irrelevant.
        private static readonly string[] EventFields = ["messagesAdded", "messagesDeleted", "labelsAdded", "labelsRemoved", "messages"];
    }
}
