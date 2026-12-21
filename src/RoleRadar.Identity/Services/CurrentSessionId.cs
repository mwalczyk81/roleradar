using Duende.IdentityServer.Services;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (research R8, FR-022). The id of the sign-in session the current request belongs to: the value Duende stamps on the
/// grants (refresh tokens) that session creates, read from <see cref="IUserSession"/>. <see cref="OwnerGrantRevocation"/> keeps the
/// grants of this session and revokes the owner's other ones, so a credential change never ends the owner's own session. Null means
/// "unknown" (no signed-in cookie, or no session id), and the caller then revokes every grant of the owner: it fails closed toward
/// ending sessions, never toward leaving a stale one. <c>SessionIdGateContractTests</c> measures that this value is the one the grants
/// and the id token's <c>sid</c> carry.
/// </summary>
public sealed class CurrentSessionId(IUserSession userSession)
{
    public async Task<string?> GetAsync(CancellationToken cancellationToken = default)
    {
        var sessionId = await userSession.GetSessionIdAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
    }
}
