using System.Net;
using System.Security.Cryptography;
using System.Text;
using MultiMail;
using MultiMail.OAuth;
using MultiMail.Core.Gmail;
using MultiMail.Core.Graph;

internal static class BrowserTests
{
    private sealed class Mock : HttpMessageHandler
    {
        public readonly List<(string Url, Dictionary<string,string> Form)> Requests = [];
        public string Reply = "";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public TimeSpan? RetryAfter;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post || request.Content?.Headers.ContentType?.MediaType != "application/x-www-form-urlencoded")
                throw new InvalidOperationException();
            Requests.Add((request.RequestUri!.AbsoluteUri, Decode(await request.Content.ReadAsStringAsync(ct))));
            var response = new HttpResponseMessage(Status) { Content = new StringContent(Reply) };
            if (RetryAfter.HasValue) response.Headers.RetryAfter = new(RetryAfter.Value);
            return response;
        }
    }

    private static Dictionary<string,string> Decode(string text) => text.Split('&').Select(x => x.Split('=', 2))
        .ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p[1]));

    private static void Check(bool ok) { if (!ok) throw new InvalidOperationException("Desktop OAuth check failed"); }

    private static async Task Reject(Task<Grant> request, OAuthError expected)
    {
        try { await request; }
        catch (OAuthException e) when (e.Reason == expected && !e.ToString().Contains("private-test")) { return; }
        throw new InvalidOperationException("Expected sanitized OAuth failure");
    }

    public static async Task RunAsync(string directory)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var path = Path.Combine(directory, "oauth.local.json");
        Check(DesktopClient.Load(directory, Service.Google) == null);
        File.WriteAllText(path, """
            {"google":{"client_id":"123-test.apps.googleusercontent.com","client_secret":"private-test"},
             "microsoft":{"client_id":"b2a75a2a-f819-421d-9366-ea069363ea5e"}}
            """);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        try { DesktopClient.Load(directory, Service.Microsoft); throw new InvalidOperationException(); }
        catch (InvalidDataException) { }
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        using var browser = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        HashSet<string> states = [], challenges = [];
        foreach (var service in new[] { Service.Google, Service.Microsoft })
        {
            var client = DesktopClient.Load(directory, service)!;
            var google = service == Service.Google;
            var handler = new Mock { Reply = """{"token_type":"Bearer","expires_in":3600,"access_token":"access-test","refresh_token":"refresh-test"}""" };
            Uri address = null!;
            using var oauth = new DesktopOAuth(handler, uri => address = uri);
            var task = oauth.AuthorizeAsync(client, ct);
            Check(address.GetLeftPart(UriPartial.Path) == (google ? "https://accounts.google.com/o/oauth2/v2/auth" :
                "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize"));
            var query = Decode(address.Query[1..]);
            var redirect = query["redirect_uri"];
            var state = query["state"];
            Check(new Uri(redirect) is { IsLoopback: true, Scheme: "http", AbsolutePath: "/", Port: > 0 } callback &&
                callback.Host == (google ? "127.0.0.1" : "localhost"));
            Check(query["code_challenge_method"] == "S256" && challenges.Add(query["code_challenge"]) && states.Add(state) &&
                state.Length == 43 && !query.ContainsKey("code_verifier") && !address.AbsoluteUri.Contains("private-test"));
            Check(google ? query["scope"] == "https://www.googleapis.com/auth/gmail.readonly" && query["access_type"] == "offline" :
                query["scope"] == "offline_access https://graph.microsoft.com/Mail.Read https://graph.microsoft.com/User.Read");
            foreach (var bad in new[] { "?code=test", "?state=wrong&code=test", $"?state={state}&state={state}&code=test",
                $"?state={state}&code=test&error=invalid", $"wrong?state={state}&code=test", $"?state={state}&code=test&%63ode=other" })
            {
                using var error = await browser.GetAsync(redirect + bad, ct);
                Check(error.StatusCode == HttpStatusCode.BadRequest && !task.IsCompleted && handler.Requests.Count == 0);
            }
            using var wrongHost = new HttpRequestMessage(HttpMethod.Get, redirect + $"?state={state}&code=test");
            wrongHost.Headers.Host = "example.invalid";
            using var refused = await browser.SendAsync(wrongHost, ct);
            Check(refused.StatusCode == HttpStatusCode.BadRequest);
            using var response = await browser.GetAsync(redirect + $"?state={state}&code=private-test%2B%2F%3D", ct);
            Check(response.IsSuccessStatusCode && response.Headers.CacheControl?.NoStore == true &&
                !(await response.Content.ReadAsStringAsync(ct)).Contains("private-test"));
            var grant = await task;
            var (url, form) = handler.Requests.Single();
            Check(url == (google ? "https://oauth2.googleapis.com/token" : "https://login.microsoftonline.com/consumers/oauth2/v2.0/token"));
            Check(form["code"] == "private-test+/=" && form["redirect_uri"] == redirect && form["grant_type"] == "authorization_code" &&
                form["client_id"] == client.Id && form.ContainsKey("client_secret") == google);
            Check(query["code_challenge"] == System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]))));
            Check(grant.Access == "access-test" && grant.Refresh == "refresh-test" && !grant.ToString()!.Contains("access-test"));
            handler.Reply = """{"token_type":"Bearer","expires_in":3600,"access_token":"second"}""";
            Check((await oauth.RefreshAsync(client, grant.Refresh!, ct)) is { Access: "second", Refresh: null });
            Check(handler.Requests.Last().Form["refresh_token"] == "refresh-test" && !handler.Requests.Last().Form.ContainsKey("code"));
            handler.Status = HttpStatusCode.BadRequest;
            handler.Reply = """{"error":"invalid_grant","error_description":"private-test"}""";
            await Reject(oauth.RefreshAsync(client, "refresh-test", ct), OAuthError.Relink);
            handler.Status = HttpStatusCode.TooManyRequests;
            await Reject(oauth.RefreshAsync(client, "refresh-test", ct), OAuthError.Unavailable);
            handler.Status = HttpStatusCode.OK;
            handler.Reply = """{"token_type":"Bearer","expires_in":3600,"access_token":"second","scope":"openid"}""";
            await Reject(oauth.RefreshAsync(client, "refresh-test", ct), OAuthError.Denied);
            handler.Reply = new string('x', 65537);
            await Reject(oauth.RefreshAsync(client, "refresh-test", ct), OAuthError.Unavailable);
            var attempts = handler.Requests.Count;
            var denied = oauth.AuthorizeAsync(client, ct);
            var other = Decode(address.Query[1..]);
            Check(states.Add(other["state"]) && challenges.Add(other["code_challenge"]));
            using var decline = await browser.GetAsync(other["redirect_uri"] + "?state=" + other["state"] + "&error=access_denied", ct);
            await Reject(denied, OAuthError.Denied);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = oauth.AuthorizeAsync(client, cancel.Token);
            cancel.Cancel();
            try { await pending; throw new InvalidOperationException(); }
            catch (OperationCanceledException) { }
            Check(attempts == handler.Requests.Count);
            Console.WriteLine($"PASS {service}: local callback, PKCE, code exchange, refresh, errors, denial and cancellation");
        }
        await CheckWorkspaceAsync(directory, browser, ct);
        await CheckBudgetAsync(directory, ct);
        await CheckReadingAsync(directory, ct);
        await CheckHistoryAsync(directory, ct);
        File.Delete(path);
    }

    private sealed class BusyInbox : HttpMessageHandler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpStatusCode BodyStatus = HttpStatusCode.OK;
        private string expected = "first";
        public int Headers, OpenedAfter = -1, Active, Overlap, Baselines, History, Lists;
        public bool FailList;
        public string Delta = """{"historyId":"100"}""";
        public string Start = "100";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Active) != 1) Interlocked.Increment(ref Overlap);
            try
            {
                Check(request.Headers.Authorization?.Parameter == expected);
                var uri = request.RequestUri!;
                var id = uri.Segments.Last();
                string json;
                if (id == "profile")
                {
                    Baselines++;
                    json = """{"historyId":"100"}""";
                }
                else if (id == "history")
                {
                    History++;
                    Check(Decode(uri.Query[1..])["startHistoryId"] == Start);
                    json = Delta;
                }
                else if (id == "messages")
                {
                    Lists++;
                    if (FailList) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    json = "{\"messages\":[" + string.Join(',', Enumerable.Range(1, 50).Select(i => "{\"id\":\"" + i + "\"}")) + "]}";
                }
                else if (uri.Query.Contains("format=metadata"))
                {
                    if (++Headers == 1)
                    {
                        Started.SetResult();
                        await Resume.Task.WaitAsync(ct);
                    }
                    json = "{\"id\":\"" + id + "\",\"internalDate\":\"1700000000000\",\"labelIds\":[\"INBOX\"],\"payload\":{}}";
                }
                else
                {
                    OpenedAfter = Headers;
                    if (BodyStatus == HttpStatusCode.Unauthorized && expected == "first")
                    {
                        expected = "second";
                        return new HttpResponseMessage(BodyStatus);
                    }
                    if (BodyStatus == HttpStatusCode.TooManyRequests)
                    {
                        var limited = new HttpResponseMessage(BodyStatus);
                        limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(60));
                        return limited;
                    }
                    json = """{"id":"1","payload":{"mimeType":"text/plain","body":{"data":"SGVsbG8","size":5}}}""";
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }

    private static async Task CheckReadingAsync(string directory, CancellationToken ct)
    {
        var a = Account.Cloud("test@example.invalid", DesktopClient.Load(directory, Service.Google)!);
        var letter = new Letter(a, 1, 0, DateTimeOffset.UnixEpoch, "Sender", "Subject", true, RemoteId: "1");
        foreach (var scenario in new[] { "sync", "pagination", "cancel", "cancel-page", "limited", "rotate" })
        {
            var http = new BusyInbox();
            if (scenario == "limited") http.BodyStatus = HttpStatusCode.TooManyRequests;
            if (scenario == "rotate") http.BodyStatus = HttpStatusCode.Unauthorized;
            var auth = new Mock { Reply = """{"token_type":"Bearer","access_token":"second","expires_in":3600}""" };
            var budget = new NetworkBudget(new Clock());
            var sessions = new Sessions();
            sessions.Access[a.Id] = "first";
            using var cloud = new CloudMail(new DesktopOAuth(auth, _ => throw new InvalidOperationException()),
                sessions, new GoogleInbox(new GmailReader(http, 1)), new Reader(Service.Microsoft));
            using var sync = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var page = cloud.InboxAsync(directory, budget, a, scenario == "pagination" ? "cursor" : null, sync.Token);
            await http.Started.Task.WaitAsync(ct);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var open = cloud.ViewAsync(directory, budget, letter, stop.Token);
            if (scenario == "cancel") stop.Cancel();
            if (scenario == "cancel-page") sync.Cancel();
            http.Resume.SetResult();
            if (scenario == "limited")
            {
                try { await open; throw new InvalidOperationException(); }
                catch (GmailReadException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { }
                try { await page; throw new InvalidOperationException(); }
                catch (OAuthException ex) when (ex.RetryAfter == TimeSpan.FromSeconds(60)) { }
                Check(http.Headers == 1 && http.OpenedAfter == 1);
            }
            else
            {
                if (scenario == "cancel")
                {
                    try { await open; throw new InvalidOperationException(); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
                else Check((await open).Text.Trim() == "Hello");
                if (scenario == "cancel-page")
                {
                    try { await page; throw new InvalidOperationException(); }
                    catch (OperationCanceledException) when (sync.IsCancellationRequested) { }
                    Check(http.Headers == 1);
                }
                else Check((await page).Letters.Length == 50 && http.Headers == 50);
                Check(http.OpenedAfter == (scenario == "cancel" ? -1 : 1));
            }
            Check(auth.Requests.Count == (scenario == "rotate" ? 1 : 0));
            Check(http.Overlap == 0 && http.Active == 0);
        }
        Console.WriteLine("PASS Gmail: queued read before next metadata GET, paging, cancellation, token rotation and shared Retry-After");
    }

    private static async Task CheckHistoryAsync(string directory, CancellationToken ct)
    {
        var a = Account.Cloud("alpha@example.invalid", DesktopClient.Load(directory, Service.Google)!);
        var b = a with { Id = Guid.NewGuid(), User = "beta@example.invalid" };
        var sessions = new Sessions();
        sessions.Access[a.Id] = sessions.Access[b.Id] = "first";
        var budget = new NetworkBudget();
        var http = new BusyInbox();
        using var cloud = new CloudMail(new DesktopOAuth(new Mock(), _ => throw new InvalidOperationException()),
            sessions, new GoogleInbox(new GmailReader(http, 1)), new Reader(Service.Microsoft));
        Task<MailPage> Sync(Account account, string? cursor = null) => cloud.InboxAsync(directory, budget, account, cursor, ct);
        var first = Sync(a);
        await http.Started.Task.WaitAsync(ct);
        var second = Sync(a);
        http.Resume.SetResult();
        await Task.WhenAll(first, second);
        Check(http is { Baselines: 1, History: 1, Lists: 1, Headers: 50, Overlap: 0 });
        await Sync(a, "independent-cursor");
        Check((await Sync(b)).Letters.All(l => l.Account == b));
        Check(http is { Baselines: 2, History: 1, Lists: 3, Headers: 150 });
        http.Delta = """{"historyId":"101","history":[{"id":"101","labelsAdded":[{"message":{"id":"1"},"labelIds":["UNREAD"]}]}]}""";
        http.FailList = true;
        try { await Sync(a); throw new InvalidOperationException(); }
        catch (GmailReadException e) when (e.StatusCode == HttpStatusCode.ServiceUnavailable) { }
        http.FailList = false;
        Check((await Sync(a)).Letters.Single(l => l.RemoteId == "1").Unread);
        http.Start = "101";
        http.Delta = """{"historyId":"101"}""";
        Check((await Sync(a)).Letters.Single(l => l.RemoteId == "1").Unread);
        Check(http is { Baselines: 2, History: 4, Lists: 5, Headers: 150 });
        await cloud.RemoveAsync(a, ct);
        sessions.Access[a.Id] = "first";
        Check((await Sync(a)).Letters.All(l => !l.Unread));
        await Sync(a with { User = "new@example.invalid" });
        Check(http is { Baselines: 4, History: 4, Lists: 7, Headers: 250 });
        Console.WriteLine("PASS Gmail: serialized checkpoints, cursor and account isolation, rollback, flags, removal and identity change");
    }

    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private static async Task CheckBudgetAsync(string directory, CancellationToken ct)
    {
        var clock = new Clock();
        var budget = new NetworkBudget(clock);
        var client = DesktopClient.Load(directory, Service.Google)!;
        var accounts = Enumerable.Range(0, 100).Select(n => Account.Cloud($"a{n}@example.invalid",
            n % 2 == 0 ? client : DesktopClient.Load(directory, Service.Microsoft)!)).ToArray();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = new HashSet<Guid>();
        int google = 0, microsoft = 0;
        var work = accounts.Concat(accounts).Select(a => budget.RunAsync(a, async () =>
        {
            lock (active)
            {
                Check(active.Add(a.Id) && active.Count <= 6);
                if (a.Provider == Service.Google) Check(++google <= 3); else Check(++microsoft <= 3);
            }
            await gate.Task.WaitAsync(ct);
            lock (active)
            {
                Check(active.Remove(a.Id));
                if (a.Provider == Service.Google) google--; else microsoft--;
            }
            return true;
        }, ct)).ToArray();
        Check(active.Count == 6 && google == 3 && microsoft == 3);
        gate.SetResult();
        await Task.WhenAll(work);
        var auth = new Mock { Status = HttpStatusCode.TooManyRequests, RetryAfter = TimeSpan.FromSeconds(90) };
        var sessions = new CloudSessions(new MemoryVault());
        var account = accounts[0];
        await sessions.LinkAsync(account, new Grant("first", "fixture", DateTimeOffset.UtcNow.AddMinutes(10)), ct);
        await sessions.InvalidateAsync(account, ct);
        using var cloud = new CloudMail(new DesktopOAuth(auth, _ => throw new InvalidOperationException()), sessions,
            new GoogleInbox(new GmailReader(new MailHandler(true), 1)), new MicrosoftInbox(new GraphReader(new MailHandler(false))));
        foreach (var elapsed in new[] { 0, 20, 89 })
        {
            clock.Seconds = elapsed;
            try { await cloud.InboxAsync(directory, budget, account, null, ct); throw new InvalidOperationException(); }
            catch (OAuthException ex) when (ex.RetryAfter == TimeSpan.FromSeconds(90 - elapsed)) { }
        }
        Check(auth.Requests.Count == 1 && await budget.RunAsync(accounts[2], () => Task.FromResult(true), ct));
        clock.Seconds = 90;
        auth.Status = HttpStatusCode.OK;
        auth.Reply = """{"token_type":"Bearer","access_token":"first","expires_in":3600}""";
        Check((await cloud.InboxAsync(directory, budget, account, null, ct)).Letters.Length == 1 && auth.Requests.Count == 2);
        Console.WriteLine("PASS 100 accounts, shared 6/3/1 network limits, per-account Retry-After and recovery");
    }

    private sealed class MailHandler(bool google) : HttpMessageHandler
    {
        public string Expected = "first";
        public bool Unauthorized;
        public int OriginalRequests, HistoryRequests;
        private string Original()
        {
            OriginalRequests++;
            const string mime = "MIME-Version: 1.0\r\nContent-Type: multipart/alternative; boundary=example\r\n\r\n" +
                "--example\r\nContent-Type: text/plain\r\n\r\n \r\n--example\r\nContent-Type: text/html; charset=utf-8\r\n" +
                "Content-Transfer-Encoding: quoted-printable\r\n\r\n<p>Mensaje =C3=ADntegro</p>" +
                "<script>ignored</script><img src=3D'https://example.invalid/track'>\r\n--example--\r\n";
            var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(mime)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return "{\"id\":\"003\",\"raw\":\"" + data + "\"}";
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Check(request.Method == HttpMethod.Get && uri.Scheme == "https" &&
                uri.Host == (google ? "gmail.googleapis.com" : "graph.microsoft.com") &&
                request.Headers.Authorization?.Parameter == Expected);
            if (Unauthorized)
            {
                Unauthorized = false;
                Expected = "second";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }
            if (uri.AbsolutePath == "/gmail/v1/users/me/history") HistoryRequests++;
            var json = uri.AbsolutePath switch
            {
                "/gmail/v1/users/me/profile" => """{"emailAddress":"mail@example.invalid","historyId":"123"}""",
                "/gmail/v1/users/me/history" => """{"historyId":"123"}""",
                "/gmail/v1/users/me/messages" => """{"messages":[{"id":"001"}]}""",
                "/gmail/v1/users/me/messages/001" when uri.Query.Contains("format=metadata") =>
                    """{"id":"001","internalDate":"1700000000000","labelIds":["INBOX","UNREAD"],"payload":{"headers":[{"name":"Subject","value":"Test"}]}}""",
                "/gmail/v1/users/me/messages/001" => """{"id":"001","payload":{"mimeType":"text/plain","body":{"data":"SGVsbG8","size":5}}}""",
                "/gmail/v1/users/me/messages/002" => """{"id":"002","sizeEstimate":300,"snippet":"Short preview","payload":{"mimeType":"text/plain","body":{"attachmentId":"skip"}}}""",
                "/gmail/v1/users/me/messages/003" when uri.Query == "?format=raw&fields=id,raw" => Original(),
                "/gmail/v1/users/me/messages/003" => """{"id":"003","sizeEstimate":400,"snippet":"Short preview","payload":{"mimeType":"text/html","body":{"size":6,"data":"SGVsbG8"}}}""",
                "/v1.0/me" => """{"mail":"mail@example.invalid"}""",
                "/v1.0/me/mailFolders/inbox/messages" =>
                    """{"value":[{"id":"001","receivedDateTime":"2025-01-01T00:00:00Z","from":{"emailAddress":{"address":"from@example.invalid"}},"subject":"Test","isRead":false}]}""",
                "/v1.0/me/messages/001" => """{"body":{"contentType":"html","content":"<div>Hello</div><img src='https://example.invalid/track'>"}}""",
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    public static async Task IsolatedAsync(string directory)
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("MM_ISOLATED_KEYRING") != "yes")
            throw new InvalidOperationException();
        var file = Path.Combine(directory, "oauth.local.json");
        File.WriteAllText(file, """
            {"google":{"client_id":"123-test.apps.googleusercontent.com"},
             "microsoft":{"client_id":"b2a75a2a-f819-421d-9366-ea069363ea5e"}}
            """);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        using var browser = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        var budget = new NetworkBudget();
        Uri address = null!;
        Accounts Open(Mock token, MailHandler gmail, MailHandler graph)
        {
            var vault = new LinuxVault();
            return new Accounts(directory, vault, new CloudMail(new DesktopOAuth(token, uri => address = uri),
                new CloudSessions(vault), new GoogleInbox(new GmailReader(gmail, 1)), new MicrosoftInbox(new GraphReader(graph))));
        }
        foreach (var service in new[] { Service.Google, Service.Microsoft })
        {
            var vault = new LinuxVault();
            var auth = new Mock { Reply = """{"token_type":"Bearer","access_token":"first","refresh_token":"fixture-one","expires_in":3600}""" };
            Account a;
            var google = new MailHandler(true);
            using (var profile = Open(auth, google, new(false)))
            {
                var pending = profile.Cloud!.LinkAsync(profile, budget, service, null, ct);
                var query = Decode(address.Query[1..]);
                using var reply = await browser.GetAsync(query["redirect_uri"] + "?state=" + query["state"] + "&code=fixture", ct);
                var (account, page) = await pending;
                a = account;
                var m = page.Letters.Single();
                Check(m is { RemoteId: "001", Subject: "Test", Unread: true } && m.Account == a);
                var view = await profile.Cloud.ViewAsync(directory, budget, m, ct);
                Check(view.Text.Trim() == "Hello" && auth.Requests.Count == 1);
                if (service == Service.Google)
                {
                    var unchanged = await profile.Cloud.InboxAsync(directory, budget, a, null, ct);
                    Check(google.HistoryRequests == 1 && unchanged.Letters.Single() == m);
                    var preview = await profile.Cloud.ViewAsync(directory, budget, m with { RemoteId = "002" }, ct);
                    Check(preview is { Text: "Short preview", PreviewReason: not null, Cacheable: false });
                    Check(google.OriginalRequests == 0);
                    var recovered = await profile.Cloud.ViewAsync(directory, budget, m with { RemoteId = "003" }, ct);
                    Check(google.OriginalRequests == 1 && recovered is { PreviewReason: null, Cacheable: true } &&
                        recovered.Text.Trim() == "Mensaje íntegro");
                    Console.WriteLine("PASS Gmail: bounded original MIME fallback and inert HTML, external part skipped");
                }
                await profile.Mail.StoreAsync(a, "INBOX", page, 0, ct);
                await profile.Mail.SaveBodyAsync(m, view.Text, ct);
                var secret = await vault.ReadAsync(a.Id, ct);
                Check(secret.StartsWith("oauth:v1\t") && secret.Contains("fixture-one") && !secret.Contains("first"));
            }
            var token = new Mock { Reply = """{"token_type":"Bearer","access_token":"second","refresh_token":"fixture-two","expires_in":3600}""" };
            using (var profile = Open(token, new(true) { Expected = "second" }, new(false) { Expected = "second" }))
            {
                Check(profile.Items.Single() == a);
                var cached = (await profile.Mail.FindAsync([a], a, "INBOX", "Test", true, 50, 0, ct)).Single();
                Check((await profile.Mail.BodyAsync(cached, ct))?.Trim() == "Hello");
                Check(await profile.Mail.BodyAsync(cached with { Account = a with { ClientId = "changed" } }, ct) == null);
                try { await profile.Cloud!.InboxAsync(directory, budget, a with { ClientId = "changed" }, null, ct); throw new InvalidOperationException(); }
                catch (OAuthException e) when (e.Reason == OAuthError.Configuration) { }
                Check(token.Requests.Count == 0);
                await profile.Cloud!.InboxAsync(directory, budget, a, null, ct);
                Check(token.Requests.Single().Form["refresh_token"] == "fixture-one");
                var rotated = await vault.ReadAsync(a.Id, ct);
                Check(rotated.Contains("fixture-two") && !rotated.Contains("fixture-one") && !rotated.Contains("second"));
            }
            var retry = new Mock { Reply = """{"token_type":"Bearer","access_token":"second","expires_in":3600}""" };
            using (var profile = Open(retry, new(true) { Expected = "second", Unauthorized = true }, new(false) { Expected = "second", Unauthorized = true }))
            {
                await profile.Cloud!.InboxAsync(directory, budget, a, null, ct);
                Check(retry.Requests.Count == 2 && retry.Requests.All(x => x.Form["refresh_token"] == "fixture-two"));
            }
            var reject = new Mock { Status = HttpStatusCode.ServiceUnavailable, Reply = """{"error":"invalid_grant"}""" };
            using (var profile = Open(reject, new(true), new(false)))
            {
                foreach (var expected in new[] { OAuthError.Unavailable, OAuthError.Relink, OAuthError.Relink })
                {
                    try { await profile.Cloud!.InboxAsync(directory, budget, a, null, ct); throw new InvalidOperationException(); }
                    catch (OAuthException e) when (e.Reason == expected) { }
                    reject.Status = HttpStatusCode.BadRequest;
                }
                Check(reject.Requests.Count == 2 && (await vault.ReadAsync(a.Id, ct)).Contains("fixture-two"));
                await profile.RemoveAsync(a, ct);
                try { await vault.ReadAsync(a.Id, ct); throw new InvalidOperationException(); }
                catch (KeyNotFoundException) { }
            }
            Console.WriteLine($"PASS {service}: simulated API, isolated Secret Service, restart, rotation, 401, temporary error, revoked grant and removal");
        }
        File.Delete(file);
    }

    private sealed class Sessions : ISessions
    {
        public Dictionary<Guid, string> Access { get; } = [];
        public int Invalidations;
        public Task LinkAsync(Account account, Grant grant, CancellationToken ct)
        {
            Access[account.Id] = grant.Access;
            return Task.CompletedTask;
        }
        public async Task<string> AccessAsync(Account account, Func<string, CancellationToken, Task<Grant>> refresh, CancellationToken ct)
        {
            if (!Access.ContainsKey(account.Id)) Access[account.Id] = (await refresh("fake-refresh", ct)).Access;
            return Access[account.Id];
        }
        public Task InvalidateAsync(Account account, CancellationToken ct)
        {
            Invalidations++;
            Access.Remove(account.Id);
            return Task.CompletedTask;
        }
        public Task RemoveAsync(Account account, CancellationToken ct)
        {
            Access.Remove(account.Id);
            return Task.CompletedTask;
        }
    }

    private sealed class Reader(Service provider) : ICloudReader
    {
        public string Address = "reader@example.org";
        public int Denials;
        public Task<string> AddressAsync(string access, CancellationToken ct) => Task.FromResult(Address);
        public Task<MailPage> InboxAsync(Account account, string access, string? cursor, CancellationToken ct)
        {
            Check(account.Provider == provider && account.User == Address && access == "fake-access");
            if (Denials-- > 0) throw new HttpRequestException(null, null, HttpStatusCode.Unauthorized);
            Check(cursor is null or "next-test");
            var letter = new Letter(account, 1, 0, DateTimeOffset.UnixEpoch, "Sender", "Inbox", true, RemoteId: cursor == null ? "001" : "1");
            return Task.FromResult(new MailPage(1, 1, [letter], cursor == null ? "next-test" : null));
        }
        public Task<CloudContent> BodyAsync(string access, string id, CancellationToken ct) =>
            Task.FromResult(new CloudContent($"<p>{provider} {id}</p><img src='https://example.invalid/track'>", true));
        public void Dispose() { }
    }

    private static async Task CheckWorkspaceAsync(string directory, HttpClient browser, CancellationToken ct)
    {
        var handler = new Mock { Reply = """{"token_type":"Bearer","expires_in":3600,"access_token":"fake-access","refresh_token":"fake-refresh"}""" };
        Uri address = null!;
        var sessions = new Sessions();
        var gmail = new Reader(Service.Google);
        var graph = new Reader(Service.Microsoft);
        var cloud = new CloudMail(new DesktopOAuth(handler, uri => address = uri), sessions, gmail, graph);
        var budget = new NetworkBudget();
        var vault = new MemoryVault();
        Account[] accounts;
        using (var profile = new Accounts(directory, vault, cloud))
        {
            async Task<(Account Account, MailPage Page)> Connect(Service service, Account? current = null)
            {
                var pending = cloud.LinkAsync(profile, budget, service, current, ct);
                var query = Decode(address.Query[1..]);
                using var response = await browser.GetAsync(query["redirect_uri"] + "?state=" + query["state"] + "&code=test", ct);
                Check(response.IsSuccessStatusCode);
                return await pending;
            }
            foreach (var service in new[] { Service.Google, Service.Microsoft })
            {
                var (a, first) = await Connect(service);
                Check(a.Provider == service && a.Port == 0);
                var reader = service == Service.Google ? gmail : graph;
                reader.Address = "other@example.org";
                try { await Connect(service, a); throw new InvalidOperationException(); }
                catch (OAuthException ex) when (ex.Reason == OAuthError.WrongAccount) { }
                reader.Address = a.User;
                try { await Connect(service); throw new InvalidOperationException(); }
                catch (OAuthException ex) when (ex.Reason == OAuthError.Duplicate) { }
                try { await profile.PasswordAsync(a, ct); throw new InvalidOperationException(); }
                catch (VaultException) { }
                var count = sessions.Invalidations;
                reader.Denials = 1;
                var next = await cloud.InboxAsync(directory, budget, a, first.NextCursor, ct);
                Check(sessions.Invalidations == count + 1 && next.NextCursor == null);
                await profile.Mail.StoreAsync(a, "INBOX", first, 0, ct);
                await profile.Mail.StoreAsync(a, "INBOX", next, 50, ct);
                foreach (var m in first.Letters.Concat(next.Letters))
                {
                    var view = await cloud.ViewAsync(directory, budget, m, ct);
                    Check(view.Text.Trim() == $"{service} {m.RemoteId}");
                    await profile.Mail.SaveBodyAsync(m, view.Text, ct);
                }
                reader.Denials = 2;
                try { await cloud.InboxAsync(directory, budget, a, null, ct); throw new InvalidOperationException(); }
                catch (OAuthException ex) when (ex.Reason == OAuthError.Relink) { }
                Check(sessions.Invalidations == count + 3 && (await Connect(service, a)).Account == a);
            }
            accounts = profile.Items.ToArray();
            Check(accounts.Length == 2 && vault.Secrets.Count == 0 && sessions.Access.Count == 2);
            var json = File.ReadAllText(Path.Combine(directory, "accounts.json"));
            Check(!json.Contains("fake-") && !json.Contains("private-test") && !json.Contains("next-test"));
        }
        var reopened = new CloudMail(new DesktopOAuth(new Mock(), _ => throw new InvalidOperationException()), sessions, gmail, graph);
        using var restored = new Accounts(directory, vault, reopened);
        Check(restored.Items.SequenceEqual(accounts));
        var all = await restored.Mail.FindAsync(restored.Items, null, "INBOX", "Inbox", true, 50, 0, ct);
        Check(all.Length == 4);
        foreach (var m in all) Check((await restored.Mail.BodyAsync(m, ct))?.Trim() == $"{m.Account.Provider} {m.RemoteId}");
        foreach (var a in accounts) await restored.RemoveAsync(a, ct);
        Check(sessions.Access.Count == 0 && restored.Items.Count == 0);
        Console.WriteLine("PASS simulated cloud inbox: identity, duplicate, reauthorization, 401 retry, HTML, paging, offline isolation and removal");
    }
}
