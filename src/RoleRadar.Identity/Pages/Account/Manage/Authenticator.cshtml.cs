using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RoleRadar.Identity.Services;
using RoleRadar.Observability;

namespace RoleRadar.Identity.Pages.Account.Manage;

/// <summary>
/// Feature 016 (FR-015, FR-020, FR-022). Replace the authenticator. A GET shows a candidate key as text and carries it in a protected
/// field for ten minutes; the stored key is untouched until a code of the candidate is entered. A good code replaces the key
/// (<see cref="AuthenticatorKeyReplacement"/>) and ends the other sessions. The key, the link and the codes are never logged.
/// </summary>
[Authorize]
[RequireRecentSignIn(SecurityEventActions.ReenrolAuthenticator)]
public class AuthenticatorModel(
    UserManager<IdentityUser<Guid>> users,
    AuthenticatorEnrolment enrolment,
    AuthenticatorKeyReplacement replacement,
    CredentialChangeCoordinator coordinator,
    CurrentSessionId currentSession,
    ILogger<AuthenticatorModel> logger) : PageModel
{
    [BindProperty]
    public string? Candidate { get; set; }

    [BindProperty]
    public string? Code { get; set; }

    [TempData]
    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; private set; }

    public EnrolmentCandidate? Shown { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        Shown = enrolment.Begin(user.Id, user.UserName!);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (!enrolment.TryReadCandidate(user.Id, Candidate, out var key))
        {
            Shown = enrolment.Begin(user.Id, user.UserName!);
            return Refuse(user, SecurityEventReasons.InvalidCandidate, "That setup has expired. Add this new key to your authenticator app and enter its code.");
        }

        var code = Code?.Trim();
        if (!await enrolment.ConfirmAsync(key, code))
        {
            // The same candidate and the same protected field, so the ten minutes still run from when the key was first shown.
            Shown = new EnrolmentCandidate(key, AuthenticatorEnrolment.EnrolmentUri(key, user.UserName!), Candidate!);
            return Refuse(user, SecurityEventReasons.WrongCode, "That code did not match the new key. Your authenticator was not changed.");
        }

        var sessionId = await currentSession.GetAsync();
        await replacement.ReplaceAsync(user.Id, key, code!);
        await coordinator.CompleteAsync(user, CredentialChange.AuthenticatorReenrolled, sessionId);
        StatusMessage = "Authenticator replaced.";
        return RedirectToPage("/Account/Manage/Index");
    }

    private PageResult Refuse(IdentityUser<Guid> user, string reason, string message)
    {
        var subject = user.Id.ToString("D");
        SecurityEvents.CredentialChangeRefused(logger, subject, SecurityEventActions.ReenrolAuthenticator, reason);
        ErrorMessage = message;
        return Page();
    }
}
