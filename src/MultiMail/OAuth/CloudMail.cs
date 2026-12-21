using MultiMail.MessageContent;

namespace MultiMail.OAuth;

internal readonly record struct CloudContent(string Text, bool Html, string? PreviewReason = null)
{
    public override string ToString() => nameof(CloudContent);
}

// Provider adapters receive only a short-lived access token. The profile owns the session.
internal interface ICloudReader : IDisposable
{
    Task<string> AddressAsync(string access, CancellationToken ct);
    Task<MailPage> InboxAsync(Account account, string access, string? cursor, CancellationToken ct);
    Task<CloudContent> BodyAsync(string access, string id, CancellationToken ct);
}

internal interface ISessions
{
    Task LinkAsync(Account account, Grant grant, CancellationToken ct);
    Task<string> AccessAsync(Account account, Func<string, CancellationToken, Task<Grant>> refresh, CancellationToken ct);
    Task InvalidateAsync(Account account, CancellationToken ct);
    Task RemoveAsync(Account account, CancellationToken ct);
}

internal sealed class CloudMail(DesktopOAuth oauth, ISessions sessions, ICloudReader google, ICloudReader microsoft) : IDisposable
{
    public static CloudMail Create(IVault vault) => new(new DesktopOAuth(), new CloudSessions(vault),
        new GoogleInbox(new Core.Gmail.GmailReader()), new MicrosoftInbox(new Core.Graph.GraphReader()));

    internal static TimeSpan RetryAfter(Exception? error) => (error switch
    {
        Core.Gmail.GmailReadException gmail => gmail.RetryAfter,
        Core.Graph.GraphReadException graph => graph.RetryAfter,
        OAuthException oauth => oauth.RetryAfter,
        _ => null
    }) ?? TimeSpan.Zero;

    private ICloudReader Reader(Service provider) => provider switch
    {
        Service.Google => google, Service.Microsoft => microsoft, _ => throw new InvalidDataException()
    };

    public static DesktopClient Registration(string directory, Service provider, Account? current)
    {
        try
        {
            var client = DesktopClient.Load(directory, provider);
            if (client != null && (current == null || current.Provider == provider && current.ClientId == client.Id)) return client;
        }
        catch (Exception) { /* Never propagate a path or a registration value to the UI. */ }
        throw new OAuthException(OAuthError.Configuration);
    }

    public async Task<(Account Account, MailPage Page)> LinkAsync(Accounts profile, NetworkBudget budget, Service provider,
        Account? current, CancellationToken ct)
    {
        var client = Registration(profile.ProfileDirectory, provider, current);
        var grant = await oauth.AuthorizeAsync(client, ct);
        var reader = Reader(provider);
        var provisional = current ?? Account.Cloud("pending@example.invalid", client);
        var (account, page) = await budget.RunAsync(provisional, async () =>
        {
            var address = await reader.AddressAsync(grant.Access, ct);
            var identified = Account.Cloud(address, client) with { Id = provisional.Id };
            if (current != null && !current.SameEndpoint(identified)) throw new OAuthException(OAuthError.WrongAccount);
            if (current == null && profile.Items.Any(identified.SameEndpoint)) throw new OAuthException(OAuthError.Duplicate);
            var a = current ?? identified;
            Core.Gmail.GmailSnapshot? snapshot = null;
            MailPage page;
            if (reader is GoogleInbox gmail) (page, snapshot) = await gmail.InitialAsync(a, grant.Access, ct);
            else page = await reader.InboxAsync(a, grant.Access, null, ct);
            ct.ThrowIfCancellationRequested();
            await profile.LinkCloudAsync(a, current != null, () => sessions.LinkAsync(a, grant, ct));
            if (snapshot != null) ((GoogleInbox)reader).Linked(a, snapshot);
            return (a, page);
        }, ct);
        return (account, page);
    }

    private sealed class Requests(ISessions sessions, DesktopOAuth oauth, Account account, DesktopClient client, NetworkBudget budget)
        : Core.Gmail.IGmailRequests
    {
        // Bound to one page or message, with at most one refresh after a 401.
        private bool retried;

        public Task<T> RunAsync<T>(Func<string, Task<T>> request, CancellationToken ct) =>
            budget.RunAsync(account, () => AuthorizedAsync(request, ct), ct);

        private async Task<T> AuthorizedAsync<T>(Func<string, Task<T>> request, CancellationToken ct)
        {
            while (true)
            {
                var token = await sessions.AccessAsync(account, (refresh, stop) => oauth.RefreshAsync(client, refresh, stop), ct);
                try { return await request(token); }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    await sessions.InvalidateAsync(account, ct);
                    if (RetryAfter(ex) > TimeSpan.Zero) throw;
                    if (retried) throw new OAuthException(OAuthError.Relink);
                    retried = true;
                }
            }
        }
    }

    public async Task<MailPage> InboxAsync(string directory, NetworkBudget budget, Account account, string? cursor, CancellationToken ct)
    {
        var provider = account.Provider ?? throw new InvalidOperationException();
        var requests = new Requests(sessions, oauth, account, Registration(directory, provider, account), budget);
        var reader = Reader(provider);
        if (reader is GoogleInbox gmail) return await gmail.ReadPageAsync(account, requests, cursor, ct);
        return await requests.RunAsync(token => reader.InboxAsync(account, token, cursor, ct), ct);
    }

    public async Task<MessageView> ViewAsync(string directory, NetworkBudget budget, Letter letter, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(letter.RemoteId)) throw new InvalidDataException();
        var provider = letter.Account.Provider ?? throw new InvalidOperationException();
        var requests = new Requests(sessions, oauth, letter.Account, Registration(directory, provider, letter.Account), budget);
        var result = await requests.RunAsync(access => Reader(provider).BodyAsync(access, letter.RemoteId, ct), ct);
        var text = SafeContent.Preview(result.Text, result.Html);
        var empty = string.IsNullOrWhiteSpace(text);
        var reason = result.PreviewReason ?? (empty ? "El mensaje no contiene texto visible." : null);
        return new(empty ? "Sin texto disponible." : text, [], reason == null, reason);
    }

    public Task RemoveAsync(Account account, CancellationToken ct)
    {
        if (google is GoogleInbox gmail) gmail.Forget(account.Id);
        return sessions.RemoveAsync(account, ct);
    }
    public void Dispose() { google.Dispose(); microsoft.Dispose(); oauth.Dispose(); }
}
