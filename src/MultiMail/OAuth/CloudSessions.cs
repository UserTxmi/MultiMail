using MultiMail.Core.Sessions;

namespace MultiMail.OAuth;

internal sealed class CloudSessions(ITokenVault vault) : ISessions
{
    private readonly TokenSessions sessions = new(vault);

    private static SessionKey Key(Account account) => new(account.Id, account.Provider switch
    {
        Service.Google => "google", Service.Microsoft => "microsoft", _ => throw new InvalidOperationException()
    }, account.ClientId!, account.User);

    private static SessionTokens Tokens(Grant grant) => new(grant.Access, grant.Refresh, grant.ExpiresAt);

    private static Exception Failure(SessionException error) => error.Error switch
    {
        SessionError.RelinkRequired => new OAuthException(OAuthError.Relink),
        SessionError.RefreshUnavailable => new OAuthException(OAuthError.Unavailable),
        SessionError.InvalidInput => new OAuthException(OAuthError.InvalidResponse),
        _ => new VaultException()
    };

    public async Task LinkAsync(Account account, Grant grant, CancellationToken ct)
    {
        try { await sessions.LinkAsync(Key(account), Tokens(grant), ct); }
        catch (SessionException ex) { throw Failure(ex); }
    }

    public async Task<string> AccessAsync(Account account, Func<string, CancellationToken, Task<Grant>> refresh, CancellationToken ct)
    {
        OAuthException? failure = null;
        try
        {
            return await sessions.AccessAsync(Key(account), async (token, stop) =>
            {
                try { return Tokens(await refresh(token, stop)); }
                catch (OAuthException ex) when (ex.InvalidGrant) { throw new InvalidGrantException(); }
                catch (OAuthException ex) { failure = ex; throw; }
            }, ct);
        }
        catch (SessionException ex) when (ex.Error == SessionError.RefreshUnavailable && failure != null)
        { throw new OAuthException(failure.Reason, retryAfter: failure.RetryAfter); }
        catch (SessionException ex) { throw Failure(ex); }
    }

    public Task InvalidateAsync(Account account, CancellationToken ct) => sessions.InvalidateAccessAsync(Key(account), ct);
    public Task RemoveAsync(Account account, CancellationToken ct) => sessions.RemoveAsync(Key(account), ct);
}
