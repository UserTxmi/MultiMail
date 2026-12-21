using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MultiMail.OAuth;

internal sealed class Grant(string access, string? refresh, DateTimeOffset expiresAt)
{
    public string Access { get; } = access;
    public string? Refresh { get; } = refresh;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
}

internal enum OAuthError { Denied, Relink, Configuration, Unavailable, InvalidResponse, WrongAccount, Duplicate }
internal sealed class OAuthException(OAuthError reason, bool invalidGrant = false, TimeSpan? retryAfter = null) : Exception("OAuth: " + reason)
{
    public OAuthError Reason { get; } = reason;
    public bool InvalidGrant { get; } = invalidGrant;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal sealed class DesktopOAuth : IDisposable
{
    private readonly HttpClient http;
    private readonly Action<Uri> open;

    public DesktopOAuth() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }, uri =>
    {
        using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }) { }

    internal DesktopOAuth(HttpMessageHandler handler, Action<Uri> open)
    {
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 65536 };
        this.open = open;
    }

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async Task<Grant> AuthorizeAsync(DesktopClient client, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var verifier = Encode(RandomNumberGenerator.GetBytes(32));
        var state = Encode(RandomNumberGenerator.GetBytes(32));
        string code, redirect;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start(8);
            var host = (client.Google ? "127.0.0.1:" : "localhost:") + ((IPEndPoint)listener.LocalEndpoint).Port;
            redirect = $"http://{host}/";
            var query = new Dictionary<string,string>
            {
                ["client_id"] = client.Id, ["response_type"] = "code", ["redirect_uri"] = redirect,
                ["scope"] = client.Scopes, ["state"] = state, ["code_challenge_method"] = "S256",
                ["code_challenge"] = Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
                ["prompt"] = client.Google ? "select_account consent" : "select_account"
            };
            if (client.Google) query.Add("access_type", "offline");
            else query.Add("response_mode", "query");
            var address = client.Authorize + "?" + string.Join('&', query.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
            try { open(new Uri(address)); }
            catch (Exception) { throw new OAuthException(OAuthError.Unavailable); }
            code = await ReceiveAsync(listener, host, state, timeout.Token);
        }
        return await RequestAsync(client, new() { ["grant_type"] = "authorization_code", ["code"] = code,
            ["code_verifier"] = verifier, ["redirect_uri"] = redirect }, true, ct);
    }

    public Task<Grant> RefreshAsync(DesktopClient client, string refresh, CancellationToken ct)
    {
        if (!Valid(refresh)) throw new OAuthException(OAuthError.Relink);
        return RequestAsync(client, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh }, false, ct);
    }

    private static bool Valid(string? value) => value is { Length: > 0 and <= 16384 } && value.All(c => c is >= '!' and <= '~');

    private async Task<Grant> RequestAsync(DesktopClient client, Dictionary<string,string> fields, bool initial, CancellationToken ct)
    {
        fields.Add("client_id", client.Id);
        if (client.GoogleSecret != null) fields.Add("client_secret", client.GoogleSecret);
        if (!initial && !client.Google) fields.Add("scope", client.Scopes);
        try
        {
            using var form = new FormUrlEncodedContent(fields);
            using var response = await http.PostAsync(client.Token, form, ct);
            if ((int)response.StatusCode is >= 500 or 429)
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
                throw new OAuthException(OAuthError.Unavailable, retryAfter: delay > TimeSpan.Zero ? delay : null);
            }
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct),
                new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var root = json.RootElement;
            string? Get(string key) => root.TryGetProperty(key, out var item) ? item.GetString() : null;
            if (response.StatusCode != HttpStatusCode.OK || root.TryGetProperty("error", out _))
                throw new OAuthException(Get("error") switch
                {
                    "invalid_grant" or "interaction_required" or "login_required" => OAuthError.Relink,
                    "unauthorized_client" or "invalid_client" or "invalid_scope" => OAuthError.Configuration,
                    "access_denied" => OAuthError.Denied, _ => OAuthError.Unavailable
                }, response.StatusCode == HttpStatusCode.BadRequest && Get("error") == "invalid_grant");
            var access = Get("access_token");
            var refresh = Get("refresh_token");
            if (!Valid(access) || !string.Equals(Get("token_type"), "Bearer", StringComparison.OrdinalIgnoreCase) ||
                !root.TryGetProperty("expires_in", out var expiry) || !expiry.TryGetInt32(out var seconds) || seconds is <= 60 or > 86400 ||
                refresh != null && !Valid(refresh)) throw new OAuthException(OAuthError.InvalidResponse);
            if (initial && refresh == null) throw new OAuthException(OAuthError.Relink);
            if (Get("scope") is string scope)
            {
                var granted = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (client.Scopes.Split(' ').Where(s => s != "offline_access").Any(s =>
                    !granted.Contains(s, StringComparer.OrdinalIgnoreCase) &&
                    (client.Google || !granted.Contains(s.Split('/')[^1], StringComparer.OrdinalIgnoreCase))))
                    throw new OAuthException(OAuthError.Denied);
            }
            return new Grant(access!, refresh, DateTimeOffset.UtcNow.AddSeconds(seconds));
        }
        catch (OAuthException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { throw new OAuthException(OAuthError.InvalidResponse); }
        catch (Exception) { throw new OAuthException(OAuthError.Unavailable); }
    }

    private static async Task<string> ReceiveAsync(TcpListener listener, string host, string state, CancellationToken ct)
    {
        // Ignore unrelated browser requests. Only a matching callback can finish the current attempt.
        var bytes = new byte[32768];
        while (true)
        {
            using var socket = await listener.AcceptTcpClientAsync(ct);
            using var stream = socket.GetStream();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            string? code = null;
            try
            {
                int length = 0;
                while (length < bytes.Length)
                {
                    int n = await stream.ReadAsync(bytes.AsMemory(length), deadline.Token);
                    if (n == 0) break;
                    length += n;
                    if (bytes.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0) continue;
                    code = Parse(Encoding.ASCII.GetString(bytes, 0, length), host, state);
                    break;
                }
                var status = code == null ? "400 Bad Request" : "200 OK";
                var text = code == null ? "Solicitud no válida." : "Volvé a Bundle Mail para ver el resultado. Podés cerrar esta pestaña.";
                var reply = $"HTTP/1.1 {status}\r\nConnection: close\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
                    $"Content-Type: text/plain; charset=utf-8\r\nContent-Security-Policy: default-src 'none'\r\n\r\n{text}";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(reply), deadline.Token);
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            ct.ThrowIfCancellationRequested();
            if (code == "") throw new OAuthException(OAuthError.Denied);
            if (code != null) return code;
        }
    }

    private static string? Parse(string request, string host, string state)
    {
        var lines = request.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first is not ["GET", var path, "HTTP/1.1"] || !path.StartsWith("/?", StringComparison.Ordinal) || path.Contains('#')) return null;
        var hosts = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hosts.Length != 1 || !hosts[0][5..].Trim().Equals(host, StringComparison.OrdinalIgnoreCase)) return null;
        var fields = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var part in path[2..].Split('&'))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2 || !fields.TryAdd(WebUtility.UrlDecode(pair[0]), WebUtility.UrlDecode(pair[1]))) return null;
        }
        if (fields.GetValueOrDefault("state") != state) return null;
        if (fields.ContainsKey("error")) return fields.ContainsKey("code") ? null : "";
        var code = fields.GetValueOrDefault("code");
        return Valid(code) ? code : null;
    }

    public void Dispose() => http.Dispose();
}
