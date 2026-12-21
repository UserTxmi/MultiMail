using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text;
using System.Text.Json;

namespace MultiMail.Core.Gmail;

public sealed record CloudHeader(string Id, DateTimeOffset Date, string Sender, string Subject, bool Unread)
{
    public override string ToString() => nameof(CloudHeader);
}

public sealed record CloudPage(IReadOnlyList<CloudHeader> Headers, string? NextCursor)
{
    public override string ToString() => nameof(CloudPage);
}

public enum BodyIssue { None, NoText, Headers, Encoding, TooLarge, External, Malformed }

public sealed record CloudBody(string Text, bool IsHtml, BodyIssue Issue = BodyIssue.None, bool CanReadOriginal = false)
{
    public bool Incomplete => Issue != BodyIssue.None;
    public override string ToString() => nameof(CloudBody);
}

// Provider status and retry delay are useful to the caller. Response text, request URIs,
// credentials and exceptions from handlers/parsers must not cross this boundary.
public sealed class GmailReadException : HttpRequestException
{
    public TimeSpan? RetryAfter { get; }

    internal GmailReadException(string message, HttpStatusCode? status = null, TimeSpan? retryAfter = null)
        : base(message, null, status) => RetryAfter = retryAfter;
}

// A page can need many GETs. The caller owns the account's turn and authorization
// for each one, including consuming the response and handling a rejected token.
public interface IGmailRequests
{
    Task<T> RunAsync<T>(Func<string, Task<T>> request, CancellationToken ct);
}

public sealed partial class GmailReader : IDisposable
{
    public const string RequiredScope = "https://www.googleapis.com/auth/gmail.readonly";
    private const string Root = "https://gmail.googleapis.com/gmail/v1/users/me/";
    private const int MaxConcurrent = 4;
    private const int MaxId = 1024, MaxCursor = 4096;
    private const int ProfileLimit = 16 * 1024, ListLimit = 128 * 1024;
    private const int MetadataLimit = 128 * 1024, FullLimit = 4 * 1024 * 1024;
    private readonly HttpClient client;
    private readonly SemaphoreSlim slots = new(MaxConcurrent);
    private readonly int metadataConcurrency;
    private readonly CancellationTokenSource lifetime = new();

    public GmailReader() : this(1) { }

    public GmailReader(int metadataConcurrency) : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        ActivityHeadersPropagator = null,
        AutomaticDecompression = DecompressionMethods.None,
        MaxResponseHeadersLength = 32,
        MaxResponseDrainSize = 0
    }, metadataConcurrency) { }

    // Ownership of the injected handler transfers to the reader. Tests supply a network-free handler.
    public GmailReader(HttpMessageHandler handler, int metadataConcurrency = MaxConcurrent)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (metadataConcurrency is < 1 or > MaxConcurrent) throw new ArgumentOutOfRangeException(nameof(metadataConcurrency));
        this.metadataConcurrency = metadataConcurrency;
        client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose()
    {
        // Cancel both pending leases and reads of responses already handed to the caller's task.
        lifetime.Cancel();
        client.Dispose();
    }

    public Task<string> AddressAsync(string accessToken, CancellationToken ct) =>
        GetAsync("profile?fields=emailAddress", accessToken, ProfileLimit, (root, _) =>
        {
            string value = Field(root, "emailAddress", 320);
            if (!MailAddress.TryCreate(value, out var address) || address.Address != value)
                throw InvalidResponse();
            return value;
        }, ct);

    private sealed class FixedAccess(string token) : IGmailRequests
    {
        public Task<T> RunAsync<T>(Func<string, Task<T>> request, CancellationToken ct) => request(token);
    }

    public Task<CloudPage> InboxAsync(string accessToken, int size, string? cursor, CancellationToken ct) =>
        ReadPageAsync(new FixedAccess(accessToken), size, cursor, ct);

    public async Task<CloudPage> ReadPageAsync(IGmailRequests requests, int size, string? cursor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (size is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(size));
        if (cursor is not null && !Opaque(cursor, MaxCursor)) throw InvalidInput(nameof(cursor));
        var (ids, next) = await ListInboxIdsAsync(requests, size, cursor, false, ct).ConfigureAwait(false);
        var results = new CloudHeader?[ids.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, ids.Length), new ParallelOptions
        {
            CancellationToken = ct, MaxDegreeOfParallelism = metadataConcurrency
        }, async (index, token) =>
        {
            string id = ids[index];
            try
            {
                results[index] = await MetadataAsync(requests, id, false, token).ConfigureAwait(false);
            }
            catch (GmailReadException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The listed message was deleted before metadata retrieval. Other failures abort the page.
            }
        }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // Stable order for equal dates, independent of the order in which HTTP calls finish.
        return new CloudPage(Array.AsReadOnly(results.OfType<CloudHeader>().OrderByDescending(h => h.Date).ToArray()), next);
    }

    public Task<CloudBody> BodyAsync(string accessToken, string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidId(id)) throw InvalidInput(nameof(id));
        return GetAsync("messages/" + Uri.EscapeDataString(id) + "?format=full&fields=id,payload,snippet,sizeEstimate",
            accessToken, FullLimit, (root, token) =>
            {
                MatchId(root, id);
                CloudBody body;
                root.TryGetProperty("payload", out var payload);
                string? preview = root.TryGetProperty("snippet", out var snippet) && snippet.ValueKind == JsonValueKind.String &&
                    snippet.GetString() is { Length: > 0 and <= 4096 } sample && !string.IsNullOrWhiteSpace(sample)
                    ? WebUtility.HtmlDecode(sample) : null;
                try
                {
                    body = MimeBody.Read(payload, token);
                    if (!body.Incomplete) return body;
                }
                catch (Exception ex) when (ex is GmailReadException or InvalidOperationException or KeyNotFoundException)
                {
                    body = new("El cuerpo del mensaje no está disponible.", false, BodyIssue.Malformed);
                }
                bool eligible = root.TryGetProperty("sizeEstimate", out var size) && size.ValueKind == JsonValueKind.Number &&
                    size.TryGetInt32(out int estimated) && estimated is > 0 and <= OriginalLimit &&
                    body.Issue != BodyIssue.TooLarge && MimeBody.OnlyInlineText(payload);
                if (!eligible && preview == null && body.Issue == BodyIssue.Malformed) throw InvalidResponse();
                return body with { Text = preview ?? body.Text, CanReadOriginal = eligible };
            }, ct);
    }

    private const int OriginalLimit = 1024 * 1024;

    // Used only for small, text-only messages whose structured payload could not be read.
    public Task<byte[]> OriginalAsync(string accessToken, string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidId(id)) throw InvalidInput(nameof(id));
        return GetAsync("messages/" + Uri.EscapeDataString(id) + "?format=raw&fields=id,raw",
            accessToken, 1400 * 1024, (root, _) =>
            {
                MatchId(root, id);
                string data = root.GetProperty("raw").GetString() ?? throw InvalidResponse();
                int size = data.AsSpan().TrimEnd('=').Length * 6 / 8;
                if (size is < 1 or > OriginalLimit) throw InvalidResponse();
                return MimeBody.Decode(data, size);
            }, ct);
    }

    private Task<(string[] Ids, string? Next)> ListInboxIdsAsync(IGmailRequests requests, int size, string? cursor,
        bool requireUnique, CancellationToken ct)
    {
        string route = "messages?labelIds=INBOX&maxResults=" + size.ToString(CultureInfo.InvariantCulture) +
            "&fields=messages(id),nextPageToken,resultSizeEstimate" +
            (cursor is null ? "" : "&pageToken=" + Uri.EscapeDataString(cursor));
        return GetAsync(route, requests, ListLimit, (root, _) => ReadPage(root, size, requireUnique), ct);
    }

    private Task<CloudHeader?> MetadataAsync(IGmailRequests requests, string id, bool requireInbox, CancellationToken ct) =>
        GetAsync<CloudHeader?>("messages/" + Uri.EscapeDataString(id) +
            "?format=metadata&metadataHeaders=From&metadataHeaders=Subject&fields=id,internalDate,labelIds,payload(headers(name,value))",
            requests, MetadataLimit, (root, _) =>
            {
                var header = ReadHeader(root, id, out bool inbox);
                return requireInbox && !inbox ? null : header;
            }, ct);

    private static (string[] Ids, string? Next) ReadPage(JsonElement root, int size, bool requireUnique)
    {
        string? next = null;
        if (root.TryGetProperty("nextPageToken", out var c))
        {
            next = c.GetString();
            if (!Opaque(next, MaxCursor)) throw InvalidResponse();
        }
        if (!root.TryGetProperty("messages", out var messages))
        {
            if (next is not null || !root.TryGetProperty("resultSizeEstimate", out var estimate) ||
                !estimate.TryGetInt64(out long count) || count != 0) throw InvalidResponse();
            return ([], null);
        }
        if (messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() > size) throw InvalidResponse();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<string>();
        foreach (var entry in messages.EnumerateArray())
        {
            string id = Field(entry, "id", MaxId);
            if (!ValidId(id)) throw InvalidResponse();
            if (seen.Add(id)) ids.Add(id);
            else if (requireUnique) throw InvalidResponse();
        }
        return (ids.ToArray(), next);
    }

    private static CloudHeader ReadHeader(JsonElement root, string id, out bool inbox)
    {
        MatchId(root, id);
        if (!long.TryParse(Field(root, "internalDate", 20), NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
            throw InvalidResponse();
        var date = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        bool unread = false;
        inbox = false;
        if (root.TryGetProperty("labelIds", out var labels))
        {
            if (labels.ValueKind != JsonValueKind.Array || labels.GetArrayLength() > 512) throw InvalidResponse();
            foreach (var label in labels.EnumerateArray())
            {
                string? value = label.GetString();
                if (!Clean(value, 256, false)) throw InvalidResponse();
                unread |= value == "UNREAD";
                inbox |= value == "INBOX";
            }
        }

        var payload = root.GetProperty("payload");
        if (payload.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        string? sender = null, subject = null;
        if (payload.TryGetProperty("headers", out var headers))
        {
            if (headers.ValueKind != JsonValueKind.Array || headers.GetArrayLength() > 128) throw InvalidResponse();
            foreach (var header in headers.EnumerateArray())
            {
                string name = Field(header, "name", 256);
                if (name.Equals("From", StringComparison.OrdinalIgnoreCase))
                {
                    string v = Field(header, "value", 8192, allowEmpty: true);
                    sender ??= v;
                }
                else if (name.Equals("Subject", StringComparison.OrdinalIgnoreCase))
                {
                    string v = Field(header, "value", 8192, allowEmpty: true);
                    subject ??= v;
                }
            }
        }
        return new CloudHeader(id, date, sender ?? "", subject ?? "", unread);
    }

    private Task<T> GetAsync<T>(string route, IGmailRequests requests, int limit,
        Func<JsonElement, CancellationToken, T> project, CancellationToken ct) =>
        requests.RunAsync(token => GetAsync(route, token, limit, project, ct), ct);

    private async Task<T> GetAsync<T>(string route, string token, int limit,
        Func<JsonElement, CancellationToken, T> project, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateBearer(token);
        using var requestTime = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        requestTime.CancelAfter(TimeSpan.FromSeconds(45)); // Includes waiting, headers and streaming the body.
        var end = requestTime.Token;
        bool acquired = false;
        try
        {
            await slots.WaitAsync(end).ConfigureAwait(false);
            acquired = true;
            using var request = new HttpRequestMessage(HttpMethod.Get, Root + route);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, end)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var retry = response.Headers.RetryAfter;
                TimeSpan? delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
                if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
                throw new GmailReadException($"Gmail respondió HTTP {(int)response.StatusCode}.", response.StatusCode, delay);
            }

            var headers = response.Content.Headers;
            long? declared = headers.ContentLength;
            if (declared > limit) throw TooLarge();
            if (headers.ContentRange is not null || headers.ContentEncoding.Count != 0)
                throw InvalidResponse();
            using Stream input = await response.Content.ReadAsStreamAsync(end).ConfigureAwait(false);
            using var bytes = new MemoryStream();
            byte[] chunk = new byte[Math.Min(8192, limit)];
            while (true)
            {
                end.ThrowIfCancellationRequested();
                // One probe byte distinguishes an exact-limit response from an oversized unframed response.
                int available = limit - (int)bytes.Length;
                int n = await input.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, available + 1)), end)
                    .ConfigureAwait(false);
                if (n == 0) break;
                if (n > available) throw TooLarge();
                if (declared.HasValue && bytes.Length + n > declared.Value) throw InvalidResponse();
                bytes.Write(chunk, 0, n);
            }
            if (declared.HasValue && declared.Value != bytes.Length) throw InvalidResponse();
            end.ThrowIfCancellationRequested();
            using var json = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length),
                new JsonDocumentOptions { MaxDepth = 48, AllowDuplicateProperties = false });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            var result = project(json.RootElement, end);
            end.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException)
        {
            throw new GmailReadException("La lectura de Gmail se interrumpió.");
        }
        catch (GmailReadException) { throw; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw InvalidResponse();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Neither transport nor JSON/charset details are safe to include in errors or logs.
            throw new GmailReadException("No se pudo completar la consulta a Gmail. Probá de nuevo en unos instantes.");
        }
        finally { if (acquired) slots.Release(); }
    }

    private static void ValidateBearer(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 16384) throw InvalidInput("accessToken");
        bool padding = false;
        foreach (char c in token)
        {
            if (c == '=') { padding = true; continue; }
            if (padding || !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/'))
                throw InvalidInput("accessToken");
        }
        if (token[0] == '=') throw InvalidInput("accessToken");
    }

    private static void MatchId(JsonElement root, string id)
    {
        if (!StringComparer.Ordinal.Equals(id, Field(root, "id", MaxId))) throw InvalidResponse();
    }

    private static bool ValidId(string? value) => Opaque(value, MaxId) && value is not ("." or "..");
    // Opaque provider values are never parsed as URLs; only escaped into a single URI component.
    private static bool Opaque(string? value, int max) => Clean(value, max, false) && !string.IsNullOrWhiteSpace(value);
    internal static bool Clean(string? value, int max, bool allowEmpty)
    {
        if (value is null || value.Length > max || (!allowEmpty && value.Length == 0)) return false;
        var span = value.AsSpan();
        while (!span.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(span, out var rune, out int taken) != OperationStatus.Done ||
                Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029) return false;
            span = span[taken..];
        }
        return true;
    }

    internal static string Field(JsonElement obj, string name, int max, bool allowEmpty = false)
    {
        string? value = obj.GetProperty(name).GetString();
        if (!Clean(value, max, allowEmpty)) throw InvalidResponse();
        return value!;
    }

    private static ArgumentException InvalidInput(string name) => new("Parámetro de lectura inválido.", name);
    private static GmailReadException TooLarge() => new("La respuesta de Gmail supera el límite de tamaño de esta vista.");
    internal static GmailReadException InvalidResponse() => new("Gmail devolvió una respuesta incompleta o no válida.");
}
