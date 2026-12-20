using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiMail;

internal enum Section { Inbox, Unread, Accounts }

internal sealed record Appearance(string Alias, int Cover, bool Favorite)
{
    public const int CoverCount = 12;
    public static Appearance Default(Guid id) => new("", id.ToByteArray()[0] % CoverCount, false);
    public bool Valid() => Cover is >= 0 and < CoverCount && Alias is { Length: <= 48 } &&
        !Alias.Any(c => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069');
}

internal sealed record Preferences
{
    public Section View { get; init; }
    public Guid? Filter { get; init; }
    public Guid? Inspected { get; init; }
    public int TileWidth { get; init; } = 212;
    public bool OldestFirst { get; init; }
    public bool ByName { get; init; }
    public Dictionary<Guid, Appearance> Styles { get; init; } = new();

    public Appearance For(Account a) => Styles.TryGetValue(a.Id, out var style) ? style : Appearance.Default(a.Id);

    public Preferences ForAccounts(IReadOnlyList<Account> accounts)
    {
        var ids = accounts.Select(a => a.Id).ToHashSet();
        return this with
        {
            View = Enum.IsDefined(View) && ids.Count > 0 ? View : Section.Inbox,
            Filter = Filter is Guid f && ids.Contains(f) ? f : null,
            Inspected = Inspected is Guid i && ids.Contains(i) ? i : null,
            TileWidth = TileWidth is 158 or 212 or 300 ? TileWidth : 212,
            Styles = (Styles ?? []).Where(p => ids.Contains(p.Key) && p.Value?.Valid() == true).ToDictionary()
        };
    }

    public static Preferences Load(string directory, IReadOnlyList<Account> accounts)
    {
        var file = new FileInfo(Path.Combine(directory, "preferences.json"));
        try
        {
            if (!file.Exists || file.LinkTarget != null || file.Length > 128 * 1024) return new();
            using var stream = file.OpenRead();
            return JsonSerializer.Deserialize(stream, PreferencesJson.Default.Preferences)?.ForAccounts(accounts) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    // The UI owns the profile lock. Keep navigation and local labels separate from login data.
    public bool Save(string directory)
    {
        if (!OperatingSystem.IsLinux()) return false;
        var file = Path.Combine(directory, "preferences.json");
        var scratch = file + ".new";
        try
        {
            File.Delete(scratch);
            using (var stream = new FileStream(scratch, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                JsonSerializer.Serialize(stream, this, PreferencesJson.Default.Preferences);
                stream.Flush(true);
            }
            File.Move(scratch, file, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

[JsonSerializable(typeof(Preferences))]
internal partial class PreferencesJson : JsonSerializerContext;
