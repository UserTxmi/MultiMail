using System.Net;
using System.Security.Cryptography;
using System.Text;
using MultiMail;
using MultiMail.OAuth;

internal static class BrowserTests
{
    private sealed class Mock : HttpMessageHandler
    {
        public readonly List<(string Url, Dictionary<string,string> Form)> Requests = [];
        public string Reply = "";
        public HttpStatusCode Status = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post || request.Content?.Headers.ContentType?.MediaType != "application/x-www-form-urlencoded")
                throw new InvalidOperationException();
            Requests.Add((request.RequestUri!.AbsoluteUri, Decode(await request.Content.ReadAsStringAsync(ct))));
            return new HttpResponseMessage(Status) { Content = new StringContent(Reply) };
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
        File.Delete(path);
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
        public Task<(string Text, bool Html)> BodyAsync(string access, string id, CancellationToken ct) =>
            Task.FromResult(($"<p>{provider} {id}</p><img src='https://example.invalid/track'>", true));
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
