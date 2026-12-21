using Microsoft.AspNetCore.Identity;

namespace RoleRadar.Identity.Configuration;

/// <summary>
/// Feature 016 (FR-014, FR-030): the one definition of what a new owner password must satisfy, used by the host (the account area's
/// password page) and by <c>identity recover-owner</c>. Identity's default composition rules plus the 8 characters create-owner asks for.
/// The platform's password validators do the checking.
/// </summary>
public static class OwnerPasswordRules
{
    public static void Configure(PasswordOptions password)
    {
        ArgumentNullException.ThrowIfNull(password);
        password.RequiredLength = 8;
    }
}
