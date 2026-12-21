using Microsoft.AspNetCore.Identity;
using RoleRadar.Identity.Data;

namespace RoleRadar.Identity.Services;

public enum PasskeyAddOutcome
{
    Added,
    LimitReached,
    InvalidName,
    DeviceRefused,
}

public enum PasskeyChangeOutcome
{
    Done,
    NotFound,
    InvalidName,
    LastMethod,
}

/// <summary>One row of the passkey list. The credential id stays on the server: the page shows a handle, never this value.</summary>
public sealed record PasskeyListing(byte[] CredentialId, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsed);

/// <summary>
/// Feature 016 (research R12, FR-019, FR-023, FR-025). Adds, renames and removes passkeys through the platform's user manager. Each
/// write runs inside one transaction that counts and checks the rules from <see cref="PasskeyPolicy"/> before it writes, so the cap of
/// 10 and the last-working-method guard hold when two requests arrive together.
/// </summary>
public sealed class PasskeyService(IdentityAppDbContext db, UserManager<IdentityUser<Guid>> users, PasskeyLastUsedStore lastUsed)
{
    public async Task<PasskeyAddOutcome> AddAsync(IdentityUser<Guid> user, UserPasskeyInfo passkey, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(passkey);
        if (!PasskeyPolicy.TryNormalizeName(name, out var normalized))
        {
            return PasskeyAddOutcome.InvalidName;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var existing = await users.GetPasskeysAsync(user);
        if (existing.Any(item => item.CredentialId.AsSpan().SequenceEqual(passkey.CredentialId)))
        {
            return PasskeyAddOutcome.DeviceRefused;
        }

        if (!PasskeyPolicy.CanAdd(existing.Count))
        {
            return PasskeyAddOutcome.LimitReached;
        }

        passkey.Name = normalized;
        Require(await users.AddOrUpdatePasskeyAsync(user, passkey), "add a passkey");
        await transaction.CommitAsync(cancellationToken);
        return PasskeyAddOutcome.Added;
    }

    public async Task<PasskeyChangeOutcome> RenameAsync(IdentityUser<Guid> user, byte[] credentialId, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(credentialId);
        if (!PasskeyPolicy.TryNormalizeName(name, out var normalized))
        {
            return PasskeyChangeOutcome.InvalidName;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var passkey = await users.GetPasskeyAsync(user, credentialId);
        if (passkey is null)
        {
            return PasskeyChangeOutcome.NotFound;
        }

        passkey.Name = normalized;
        Require(await users.AddOrUpdatePasskeyAsync(user, passkey), "rename a passkey");
        await transaction.CommitAsync(cancellationToken);
        return PasskeyChangeOutcome.Done;
    }

    public async Task<PasskeyChangeOutcome> RemoveAsync(IdentityUser<Guid> user, byte[] credentialId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(credentialId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var existing = await users.GetPasskeysAsync(user);
        if (!existing.Any(item => item.CredentialId.AsSpan().SequenceEqual(credentialId)))
        {
            return PasskeyChangeOutcome.NotFound;
        }

        var authenticatorEnrolled = await users.GetAuthenticatorKeyAsync(user) is not null;
        if (!PasskeyPolicy.CanRemove(existing.Count, authenticatorEnrolled))
        {
            return PasskeyChangeOutcome.LastMethod;
        }

        Require(await users.RemovePasskeyAsync(user, credentialId), "remove a passkey");
        await lastUsed.RemoveAsync(user, credentialId);
        await transaction.CommitAsync(cancellationToken);
        return PasskeyChangeOutcome.Done;
    }

    public async Task<IReadOnlyList<PasskeyListing>> ListAsync(IdentityUser<Guid> user)
    {
        ArgumentNullException.ThrowIfNull(user);

        var listings = new List<PasskeyListing>();
        foreach (var passkey in (await users.GetPasskeysAsync(user)).OrderBy(item => item.CreatedAt))
        {
            listings.Add(new PasskeyListing(passkey.CredentialId, passkey.Name ?? string.Empty, passkey.CreatedAt, await lastUsed.GetAsync(user, passkey.CredentialId)));
        }

        return listings;
    }

    private static void Require(IdentityResult result, string action)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"The platform could not {action}.");
        }
    }
}
