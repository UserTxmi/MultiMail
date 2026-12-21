using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MultiMail.Core.Gmail;

namespace MultiMail.Tests.Gmail;

internal static partial class Program
{
    private const string Alpha = "fixture-alpha", Beta = "fixture-beta";
    private const string Root = "/gmail/v1/users/me/";
    private static readonly ConcurrentQueue<string> Violations = new();

    private static async Task<int> Main()
    {
        (string Name, Func<Task> Run)[] checks =
        [
            ("profile and per-request scope", Profile),
            ("metadata projection, stable order, bounded concurrency and deleted item", Page),
            ("one metadata request per account in the desktop configuration", SerialPage),
            ("opaque ID including delimiters remains a single component", OpaqueId),
            ("escaped continuation, destination fixed", Continuation),
            ("empty inbox", EmptyPage),
            ("nested multipart prefers plaintext with charset", Plain),
            ("folded MIME headers, tabs and empty alternative", FoldedHeaders),
            ("malformed inline data does not mask an intact alternative", Alternative),
            ("separate preview only for the requested message", Preview),
            ("original restricted to small inline messages", Recovery),
            ("original identity, encoding, bounds and cancellation", Original),
            ("HTML is inert data", Html),
            ("attachments, named containers and forwarded messages skipped", Attachments),
            ("external body is unavailable, never fetched", Unavailable),
            ("unrecognised charset does not expose undecodable text", Charset),
            ("base64url padded and unpadded", Base64),
            ("entry limits and invalid components before HTTP", Inputs),
            ("safe metadata fields", Fields),
            ("missing or inconsistent provider fields", Incomplete),
            ("malformed JSON", BadJson),
            ("strict streaming limit without Content-Length", Limit),
            ("advertised oversized, truncated or partial response", Framing),
            ("401 and 429: typed safe status and Retry-After", Errors),
            ("redirect not followed", Redirect),
            ("transport exception redacted", TransportError),
            ("cancellation before request and during stream", Cancel),
            ("two simultaneous accounts are isolated", Accounts),
            ("mismatched metadata identity is not returned", WrongId),
            ("MIME bounds, malformed data, absent data", MimeLimits),
            ("unread is derived only from label IDs", Flags),
            .. HistoryChecks()
        ];
        int passed = 0;
        foreach (var (name, run) in checks)
        {
            try
            {
                await run().WaitAsync(TimeSpan.FromSeconds(15));
                if (!Violations.IsEmpty) throw new CheckFailed();
                passed++;
            }
            catch (Exception e)
            {
                // Nothing from messages, tokens, provider errors or URLs belongs in test output.
                Console.Error.WriteLine($"FAIL {name} ({e.GetType().Name})");
            }
            while (Violations.TryDequeue(out _)) { }
        }
        Console.WriteLine($"GmailReader: {passed}/{checks.Length} passed");
        return passed == checks.Length ? 0 : 1;
    }

    private sealed class CheckFailed : Exception;
    private static void Check(bool b) { if (!b) throw new CheckFailed(); }
    private static async Task<T> Throws<T>(Func<Task> f) where T : Exception
    {
        try { await f(); } catch (T e) { return e; }
        throw new CheckFailed();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
        : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<(Uri Uri, string Bearer)> Calls = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var uri = r.RequestUri!;
            if (r.Method != HttpMethod.Get || r.Content is not null || uri.Scheme != "https" ||
                uri.Host != "gmail.googleapis.com" || uri.Port != 443 || uri.UserInfo.Length != 0 ||
                uri.Fragment.Length != 0 || !uri.AbsolutePath.StartsWith(Root, StringComparison.Ordinal) ||
                r.Headers.Authorization?.Scheme != "Bearer" || r.Headers.Contains("Cookie"))
                Violations.Enqueue("request");
            string bearer = r.Headers.Authorization?.Parameter ?? "";
            if (bearer is not (Alpha or Beta or RotatedAlpha)) Violations.Enqueue("authorization");
            Calls.Enqueue((uri, bearer));
            return answer(r, ct);
        }
    }

    private static Handler Respond(Func<HttpRequestMessage, HttpResponseMessage> f) =>
        new((r, _) => Task.FromResult(f(r)));
    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static string Q(string value) => "\"" + JsonEncodedText.Encode(value).ToString() + "\"";
    private static string O(params (string Key, string Json)[] values) =>
        "{" + string.Join(",", values.Select(v => Q(v.Key) + ":" + v.Json)) + "}";
    private static string A(params string[] values) => "[" + string.Join(",", values) + "]";
    private static string H(string name, string value) => O(("name", Q(name)), ("value", Q(value)));
    private static string Msg(string id, string part) => O(("id", Q(id)), ("payload", part));
    private static string Leaf(string type, byte[] bytes, string headers = "[]", string file = "") =>
        O(("mimeType", Q(type)), ("filename", Q(file)), ("headers", headers),
          ("body", O(("size", bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                     ("data", Q(Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('='))))));
    private static string Multi(params string[] parts) =>
        O(("mimeType", Q("multipart/mixed")), ("parts", A(parts)));
    private static string ListOf(params string[] ids) =>
        O(("messages", A(ids.Select(i => O(("id", Q(i)))).ToArray())));
    private static string Meta(string id, string ms = "10", bool unread = true, string subject = "Fixture") =>
        O(("id", Q(id)), ("internalDate", Q(ms)), ("labelIds", unread ? A(Q("INBOX"), Q("UNREAD")) : A(Q("INBOX"))),
          ("payload", O(("headers", A(H("From", "a@example.invalid"), H("Subject", subject))))));
    private static string Part(Uri uri) => Uri.UnescapeDataString(uri.AbsolutePath[(Root.Length + "messages/".Length)..]);
    private static bool IsList(Uri u) => u.AbsolutePath == Root + "messages";
    private static async Task<CloudBody> Body(string part)
    {
        var h = Respond(_ => Json(Msg("fixture", part)));
        using var reader = new GmailReader(h);
        var body = await reader.BodyAsync(Alpha, "fixture", default);
        Check(h.Calls.Count == 1 && h.Calls.Single().Uri.AbsolutePath == Root + "messages/fixture" &&
            h.Calls.Single().Uri.Query.Contains("format=full", StringComparison.Ordinal));
        return body;
    }

    private static async Task Profile()
    {
        var h = Respond(_ => Json(O(("emailAddress", Q("first@example.invalid")))));
        using var r = new GmailReader(h);
        Check(await r.AddressAsync(Alpha, default) == "first@example.invalid");
        Check(h.Calls.Single().Uri.AbsolutePath == Root + "profile" &&
            GmailReader.RequiredScope == "https://www.googleapis.com/auth/gmail.readonly");
    }

    private static async Task Page()
    {
        int inFlight = 0, peak = 0;
        var two = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = new Handler(async (r, ct) =>
        {
            var url = r.RequestUri!;
            if (IsList(url))
            {
                if (!url.Query.Contains("maxResults=6") || !url.Query.Contains("labelIds=INBOX"))
                    Violations.Enqueue("list");
                return Json(O(("messages", A(new[] { "a", "b", "gone", "c", "d", "e" }.Select(i => O(("id", Q(i)))).ToArray())),
                    ("nextPageToken", Q("next + /="))));
            }
            string id = Part(url);
            if (!url.Query.Contains("format=metadata") || !url.Query.Contains("metadataHeaders=From") ||
                !url.Query.Contains("metadataHeaders=Subject")) Violations.Enqueue("projection");
            int n = Interlocked.Increment(ref inFlight);
            lock (two) { peak = Math.Max(peak, n); }
            if (n >= 2) two.TrySetResult();
            try
            {
                await two.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
                if (id == "a") await Task.Delay(15, ct);
                return id == "gone" ? Json("{}", HttpStatusCode.NotFound) :
                    Json(Meta(id, id is "a" or "b" ? "20" : "10", id == "c", "Correo 🍋"));
            }
            finally { Interlocked.Decrement(ref inFlight); }
        });
        using var reader = new GmailReader(h);
        var page = await reader.InboxAsync(Alpha, 6, null, default);
        Check(page.Headers.Select(i => i.Id).SequenceEqual(["a", "b", "c", "d", "e"]));
        Check(page.NextCursor == "next + /=" && peak is >= 2 and <= 4 && h.Calls.Count == 7);
        Check(page.Headers[2] == new CloudHeader("c", DateTimeOffset.FromUnixTimeMilliseconds(10),
            "a@example.invalid", "Correo 🍋", true));
        Check(!page.ToString().Contains("next") && !page.Headers[2].ToString().Contains("Correo"));
    }

    private static async Task SerialPage()
    {
        int active = 0;
        var h = new Handler(async (r, ct) =>
        {
            if (IsList(r.RequestUri!)) return Json(ListOf("a", "b", "c"));
            if (Interlocked.Increment(ref active) != 1) Violations.Enqueue("parallel metadata");
            await Task.Yield();
            Interlocked.Decrement(ref active);
            return Json(Meta(Part(r.RequestUri!)));
        });
        using var reader = new GmailReader(h, 1);
        Check((await reader.InboxAsync(Alpha, 3, null, default)).Headers.Count == 3);
    }

    private static async Task OpaqueId()
    {
        string id = "abcdefghijklmnopqrstuvwxyz/ #?%+🍋";
        var h = Respond(r => IsList(r.RequestUri!) ? Json(ListOf(id)) : Json(Meta(id)));
        using var reader = new GmailReader(h);
        var page = await reader.InboxAsync(Alpha, 1, null, default);
        Check(page.Headers.Single().Id == id && h.Calls.Last().Uri.AbsolutePath ==
            Root + "messages/" + Uri.EscapeDataString(id));
    }

    private static async Task Continuation()
    {
        string cursor = "https://example.invalid/fixture?a=1&labelIds=OTHER#part";
        var h = Respond(_ => Json(ListOf()));
        using var reader = new GmailReader(h);
        var page = await reader.InboxAsync(Alpha, 50, cursor, default);
        var call = h.Calls.Single().Uri;
        Check(IsList(call) && call.Query.EndsWith("&pageToken=" + Uri.EscapeDataString(cursor), StringComparison.Ordinal)
            && page.NextCursor is null && page.Headers.Count == 0);
    }

    private static async Task EmptyPage()
    {
        var h = Respond(_ => Json("{\"resultSizeEstimate\":0}"));
        using var r = new GmailReader(h);
        var p = await r.InboxAsync(Alpha, 1, null, default);
        Check(p.Headers.Count == 0 && p.NextCursor is null && h.Calls.Count == 1);
    }

    private static async Task Plain()
    {
        var latin = Leaf("text/plain", Encoding.Latin1.GetBytes("Limón"), A(H("Content-Type", "text/plain; charset=\"iso-8859-1\"")));
        var html = Leaf("text/html", "<p>html</p>"u8.ToArray());
        var text = await Body(Multi(html, Multi(latin)));
        Check(text == new CloudBody("Limón", false));
    }

    private static async Task FoldedHeaders()
    {
        var html = Leaf("text/html", "<p>Example</p>"u8.ToArray(), A(H("Content-Type", "text/html;\tcharset=utf-8")));
        var payload = O(("mimeType", Q("multipart/alternative")),
            ("headers", A(H("Content-Type", "multipart/alternative;\r\n\tboundary=fixture"))),
            ("parts", A(Leaf("text/plain", " \r\n"u8.ToArray()), html)));
        Check(await Body(payload) == new CloudBody("<p>Example</p>", true));
        Check(await Body(Leaf("text/plain", "Body"u8.ToArray(), A(H("Content-Type", "text/plain;\n charset=utf-8")))) == new CloudBody("Body", false));
        foreach (var value in new[] { "inline;\r\n filename=hidden.txt", "inline\r\nX-Forged: yes", "inline\nattachment" })
        {
            var hidden = Leaf("text/plain", "hidden"u8.ToArray(), A(H("Content-Disposition", value)));
            Check(await Body(Multi(hidden, html)) == new CloudBody("<p>Example</p>", true));
        }
    }

    private static async Task Alternative()
    {
        var broken = O(("mimeType", Q("text/plain")), ("body", O(("size", "3"), ("data", Q("bad!")))));
        var html = Leaf("text/html", "<b>Example</b>"u8.ToArray());
        foreach (var parts in new[] { A(broken, html), A(html, broken) })
            Check(await Body(O(("mimeType", Q("multipart/alternative")), ("parts", parts))) == new CloudBody("<b>Example</b>", true));
        await Throws<GmailReadException>(() => Body(Multi(broken)));
    }

    private static async Task Preview()
    {
        string Message(string id, string part) => O(("id", Q(id)), ("payload", part), ("snippet", Q("Sample &amp; preview")));
        string part = O(("mimeType", Q("text/html")), ("body", O(("size", "3"), ("data", Q("bad!")))));
        var h = Respond(_ => Json(Message("fixture", part)));
        using var r = new GmailReader(h);
        Check(await r.BodyAsync(Alpha, "fixture", default) == new CloudBody("Sample & preview", false, BodyIssue.Malformed));
        Check(h.Calls.Single().Uri.Query.Contains("snippet"));
        using var other = new GmailReader(Respond(_ => Json(Message("other", part))));
        await Throws<GmailReadException>(() => other.BodyAsync(Alpha, "fixture", default));
        using var complete = new GmailReader(Respond(_ => Json(Message("fixture", Leaf("text/plain", "Full message"u8.ToArray())))));
        Check(await complete.BodyAsync(Alpha, "fixture", default) == new CloudBody("Full message", false));
    }

    private static async Task Recovery()
    {
        var bad = O(("mimeType", Q("text/html")), ("body", O(("size", "3"), ("data", Q("bad!")))));
        async Task<bool> CanRead(string part, int size = 400)
        {
            var message = O(("id", Q("fixture")), ("payload", part), ("snippet", Q("preview")), ("sizeEstimate", size.ToString()));
            using var reader = new GmailReader(Respond(_ => Json(message)));
            return (await reader.BodyAsync(Alpha, "fixture", default)).CanReadOriginal;
        }
        Check(await CanRead(bad) && await CanRead(Multi(bad)));
        var noSnippet = O(("id", Q("fixture")), ("payload", bad), ("sizeEstimate", "400"));
        using var noPreview = new GmailReader(Respond(_ => Json(noSnippet)));
        Check((await noPreview.BodyAsync(Alpha, "fixture", default)) is { CanReadOriginal: true, Issue: BodyIssue.Malformed });
        Check(!await CanRead(bad, 1048577) && !await CanRead(bad, 0));
        foreach (string other in new[] { Leaf("text/plain", [], file: "named"), Leaf("image/png", []),
            Leaf("text/plain", [], A(H("Content-Type", "text/html"))),
            Leaf("text/plain", [], A(H("Content-Disposition", "inline"), H("Content-Disposition", "inline"))),
            Leaf("text/plain", [], A(H("Content-Type", "text/plain"), H("Content-Type", "text/plain"))),
            Leaf("text/plain", [], A(H("Content-Disposition", "attachment"))), Leaf("text/html", [], A(H("Content-Type", "text/html; name*=x"))),
            O(("mimeType", Q("text/plain")), ("body", O(("attachmentId", Q("skip"))))),
            O(("mimeType", Q("message/rfc822")), ("parts", A(bad))) })
            Check(!await CanRead(Multi(bad, other)));
    }

    private static async Task Original()
    {
        var h = Respond(_ => Json(O(("id", Q("fixture")), ("raw", Q("YQ==")))));
        using var reader = new GmailReader(h);
        Check((await reader.OriginalAsync(Alpha, "fixture", default)).SequenceEqual("a"u8.ToArray()));
        await Throws<OperationCanceledException>(() => reader.OriginalAsync(Alpha, "fixture", new CancellationToken(true)));
        Check(h.Calls.Single().Uri.Query == "?format=raw&fields=id,raw");
        foreach (var pair in new[] { ("other", "YQ"), ("fixture", "Y!"), ("fixture", ""), ("fixture", new string('x', 1398104)) })
        {
            using var bad = new GmailReader(Respond(_ => Json(O(("id", Q(pair.Item1)), ("raw", Q(pair.Item2))))));
            await Throws<GmailReadException>(() => bad.OriginalAsync(Alpha, "fixture", default));
        }
    }

    private static async Task Html()
    {
        const string fragment = "<p>inert</p><img src=\"https://example.invalid/picture\">";
        var b = await Body(Leaf("text/html", Encoding.UTF8.GetBytes(fragment)));
        Check(b.Text == fragment && b.IsHtml && !b.ToString().Contains("inert"));
    }

    private static async Task Attachments()
    {
        byte[] secret = "not the inline body"u8.ToArray();
        var subtree = O(("mimeType", Q("multipart/mixed")), ("filename", Q("container")), ("parts", A(Leaf("text/plain", secret))));
        var msg = Multi(Leaf("text/plain", secret, file: "item.txt"),
            Leaf("text/plain", secret, A(H("Content-Disposition", "attachment"))),
            Leaf("text/plain", secret, A(H("Content-Type", "text/plain; name=note.txt"))),
            Leaf("text/plain", secret, A(H("Content-Disposition", "inline; filename*=utf-8''note.txt"))),
            O(("mimeType", Q("message/rfc822")), ("parts", A(Leaf("text/plain", secret)))),
            O(("mimeType", Q("multipart/related")), ("body", O(("attachmentId", Q("external-part")))),
                ("parts", A(Leaf("text/plain", secret)))),
            subtree, Leaf("text/html", "<b>inline</b>"u8.ToArray()));
        Check(await Body(msg) == new CloudBody("<b>inline</b>", true));
    }

    private static async Task Unavailable()
    {
        var b = await Body(O(("mimeType", Q("text/plain")), ("body", O(("attachmentId", Q("NOT_FETCHED")), ("size", "10")))));
        Check(b.Issue == BodyIssue.External && !b.IsHtml && b.Text.Length > 0 && !b.Text.Contains("NOT_FETCHED"));
    }

    private static async Task Charset()
    {
        var b = await Body(Multi(Leaf("text/plain", [0xff], A(H("Content-Type", "text/plain; charset=unknown-x-fixture"))),
            Leaf("text/html", "<p>fallback</p>"u8.ToArray())));
        Check(b == new CloudBody("<p>fallback</p>", true));
    }

    private static async Task Base64()
    {
        foreach (string b64 in new[] { "-_8", "-_8=" })
        {
            var b = await Body(O(("mimeType", Q("text/plain")), ("headers", A(H("Content-Type", "text/plain; charset=iso-8859-1"))),
                ("body", O(("size", "2"), ("data", Q(b64))))));
            Check(b.Text == "ûÿ" && !b.IsHtml);
        }
    }

    private static async Task Inputs()
    {
        var h = Respond(_ => Json("{}")); using var reader = new GmailReader(h);
        foreach (var id in new[] { ".", "..", "", "a\nb", new string('a',1025) })
            await Throws<ArgumentException>(() => reader.BodyAsync(Alpha, id, default));
        foreach (var size in new[] { 0, 51, int.MaxValue })
            await Throws<ArgumentOutOfRangeException>(() => reader.InboxAsync(Alpha, size, null, default));
        foreach (var cursor in new[] { "", "x\rx", new string('c',4097) })
            await Throws<ArgumentException>(() => reader.InboxAsync(Alpha, 1, cursor, default));
        foreach (var bearer in new[] { "", "fixture token", "a\nb", new string('t',16385) })
            await Throws<ArgumentException>(() => reader.AddressAsync(bearer, default));
        Check(h.Calls.IsEmpty);
    }

    private static async Task Fields()
    {
        var h = Respond(r => IsList(r.RequestUri!) ? Json(ListOf("safe")) : Json(Meta("safe", subject: "one\r\ntwo")));
        using var reader = new GmailReader(h);
        var ex = await Throws<GmailReadException>(() => reader.InboxAsync(Alpha, 1, null, default));
        NoLeak(ex, "two");
        using var p = new GmailReader(Respond(_ => Json(O(("emailAddress", Q("not an address"))))));
        await Throws<GmailReadException>(() => p.AddressAsync(Alpha, default));
    }

    private static async Task Incomplete()
    {
        foreach (var bad in new[] { "{}", "[]", "{\"messages\":{},\"nextPageToken\":\"x\"}",
            ListOf("a","b"), "{\"messages\":[{}]}", "{\"messages\":[],\"nextPageToken\":\"bad\\nvalue\"}" })
        {
            using var r = new GmailReader(Respond(_ => Json(bad)));
            await Throws<GmailReadException>(() => r.InboxAsync(Alpha,1,null,default));
        }
        var h = Respond(r => Json(IsList(r.RequestUri!) ? ListOf("x") : "{\"id\":\"x\",\"internalDate\":\"bad-date\"}"));
        using var reader = new GmailReader(h);
        await Throws<GmailReadException>(() => reader.InboxAsync(Alpha,1,null,default));
    }

    private static async Task BadJson()
    {
        foreach (string invalid in new[] { "{\"emailAddress\":", "{\"emailAddress\":\"a@example.invalid\",\"emailAddress\":\"b@example.invalid\"}" })
        {
            using var r = new GmailReader(Respond(_ => Json(invalid)));
            await Throws<GmailReadException>(() => r.AddressAsync(Alpha,default));
        }
    }

    private sealed class NonSeek(byte[] data, bool stall = false) : Stream
    {
        private int pos;
        internal int BytesRead => pos;
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(data.Length - pos, count);
            Array.Copy(data, pos, buffer, offset, n); pos += n; return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            if (stall) await Task.Delay(Timeout.Infinite,cancellationToken);
            int n = Math.Min(data.Length - pos, buffer.Length);
            data.AsMemory(pos,n).CopyTo(buffer); pos += n; return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task Limit()
    {
        byte[] good = Encoding.UTF8.GetBytes(O(("emailAddress", Q("a@example.invalid"))).PadRight(16 * 1024));
        var fits = new NonSeek(good);
        using var ok = new GmailReader(Respond(_ => new(HttpStatusCode.OK) { Content = new StreamContent(fits) }));
        Check(await ok.AddressAsync(Alpha, default) == "a@example.invalid" && fits.BytesRead == good.Length);
        var over = new NonSeek(new byte[32 * 1024]);
        using var reader = new GmailReader(Respond(_ => new(HttpStatusCode.OK) { Content = new StreamContent(over) }));
        await Throws<GmailReadException>(() => reader.AddressAsync(Alpha,default));
        Check(over.BytesRead == good.Length + 1);
    }

    private static async Task Framing()
    {
        foreach (int n in new[] { 3, 120, 17000 })
        {
            var stream = new NonSeek("{\"emailAddress\":\"a@example.invalid\"}"u8.ToArray());
            using var r = new GmailReader(Respond(_ =>
            {
                var content = new StreamContent(stream); content.Headers.ContentLength = n;
                return new(HttpStatusCode.OK) { Content = content };
            }));
            await Throws<GmailReadException>(() => r.AddressAsync(Alpha, default));
            if (n == 17000) Check(stream.BytesRead == 0);
        }
        using var partial = new GmailReader(Respond(_ => Json("{}",HttpStatusCode.PartialContent)));
        Check((await Throws<GmailReadException>(() => partial.AddressAsync(Alpha,default))).StatusCode == HttpStatusCode.PartialContent);
    }

    private static void NoLeak(Exception e, string marker)
    {
        string display = e.ToString();
        Check(e.InnerException is null && !display.Contains(marker,StringComparison.Ordinal) &&
            !display.Contains(Alpha,StringComparison.Ordinal) && !display.Contains("gmail.googleapis.com",StringComparison.Ordinal));
    }

    private static async Task Errors()
    {
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests })
        {
            var h = Respond(_ =>
            {
                var response = Json("PRIVATE_FIXTURE",status);
                if (status == HttpStatusCode.TooManyRequests) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(19));
                return response;
            });
            using var r = new GmailReader(h);
            var ex = await Throws<GmailReadException>(() => r.AddressAsync(Alpha,default));
            Check(ex.StatusCode == status && ex.RetryAfter == (status == HttpStatusCode.TooManyRequests ? TimeSpan.FromSeconds(19) : null));
            NoLeak(ex,"PRIVATE_FIXTURE"); Check(h.Calls.Count == 1);
        }
    }

    private static async Task Redirect()
    {
        var h = Respond(_ =>
        {
            var v = Json("PRIVATE_FIXTURE",HttpStatusCode.Redirect);
            v.Headers.Location = new Uri("https://example.invalid/not-followed");
            return v;
        });
        using var r = new GmailReader(h);
        var ex = await Throws<GmailReadException>(() => r.InboxAsync(Alpha,1,null,default));
        Check(ex.StatusCode == HttpStatusCode.Redirect && h.Calls.Count == 1); NoLeak(ex, "not-followed");
    }

    private static async Task TransportError()
    {
        using var r = new GmailReader(Respond(_ => throw new HttpRequestException("PRIVATE_FIXTURE " + Alpha)));
        NoLeak(await Throws<GmailReadException>(() => r.AddressAsync(Alpha,default)), "PRIVATE_FIXTURE");
    }

    private static async Task Cancel()
    {
        var stream = new NonSeek([],true);
        var h = Respond(_ => new(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        using var r = new GmailReader(h);
        await Throws<OperationCanceledException>(() => r.InboxAsync(Alpha,1,null,new CancellationToken(true)));
        Check(h.Calls.IsEmpty);
        using var stop = new CancellationTokenSource();
        var running = r.AddressAsync(Alpha,stop.Token);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(3)); stop.Cancel();
        var cancelled = await Throws<OperationCanceledException>(() => running);
        Check(cancelled.CancellationToken == stop.Token && h.Calls.Count == 1);
        NoLeak(cancelled,"PRIVATE_FIXTURE");
    }

    private static async Task Accounts()
    {
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int n = 0;
        var h = new Handler(async (r,ct) =>
        {
            if (Interlocked.Increment(ref n) == 2) both.TrySetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(3),ct);
            string id = r.Headers.Authorization!.Parameter == Alpha ? "a" : "b";
            return Json(Msg(id, Leaf("text/plain", Encoding.UTF8.GetBytes(id))));
        });
        using var reader = new GmailReader(h);
        var a = reader.BodyAsync(Alpha, "a",default); var b = reader.BodyAsync(Beta,"b",default);
        await Task.WhenAll(a,b);
        Check(a.Result.Text == "a" && b.Result.Text == "b" && h.Calls.Count == 2);
        Check(h.Calls.All(x => Part(x.Uri) == (x.Bearer == Alpha ? "a" : "b")));
    }

    private static async Task WrongId()
    {
        using var r = new GmailReader(Respond(q => Json(IsList(q.RequestUri!) ? ListOf("requested") : Meta("different"))));
        await Throws<GmailReadException>(() => r.InboxAsync(Alpha,1,null,default));
        using var r2 = new GmailReader(Respond(_ => Json(Msg("different",Leaf("text/plain","x"u8.ToArray())))));
        await Throws<GmailReadException>(() => r2.BodyAsync(Alpha,"requested",default));
    }

    private static async Task MimeLimits()
    {
        var missing = await Body(O(("mimeType",Q("text/plain")),("body",O(("size","3")))));
        Check(!missing.IsHtml && missing.Text.Contains("no está disponible",StringComparison.Ordinal));
        foreach (var data in new[] { ("bad!",3), ("YQ==",2) })
        {
            var part = O(("mimeType",Q("text/plain")),("body",O(("size",data.Item2.ToString()),("data",Q(data.Item1)))));
            await Throws<GmailReadException>(() => Body(part));
        }
        var depth = Leaf("text/plain","x"u8.ToArray());
        for (int i=0; i<14; i++) depth=Multi(depth);
        await Throws<GmailReadException>(()=>Body(depth));
        var many = Multi(Enumerable.Repeat(Leaf("text/plain",[]),257).ToArray());
        await Throws<GmailReadException>(()=>Body(many));
    }

    private static async Task Flags()
    {
        using var r = new GmailReader(Respond(q => Json(IsList(q.RequestUri!) ? ListOf("first","second") :
            Part(q.RequestUri!) == "first" ? Meta("first","1",false,"UNREAD") : Meta("second","2",true,"seen"))));
        var p=await r.InboxAsync(Alpha,2,null,default);
        Check(p.Headers.Count==2 && p.Headers[0].Id=="second" && p.Headers[0].Unread &&
            p.Headers[1].Id=="first" && !p.Headers[1].Unread);
    }
}
