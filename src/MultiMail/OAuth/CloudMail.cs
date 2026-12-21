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
            var page = await reader.InboxAsync(a, grant.Access, null, ct);
            ct.ThrowIfCancellationRequested();
            await profile.LinkCloudAsync(a, current != null, () => sessions.LinkAsync(a, grant, ct));
            return (a, page);
        }, ct);
        return (account, page);
    }

    private async Task<T> ReadAsync<T>(string directory, Account account, NetworkBudget budget,
        Func<ICloudReader, string, Task<T>> read, CancellationToken ct)
    {
        var provider = account.Provider ?? throw new InvalidOperationException();
        var client = Registration(directory, provider, account);
        return await budget.RunAsync(account, async () =>
        {
            for (int attempt = 0; ; attempt++)
            {
                var token = await sessions.AccessAsync(account, (refresh, stop) => oauth.RefreshAsync(client, refresh, stop), ct);
                try { return await read(Reader(provider), token); }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    await sessions.InvalidateAsync(account, ct);
                    if (attempt > 0) throw new OAuthException(OAuthError.Relink);
                }
            }
        }, ct);
    }

    public Task<MailPage> InboxAsync(string directory, NetworkBudget budget, Account account, string? cursor, CancellationToken ct) =>
        ReadAsync(directory, account, budget, (reader, token) => reader.InboxAsync(account, token, cursor, ct), ct);

    public async Task<MessageView> ViewAsync(string directory, NetworkBudget budget, Letter letter, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(letter.RemoteId)) throw new InvalidDataException();
        var result = await ReadAsync(directory, letter.Account, budget,
            (reader, access) => reader.BodyAsync(access, letter.RemoteId, ct), ct);
        var text = SafeContent.Preview(result.Text, result.Html);
        var empty = string.IsNullOrWhiteSpace(text);
        var reason = result.PreviewReason ?? (empty ? "El mensaje no contiene texto visible." : null);
        return new(empty ? "Sin texto disponible." : text, [], reason == null, reason);
    }

    public Task RemoveAsync(Account account, CancellationToken ct) => sessions.RemoveAsync(account, ct);
    public void Dispose() { google.Dispose(); microsoft.Dispose(); oauth.Dispose(); }
}
