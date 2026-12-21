using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using MultiMail.Core.Gmail;

namespace MultiMail.Tests.Gmail;

internal static partial class Program
{
    private const string RotatedAlpha = "fixture-alpha-rotated";
    private static (string, Func<Task>)[] HistoryChecks() =>
    [
        ("history initial 50, one GET unchanged, immutable checkpoint", HistoryCost),
        ("change during first scan is replayed from the earlier baseline", HistoryRace),
        ("add, delete, archive, flags and simultaneous refill at boundary", HistoryRefill),
        ("paged chronology, escaped cursor, stable start and final ID", HistoryPagination),
        ("untyped and conflicting changes refresh exactly once", HistoryAmbiguity),
        ("404 on a later history page rebuilds from a new baseline", HistoryExpired),
        ("cycles, record/page/ID/occurrence budgets and opaque changes rebuild once", HistoryBounds),
        ("bad or regressing checkpoint and incomplete provider JSON", HistoryInvalid),
        ("wrong metadata ID and malformed late history never return a partial result", HistoryAtomic),
        ("truncated and oversized history response", HistoryFraming),
        ("typed HTTP and retry delays survive history and recovery", HistoryStatus),
        ("cancellation before HTTP and after the first history page", HistoryCancellation),
        ("two accounts and a rotated token share no reader state", HistoryAccounts),
        ("list/metadata races retry once and never return a short page", HistoryWindowRace)
    ];

    // Each expected request is explicitly scripted. Nothing falls through to a real handler.
    private sealed class Wire : IDisposable
    {
        private readonly Queue<(string Path, Action<Dictionary<string, string>> Query,
            Func<HttpResponseMessage> Reply, string Token)> script = new();
        private int active;
        internal readonly Handler Http;
        internal readonly GmailReader Reader;
        internal Wire(int concurrency = 4)
        {
            Http = new Handler(async (r, ct) =>
            {
                if (Interlocked.Increment(ref active) != 1) Violations.Enqueue("overlapping sync requests");
                try
                {
                    await Task.Yield();
                    ct.ThrowIfCancellationRequested();
                    if (!script.TryDequeue(out var step)) throw new CheckFailed();
                    var uri = r.RequestUri!;
                    Check(uri.AbsolutePath == Root + step.Path && r.Headers.Authorization?.Parameter == step.Token);
                    var pairs = uri.Query.TrimStart('?').Split('&')
                        .Select(s => s.Split('=', 2)).GroupBy(s => s[0]).ToDictionary(g => g.Key,
                            g => string.Join(",", g.Select(s => Uri.UnescapeDataString(s[1]))));
                    step.Query(pairs);
                    return step.Reply();
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Violations.Enqueue("unexpected fixture request");
                    throw;
                }
                finally { Interlocked.Decrement(ref active); }
            });
            Reader = new GmailReader(Http, concurrency);
        }
        internal void Done() => Check(script.Count == 0 && Violations.IsEmpty);
        public void Dispose() => Reader.Dispose();
        internal void Profile(string n, string token = Alpha) =>
            script.Enqueue(("profile", q => Check(q.Count == 1 && q["fields"] == "historyId"),
                () => Json(Tip(n)), token));
        internal void List(string[] ids, string? next = null, string token = Alpha)
        {
            string body = ListOf(ids);
            if (next is not null) body = body[..^1] + ",\"nextPageToken\":" + Q(next) + "}";
            script.Enqueue(("messages", q => Check(q.Count == 3 && q["labelIds"] == "INBOX" &&
                q["maxResults"] == "50" && q["fields"].Contains("nextPageToken")),
                () => Json(body), token));
        }
        internal void Metadata(string id, string body, string token = Alpha,
            HttpStatusCode status = HttpStatusCode.OK)
        {
            // The same query key selects both headers; validate both projections.
            script.Enqueue(("messages/" + Uri.EscapeDataString(id), q => Check(q["format"] == "metadata" &&
                q["metadataHeaders"] == "From,Subject" && q["fields"].Contains("internalDate")),
                () => Json(body, status), token));
        }
        internal void Hist(string start, string body, string? cursor = null, string token = Alpha) =>
            Hist(start, () => Json(body), cursor, token);
        internal void Hist(string start, Func<HttpResponseMessage> answer, string? cursor = null, string token = Alpha)
        {
            script.Enqueue(("history", q => Check(q["startHistoryId"] == start && q["maxResults"] == "100" &&
                q["fields"].Contains("messagesDeleted(message(id))") &&
                q.GetValueOrDefault("pageToken") == cursor && !q.ContainsKey("labelId") &&
                q.Count == (cursor is null ? 3 : 4)), answer, token));
        }
        internal async Task<GmailSnapshot> Seed(string n = "100", string[]? ids = null, string token = Alpha)
        {
            ids ??= [];
            Profile(n, token); List(ids, token: token);
            foreach (var id in ids) Metadata(id, Meta(id, unread: false), token);
            var s = await Reader.SyncInboxAsync(token, null, default);
            Done();
            Check(s.HistoryId == n && s.Page.Headers.Select(x => x.Id).SequenceEqual(ids));
            return s;
        }
    }

    private static string Tip(string h) => O(("historyId", Q(h)));
    private static string HistBody(string h, string[] records, string? next = null) => next is null
        ? O(("historyId", Q(h)), ("history", A(records)))
        : O(("historyId", Q(h)), ("history", A(records)), ("nextPageToken", Q(next)));
    private static string Rec(string id, params (string Key, string Json)[] changes) =>
        O([("id", Q(id)), .. changes]);
    private static string Id(string id) => O(("id", Q(id)));
    private static string Message(string id) => O(("message", Id(id)));
    private static string Labels(string id, params string[] labels) =>
        O(("message", Id(id)), ("labelIds", A(labels.Select(Q).ToArray())));
    private static string[] Ids(int count) => Enumerable.Range(0, count).Select(i => $"m{i:D2}").ToArray();

    private static async Task HistoryCost()
    {
        var ids = Ids(50);
        using var old = new Wire(1);
        old.List(ids, "first-cursor");
        foreach (var id in ids) old.Metadata(id, Meta(id));
        long begin = GC.GetTotalAllocatedBytes(true);
        var plain = await old.Reader.InboxAsync(Alpha, 50, null, default);
        long oldAllocation = GC.GetTotalAllocatedBytes(true) - begin;
        old.Done(); Check(old.Http.Calls.Count == 51);

        using var w = new Wire();
        w.Profile("1234567"); w.List(ids, "first-cursor");
        foreach (var id in ids) w.Metadata(id, Meta(id));
        var s = await w.Reader.SyncInboxAsync(Alpha, null, default);
        w.Done();
        Check(w.Http.Calls.Count == 52 && plain.Headers.SequenceEqual(s.Page.Headers) &&
            plain.NextCursor == s.Page.NextCursor && s.HistoryId == "1234567");
        Check(((IList<CloudHeader>)s.Page.Headers).IsReadOnly && s.ToString() == nameof(GmailSnapshot));

        w.Hist("1234567", Tip("1234567"));
        begin = GC.GetTotalAllocatedBytes(true);
        var same = await w.Reader.SyncInboxAsync(Alpha, s, default);
        long incrementalAllocation = GC.GetTotalAllocatedBytes(true) - begin;
        w.Done(); Check(w.Http.Calls.Count == 53 && ReferenceEquals(s, same));
        // These process-wide allocations include the fake transport; never a performance assertion.
        Console.WriteLine($"History fixture (50 headers): full=51 GET; initial=52; unchanged=1; " +
            $"allocated bytes full={oldAllocation}, unchanged={incrementalAllocation}");
    }

    private static async Task HistoryRace()
    {
        var gate = new object();
        var messages = new List<string> { "old" };
        var enteredMetadata = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeMetadata = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string checkpoint = "100";
        const string added = "new /?%+🍋";

        var handler = new Handler(async (request, ct) =>
        {
            Uri u = request.RequestUri!;
            if (u.AbsolutePath == Root + "profile")
            {
                lock (gate) return Json(Tip(checkpoint));
            }
            if (IsList(u))
            {
                lock (gate) return Json(O(("messages", A(messages.Select(Id).ToArray())),
                    ("nextPageToken", Q(messages.Count == 1 ? "first" : "cursor +"))));
            }
            if (u.AbsolutePath == Root + "history")
            {
                lock (gate)
                {
                    Check(checkpoint == "107" && messages.Contains(added) &&
                        u.Query.Contains("startHistoryId=100&", StringComparison.Ordinal));
                    return Json(HistBody(checkpoint, [Rec("105", ("messagesAdded", A(Message(added))))]));
                }
            }
            string requested = Part(u);
            if (requested == "old")
            {
                enteredMetadata.TrySetResult();
                await resumeMetadata.Task.WaitAsync(ct);
            }
            lock (gate)
            {
                Check(messages.Contains(requested));
                return Json(Meta(requested, requested == added ? "30" : "10"));
            }
        });
        using var reader = new GmailReader(handler);
        var scan = reader.SyncInboxAsync(Alpha, null, default);
        try
        {
            await enteredMetadata.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // This actual mailbox mutation is between the first list and its last outstanding GET.
            lock (gate) { messages.Insert(0, added); checkpoint = "107"; }
        }
        finally { resumeMetadata.TrySetResult(); }
        var first = await scan;
        Check(first.HistoryId == "100" && first.Page.Headers.Count == 1 && first.Page.NextCursor == "first");
        var next = await reader.SyncInboxAsync(Alpha, first, default);
        Check(next.HistoryId == "107" && next.Page.NextCursor == "cursor +" &&
            next.Page.Headers.Select(x => x.Id).SequenceEqual([added, "old"]) &&
            first.Page.Headers.Count == 1 && handler.Calls.Count == 6);
    }

    private static async Task HistoryRefill()
    {
        using var w = new Wire();
        var old = Ids(50);
        w.Profile("100"); w.List(old, "original");
        foreach (var id in old) w.Metadata(id, Meta(id, "100", id == "m03"));
        var a = await w.Reader.SyncInboxAsync(Alpha, null, default); w.Done();
        w.Hist("100", HistBody("200", [
            Rec("121", ("messagesAdded", A(Message("addition"))), ("messages", A(Id("addition")))),
            Rec("153", ("labelsRemoved", A(Labels("m01", "INBOX"), Labels("m03", "UNREAD")))),
            Rec("181", ("messagesDeleted", A(Message("m00"))), ("labelsAdded", A(Labels("m02", "UNREAD")))),
            Rec("197", ("labelsAdded", A(Labels("offscreen", "STARRED"))))
        ]));
        string[] newOrder = ["addition", .. old.Skip(2), "refill"];
        w.List(newOrder, "fresh"); w.Metadata("addition", Meta("addition", "200"));
        w.Metadata("refill", Meta("refill", "50", false));
        var b = await w.Reader.SyncInboxAsync(Alpha, a, default); w.Done();
        Check(b.Page.Headers.Select(x => x.Id).SequenceEqual(newOrder) && b.HistoryId == "200" &&
            b.Page.NextCursor == "fresh" && b.Page.Headers.Single(x => x.Id == "m02").Unread &&
            !b.Page.Headers.Single(x => x.Id == "m03").Unread && !a.Page.Headers[2].Unread && a.Page.Headers[3].Unread);
        Check(w.Http.Calls.Count == 56 && ReferenceEquals(a.Page.Headers[17], b.Page.Headers.Single(x => x.Id == "m17")));
        Console.WriteLine("History fixture (50 simultaneous refill): history=1 list=1 metadata=2 total=4");
    }

    private static async Task HistoryPagination()
    {
        const string h = "9223372036854775808", h1 = "9223372036854775809", h2 = "9223372036854775820";
        const string cursor = "next +/=% 🍋";
        using var w = new Wire();
        var a = await w.Seed(h, ["a", "b"]);
        w.Hist(h, HistBody(h1, [Rec(h1, ("labelsAdded", A(Labels("a", "UNREAD"))))], cursor));
        w.Hist(h, HistBody(h2, [Rec(h2, ("labelsRemoved", A(Labels("a", "UNREAD"))))]), cursor);
        w.List(["b", "a"], "changed");
        var b = await w.Reader.SyncInboxAsync(Alpha, a, default); w.Done();
        Check(b.HistoryId == h2 && b.Page.NextCursor == "changed" &&
            b.Page.Headers.Select(x => x.Id).SequenceEqual(["b", "a"]) && !b.Page.Headers[1].Unread &&
            w.Http.Calls.Any(x => x.Uri.Query.EndsWith("&pageToken=" + Uri.EscapeDataString(cursor), StringComparison.Ordinal)));
    }

    private static async Task HistoryAmbiguity()
    {
        using var w = new Wire(); var a = await w.Seed(ids: ["a", "b", "c"]);
        w.Hist("100", HistBody("120", [
            Rec("105", ("messages", A(Id("a")))),
            Rec("119", ("labelsRemoved", A(Labels("b","UNREAD"))), ("labelsAdded", A(Labels("b","UNREAD"))))
        ]));
        w.List(["c", "b", "a"]); w.Metadata("b", Meta("b", "500", true)); w.Metadata("a", Meta("a", "200", false, "new-header"));
        var b = await w.Reader.SyncInboxAsync(Alpha, a, default); w.Done();
        Check(b.Page.Headers.Select(x=>x.Id).SequenceEqual(["b", "a", "c"]) && b.Page.Headers[0].Unread &&
            b.Page.Headers[1].Subject == "new-header" && b.Page.Headers[2] == a.Page.Headers[2]);
    }

    private static async Task HistoryExpired()
    {
        using var w = new Wire(); var a = await w.Seed(ids: ["a"]);
        w.Hist("100", HistBody("105", [Rec("103", ("messagesDeleted", A(Message("a"))))], "p2"));
        w.Hist("100", () => Json("PRIVATE_FIXTURE", HttpStatusCode.NotFound), "p2");
        w.Profile("200"); w.List(["a"]); w.Metadata("a", Meta("a", subject: "fresh"));
        var b = await w.Reader.SyncInboxAsync(Alpha, a, default); w.Done();
        Check(a.Page.Headers[0].Subject == "Fixture" && b.Page.Headers[0].Subject == "fresh" && b.HistoryId == "200");
        w.Hist("200", Tip("200"));
        Check(ReferenceEquals(b,await w.Reader.SyncInboxAsync(Alpha,b,default))); w.Done();
    }

    private static async Task HistoryBounds()
    {
        // Each unusable stream must stop, get a new pre-list baseline and discard all prior headers.
        static async Task Rebuild(Action<Wire> arrange)
        {
            using var w = new Wire(); var a = await w.Seed();
            arrange(w); w.Profile("9000"); w.List([]);
            var b = await w.Reader.SyncInboxAsync(Alpha, a, default); w.Done();
            Check(b.HistoryId == "9000" && a.HistoryId == "100");
        }
        string R(string n) => Rec(n, ("messages", A(Id("same"))));
        await Rebuild(w => {
            w.Hist("100", HistBody("150", [R("101")], "p")); w.Hist("100", HistBody("151", [R("102")], "p"), "p");
        });
        await Rebuild(w => {
            for (int i=0;i<8;i++)
                w.Hist("100",HistBody("200",[R((101+i).ToString(CultureInfo.InvariantCulture))], "p"+(i+1)),
                    i==0?null:"p"+i);
        });
        await Rebuild(w => w.Hist("100", HistBody("200", [R("101"),R("101")])));
        await Rebuild(w => w.Hist("100", HistBody("150", [R("151")])));
        await Rebuild(w => w.Hist("100", HistBody("200", [Rec("101")])));
        await Rebuild(w => w.Hist("100", O(("historyId", Q("200")), ("nextPageToken", Q("p")))));
        await Rebuild(w => w.Hist("100", HistBody("500", Enumerable.Range(101,101).Select(n=>R(n.ToString())).ToArray())));
        await Rebuild(w => w.Hist("100", HistBody("200", [Rec("101",("messages", A(Ids(513).Select(Id).ToArray())))])));
        await Rebuild(w => w.Hist("100", HistBody("200", [Rec("101",("messages", A(Enumerable.Repeat(Id("same"),2049).ToArray())))])));
    }

    private static async Task HistoryInvalid()
    {
        foreach (string id in new[] { "0", " 101", "1e2", "18446744073709551616", "" })
        {
            using var w = new Wire(); w.Profile(id);
            NoLeak(await Throws<GmailReadException>(()=>w.Reader.SyncInboxAsync(Alpha,null,default)), Alpha);
            w.Done(); Check(w.Http.Calls.Count == 1);
        }
        foreach (string bad in new[] { "{}", "{\"historyId\":\"100\",\"history\":{} }", "{\"historyId\":\"100\"",
            HistBody("110",[Rec("105",("labelsAdded", A(Labels("x"))))]),
            HistBody("110",[Rec("105",("messages", A(Id(".."))))]),
            O(("historyId",Q("100")),("nextPageToken",Q("\nPRIVATE_FIXTURE"))) })
        {
            using var w = new Wire(); var a = await w.Seed(); w.Hist("100",bad);
            NoLeak(await Throws<GmailReadException>(()=>w.Reader.SyncInboxAsync(Alpha,a,default)),"PRIVATE_FIXTURE");
            w.Done(); Check(a.HistoryId=="100" && w.Http.Calls.Count==3);
        }
        using var r = new Wire(); var earlier=await r.Seed();
        r.Hist("100",Tip("99")); r.Profile("99");
        await Throws<GmailReadException>(()=>r.Reader.SyncInboxAsync(Alpha,earlier,default));
        r.Done(); Check(earlier.HistoryId=="100");
    }

    private static async Task HistoryAtomic()
    {
        using var w = new Wire(); var a = await w.Seed(ids: ["original"]);
        string change = Rec("110", ("messagesAdded", A(Message("new"))));
        w.Hist("100", HistBody("120",[change],"next")); w.Hist("100","{\"history\":", "next");
        await Throws<GmailReadException>(()=>w.Reader.SyncInboxAsync(Alpha,a,default)); w.Done();
        w.Hist("100",HistBody("120",[change])); w.List(["original","new"]); w.Metadata("new",Meta("different"));
        await Throws<GmailReadException>(()=>w.Reader.SyncInboxAsync(Alpha,a,default)); w.Done();
        w.Hist("100",HistBody("120",[change])); w.List(["original","new"]); w.Metadata("new",Meta("new"));
        var done = await w.Reader.SyncInboxAsync(Alpha,a,default); w.Done();
        Check(a.HistoryId=="100" && a.Page.Headers.Count==1 && done.HistoryId=="120" && done.Page.Headers.Count==2);
    }

    private static async Task HistoryFraming()
    {
        using var w=new Wire(); var a=await w.Seed();
        foreach (bool large in new[]{false,true})
        {
            w.Hist("100", () => {
                byte[] bytes=large?new byte[256*1024+1]:Encoding.UTF8.GetBytes(Tip("100"));
                var body=new StreamContent(new NonSeek(bytes));
                if (!large) body.Headers.ContentLength=bytes.Length+1;
                return new(HttpStatusCode.OK){Content=body};
            });
            await Throws<GmailReadException>(()=>w.Reader.SyncInboxAsync(Alpha,a,default));
            w.Done(); Check(a.HistoryId=="100");
        }
    }

    private static async Task HistoryStatus()
    {
        using var w = new Wire(); var a=await w.Seed();
        foreach (var status in new[]{HttpStatusCode.Unauthorized,HttpStatusCode.TooManyRequests,HttpStatusCode.NotFound})
        {
            w.Hist("100", () => {var r=Json("PRIVATE_FIXTURE",status);
                r.Headers.RetryAfter=new RetryConditionHeaderValue(TimeSpan.FromSeconds(17));return r;});
            var err=await Throws<GmailReadException>(()=>w.Reader.SyncInboxAsync(Alpha,a,default));
            w.Done(); Check(err.StatusCode==status && err.RetryAfter==TimeSpan.FromSeconds(17)); NoLeak(err,"PRIVATE_FIXTURE");
        }
        w.Hist("100",()=>Json("{}",HttpStatusCode.NotFound)); w.Profile("150"); w.List(["x"]);
        w.Metadata("x","PRIVATE_FIXTURE",status:HttpStatusCode.Unauthorized);
        var denied=await Throws<GmailReadException>(()=>w.Reader.SyncInboxAsync(Alpha,a,default)); w.Done();
        Check(denied.StatusCode==HttpStatusCode.Unauthorized && a.HistoryId=="100");
    }

    private static async Task HistoryCancellation()
    {
        using var w = new Wire(); var a=await w.Seed();
        await Throws<OperationCanceledException>(()=>w.Reader.SyncInboxAsync(Alpha,a,new CancellationToken(true)));
        Check(w.Http.Calls.Count==2);
        w.Hist("100",HistBody("110",[Rec("105",("messages", A(Id("x"))))],"p"));
        var stream=new NonSeek([],true);
        w.Hist("100",()=>new(HttpStatusCode.OK){Content=new StreamContent(stream)},"p");
        using var stop=new CancellationTokenSource();
        var reading=w.Reader.SyncInboxAsync(Alpha,a,stop.Token);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(3)); stop.Cancel();
        var e=await Throws<OperationCanceledException>(()=>reading);
        w.Done(); Check(e.CancellationToken==stop.Token && a.HistoryId=="100");
        w.Hist("100",Tip("100")); Check(ReferenceEquals(a,await w.Reader.SyncInboxAsync(Alpha,a,default))); w.Done();
    }

    private static async Task HistoryAccounts()
    {
        var calls=new ConcurrentDictionary<string,int>();
        var handler=new Handler(async (req,ct)=>{
            var t=req.Headers.Authorization!.Parameter!; var u=req.RequestUri!;
            bool a=t is Alpha or RotatedAlpha;
            string id=a?"only-first":"only-second";
            calls.AddOrUpdate(t,1,(_,n)=>n+1);
            await Task.Yield(); ct.ThrowIfCancellationRequested();
            if(u.AbsolutePath==Root+"profile") return Json(Tip(a?"100":"200"));
            if(IsList(u)) return Json(ListOf(id));
            if(u.AbsolutePath==Root+"history")
            {
                if (!u.Query.StartsWith("?"+"startHistoryId="+(a?"100":"200")+"&",StringComparison.Ordinal))
                    Violations.Enqueue("account checkpoint");
                return Json(Tip(a?"100":"200"));
            }
            return Json(Meta(id,subject:id));
        });
        using var reader=new GmailReader(handler);
        var both=await Task.WhenAll(reader.SyncInboxAsync(Alpha,null,default),reader.SyncInboxAsync(Beta,null,default));
        var next=await Task.WhenAll(reader.SyncInboxAsync(RotatedAlpha,both[0],default),reader.SyncInboxAsync(Beta,both[1],default));
        Check(next[0].Page.Headers[0].Subject=="only-first" && next[1].Page.Headers[0].Subject=="only-second" &&
            calls[Alpha]==3 && calls[RotatedAlpha]==1 && calls[Beta]==4 && next[0].ToString()==nameof(GmailSnapshot));
    }

    private static async Task HistoryWindowRace()
    {
        using var w=new Wire(); w.Profile("100");
        w.List(["old","gone"]); w.Metadata("old",Meta("old")); w.Metadata("gone","{}",status:HttpStatusCode.NotFound);
        w.List(["old","refill"]); w.Metadata("refill",Meta("refill"));
        var a=await w.Reader.SyncInboxAsync(Alpha,null,default);w.Done();
        Check(a.Page.Headers.Select(h=>h.Id).SequenceEqual(["old","refill"]));
        var change=Rec("105",("messagesAdded",A(Message("m"))));
        w.Hist("100",HistBody("110",[change]));
        for(int i=0;i<2;i++)
        {
            w.List(["old","m"]);
            w.Metadata("m", O(("id",Q("m")),("internalDate",Q("90")),("labelIds",A(Q("STARRED"))),("payload","{}")));
        }
        await Throws<GmailReadException>(()=>w.Reader.SyncInboxAsync(Alpha,a,default)); w.Done();
        w.Hist("100",HistBody("110",[change])); w.List(["m","m"]);
        await Throws<GmailReadException>(()=>w.Reader.SyncInboxAsync(Alpha,a,default)); w.Done();
        Check(a.HistoryId=="100" && a.Page.Headers.Select(h=>h.Id).SequenceEqual(["old","refill"]));
    }
}
