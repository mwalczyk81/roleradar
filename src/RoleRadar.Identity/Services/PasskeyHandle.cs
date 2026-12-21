using Microsoft.AspNetCore.DataProtection;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (research R15). The passkey list never renders a credential id. Each row carries this opaque handle, which the rename
/// and remove forms post back and only the server can turn into the credential id. Data Protection, purpose
/// <see cref="Purpose"/>, bound to the user, valid <see cref="Lifetime"/> (one page view).
/// </summary>
public sealed class PasskeyHandle
{
    public const string Purpose = "RoleRadar.Passkeys.Handle";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private readonly ExpiringProtector _protector;

    public PasskeyHandle(IDataProtectionProvider provider, TimeProvider clock) =>
        _protector = new ExpiringProtector(provider, Purpose, clock, Lifetime);

    public string Protect(Guid userId, byte[] credentialId)
    {
        ArgumentNullException.ThrowIfNull(credentialId);
        return _protector.Protect(userId, credentialId);
    }

    /// <summary>False, with an empty id, for a wrong, expired, foreign or tampered handle.</summary>
    public bool TryUnprotect(Guid userId, string? handle, out byte[] credentialId) =>
        _protector.TryUnprotect(userId, handle, out credentialId);
}
