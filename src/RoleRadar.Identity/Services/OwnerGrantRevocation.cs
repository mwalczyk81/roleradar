using Microsoft.EntityFrameworkCore;
using RoleRadar.Identity.Data;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (research R7 and R8, FR-022). Revokes the owner's refresh tokens and other persisted grants after a credential change.
/// The owner's own change must not end the owner's own session, so in the account and web flows the grants of the CURRENT session are
/// kept: a grant is deleted when its session id is null or differs from <c>exceptSessionId</c>. When no session is current (the
/// recovery command) or the current session id cannot be read, <c>exceptSessionId</c> is null or blank and every grant of the owner is
/// deleted, failing closed toward ending sessions. The delete goes straight to Duende's operational table, because the CLI has no
/// Duende services and the recovery delete must share one database transaction with everything else; it joins the caller's
/// transaction when one is open. The table is Duende's documented operational-store entity, and a contract test drives the real token
/// endpoint after a change, so the behaviour and not the table layout is what is pinned.
/// </summary>
public sealed class OwnerGrantRevocation(IdentityAppDbContext db)
{
    /// <returns>How many grants were deleted.</returns>
    public async Task<int> RevokeAsync(Guid ownerId, string? exceptSessionId, CancellationToken cancellationToken = default)
    {
        var subject = ownerId.ToString("D");
        var grants = db.PersistedGrants.Where(grant => grant.SubjectId == subject);

        if (!string.IsNullOrWhiteSpace(exceptSessionId))
        {
            grants = grants.Where(grant => grant.SessionId == null || grant.SessionId != exceptSessionId);
        }

        return await grants.ExecuteDeleteAsync(cancellationToken);
    }
}
