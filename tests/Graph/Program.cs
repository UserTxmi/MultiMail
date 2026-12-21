using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MultiMail.Core.Graph;

internal static class Program
{
    private const string Inbox = "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages";
    private const string Select = "id,receivedDateTime,from,subject,isRead";
    private const string Query = "?$select=" + Select + "&$orderby=receivedDateTime%20desc&$top=2";
    private const string Token = "synthetic-access.01";
    private const string Profile = """{"mail":"alice@example.invalid"}""";
    private static readonly DateTimeOffset Date = new(2025, 2, 3, 4, 5, 6, TimeSpan.Zero);

    public static async Task<int> Main()
    {
        (string Name, Func<Task> Run)[] tests = [
            ("profile and validated fallback", Profiles),
            ("header-only Inbox and newest first", InboxHeaders),
            ("opaque paging link round trip", Paging),
            ("off-scope and incomplete cursors rejected before I/O", InvalidCursors),
            ("opaque message IDs, escaped single path segment", BodyIds),
            ("body text and inert HTML fallback", Bodies),
            ("incomplete, duplicate and malformed JSON", InvalidJson),
            ("invalid token, size, id and header fields", InvalidFields),
            ("status, Retry-After and redacted errors", Errors),
            ("advertised and actual byte boundaries", ByteLimits),
            ("page and body limits on streamed JSON", PageAndBodyLimits),
            ("cancellation before send, during send and during read", Cancellation),
            ("concurrent tokens isolated", TokenIsolation)
        ];
        int passed = 0;
        foreach (var (name, run) in tests)
        {
            try { await run(); Console.WriteLine("PASS " + name); passed++; }
            catch (Exception e) { Console.Error.WriteLine("FAIL " + name + ": " + e.GetType().Name); }
        }
        Console.WriteLine($"{passed}/{tests.Length} groups passed");
        return passed == tests.Length ? 0 : 1;
    }

    private static string Q(string s) => "\"" + JsonEncodedText.Encode(s) + "\"";
    private static string Row(string id = "opaque-ID==", string date = "2025-02-03T04:05:06Z",
        string sender = "from@example.invalid", string subject = "subject", bool read = false) =>
        "{\"id\":" + Q(id) + ",\"receivedDateTime\":" + Q(date) + ",\"from\":{\"emailAddress\":{\"address\":" +
        Q(sender) + "}},\"subject\":" + Q(subject) + ",\"isRead\":" + (read ? "true" : "false") + "}";
    private static string Page(string rows, string? next = null) => "{\"value\":[" + rows + "]" +
        (next is null ? "" : ",\"@odata.nextLink\":" + Q(next)) + "}";
    private static string Body(string type, string text) => "{\"body\":{\"contentType\":" + Q(type) + ",\"content\":" + Q(text) + "}}";
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static GraphReader WithJson(string s) => new(new Handler(_ => Json(s)));
    private static void Check(bool ok) { if (!ok) throw new InvalidOperationException("Assertion failed."); }
    private static async Task<T> Throws<T>(Func<Task> run) where T : Exception
    {
        try { await run(); } catch (T ex) { return ex; }
        throw new InvalidOperationException("Expected exception.");
    }

    private static void Common(HttpRequestMessage req, string token)
    {
        Check(req.Method == HttpMethod.Get && req.Content is null && req.RequestUri?.Scheme == "https" &&
              req.RequestUri.Host == "graph.microsoft.com" && req.RequestUri.Port == 443);
        Check(req.Headers.Authorization?.Scheme == "Bearer" && req.Headers.Authorization.Parameter == token);
        Check(!req.Headers.Contains("Cookie") && !req.RequestUri!.OriginalString.Contains(token, StringComparison.Ordinal));
    }
    private static string Pref(HttpRequestMessage req) => string.Join(",", req.Headers.GetValues("Prefer"));

    private static async Task Profiles()
    {
        var h = new Handler(req => { Common(req, Token); Check(req.RequestUri!.AbsolutePath == "/v1.0/me" &&
            Uri.UnescapeDataString(req.RequestUri.Query) == "?$select=mail,userPrincipalName");
            return Json("""{"mail":"alice@example.invalid","userPrincipalName":"other@example.invalid"}"""); });
        using var r = new GraphReader(h);
        Check(await r.AddressAsync(Token, default) == "alice@example.invalid" && h.Calls == 1);
        foreach (var j in new[] { """{"mail":null,"userPrincipalName":"u@example.invalid"}""",
                 """{"mail":"Invalid Address","userPrincipalName":"u@example.invalid"}""",
                 """{"userPrincipalName":"u@example.invalid"}""" })
        {
            using var rr = WithJson(j);
            Check(await rr.AddressAsync(Token, default) == "u@example.invalid");
        }
        foreach (var j in new[] { "{}", """{"mail":"Name <a@example.invalid>"}""",
                 """{"mail":"a@example.invalid\r\n","userPrincipalName":"bad"}""" })
        {
            using var rr = WithJson(j);
            await Throws<GraphReadException>(() => rr.AddressAsync(Token, default));
        }
    }
    private static async Task InboxHeaders()
    {
        var h = new Handler(req => {
            Common(req, Token);
            Check(Uri.UnescapeDataString(req.RequestUri!.AbsoluteUri) == Uri.UnescapeDataString(Inbox + Query));
            Check(Pref(req).Contains("IdType=\"ImmutableId\""));
            Check(!req.RequestUri.Query.Contains("body", StringComparison.OrdinalIgnoreCase) &&
                  !req.RequestUri.Query.Contains("attach", StringComparison.OrdinalIgnoreCase));
            return Json(Page(Row("old", "2024-02-03T04:05:06Z", read: true) + "," +
                Row("B+/=:%", subject:"Limón 🍋")));
        });
        using var r = new GraphReader(h);
        var p = await r.InboxAsync(Token, 2, null, default);
        Check(p.Headers.Count == 2 && p.Headers[0] == new CloudHeader("B+/=:%", Date, "from@example.invalid","Limón 🍋",true));
        Check(!p.Headers[1].Unread && p.NextCursor is null && h.Calls == 1);
    }
    private static async Task Paging()
    {
        foreach (var next in new[] {
            Inbox + Query + "&$skip=7",
            Inbox.Replace(".com/", ".com:443/") + "?%24skiptoken=a%2Bb%2F%3D%3D&%24orderby=receivedDateTime%20desc&%24select=from%2Cid%2CisRead%2CreceivedDateTime%2Csubject&%24top=2"
        })
        {
            int i = 0;
            var h = new Handler(req => { Common(req, Token); Check(Pref(req).Contains("ImmutableId"));
                if (i++ == 0) return Json(Page(Row(), next));
                Check(req.RequestUri!.OriginalString == next);
                return Json(Page("")); });
            using var r = new GraphReader(h);
            var first = await r.InboxAsync(Token, 2, null, default);
            Check(first.NextCursor == next);
            var last = await r.InboxAsync(Token, 2, first.NextCursor, default);
            Check(last.Headers.Count == 0 && last.NextCursor is null && h.Calls == 2);
        }
    }
    private static async Task InvalidCursors()
    {
        var good = Inbox + Query + "&$skip=2";
        string[] bad = [
            good.Replace("https:", "http:"), good.Replace("graph.microsoft.com", "else.example.invalid"),
            good.Replace(".com/", ".com:8443/"), good.Replace("https://","https://name@"),
            good.Replace("/me/", "/users/another/"), good.Replace("/inbox/","/archive/"),
            good.Replace("/inbox/","/extra/../inbox/"), good.Replace("/inbox/","/%69nbox/"),
            good + "#", good + "#fragment", Inbox + "?$skip=2", good + "&$expand=attachments",
            good.Replace("from,", "body,"), good.Replace("desc", "asc"), good.Replace("$top=2", "$top=51"),
            good.Replace("$skip=2", "$top=2"), good.Replace("$skip=2", "$skip=-1"),
            good.Replace("$skip=2", "$skiptoken=bad%0Dvalue"), good + "%", new string('z', 8193)
        ];
        foreach (var url in bad)
        {
            var h = new Handler(_ => Json(Page("", url)));
            using var r = new GraphReader(h);
            await Throws<ArgumentException>(() => r.InboxAsync(Token, 2, url, default)); Check(h.Calls == 0);
            await Throws<GraphReadException>(() => r.InboxAsync(Token, 2, null, default)); Check(h.Calls == 1);
        }
    }
    private static async Task BodyIds()
    {
        foreach (var id in new[] { "AaB+/==", "x/y?z#1", "encoded%2Fword", "x 🍋+z", "%2e%2e", "a\\b" })
        {
            var h = new Handler(req => { Common(req, Token);
                Check(req.RequestUri!.OriginalString == "https://graph.microsoft.com/v1.0/me/messages/" + Uri.EscapeDataString(id) + "?$select=body");
                Check(req.RequestUri.AbsolutePath == "/v1.0/me/messages/" + Uri.EscapeDataString(id));
                Check(Pref(req).Contains("outlook.body-content-type=\"text\"") && Pref(req).Contains("ImmutableId"));
                return Json(Body("text", "value")); });
            using var r = new GraphReader(h); Check(await r.BodyAsync(Token, id, default) == new CloudBody("value", false));
        }
    }
    private static async Task Bodies()
    {
        foreach (var (type,s,html) in new[] { ("Text","  línea\n🌞  ",false), ("html","<p>text</p><img src='https://example.invalid/image'>",true), ("text","",false) })
        {
            var h = new Handler(_ => Json(Body(type,s))); using var r = new GraphReader(h);
            Check(await r.BodyAsync(Token, "id", default) == new CloudBody(s,html) && h.Calls == 1);
        }
        using var unknown = WithJson(Body("attachment", "ignored"));
        await Throws<GraphReadException>(() => unknown.BodyAsync(Token,"id",default));
    }
    private static async Task InvalidJson()
    {
        foreach (var j in new[] {"", "{", "[]", """{"value":{}}""", Page("{}"), """{"value":[],"value":[]}""",
            Page(Row().Replace("\"isRead\":false","\"isRead\":\"false\"")), Page(Row("x", "2025-02-03T04:05:06")),
            Page(Row("id") + "," + Row("id2") + "," + Row("id3")),
            """{"value":[],"@odata.nextLink":42}""" })
        {
            using var r = WithJson(j); await Throws<GraphReadException>(() => r.InboxAsync(Token,2,null,default));
        }
        foreach (var j in new[] { "{}", """{"body":null}""", """{"body":{"contentType":"text"}}""", """{"body":{"contentType":"text","content":false}}""" })
        {
            using var r = WithJson(j); await Throws<GraphReadException>(() => r.BodyAsync(Token,"id",default));
        }
    }
    private static async Task InvalidFields()
    {
        var h = new Handler(_ => Json(Profile)); using var r = new GraphReader(h);
        foreach (var s in new[] { "", "a b", "abc\r\nnext", "=a", new string('x',16385) })
            await Throws<ArgumentException>(() => r.AddressAsync(s, default));
        foreach (var s in new[] {"", ".", "..", "\uD800", "x\u0000y", new string('x',2049)})
            await Throws<ArgumentException>(() => r.BodyAsync(Token, s, default));
        foreach (int n in new[] {0, 51})
            await Throws<ArgumentOutOfRangeException>(() => r.InboxAsync(Token, n, null, default));
        Check(h.Calls == 0);
        foreach (var row in new[] {Row(subject:"a\r\nb"),Row(sender:"not-mail"),Row(id:".."),Row(subject:new string('x',8193))})
        {
            using var rr=WithJson(Page(row)); await Throws<GraphReadException>(()=>rr.InboxAsync(Token,1,null,default));
        }
    }
    private static async Task Errors()
    {
        foreach (var code in new[]{HttpStatusCode.Unauthorized,HttpStatusCode.TooManyRequests,HttpStatusCode.Redirect,HttpStatusCode.PartialContent})
        {
            var h = new Handler(_ => {
                var res = new HttpResponseMessage(code) { ReasonPhrase = "response-marker", Content = new StringContent("private-body-marker") };
                res.Headers.RetryAfter = new(TimeSpan.FromSeconds(17));
                res.Headers.Location = new Uri("https://else.example.invalid/private-path-marker");
                return res;
            });
            using var r = new GraphReader(h); var e=await Throws<GraphReadException>(()=>r.BodyAsync(Token,"opaque-private-id",default));
            Check(e.StatusCode==code && e.RetryAfter==TimeSpan.FromSeconds(17) && h.Calls==1 && e.InnerException is null);
            Check(!new[]{Token,"response-marker","private-body-marker","private-path-marker","opaque-private-id","graph.microsoft.com"}.Any(e.ToString().Contains));
        }
        var when = new DateTimeOffset(2037, 5, 3, 0, 0, 0, TimeSpan.Zero);
        using var timed = new GraphReader(new Handler(_=>{var x=new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);x.Headers.RetryAfter=new(when);return x;}));
        Check((await Throws<GraphReadException>(()=>timed.AddressAsync(Token,default))).RetryAt == when);
        using var network = new GraphReader(new Handler(_=>throw new HttpRequestException("private-network-marker")));
        var safe = await Throws<GraphReadException>(()=>network.AddressAsync(Token,default));
        Check(safe.InnerException is null && !safe.ToString().Contains("private-network-marker"));
    }
    private static async Task ByteLimits()
    {
        const int cap=65536;
        foreach (var delta in new[]{-1,0,1,100000})
        {
            var data = new MemoryStream(Encoding.UTF8.GetBytes(Profile.PadRight(cap+delta)));
            var probe = new ProbeStream(data);
            using var r = new GraphReader(new Handler(_=>new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(probe)}));
            if(delta<=0) Check(await r.AddressAsync(Token,default)=="alice@example.invalid");
            else await Throws<GraphReadException>(()=>r.AddressAsync(Token,default));
            Check(probe.BytesRead==Math.Min(cap+1,cap+delta));
        }
        foreach(var len in new[]{(long)cap+1, 1234L})
        {
            var probe = new ProbeStream(new MemoryStream(Encoding.UTF8.GetBytes(Profile)));
            using var r=new GraphReader(new Handler(_=>{var content=new StreamContent(probe);content.Headers.ContentLength=len;
                return new HttpResponseMessage(HttpStatusCode.OK){Content=content};}));
            await Throws<GraphReadException>(()=>r.AddressAsync(Token,default));
            if(len>cap) Check(probe.BytesRead==0);
        }
    }
    private static async Task PageAndBodyLimits()
    {
        foreach (bool body in new[] { false, true })
        {
            int cap = (body ? 2 : 1) * 1024 * 1024;
            string json = body ? Body("text", "body") : Page(Row());
            foreach (var extra in new[] { 0, 1 })
            {
                var probe = new ProbeStream(new MemoryStream(Encoding.UTF8.GetBytes(json.PadRight(cap + extra))));
                using var reader = new GraphReader(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StreamContent(probe) }));
                Task result = body ? reader.BodyAsync(Token, "id", default) : reader.InboxAsync(Token, 1, null, default);
                if (extra == 0) await result;
                else await Throws<GraphReadException>(() => result);
                Check(probe.BytesRead == cap + extra);
            }
        }
    }

    private static async Task Cancellation()
    {
        var h=new Handler(_=>Json(Profile)); using var r=new GraphReader(h);
        await Throws<OperationCanceledException>(()=>r.AddressAsync(Token,new CancellationToken(true)));Check(h.Calls==0);
        foreach(bool duringRead in new[]{false,true})
        {
            var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rr=new GraphReader(new Handler(async (_,ct)=>{
                if(!duringRead){reached.SetResult();await Task.Delay(Timeout.Infinite,ct);}
                return new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(new ProbeStream(new MemoryStream(),reached))};
            }));
            using var cts=new CancellationTokenSource();var pending=rr.AddressAsync(Token,cts.Token);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(3));cts.Cancel();
            var e=await Throws<OperationCanceledException>(()=>pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Check(e.CancellationToken==cts.Token && e.InnerException is null);
        }
    }
    private static async Task TokenIsolation()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int n=0;
        var h = new Handler(async(req,ct)=>{
            if(Interlocked.Increment(ref n)==2)release.SetResult();await release.Task.WaitAsync(TimeSpan.FromSeconds(3),ct);
            string who=req.Headers.Authorization!.Parameter!;Check(who is "first" or "second");Common(req,who);
            return Json("{\"mail\":"+Q(who+"@example.invalid")+"}");});
        using var r=new GraphReader(h);
        var result=await Task.WhenAll(r.AddressAsync("first",default),r.AddressAsync("second",default));
        Check(result.SequenceEqual(new[]{"first@example.invalid","second@example.invalid"}) && h.Calls==2);
    }
    private sealed class Handler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> f) : HttpMessageHandler
    {
        public Handler(Func<HttpRequestMessage,HttpResponseMessage> f) : this((r,_)=>Task.FromResult(f(r))) {}
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)
        { Interlocked.Increment(ref Calls); return f(r,ct); }
    }

    private sealed class ProbeStream(Stream inner, TaskCompletionSource? stall=null) : Stream
    {
        public long BytesRead;
        public override bool CanRead=>true; public override bool CanSeek=>false; public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override async ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken ct=default)
        {
            if(stall is not null){stall.TrySetResult();await Task.Delay(Timeout.Infinite,ct);}
            var n=await inner.ReadAsync(b,ct);BytesRead+=n;return n;
        }
        public override int Read(byte[] b,int o,int c)=>throw new NotSupportedException();
        public override long Seek(long o,SeekOrigin s)=>throw new NotSupportedException();public override void SetLength(long v)=>throw new NotSupportedException();
        public override void Write(byte[] b,int o,int c)=>throw new NotSupportedException();public override void Flush()=>throw new NotSupportedException();
        protected override void Dispose(bool disposing){if(disposing)inner.Dispose();base.Dispose(disposing);}
    }
}
