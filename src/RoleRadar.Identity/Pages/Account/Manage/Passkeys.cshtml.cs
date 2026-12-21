using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RoleRadar.Identity.Services;
using RoleRadar.Observability;

namespace RoleRadar.Identity.Pages.Account.Manage;

/// <summary>One passkey as the page shows it: name, dates and an opaque handle. The credential id never leaves the server.</summary>
public sealed record PasskeyRow(string Name, string Added, string LastUsed, string Handle);

/// <summary>
/// Feature 016 (FR-009, FR-012, FR-016 to FR-019, FR-025). List, add, rename and remove passkeys. The page needs a recent sign-in. Every
/// write goes through <see cref="PasskeyService"/> (cap, names and the last-working-method guard in one transaction) and then
/// <see cref="CredentialChangeCoordinator"/> (other sessions end, this one continues). Every outcome redirects back to the list with one
/// message, and raises exactly one event.
/// </summary>
[Authorize]
[RequireRecentSignIn(SecurityEventActions.AddPasskey)]
public class PasskeysModel(
    UserManager<IdentityUser<Guid>> users,
    SignInManager<IdentityUser<Guid>> signIn,
    PasskeyService passkeys,
    PasskeyHandle handles,
    PasskeyRegistration registration,
    CredentialChangeCoordinator coordinator,
    CurrentSessionId currentSession,
    PasskeyEnvironment environment,
    ILogger<PasskeysModel> logger) : PageModel
{
    private const string CapMessage = "You have the most passkeys allowed. Remove one to add another.";

    [BindProperty]
    public string? Handle { get; set; }

    [BindProperty]
    public string? Name { get; set; }

    [BindProperty]
    public string? PasskeyCredentialJson { get; set; }

    [TempData]
    public string? StatusMessage { get; set; }

    [TempData]
    public string? ErrorMessage { get; set; }

    public IReadOnlyList<PasskeyRow> Rows { get; private set; } = [];

    public string? OptionsJson { get; private set; }

    public bool Unavailable { get; private set; }

    public bool AtLimit { get; private set; }

    public string CapExplanation => $"You have {PasskeyPolicy.MaxPasskeys} passkeys, the most passkeys allowed. Remove one to add another.";

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        var listing = await passkeys.ListAsync(user);
        Rows = [.. listing.Select(item => new PasskeyRow(
            item.Name,
            item.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            item.LastUsed is { } used ? used.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture) : "never",
            handles.Protect(user.Id, item.CredentialId)))];

        AtLimit = !PasskeyPolicy.CanAdd(listing.Count);
        Unavailable = !environment.IsAvailableForRequestHost(Request.Host.Value);
        if (!Unavailable && !AtLimit)
        {
            Name = registration.DefaultName();
            OptionsJson = await signIn.MakePasskeyCreationOptionsAsync(new PasskeyUserEntity
            {
                Id = user.Id.ToString("D"),
                Name = user.UserName ?? string.Empty,
                DisplayName = user.UserName ?? string.Empty,
            });
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAddAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        var outcome = await registration.AddAsync(user, Request.Host.Value, PasskeyCredentialJson, Name);
        if (outcome == PasskeyRegistrationOutcome.Added)
        {
            StatusMessage = "Passkey added.";
        }
        else
        {
            ErrorMessage = "The passkey was not saved. " + outcome switch
            {
                PasskeyRegistrationOutcome.LimitReached => CapMessage,
                PasskeyRegistrationOutcome.DeviceRefused => "This device is already registered.",
                PasskeyRegistrationOutcome.InvalidName => "Give it a name of 1 to 40 characters.",
                PasskeyRegistrationOutcome.PasskeysUnavailable => "Passkeys need a host name address.",
                _ => "Try again.",
            };
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRenameAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (!handles.TryUnprotect(user.Id, Handle, out var credentialId))
        {
            return Refuse(user, SecurityEventActions.RenamePasskey, SecurityEventReasons.InvalidHandle, "That passkey could not be found. Reload the page and try again.");
        }

        switch (await passkeys.RenameAsync(user, credentialId, Name ?? string.Empty))
        {
            case PasskeyChangeOutcome.Done:
                await coordinator.CompleteAsync(user, CredentialChange.PasskeyRenamed, await currentSession.GetAsync());
                StatusMessage = "Passkey renamed.";
                return RedirectToPage();
            case PasskeyChangeOutcome.InvalidName:
                return Refuse(user, SecurityEventActions.RenamePasskey, SecurityEventReasons.InvalidInput, "Give the passkey a name of 1 to 40 characters.");
            default:
                return Refuse(user, SecurityEventActions.RenamePasskey, SecurityEventReasons.InvalidHandle, "That passkey could not be found. Reload the page and try again.");
        }
    }

    public async Task<IActionResult> OnPostRemoveAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (!handles.TryUnprotect(user.Id, Handle, out var credentialId))
        {
            return Refuse(user, SecurityEventActions.RemovePasskey, SecurityEventReasons.InvalidHandle, "That passkey could not be found. Reload the page and try again.");
        }

        switch (await passkeys.RemoveAsync(user, credentialId))
        {
            case PasskeyChangeOutcome.Done:
                await coordinator.CompleteAsync(user, CredentialChange.PasskeyRemoved, await currentSession.GetAsync());
                StatusMessage = "Passkey removed.";
                return RedirectToPage();
            case PasskeyChangeOutcome.LastMethod:
                return Refuse(user, SecurityEventActions.RemovePasskey, SecurityEventReasons.LastMethod, "That passkey is your only way to sign in. Add another passkey or an authenticator first.");
            default:
                return Refuse(user, SecurityEventActions.RemovePasskey, SecurityEventReasons.InvalidHandle, "That passkey could not be found. Reload the page and try again.");
        }
    }

    private RedirectToPageResult Refuse(IdentityUser<Guid> user, string action, string reason, string message)
    {
        var subject = user.Id.ToString("D");
        SecurityEvents.CredentialChangeRefused(logger, subject, action, reason);
        ErrorMessage = message;
        return RedirectToPage();
    }
}
