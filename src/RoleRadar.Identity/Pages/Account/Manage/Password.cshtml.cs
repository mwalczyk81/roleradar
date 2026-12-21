using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RoleRadar.Identity.Services;
using RoleRadar.Observability;

namespace RoleRadar.Identity.Pages.Account.Manage;

/// <summary>
/// Feature 016 (FR-014, FR-022). Change the password: the current one and the new one twice, checked by
/// <see cref="UserManager{TUser}.ChangePasswordAsync"/> against the host's password rules. Success ends the other sessions through
/// <see cref="CredentialChangeCoordinator"/>; anything else changes nothing, says what to fix and raises one refusal. No typed value is
/// ever written back to the page or logged.
/// </summary>
[Authorize]
[RequireRecentSignIn(SecurityEventActions.ChangePassword)]
public class PasswordModel(
    UserManager<IdentityUser<Guid>> users,
    CredentialChangeCoordinator coordinator,
    CurrentSessionId currentSession,
    ILogger<PasswordModel> logger) : PageModel
{
    private const string PasswordMismatch = "PasswordMismatch";

    [BindProperty]
    public string? CurrentPassword { get; set; }

    [BindProperty]
    public string? NewPassword { get; set; }

    [BindProperty]
    public string? ConfirmNewPassword { get; set; }

    [TempData]
    public string? StatusMessage { get; set; }

    public async Task<IActionResult> OnGetAsync() =>
        await users.GetUserAsync(User) is null ? Challenge() : Page();

    public async Task<IActionResult> OnPostAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (string.IsNullOrEmpty(CurrentPassword))
        {
            ModelState.AddModelError(nameof(CurrentPassword), "Enter your current password.");
        }

        if (string.IsNullOrEmpty(NewPassword))
        {
            ModelState.AddModelError(nameof(NewPassword), "Enter a new password.");
        }
        else if (!string.Equals(NewPassword, ConfirmNewPassword, StringComparison.Ordinal))
        {
            ModelState.AddModelError(nameof(ConfirmNewPassword), "The new passwords do not match.");
        }

        if (!ModelState.IsValid)
        {
            return Refuse(user, SecurityEventReasons.InvalidInput);
        }

        var sessionId = await currentSession.GetAsync();
        var result = await users.ChangePasswordAsync(user, CurrentPassword!, NewPassword!);
        if (!result.Succeeded)
        {
            var wrongCurrent = result.Errors.Any(error => error.Code == PasswordMismatch);
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(
                    error.Code == PasswordMismatch ? nameof(CurrentPassword) : nameof(NewPassword),
                    error.Code == PasswordMismatch ? "Your current password is not correct." : error.Description);
            }

            return Refuse(user, wrongCurrent ? SecurityEventReasons.WrongPassword : SecurityEventReasons.InvalidInput);
        }

        await coordinator.CompleteAsync(user, CredentialChange.PasswordChanged, sessionId);
        StatusMessage = "Password changed.";
        return RedirectToPage("/Account/Manage/Index");
    }

    private PageResult Refuse(IdentityUser<Guid> user, string reason)
    {
        var subject = user.Id.ToString("D");
        SecurityEvents.CredentialChangeRefused(logger, subject, SecurityEventActions.ChangePassword, reason);
        return Page();
    }
}
