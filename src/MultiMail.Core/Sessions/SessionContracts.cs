namespace MultiMail.Core.Sessions;

/// <summary>An exact (case-sensitive) binding; the address and client ID are not display text.</summary>
public sealed record SessionKey(Guid AccountId, string Provider, string ClientId, string Address)
{
    public override string ToString() => "SessionKey [redacted]";
}

public sealed record SessionTokens(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt)
{
    public override string ToString() => "SessionTokens [redacted]";
}

/// <summary>Accessed only under the account gate. Reads must distinguish proven absence
/// (KeyNotFoundException) from operational errors. Never map an ambiguous Secret Service
/// lookup failure to absence. Writes replace the whole value, not a partial record.</summary>
public interface ITokenVault
{
    Task StoreAsync(Guid id, string secret, CancellationToken ct);
    Task<string> ReadAsync(Guid id, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
}

/// <summary>The refresh adapter throws this ONLY for a verified OAuth invalid_grant.
/// It must not pass response text, tokens or nested errors.</summary>
public sealed class InvalidGrantException() : Exception("El permiso de renovación ya no es válido.")
{
    public override string ToString() => Message;
}

public enum SessionError
{
    InvalidInput, InvalidBinding, RelinkRequired, RefreshUnavailable, VaultUnavailable
}

public sealed class SessionException : Exception
{
    public SessionError Error { get; }

    internal SessionException(SessionError error) : base(error switch
    {
        SessionError.InvalidInput => "Los datos de la sesión no son válidos.",
        SessionError.InvalidBinding => "La credencial no corresponde a esta cuenta.",
        SessionError.RelinkRequired => "Volvé a vincular la cuenta.",
        SessionError.RefreshUnavailable => "No se pudo renovar el acceso.",
        _ => "No se pudo acceder al almacén de credenciales."
    }) => Error = error;

    public override string ToString() => Message;
}
