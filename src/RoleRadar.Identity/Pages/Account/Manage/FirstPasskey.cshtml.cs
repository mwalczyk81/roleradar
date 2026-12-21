using Duende.IdentityServer.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RoleRadar.Identity.Services;

namespace RoleRadar.Identity.Pages.Account.Manage;

/// <summary>
/// Feature 016 (FR-008, FR-009, SC-002). The skippable "Add a passkey" step, offered once after the first sign-in of an owner who has no
/// passkey. It is marked as offered when it is first displayed, so it is shown once even if the tab is closed. It follows a sign-in, so it
/// is not gated by the recent sign-in window. The ceremony options are requested on the first GET and again only when a failed attempt
/// re-renders the step.
/// </summary>
[Authorize]
public class FirstPasskeyModel(
    UserManager<IdentityUser<Guid>> users,
    SignInManager<IdentityUser<Guid>> signIn,
    PasskeyEnvironment environment,
    FirstPasskeyPrompt prompt,
    PasskeyRegistration registration,
    IIdentityServerInteractionService interaction) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    [BindProperty]
    public string? PasskeyCredentialJson { get; set; }

    [BindProperty]
    public string? Name { get; set; }

    public string? OptionsJson { get; private set; }

    public string? Message { get; private set; }

    public bool Skipped { get; private set; }

    /// <summary>Where the owner was going: a local address or one Identity itself issued, otherwise the site root.</summary>
    public string Destination => !string.IsNullOrEmpty(ReturnUrl) && (Url.IsLocalUrl(ReturnUrl) || interaction.IsValidReturnUrl(ReturnUrl)) ? ReturnUrl : "/";

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (!environment.IsAvailableForRequestHost(Request.Host.Value) || !await prompt.ShouldOfferAsync(user))
        {
            return Redirect(Destination);
        }

        await prompt.MarkOfferedAsync(user);
        await LoadAsync(user);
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
            return Redirect(Destination);
        }

        Message = "The passkey was not saved. " + outcome switch
        {
            PasskeyRegistrationOutcome.LimitReached => "You already have the most passkeys allowed. Remove one from the account area first.",
            PasskeyRegistrationOutcome.DeviceRefused => "This device is already registered.",
            PasskeyRegistrationOutcome.InvalidName => "Give it a name of 1 to 40 characters.",
            PasskeyRegistrationOutcome.PasskeysUnavailable => "Passkeys are not available at this address.",
            _ => "Try again, or skip this step.",
        } + " Your sign-in is not affected.";
        await LoadAsync(user);
        return Page();
    }

    public IActionResult OnPostSkip()
    {
        Skipped = true;
        return Page();
    }

    private async Task LoadAsync(IdentityUser<Guid> user)
    {
        Name = string.IsNullOrWhiteSpace(Name) ? registration.DefaultName() : Name;
        OptionsJson = await signIn.MakePasskeyCreationOptionsAsync(new PasskeyUserEntity
        {
            Id = user.Id.ToString("D"),
            Name = user.UserName ?? string.Empty,
            DisplayName = user.UserName ?? string.Empty,
        });
    }
}
