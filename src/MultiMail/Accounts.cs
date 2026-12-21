using System.Text.Json;
using System.Text.Json.Serialization;
using MultiMail.Core.Accounts;
using MultiMail.Core.Sessions;
using MultiMail.OAuth;

namespace MultiMail;

internal sealed record Account(Guid Id, string User, string Host, int Port, bool Removing = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientId = null)
{
    public static Account Create(string user, string host, int port)
    {
        user = user.Trim();
        host = host.Trim().ToLowerInvariant();
        if (user.Length is 0 or > 320 || user.Any(char.IsControl) || port is < 1 or > 65535 ||
            host.Length is 0 or > 253 || Uri.CheckHostName(host) == UriHostNameType.Unknown ||
            host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':')))
            throw new ArgumentException("Revisá el usuario, el servidor y el puerto IMAP.");
        return new(Guid.NewGuid(), user, host, port);
    }

    // Port zero prevents older IMAP-only builds from treating an OAuth profile as a mail server.
    public static Account Cloud(string address, DesktopClient client)
    {
        if (address.Length is 0 or > 320 || address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            !System.Net.Mail.MailAddress.TryCreate(address, out var parsed) || parsed.Address != address)
            throw new InvalidDataException();
        return new(Guid.NewGuid(), address, client.Google ? "gmail.googleapis.com" : "graph.microsoft.com", 0, ClientId: client.Id);
    }

    [JsonIgnore] public Service? Provider => ClientId == null ? null : Host switch
    {
        "gmail.googleapis.com" => Service.Google, "graph.microsoft.com" => Service.Microsoft,
        _ => throw new InvalidDataException()
    };

    [JsonIgnore] public string Endpoint => Provider switch
    {
        Service.Google => "Gmail", Service.Microsoft => "Outlook / Hotmail", _ => $"{Host}:{Port}"
    };
    [JsonIgnore] public string Display => $"{User} · {Endpoint}";
    public bool SameEndpoint(Account other) => Host == other.Host && Port == other.Port &&
        User.Equals(other.User, Provider == null ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    public void Validate()
    {
        var expected = Provider is { } provider ? Cloud(User, new DesktopClient(provider, ClientId!)) : Create(User, Host, Port);
        if (Id == Guid.Empty || !SameEndpoint(expected)) throw new InvalidDataException();
    }
}

[JsonSerializable(typeof(Account[]))]
internal partial class ProfileJson : JsonSerializerContext;

internal interface IVault : ITokenVault;

internal sealed class LinuxVault : IVault
{
    private readonly SecretToolVault service = new();
    public Task StoreAsync(Guid id, string secret, CancellationToken ct) => service.StoreAsync(id, secret, ct);
    public async Task<string> ReadAsync(Guid id, CancellationToken ct)
    {
        try { return await service.ReadAsync(id, ct); }
        catch (InvalidOperationException)
        {
            if (await MissingAsync(id, ct)) throw new KeyNotFoundException();
            throw new VaultException();
        }
    }

    // secret-tool lookup conflates absence with failure. Confirm that both unlocked and
    // locked object lists are empty before allowing creation of a new OAuth credential.
    private static async Task<bool> MissingAsync(Guid id, CancellationToken ct)
    {
        var info = new System.Diagnostics.ProcessStartInfo("/usr/bin/gdbus")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "call", "--session", "--timeout", "5", "--dest", "org.freedesktop.secrets",
                "--object-path", "/org/freedesktop/secrets", "--method", "org.freedesktop.Secret.Service.SearchItems",
                $"{{'application':'MultiMail','account':'{id:D}'}}" }
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var process = System.Diagnostics.Process.Start(info) ?? throw new VaultException();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            return process.ExitCode == 0 && (await output).Trim() == "(@ao [], @ao [])";
        }
        finally { if (!process.HasExited) process.Kill(); }
    }
    public Task DeleteAsync(Guid id, CancellationToken ct) => service.DeleteAsync(id, ct);
}

internal sealed class VaultException : Exception;

// The profile is owned by a single desktop instance. Only the UI mutates its registry.
internal sealed class Accounts : IDisposable
{
    private readonly string file;
    private readonly FileStream instance;
    private readonly IVault vault;
    public string ProfileDirectory { get; }
    public LocalMail Mail { get; }
    public CloudMail? Cloud { get; }
    public IReadOnlyList<Account> Items { get; private set; }

    public Accounts(string directory, IVault vault, CloudMail? cloud = null)
    {
        Cloud = cloud;
        this.vault = vault;
        ProfileDirectory = directory;
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Directory.CreateDirectory(directory, owner | UnixFileMode.UserExecute);
        if (new DirectoryInfo(directory).LinkTarget != null) throw new IOException();
        File.SetUnixFileMode(directory, owner | UnixFileMode.UserExecute);
        file = Path.Combine(directory, "accounts.json");
        instance = new FileStream(Path.Combine(directory, "instance.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            var items = File.Exists(file)
                ? JsonSerializer.Deserialize(File.ReadAllBytes(file), ProfileJson.Default.AccountArray) ?? throw new InvalidDataException()
                : [];
            if (items.Length > 100 || items.Select(a => a.Id).Distinct().Count() != items.Length)
                throw new InvalidDataException();
            foreach (var a in items) a.Validate();
            Items = items;
            Mail = new LocalMail(directory, items);
        }
        catch { instance.Dispose(); throw; }
    }

    private void Save(Account[] accounts)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var scratch = file + ".new";
        File.Delete(scratch);
        using (var stream = new FileStream(scratch, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        }))
        {
            JsonSerializer.Serialize(stream, accounts, ProfileJson.Default.AccountArray);
            stream.Flush(true);
        }
        File.Move(scratch, file, true);
        Items = accounts;
    }

    // Bind each password to the original destination inside the keyring. Editing the
    // JSON file must never redirect credentials to another server or username.
    private static string Prefix(Account a) => $"v1\t{a.Host}\t{a.Port}\t{a.User}\t";

    public async Task<string> PasswordAsync(Account a, CancellationToken ct)
    {
        if (a.Provider != null) throw new VaultException();
        try
        {
            var value = await vault.ReadAsync(a.Id, ct);
            var prefix = Prefix(a);
            if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length == prefix.Length)
                throw new VaultException();
            return value[prefix.Length..];
        }
        catch (Exception) when (!ct.IsCancellationRequested) { throw new VaultException(); }
    }

    private async Task SavePasswordAsync(Account a, string password, CancellationToken ct)
    {
        if (a.Provider != null) throw new VaultException();
        if (password.Length is 0 or > 1024 || password.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException();
        try
        {
            await vault.StoreAsync(a.Id, Prefix(a) + password, ct);
            if (await PasswordAsync(a, ct) != password) throw new VaultException();
        }
        catch { throw new VaultException(); }
    }

    public Task ReplacePasswordAsync(Account a, string password, CancellationToken ct)
    {
        if (a.Removing || !Items.Contains(a)) throw new InvalidOperationException();
        return SavePasswordAsync(a, password, ct);
    }

    public Task AddAsync(Account a, string password, CancellationToken ct)
    {
        if (a.Provider != null || password.Length is 0 or > 1024 || password.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException();
        return RegisterAsync(a, () => SavePasswordAsync(a, password, ct));
    }

    private async Task RegisterAsync(Account a, Func<Task> store)
    {
        a.Validate();
        if (Items.Count >= 100 || Items.Any(x => x.Id == a.Id || x.SameEndpoint(a)) || a.Removing)
            throw new InvalidOperationException();
        // Journal an unfinished operation before touching the keyring.
        var previous = Items.ToArray();
        Save([..previous, a with { Removing = true }]);
        try
        {
            await store();
            Save([..previous, a]);
        }
        catch
        {
            try { await ForgetAsync(a, CancellationToken.None); Save(previous); }
            catch { /* Keep the pending record so cleanup can be retried. */ }
            throw new VaultException();
        }
    }

    internal Task LinkCloudAsync(Account a, bool replace, Func<Task> store)
    {
        if (Cloud == null || a.Provider == null || a.Removing) throw new InvalidOperationException();
        if (!replace) return RegisterAsync(a, store);
        if (!Items.Contains(a)) throw new InvalidOperationException();
        return store();
    }

    private Task ForgetAsync(Account a, CancellationToken ct) => a.Provider == null ? vault.DeleteAsync(a.Id, ct) :
        (Cloud ?? throw new VaultException()).RemoveAsync(a, ct);

    public async Task RemoveAsync(Account account, CancellationToken ct)
    {
        if (!Items.Contains(account)) throw new InvalidOperationException();
        Save(Items.Select(x => x == account ? x with { Removing = true } : x).ToArray());
        await Mail.RemoveAsync(account, ct);
        try { await ForgetAsync(account, ct); }
        catch { throw new VaultException(); }
        Save(Items.Where(x => x.Id != account.Id).ToArray());
    }

    public void Dispose() { Cloud?.Dispose(); Mail.Dispose(); instance.Dispose(); }
}
