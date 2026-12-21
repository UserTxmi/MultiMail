using System.Runtime.CompilerServices;

namespace MultiMail.Core.Sessions;

/// <summary>One live vault adapter per profile. Managers sharing that adapter also share
/// account gates, but never reuse one another's RAM access tokens. The adapter must
/// serialize external/profile changes; this is not a cross-process lock.</summary>
public sealed class TokenSessions
{
    private static readonly ConditionalWeakTable<ITokenVault, Gates> ByVault = new();
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);
    private readonly ITokenVault vault;
    private readonly TimeProvider clock;
    private readonly Gates gates;

    public TokenSessions(ITokenVault vault, TimeProvider? clock = null)
    {
        this.vault = vault ?? throw new ArgumentNullException(nameof(vault));
        this.clock = clock ?? TimeProvider.System;
        gates = ByVault.GetValue(vault, static _ => new Gates());
    }

    public Task LinkAsync(SessionKey key, SessionTokens tokens, CancellationToken ct) =>
        InAccountAsync(key, async slot =>
        {
            if (tokens is null || !VaultEnvelope.Text(tokens.AccessToken, limited: false))
                throw new SessionException(SessionError.InvalidInput);
            var encoded = VaultEnvelope.Write(key, tokens.RefreshToken, SessionError.InvalidInput);
            // A link may replace the same binding or a positively absent slot, never IMAP
            // or a generic failed lookup. Read verifies the whole envelope before mutation.
            await ReadAsync(key, slot, ct).ConfigureAwait(false);
            slot.Access.Clear();
            await StoreAsync(key.AccountId, encoded, ct).ConfigureAwait(false);
            Remember(slot, key, tokens);
            return true;
        }, ct);

    public Task<string> AccessAsync(SessionKey key,
        Func<string, CancellationToken, Task<SessionTokens>> refresh, CancellationToken ct) =>
        InAccountAsync(key, async slot =>
        {
            if (refresh is null) throw new SessionException(SessionError.InvalidInput);
            if (slot.Relink) throw new SessionException(SessionError.RelinkRequired);
            if (slot.Access.TryGetValue(this, out var access) && access.ExpiresAt - clock.GetUtcNow() > Margin)
                return access.Token;

            slot.Access.Remove(this);
            var previous = await ReadAsync(key, slot, ct).ConfigureAwait(false)
                ?? throw new SessionException(SessionError.RelinkRequired);
            SessionTokens next;
            try { next = await refresh(previous, ct).ConfigureAwait(false); }
            catch (InvalidGrantException)
            {
                // A verified rejection requires explicit relinking. Do not erase the vault
                // on exceptions; only RemoveAsync deletes it.
                slot.Access.Clear();
                slot.Relink = true;
                ct.ThrowIfCancellationRequested();
                throw new SessionException(SessionError.RelinkRequired);
            }
            catch (Exception)
            {
                ct.ThrowIfCancellationRequested();
                throw new SessionException(SessionError.RefreshUnavailable);
            }
            ct.ThrowIfCancellationRequested();
            if (next is null || !VaultEnvelope.Text(next.AccessToken, limited: false) || next.ExpiresAt <= clock.GetUtcNow())
                throw new SessionException(SessionError.RefreshUnavailable);
            if (next.RefreshToken is not null && !string.Equals(next.RefreshToken, previous, StringComparison.Ordinal))
            {
                var rotated = VaultEnvelope.Write(key, next.RefreshToken, SessionError.RefreshUnavailable);
                slot.Access.Clear(); // An uncertain store must never unlock a new access.
                await StoreAsync(key.AccountId, rotated, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            Remember(slot, key, next);
            return next.AccessToken;
        }, ct);

    /// <summary>On 401 discard only RAM access for the exact binding. No vault mutation or callback.</summary>
    public Task InvalidateAccessAsync(SessionKey key, CancellationToken ct) =>
        InAccountAsync(key, slot => { slot.Access.Clear(); return Task.FromResult(true); }, ct);

    public Task RemoveAsync(SessionKey key, CancellationToken ct) =>
        InAccountAsync(key, async slot =>
        {
            if (await ReadAsync(key, slot, ct).ConfigureAwait(false) is null) return true;
            slot.Access.Clear();
            try { await vault.DeleteAsync(key.AccountId, ct).ConfigureAwait(false); }
            catch (KeyNotFoundException) { /* Confirmed absent is already removed. */ }
            catch (Exception)
            {
                ct.ThrowIfCancellationRequested();
                throw new SessionException(SessionError.VaultUnavailable);
            }
            slot.Forget();
            return true;
        }, ct);

    private void Remember(Slot slot, SessionKey key, SessionTokens tokens)
    {
        slot.Binding = key;
        slot.Relink = false;
        slot.Access.Clear();
        slot.Access.Add(this, new AccessValue(tokens.AccessToken, tokens.ExpiresAt));
    }

    private async Task<string?> ReadAsync(SessionKey key, Slot slot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string value;
        try { value = await vault.ReadAsync(key.AccountId, ct).ConfigureAwait(false); }
        catch (KeyNotFoundException)
        {
            slot.Forget();
            ct.ThrowIfCancellationRequested();
            return null;
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new SessionException(SessionError.VaultUnavailable);
        }
        ct.ThrowIfCancellationRequested();
        try
        {
            var token = VaultEnvelope.Read(key, value);
            slot.Binding = key;
            return token;
        }
        catch (SessionException) { slot.Access.Clear(); throw; }
    }

    private async Task StoreAsync(Guid id, string value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { await vault.StoreAsync(id, value, ct).ConfigureAwait(false); }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new SessionException(SessionError.VaultUnavailable);
        }
    }

    private async Task<T> InAccountAsync<T>(SessionKey key, Func<Slot,Task<T>> operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        VaultEnvelope.CheckKey(key);
        var slot = gates.Rent(key.AccountId);
        try
        {
            await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (slot.Binding is not null && slot.Binding != key) throw new SessionException(SessionError.InvalidBinding);
                return await operation(slot).ConfigureAwait(false);
            }
            finally { slot.Gate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (SessionException) { throw; }
        catch (Exception) { throw new SessionException(SessionError.RefreshUnavailable); }
        finally { gates.Release(key.AccountId, slot); }
    }

    private sealed class AccessValue(string token, DateTimeOffset expiresAt)
    {
        internal string Token { get; } = token;
        internal DateTimeOffset ExpiresAt { get; } = expiresAt;
    }

    // Reference counts include all waiters. Never remove a gate underneath a waiter;
    // unlinked/missing IDs do not accumulate locks. No refresh token is held in a slot.
    private sealed class Gates
    {
        private readonly Dictionary<Guid, Slot> slots = new();

        internal Slot Rent(Guid id)
        {
            lock (slots)
            {
                if (!slots.TryGetValue(id, out var slot)) slots.Add(id, slot = new Slot());
                ++slot.Users;
                return slot;
            }
        }

        internal void Release(Guid id, Slot slot)
        {
            lock (slots)
                if (--slot.Users == 0 && slot.Binding is null) slots.Remove(id);
        }
    }

    private sealed class Slot
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly ConditionalWeakTable<TokenSessions, AccessValue> Access = new();
        internal SessionKey? Binding;
        internal bool Relink;
        internal int Users;

        internal void Forget() { Access.Clear(); Binding = null; Relink = false; }
    }
}
