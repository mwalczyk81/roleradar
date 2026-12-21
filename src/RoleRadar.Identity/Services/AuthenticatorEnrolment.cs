using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;

namespace RoleRadar.Identity.Services;

/// <summary>A candidate authenticator key: shown to the owner as text, carried to the next request in a protected field.</summary>
/// <param name="Key">The Base32 key. Shown once, never logged.</param>
/// <param name="EnrolmentUri">The <c>otpauth://</c> link, as text. There is no QR image (create-owner prints none either).</param>
/// <param name="ProtectedField">The key, protected for the user, valid for <see cref="AuthenticatorEnrolment.CandidateLifetime"/>.</param>
public sealed record EnrolmentCandidate(string Key, string EnrolmentUri, string ProtectedField);

/// <summary>
/// Feature 016 (research R13, FR-015, FR-020). Re-enrolling the authenticator must show the new key and check its first code BEFORE
/// the stored key is replaced, or the old key would stop working before the owner has the new one. The platform provider checks a
/// code only against the STORED key, so the candidate is checked with the same provider over a throwaway in-memory store that holds
/// only the candidate. No TOTP maths lives here. This class touches no database, so the stored key is untouched by construction;
/// replacing it is a separate transaction that runs only after <see cref="ConfirmAsync"/> returns true.
/// </summary>
public sealed class AuthenticatorEnrolment
{
    public const string CandidatePurpose = "RoleRadar.Authenticator.Candidate";

    public static readonly TimeSpan CandidateLifetime = TimeSpan.FromMinutes(10);

    private const int CodeLength = 6;

    private readonly ExpiringProtector _protector;

    public AuthenticatorEnrolment(IDataProtectionProvider provider, TimeProvider clock) =>
        _protector = new ExpiringProtector(provider, CandidatePurpose, clock, CandidateLifetime);

    public EnrolmentCandidate Begin(Guid userId, string username)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        var key = GenerateKey();
        return new EnrolmentCandidate(key, EnrolmentUri(key, username), _protector.Protect(userId, Encoding.UTF8.GetBytes(key)));
    }

    /// <summary>A new key from the platform generator. Nothing is stored.</summary>
    public static string GenerateKey()
    {
        using var services = CreateThrowawayServices(candidateKey: null);
        return services.GetRequiredService<UserManager<IdentityUser<Guid>>>().GenerateNewAuthenticatorKey();
    }

    /// <summary>The <c>otpauth://</c> link for a key, in the form <c>create-owner</c> prints.</summary>
    public static string EnrolmentUri(string key, string accountLabel) => new OtpUri(OtpType.Totp, key, accountLabel, "RoleRadar").ToString();

    /// <summary>Whether <paramref name="code"/> is a valid code of <paramref name="candidateKey"/>, by the platform authenticator provider.</summary>
    public Task<bool> ConfirmAsync(string candidateKey, string? code) => IsCodeOfAsync(candidateKey, code);

    /// <summary>The same check for a caller with no Data Protection (the recovery command, which keeps the candidate in memory).</summary>
    public static async Task<bool> IsCodeOfAsync(string candidateKey, string? code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateKey);
        if (code is null || code.Length != CodeLength || !code.All(char.IsAsciiDigit))
        {
            return false;
        }

        using var services = CreateThrowawayServices(candidateKey);
        var users = services.GetRequiredService<UserManager<IdentityUser<Guid>>>();
        var throwaway = new IdentityUser<Guid> { Id = Guid.Empty, UserName = "candidate" };
        return await users.VerifyTwoFactorTokenAsync(throwaway, TokenOptions.DefaultAuthenticatorProvider, code);
    }

    /// <summary>The candidate key from the protected field, or false when it is missing, tampered, for another user or older than ten minutes.</summary>
    public bool TryReadCandidate(Guid userId, string? protectedField, out string candidateKey)
    {
        candidateKey = string.Empty;
        if (!_protector.TryUnprotect(userId, protectedField, out var bytes))
        {
            return false;
        }

        candidateKey = Encoding.UTF8.GetString(bytes);
        return candidateKey.Length > 0;
    }

    private static ServiceProvider CreateThrowawayServices(string? candidateKey)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IUserStore<IdentityUser<Guid>>>(new CandidateStore(candidateKey));
        services.AddIdentityCore<IdentityUser<Guid>>()
            .AddTokenProvider<AuthenticatorTokenProvider<IdentityUser<Guid>>>(TokenOptions.DefaultAuthenticatorProvider);
        return services.BuildServiceProvider();
    }

    /// <summary>An in-memory user store that knows one authenticator key and nothing else. It cannot create, change or find users.</summary>
    private sealed class CandidateStore(string? key) : IUserStore<IdentityUser<Guid>>, IUserAuthenticatorKeyStore<IdentityUser<Guid>>
    {
        public Task<string?> GetAuthenticatorKeyAsync(IdentityUser<Guid> user, CancellationToken cancellationToken) =>
            Task.FromResult(key);

        public Task SetAuthenticatorKeyAsync(IdentityUser<Guid> user, string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string> GetUserIdAsync(IdentityUser<Guid> user, CancellationToken cancellationToken) =>
            Task.FromResult(user.Id.ToString("D", CultureInfo.InvariantCulture));

        public Task<string?> GetUserNameAsync(IdentityUser<Guid> user, CancellationToken cancellationToken) =>
            Task.FromResult(user.UserName);

        public Task SetUserNameAsync(IdentityUser<Guid> user, string? userName, CancellationToken cancellationToken)
        {
            user.UserName = userName;
            return Task.CompletedTask;
        }

        public Task<string?> GetNormalizedUserNameAsync(IdentityUser<Guid> user, CancellationToken cancellationToken) =>
            Task.FromResult(user.NormalizedUserName);

        public Task SetNormalizedUserNameAsync(IdentityUser<Guid> user, string? normalizedName, CancellationToken cancellationToken)
        {
            user.NormalizedUserName = normalizedName;
            return Task.CompletedTask;
        }

        public Task<IdentityResult> CreateAsync(IdentityUser<Guid> user, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IdentityResult> UpdateAsync(IdentityUser<Guid> user, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IdentityResult> DeleteAsync(IdentityUser<Guid> user, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IdentityUser<Guid>?> FindByIdAsync(string userId, CancellationToken cancellationToken) =>
            Task.FromResult<IdentityUser<Guid>?>(null);

        public Task<IdentityUser<Guid>?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) =>
            Task.FromResult<IdentityUser<Guid>?>(null);

        public void Dispose()
        {
        }
    }
}
