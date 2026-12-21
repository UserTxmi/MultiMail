using MultiMail.Core.Gmail;
using MultiMail.Core.Graph;

namespace MultiMail.OAuth;

internal sealed class GoogleInbox(GmailReader reader) : ICloudReader
{
    public Task<string> AddressAsync(string access, CancellationToken ct) => reader.AddressAsync(access, ct);

    public async Task<MailPage> InboxAsync(Account account, string access, string? cursor, CancellationToken ct)
    {
        if (account.Provider != Service.Google) throw new InvalidOperationException();
        var page = await reader.InboxAsync(access, 50, cursor, ct);
        return new MailPage(1, page.Headers.Count, page.Headers.Select(h => new Letter(account, 1, 0,
            h.Date, h.Sender, h.Subject, h.Unread, RemoteId: h.Id)).ToArray(), page.NextCursor);
    }

    public async Task<(string Text, bool Html)> BodyAsync(string access, string id, CancellationToken ct)
    {
        var body = await reader.BodyAsync(access, id, ct);
        return (body.Text, body.IsHtml);
    }

    public void Dispose() => reader.Dispose();
}

internal sealed class MicrosoftInbox(GraphReader reader) : ICloudReader
{
    public Task<string> AddressAsync(string access, CancellationToken ct) => reader.AddressAsync(access, ct);

    public async Task<MailPage> InboxAsync(Account account, string access, string? cursor, CancellationToken ct)
    {
        if (account.Provider != Service.Microsoft) throw new InvalidOperationException();
        var page = await reader.InboxAsync(access, 50, cursor, ct);
        return new MailPage(1, page.Headers.Count, page.Headers.Select(h => new Letter(account, 1, 0,
            h.Date, h.Sender, h.Subject, h.Unread, RemoteId: h.Id)).ToArray(), page.NextCursor);
    }

    public async Task<(string Text, bool Html)> BodyAsync(string access, string id, CancellationToken ct)
    {
        var body = await reader.BodyAsync(access, id, ct);
        return (body.Text, body.IsHtml);
    }

    public void Dispose() => reader.Dispose();
}
