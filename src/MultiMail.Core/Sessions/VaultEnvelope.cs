using System.Buffers;
using System.Text;
using System.Text.Json;

namespace MultiMail.Core.Sessions;

// IMAP uses "v1\t". This separate namespace has one positional schema with no
// optional fields: [guid-D, provider, clientId, address, refreshToken].
internal static class VaultEnvelope
{
    internal const int Limit = 8192;
    private const string Prefix = "oauth:v1\t";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool Text(string? value, bool limited = true)
    {
        if (string.IsNullOrEmpty(value) || (limited && value.Length > Limit) ||
            value.AsSpan().ContainsAny('\r', '\n', '\0')) return false;
        try { return Utf8.GetByteCount(value) <= (limited ? Limit : int.MaxValue); }
        catch (ArgumentException) { return false; }
    }

    internal static void CheckKey(SessionKey? key)
    {
        if (key is null || key.AccountId == Guid.Empty || key.Provider is not ("google" or "microsoft") ||
            !Text(key.ClientId) || !Text(key.Address))
            throw new SessionException(SessionError.InvalidInput);
    }

    internal static string Write(SessionKey key, string? refresh, SessionError error)
    {
        if (!Text(refresh)) throw new SessionException(error);
        var output = new ArrayBufferWriter<byte>();
        try
        {
            using var writer = new Utf8JsonWriter(output);
            writer.WriteStartArray();
            writer.WriteStringValue(key.AccountId);
            writer.WriteStringValue(key.Provider);
            writer.WriteStringValue(key.ClientId);
            writer.WriteStringValue(key.Address);
            writer.WriteStringValue(refresh);
            writer.WriteEndArray();
            writer.Flush();
            if (Prefix.Length + output.WrittenCount > Limit) throw new SessionException(error);
            return string.Concat(Prefix, Utf8.GetString(output.WrittenSpan));
        }
        finally { output.Clear(); } // Do not retain the temporary copy of the refresh token.
    }

    internal static string Read(SessionKey key, string? raw)
    {
        if (!Text(raw) || !raw!.StartsWith(Prefix, StringComparison.Ordinal))
            throw new SessionException(SessionError.InvalidBinding);
        try
        {
            using var doc = JsonDocument.Parse(raw.AsMemory(Prefix.Length), new JsonDocumentOptions { MaxDepth = 2 });
            var a = doc.RootElement;
            if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != 5 ||
                !a[0].ValueEquals(key.AccountId.ToString("D")) || !a[1].ValueEquals(key.Provider) ||
                !a[2].ValueEquals(key.ClientId) || !a[3].ValueEquals(key.Address) ||
                a[4].ValueKind != JsonValueKind.String) throw new SessionException(SessionError.InvalidBinding);
            var refresh = a[4].GetString();
            return Text(refresh) ? refresh! : throw new SessionException(SessionError.InvalidBinding);
        }
        catch (JsonException) { throw new SessionException(SessionError.InvalidBinding); }
        catch (InvalidOperationException) { throw new SessionException(SessionError.InvalidBinding); }
        catch (ArgumentException) { throw new SessionException(SessionError.InvalidBinding); }
    }
}
