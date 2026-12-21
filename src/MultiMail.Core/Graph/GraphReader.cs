using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text.Json;

namespace MultiMail.Core.Graph;

public sealed record CloudHeader(string Id, DateTimeOffset Date, string Sender, string Subject, bool Unread);
public sealed record CloudPage(IReadOnlyList<CloudHeader> Headers, string? NextCursor);
public sealed record CloudBody(string Text, bool IsHtml);

/// <summary>A sanitized failure: no response body, request URI, transport exception, or credential is retained.</summary>
public sealed class GraphReadException : HttpRequestException
{
    public TimeSpan? RetryAfter { get; }
    public DateTimeOffset? RetryAt { get; }

    internal GraphReadException(HttpStatusCode? status = null, RetryConditionHeaderValue? retry = null)
        : base(status is { } s ? $"Graph request failed (HTTP {(int)s})." : "Graph request failed.", null, status)
    {
        RetryAt = retry?.Date;
        var now = DateTimeOffset.UtcNow;
        RetryAfter = retry?.Delta ?? (RetryAt is { } date ? (date > now ? date - now : TimeSpan.Zero) : null);
    }
}

/// <summary>Read-only global Graph v1.0 client. The caller owns consent and token renewal.</summary>
public sealed class GraphReader : IDisposable
{
    private const int ProfileBytes = 64 * 1024;
    private const int PageBytes = 1024 * 1024;
    private const int BodyBytes = 2 * 1024 * 1024;
    private const string Root = "https://graph.microsoft.com/v1.0/me";
    private const string Inbox = Root + "/mailFolders/inbox/messages";
    internal const string Fields = "id,receivedDateTime,from,subject,isRead";

    private readonly HttpClient client;

    public GraphReader() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        ActivityHeadersPropagator = null,
        MaxResponseHeadersLength = 32
    })
    { }

    // The injected handler is a trusted transport (typically a test double); it is owned by this reader.
    public GraphReader(HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose() => client.Dispose();

    public Task<string> AddressAsync(string accessToken, CancellationToken ct) =>
        FetchAsync(new Uri(Root + "?$select=mail,userPrincipalName"), accessToken, ProfileBytes, null, ct, root =>
        {
            Shape(root);
            foreach (var name in new[] { "mail", "userPrincipalName" })
                if (root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String &&
                    field.GetString() is { } address && IsAddress(address))
                    return address;
            throw InvalidData();
        });

    public Task<CloudPage> InboxAsync(string accessToken, int size, string? cursor, CancellationToken ct)
    {
        if (size is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(size));
        var url = cursor is null
            ? new Uri(Inbox + "?$select=" + Fields + "&$orderby=receivedDateTime%20desc&$top=" + size.ToString(CultureInfo.InvariantCulture))
            : GraphCursor.Validate(cursor, size) ?? throw new ArgumentException("Invalid Graph cursor.", nameof(cursor));

        return FetchAsync(url, accessToken, PageBytes, "IdType=\"ImmutableId\"", ct, root =>
        {
            Shape(root);
            var value = Required(root, "value");
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > size) throw InvalidData();
            var headers = new List<CloudHeader>(value.GetArrayLength());
            foreach (var row in value.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                Shape(row);
                var id = Text(row, "id");
                var date = Required(row, "receivedDateTime");
                var sent = Required(row, "from");
                Shape(sent);
                var email = Required(sent, "emailAddress");
                Shape(email);
                var sender = Text(email, "address");
                var subject = Text(row, "subject");
                var read = Required(row, "isRead");
                if (!ValidId(id) || !IsAddress(sender) || subject.Length > 8192 || !HeaderSafe(subject) ||
                    date.ValueKind != JsonValueKind.String || !date.TryGetDateTimeOffset(out var stamp) ||
                    !HasOffset(date.GetString()!) || read.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw InvalidData();
                headers.Add(new(id, stamp, sender, subject, !read.GetBoolean()));
            }
            string? next = null;
            if (root.TryGetProperty("@odata.nextLink", out var link) && link.ValueKind != JsonValueKind.Null)
            {
                if (link.ValueKind != JsonValueKind.String || (next = link.GetString()) is null ||
                    GraphCursor.Validate(next, size) is null) throw InvalidData();
            }
            return new CloudPage(headers.OrderByDescending(h => h.Date).ToArray(), next);
        });
    }

    public Task<CloudBody> BodyAsync(string accessToken, string id, CancellationToken ct)
    {
        if (!ValidId(id)) throw new ArgumentException("Invalid Graph message ID.", nameof(id));
        var url = new Uri(Root + "/messages/" + Uri.EscapeDataString(id) + "?$select=body");
        return FetchAsync(url, accessToken, BodyBytes, "IdType=\"ImmutableId\", outlook.body-content-type=\"text\"", ct, root =>
        {
            Shape(root);
            var body = Required(root, "body");
            Shape(body);
            var type = Text(body, "contentType");
            var html = string.Equals(type, "html", StringComparison.OrdinalIgnoreCase);
            if (!html && !string.Equals(type, "text", StringComparison.OrdinalIgnoreCase)) throw InvalidData();
            return new CloudBody(Text(body, "content"), html);
        });
    }

    private async Task<T> FetchAsync<T>(Uri url, string token, int cap, string? prefer, CancellationToken ct,
        Func<JsonElement, T> project)
    {
        ct.ThrowIfCancellationRequested();
        if (!BearerSafe(token)) throw new ArgumentException("Invalid access token.", nameof(token));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        HttpStatusCode? status = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new("application/json"));
            if (prefer is not null) request.Headers.Add("Prefer", prefer);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            status = response.StatusCode;
            if (status != HttpStatusCode.OK) throw new GraphReadException(status, response.Headers.RetryAfter);
            long? advertised = response.Content.Headers.ContentLength;
            if (advertised is < 0 || advertised > cap) throw new GraphReadException(status);
            using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var bytes = new MemoryStream(advertised is { } known ? (int)known : 0);
            var buffer = new byte[8192];
            while (true)
            {
                // At most one sentinel byte beyond cap, even for a chunked response.
                var n = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, cap + 1 - (int)bytes.Length)), timeout.Token).ConfigureAwait(false);
                if (n == 0) break;
                if (bytes.Length + n > cap) throw new GraphReadException(status);
                bytes.Write(buffer, 0, n);
            }
            if (advertised is { } length && length != bytes.Length) throw new GraphReadException(status);
            using var json = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length), new JsonDocumentOptions { MaxDepth = 32 });
            timeout.Token.ThrowIfCancellationRequested();
            var result = project(json.RootElement);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("Graph request cancelled.", ct);
        }
        catch (GraphReadException) { throw; }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // Network, parsing and transport errors can quote sensitive strings. Do not chain them.
            throw new GraphReadException(status);
        }
    }

    private static bool BearerSafe(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 16384) return false;
        bool padding = false;
        foreach (var c in s)
        {
            if (c == '=') { padding = true; continue; }
            if (padding || !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/')) return false;
        }
        return s[0] != '=';
    }

    private static bool HasOffset(string date) => date.EndsWith('Z') ||
        (date.Length >= 6 && date[^6] is '+' or '-' && date[^3] == ':');

    private static bool IsAddress(string? address) => address is { Length: > 0 and <= 320 } &&
        HeaderSafe(address) && !address.Any(char.IsWhiteSpace) &&
        MailAddress.TryCreate(address, out var parsed) && parsed.Address == address && parsed.DisplayName.Length == 0;

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 2048 } && id is not ("." or "..") &&
        !string.IsNullOrWhiteSpace(id) && HeaderSafe(id);

    private static bool HeaderSafe(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsControl(c) || c is '\u2028' or '\u2029') return false;
            if (char.IsSurrogate(c) && !(char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[++i]))) return false;
        }
        return true;
    }

    private static FormatException InvalidData() => new("Invalid Graph response.");
    private static void Shape(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw InvalidData();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in element.EnumerateObject()) if (!names.Add(p.Name)) throw InvalidData();
    }
    private static JsonElement Required(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v : throw InvalidData();
    private static string Text(JsonElement e, string name) =>
        Required(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : throw InvalidData();
}
