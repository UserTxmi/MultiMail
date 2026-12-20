using System.Text.Json;

namespace MultiMail.OAuth;

internal enum Service { Google, Microsoft }

// Registration data is local to this installation. Providers and endpoints are fixed in code.
internal sealed class DesktopClient
{
    private const string MicrosoftAuthority = "https://login.microsoftonline.com/consumers/oauth2/v2.0/";
    public Service Service { get; }
    public string Id { get; }
    public string? GoogleSecret { get; }
    public bool Google => Service == Service.Google;
    public string Authorize => Google ? "https://accounts.google.com/o/oauth2/v2/auth" : MicrosoftAuthority + "authorize";
    public string Token => Google ? "https://oauth2.googleapis.com/token" : MicrosoftAuthority + "token";
    public string Scopes => Google ? "https://www.googleapis.com/auth/gmail.readonly" :
        "offline_access https://graph.microsoft.com/Mail.Read https://graph.microsoft.com/User.Read";

    internal DesktopClient(Service service, string id, string? googleSecret = null)
    {
        if (!Enum.IsDefined(service) || string.IsNullOrEmpty(id) || id.Length > 256) throw new InvalidDataException();
        Service = service;
        if (Google)
        {
            const string suffix = ".apps.googleusercontent.com";
            if (!id.EndsWith(suffix, StringComparison.Ordinal) || id.Length == suffix.Length ||
                !id[..^suffix.Length].All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
                googleSecret != null && (googleSecret.Length is 0 or > 512 || googleSecret.Any(char.IsControl)))
                throw new InvalidDataException();
        }
        else if (!Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty || googleSecret != null)
            throw new InvalidDataException();
        Id = id;
        GoogleSecret = googleSecret;
    }

    public static DesktopClient? Load(string directory, Service service)
    {
        if (!OperatingSystem.IsLinux()) return null;
        var file = new FileInfo(Path.Combine(directory, "oauth.local.json"));
        if (!file.Exists) return null;
        if (file.LinkTarget != null || file.Length > 16 * 1024 ||
            (file.UnixFileMode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0) throw new InvalidDataException();
        using var input = file.OpenRead();
        using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        if (!json.RootElement.TryGetProperty(service == Service.Google ? "google" : "microsoft", out var entry)) return null;
        if (!entry.TryGetProperty("client_id", out var id)) throw new InvalidDataException();
        return new(service, id.GetString() ?? "", entry.TryGetProperty("client_secret", out var secret) ? secret.GetString() : null);
    }
}
