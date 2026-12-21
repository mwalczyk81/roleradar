using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RoleRadar.Identity.Configuration;
using RoleRadar.Identity.Data;
using RoleRadar.Observability;

namespace RoleRadar.Identity.Services;

/// <summary>A new authenticator key held in memory until the owner proves they have it, with its enrolment link.</summary>
public sealed record RecoveryCandidate(string Key, string EnrolmentUri);

/// <summary>
/// Feature 016 (contracts/cli-recover-owner.md, FR-029 to FR-031). The rules of recovering an owner who has lost every passkey and the
/// authenticator, without the terminal. Nothing is written until a code of the candidate key is given, and no lock is held before that.
/// Then ONE transaction: the new key with its replay memory (<see cref="AuthenticatorKeyReplacement"/>), no passkeys and none of their
/// rows (so the "Add a passkey" step is offered again), a new security stamp, no failed-attempt count or lockout, and every grant of the
/// owner deleted, because no session is current here. A new password, when one is given, is judged by the platform's validators with the
/// host's rules before anything is written and is stored in that same transaction; with none, the password is not touched.
/// </summary>
public sealed class OwnerRecoveryService(IdentityAppDbContext db, TimeProvider clock, ILogger<OwnerRecoveryService> logger)
{
    /// <summary>The account name in the enrolment link. Not the username, which this command never prints.</summary>
    private const string AccountLabel = "owner";

    /// <summary>The single owner's id, or null when no owner has been created.</summary>
    public async Task<Guid?> FindOwnerAsync(CancellationToken cancellationToken = default) =>
        await db.Users.AsNoTracking().OrderBy(user => user.Id).Select(user => (Guid?)user.Id).FirstOrDefaultAsync(cancellationToken);

    public Task<int> CountPasskeysAsync(Guid ownerId, CancellationToken cancellationToken = default) =>
        db.Set<IdentityUserPasskey<Guid>>().CountAsync(passkey => passkey.UserId == ownerId, cancellationToken);

    public RecoveryCandidate NewCandidate()
    {
        var key = AuthenticatorEnrolment.GenerateKey();
        return new RecoveryCandidate(key, AuthenticatorEnrolment.EnrolmentUri(key, AccountLabel));
    }

    /// <summary>False, with nothing written, when <paramref name="code"/> is not a code of <paramref name="candidateKey"/>.</summary>
    /// <summary>Why <paramref name="password"/> cannot be the owner's password, in the platform's words. Empty when it can. Writes nothing.</summary>
    public async Task<IReadOnlyList<string>> CheckPasswordAsync(Guid ownerId, string password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(password);
        var owner = await db.Users.AsNoTracking().SingleAsync(user => user.Id == ownerId, cancellationToken);
        await using var platform = PlatformIdentity();
        var users = platform.GetRequiredService<UserManager<IdentityUser<Guid>>>();

        var errors = new List<string>();
        foreach (var validator in users.PasswordValidators)
        {
            errors.AddRange((await validator.ValidateAsync(users, owner, password)).Errors.Select(error => error.Description));
        }

        return errors;
    }

    /// <summary>
    /// False, with nothing written, when <paramref name="code"/> is not a code of <paramref name="candidateKey"/> or
    /// <paramref name="newPassword"/> breaks the rules (ask <see cref="CheckPasswordAsync"/> first to say why).
    /// A null <paramref name="newPassword"/> keeps the current one.
    /// </summary>
    public async Task<bool> RecoverAsync(Guid ownerId, string candidateKey, string? code, string? newPassword = null, CancellationToken cancellationToken = default)
    {
        if (!await AuthenticatorEnrolment.IsCodeOfAsync(candidateKey, code)
            || (newPassword is not null && (await CheckPasswordAsync(ownerId, newPassword, cancellationToken)).Count > 0))
        {
            return false;
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await new AuthenticatorKeyReplacement(db, clock).ReplaceAsync(ownerId, candidateKey, code!, cancellationToken);

            await db.Set<IdentityUserPasskey<Guid>>().Where(passkey => passkey.UserId == ownerId).ExecuteDeleteAsync(cancellationToken);
            await db.UserTokens
                .Where(token => token.UserId == ownerId && token.LoginProvider == PasskeyLastUsedStore.LoginProvider)
                .ExecuteDeleteAsync(cancellationToken);

            var user = await db.Users.SingleAsync(u => u.Id == ownerId, cancellationToken);
            user.SecurityStamp = Guid.NewGuid().ToString("D");
            user.ConcurrencyStamp = Guid.NewGuid().ToString("D");
            user.AccessFailedCount = 0;
            user.LockoutEnd = null;
            if (newPassword is not null)
            {
                await using var platform = PlatformIdentity();
                user.PasswordHash = platform.GetRequiredService<IPasswordHasher<IdentityUser<Guid>>>().HashPassword(user, newPassword);
            }

            await db.SaveChangesAsync(cancellationToken);

            await new OwnerGrantRevocation(db).RevokeAsync(ownerId, exceptSessionId: null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        var subject = ownerId.ToString("D");
        SecurityEvents.OwnerAccessRecovered(logger, subject);
        return true;
    }

    /// <summary>
    /// The platform's user manager and password hasher with the host's password rules, for a caller with no Identity services of its own
    /// (the CLI), the way <see cref="OwnerProvisioningService.Create"/> does it.
    /// </summary>
    private ServiceProvider PlatformIdentity()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddIdentityCore<IdentityUser<Guid>>(options =>
            {
                IdentityStoreSetup.ConfigureIdentityOptions(options);
                OwnerPasswordRules.Configure(options.Password);
            })
            .AddEntityFrameworkStores<IdentityAppDbContext>();
        return services.BuildServiceProvider();
    }
}
