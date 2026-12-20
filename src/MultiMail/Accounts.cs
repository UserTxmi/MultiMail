using System.Text.Json;
using System.Text.Json.Serialization;
using MultiMail.Core.Accounts;

namespace MultiMail;

internal sealed record Account(Guid Id, string User, string Host, int Port, bool Removing = false)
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

    [JsonIgnore]
    public string Display => $"{User} · {Host}:{Port}";
    public bool SameEndpoint(Account other) => Host == other.Host && Port == other.Port && User == other.User;
}

[JsonSerializable(typeof(Account[]))]
internal partial class ProfileJson : JsonSerializerContext;

internal interface IVault
{
    Task StoreAsync(Guid id, string secret, CancellationToken ct);
    Task<string> ReadAsync(Guid id, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
}

internal sealed class LinuxVault : IVault
{
    private readonly SecretToolVault service = new();
    public Task StoreAsync(Guid id, string secret, CancellationToken ct) => service.StoreAsync(id, secret, ct);
    public Task<string> ReadAsync(Guid id, CancellationToken ct) => service.ReadAsync(id, ct);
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
    public IReadOnlyList<Account> Items { get; private set; }

    public Accounts(string directory, IVault vault)
    {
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
            foreach (var a in items)
                if (a.Id == Guid.Empty || !a.SameEndpoint(Account.Create(a.User, a.Host, a.Port)))
                    throw new InvalidDataException();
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

    public async Task AddAsync(Account a, string password, CancellationToken ct)
    {
        if (Items.Count >= 100 || Items.Any(x => x.Id == a.Id || x.SameEndpoint(a)) || a.Removing)
            throw new InvalidOperationException();
        if (password.Length is 0 or > 1024 || password.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException();
        // Journal an unfinished operation before touching the keyring.
        var previous = Items.ToArray();
        Save([..previous, a with { Removing = true }]);
        try
        {
            await SavePasswordAsync(a, password, ct);
            Save([..previous, a]);
        }
        catch
        {
            try { await vault.DeleteAsync(a.Id, CancellationToken.None); Save(previous); }
            catch { /* Keep the pending record so cleanup can be retried. */ }
            throw new VaultException();
        }
    }

    public async Task RemoveAsync(Account account, CancellationToken ct)
    {
        if (!Items.Contains(account)) throw new InvalidOperationException();
        Save(Items.Select(x => x == account ? x with { Removing = true } : x).ToArray());
        await Mail.RemoveAsync(account, ct);
        try { await vault.DeleteAsync(account.Id, ct); }
        catch { throw new VaultException(); }
        Save(Items.Where(x => x.Id != account.Id).ToArray());
    }

    public void Dispose() { Mail.Dispose(); instance.Dispose(); }
}
