using System.ComponentModel.DataAnnotations;
using Duende.IdentityServer.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.DependencyInjection;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using RoleRadar.Observability;

namespace RoleRadar.Identity.Pages.Account;

[AllowAnonymous]
public class LoginModel : PageModel
{
    /// <summary>The platform's single, generic refusal for every passkey failure (FR-004): it never says whether the credential, the account or the verification was at fault.</summary>
    public const string PasskeyFailedMessage = "Passkey sign-in failed. Try again or sign in another way.";

    private readonly SignInManager<IdentityUser<Guid>> _signInManager;
    private readonly UserManager<IdentityUser<Guid>> _userManager;
    private readonly OwnerProvisioningService _provisioningService;
    private readonly IIdentityServerInteractionService _interactionService;
    private readonly ILogger<LoginModel> _logger;
    private readonly PasskeyEnvironment? _passkeyEnvironment;
    private readonly OwnerSignIn? _ownerSignIn;
    private readonly PasskeySignInPolicy? _passkeyPolicy;
    private readonly FirstPasskeyPrompt? _firstPasskeyPrompt;

    /// <summary>The password-and-code page alone, with no passkey features (what the existing tests build).</summary>
    public LoginModel(
        SignInManager<IdentityUser<Guid>> signInManager,
        UserManager<IdentityUser<Guid>> userManager,
        OwnerProvisioningService provisioningService,
        IIdentityServerInteractionService interactionService,
        ILogger<LoginModel> logger)
        : this(signInManager, userManager, provisioningService, interactionService, logger, null, null, null, null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public LoginModel(
        SignInManager<IdentityUser<Guid>> signInManager,
        UserManager<IdentityUser<Guid>> userManager,
        OwnerProvisioningService provisioningService,
        IIdentityServerInteractionService interactionService,
        ILogger<LoginModel> logger,
        PasskeyEnvironment? passkeyEnvironment,
        OwnerSignIn? ownerSignIn,
        PasskeySignInPolicy? passkeyPolicy,
        FirstPasskeyPrompt? firstPasskeyPrompt)
    {
        _signInManager = signInManager;
        _userManager = userManager;
        _provisioningService = provisioningService;
        _interactionService = interactionService;
        _logger = logger;
        _passkeyEnvironment = passkeyEnvironment;
        _ownerSignIn = ownerSignIn;
        _passkeyPolicy = passkeyPolicy;
        _firstPasskeyPrompt = firstPasskeyPrompt;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty]
    public TwoFactorModel TwoFactorInput { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    [BindProperty]
    public bool RequiresTwoFactor { get; set; }

    /// <summary>"1" when the owner was sent here to confirm it is them before a credential change (research R6).</summary>
    [BindProperty(SupportsGet = true)]
    public string? Reauth { get; set; }

    public bool IsReauth => Reauth == "1";

    /// <summary>The credential the browser produced (filled in by /js/passkeys.js).</summary>
    [BindProperty]
    public string? PasskeyCredentialJson { get; set; }

    /// <summary>
    /// The passkey request options JSON for the "Sign in with a passkey" form, or null when the form is not shown. Requested ONLY on the
    /// first GET and on a failed-passkey re-render, never while the code step is showing: the ceremony state shares the
    /// <c>Identity.TwoFactorUserId</c> cookie with the password-then-code step, so asking for options then would drop the pending step
    /// (measured at T001, research R5).
    /// </summary>
    public string? PasskeyOptionsJson { get; private set; }

    public sealed class InputModel
    {
        [Required]
        public string Username { get; set; } = string.Empty;

        [Required]
        [DataType(DataType.Password)]
        public string Password { get; set; } = string.Empty;
    }

    public sealed class TwoFactorModel
    {
        [Required]
        [StringLength(7, MinimumLength = 6)]
        public string Code { get; set; } = string.Empty;
    }

    public async Task OnGetAsync(string? returnUrl = null)
    {
        ReturnUrl = returnUrl ?? "/";
        NormalizeReturnUrl();
        await LoadPasskeyOptionsAsync();
    }

    /// <summary>The "Sign in with a passkey" button: usernameless, one gesture, no code afterwards (FR-002, FR-024).</summary>
    public async Task<IActionResult> OnPostPasskeyAsync()
    {
        // This form posts no username, password or code, so binding recorded "required" errors for them; none belongs on this page.
        ModelState.Clear();
        NormalizeReturnUrl();

        var credentialJson = PasskeyCredentialJson;
        if (_passkeyEnvironment is null || _ownerSignIn is null || _passkeyPolicy is null
            || !_passkeyEnvironment.IsAvailableForRequestHost(Request.Host.Value))
        {
            UnmatchedAccountEvents.PasskeySignInFailed(_logger, SecurityEventReasons.NotAllowed);
            return await FailedPasskeyAsync();
        }

        PasskeyAssertionResult<IdentityUser<Guid>> assertion;
        try
        {
            assertion = await _signInManager.PerformPasskeyAssertionAsync(credentialJson ?? string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The platform may throw for JSON it cannot read; that is a refused assertion, not a server error. Nothing of it is logged.
            assertion = PasskeyAssertionResult.Fail<IdentityUser<Guid>>(new PasskeyException("The credential could not be read."));
        }

        var decision = await _passkeyPolicy.EvaluateAsync(assertion, credentialJson);
        if (!decision.Allowed)
        {
            if (decision.User is null)
            {
                UnmatchedAccountEvents.PasskeySignInFailed(_logger, decision.Reason!);
            }
            else
            {
                var knownSubject = SubjectOf(decision.User);
                SecurityEvents.PasskeySignInFailed(_logger, knownSubject, decision.Reason!);
                if (decision.LockedOutNow)
                {
                    SecurityEvents.AccountLockedOut(_logger, knownSubject);
                }
            }

            return await FailedPasskeyAsync();
        }

        var subject = SubjectOf(decision.User!);
        await _ownerSignIn.SignInAsync(decision.User!, "passkey");
        SecurityEvents.PasskeySignInSucceeded(_logger, subject);

        // A passkey sign-in means the owner already has a passkey, so the "Add a passkey" step is never offered here.
        return ValidateAndRedirect(ReturnUrl!);
    }

    public async Task<IActionResult> OnPostAsync()
    {
        NormalizeReturnUrl();

        if (!RequiresTwoFactor)
        {
            // Razor Pages binds and validates both input models on every post. The password step's form has no code
            // field, so binding has already recorded "The Code field is required" and the length message for it. With
            // no TwoFactorInput.* value posted, MVC binds that model with an empty prefix, so the key is plain "Code"
            // (not "TwoFactorInput.Code"); both forms are dropped. The page lists every ModelState error, so only this
            // step's own errors may show. The Input entries stay, and the code step (RequiresTwoFactor) keeps its
            // field messages.
            var codeKeys = ModelState.Keys
                .Where(k => k == nameof(TwoFactorModel.Code)
                    || k == nameof(TwoFactorInput)
                    || k.StartsWith(nameof(TwoFactorInput) + ".", StringComparison.Ordinal))
                .ToList();
            foreach (var key in codeKeys)
            {
                ModelState.Remove(key);
            }
        }

        if (RequiresTwoFactor)
        {
            if (string.IsNullOrWhiteSpace(TwoFactorInput.Code))
            {
                ModelState.AddModelError(string.Empty, "Please enter your 6-digit authenticator code.");
                return Page();
            }

            var cleanCode = TwoFactorInput.Code.Replace(" ", string.Empty).Replace("-", string.Empty);
            var twoFactorUser = await _signInManager.GetTwoFactorAuthenticationUserAsync();
            if (twoFactorUser is not null)
            {
                var twoFactorSubject = SubjectOf(twoFactorUser);
                if (await _userManager.IsLockedOutAsync(twoFactorUser))
                {
                    // The code was not checked: the account was already locked, so only the lockout is reported.
                    SecurityEvents.AccountLockedOut(_logger, twoFactorSubject);
                    ModelState.AddModelError(string.Empty, "Account is locked due to multiple failed login attempts. Please try again after 15 minutes.");
                    return Page();
                }

                if (await _provisioningService.VerifyTotpAndActivateAsync(twoFactorUser.Id, cleanCode))
                {
                    await _userManager.ResetAccessFailedCountAsync(twoFactorUser);
                    await SignInOwnerAsync(twoFactorUser);
                    SecurityEvents.SignInSucceeded(_logger, twoFactorSubject);
                    return await RedirectAfterSignInAsync(twoFactorUser);
                }

                await _userManager.AccessFailedAsync(twoFactorUser);
                SecurityEvents.OneTimeCodeFailed(_logger, twoFactorSubject);
                if (await _userManager.IsLockedOutAsync(twoFactorUser))
                {
                    SecurityEvents.AccountLockedOut(_logger, twoFactorSubject);
                    ModelState.AddModelError(string.Empty, "Account is locked due to multiple failed login attempts. Please try again after 15 minutes.");
                    return Page();
                }

                ModelState.AddModelError(string.Empty, "Invalid verification code.");
                return Page();
            }

            // Without the two-factor cookie Identity cannot name an account, so nothing is verified and this attempt has no
            // subject. A code is checked only for a resolved account, through the guarded verifier above: the sign-in manager's
            // own authenticator sign-in would reach the platform provider directly, which accepts a code more than once
            // (ADR 0042), and it needs the same two-factor cookie, so it could never succeed here anyway.
            UnmatchedAccountEvents.SignInFailed(_logger);
            ModelState.AddModelError(string.Empty, "Invalid verification code.");
            return Page();
        }

        if (string.IsNullOrWhiteSpace(Input.Username) || string.IsNullOrWhiteSpace(Input.Password))
        {
            ModelState.AddModelError(string.Empty, "Username and password are required.");
            return Page();
        }

        var result = await _signInManager.PasswordSignInAsync(
            Input.Username.Trim(),
            Input.Password,
            isPersistent: false,
            lockoutOnFailure: true);

        if (result.RequiresTwoFactor)
        {
            RequiresTwoFactor = true;
            ModelState.Clear();
            return Page();
        }

        // The typed username goes to the user store and nowhere else: only the matched account's id is ever logged.
        var account = await _userManager.FindByNameAsync(Input.Username.Trim());
        var accountSubject = account is null ? null : SubjectOf(account);

        if (result.Succeeded)
        {
            if (accountSubject is not null)
            {
                SecurityEvents.SignInSucceeded(_logger, accountSubject);
            }

            if (account is not null)
            {
                await SignInOwnerAsync(account);
                return await RedirectAfterSignInAsync(account);
            }

            return ValidateAndRedirect(ReturnUrl!);
        }

        // Every other outcome is a failed attempt. An attempt against an already locked account fails too, and Identity
        // does not say whether this attempt or an earlier one started the lockout, so it reports both events.
        if (accountSubject is null)
        {
            UnmatchedAccountEvents.SignInFailed(_logger);
        }
        else
        {
            SecurityEvents.SignInFailed(_logger, accountSubject);
        }

        if (result.IsLockedOut)
        {
            if (accountSubject is not null)
            {
                SecurityEvents.AccountLockedOut(_logger, accountSubject);
            }

            ModelState.AddModelError(string.Empty, "Account is locked due to multiple failed login attempts. Please try again after 15 minutes.");
            return Page();
        }

        ModelState.AddModelError(string.Empty, "Invalid username or password.");
        return Page();
    }

    private static string SubjectOf(IdentityUser<Guid> user) => user.Id.ToString("D");

    /// <summary>
    /// With <c>reauth=1</c> the only destinations are the account area's own pages; anything else becomes the account overview. Without it
    /// the return URL is whatever the sign-in was started with (validated again at redirect time, as before).
    /// </summary>
    private void NormalizeReturnUrl()
    {
        if (IsReauth)
        {
            ReturnUrl = IsManagePath(ReturnUrl) ? ReturnUrl : "/Account/Manage";
            return;
        }

        ReturnUrl ??= "/";
    }

    private static bool IsManagePath(string? path) =>
        path is not null
        && path.StartsWith("/Account/Manage", StringComparison.Ordinal)
        && (path.Length == "/Account/Manage".Length || path["/Account/Manage".Length] is '/' or '?')
        && !path.Contains("//", StringComparison.Ordinal)
        && !path.Contains('\\', StringComparison.Ordinal);

    private async Task LoadPasskeyOptionsAsync()
    {
        if (_passkeyEnvironment is null || !_passkeyEnvironment.IsAvailableForRequestHost(Request.Host.Value))
        {
            return;
        }

        PasskeyOptionsJson = await _signInManager.MakePasskeyRequestOptionsAsync(null);
    }

    private async Task<IActionResult> FailedPasskeyAsync()
    {
        ModelState.AddModelError(string.Empty, PasskeyFailedMessage);
        await LoadPasskeyOptionsAsync(); // a failed-passkey re-render gets a fresh ceremony; there is no pending code step to lose
        return Page();
    }

    /// <summary>Signs the owner in with the recent sign-in marker (feature 016). Without the passkey services (the existing tests) it signs in as before.</summary>
    private async Task SignInOwnerAsync(IdentityUser<Guid> user)
    {
        if (_ownerSignIn is not null)
        {
            await _ownerSignIn.SignInAsync(user);
        }
        else
        {
            await _signInManager.SignInAsync(user, isPersistent: false);
        }
    }

    /// <summary>
    /// After a password-and-code sign-in: the one-time "Add a passkey" step for an owner with no passkey, unless this sign-in was only to
    /// confirm identity for a change (<c>reauth=1</c>); otherwise the validated return URL (FR-007, FR-008).
    /// </summary>
    private async Task<IActionResult> RedirectAfterSignInAsync(IdentityUser<Guid> user)
    {
        if (!IsReauth && _firstPasskeyPrompt is not null && await _firstPasskeyPrompt.ShouldOfferAsync(user))
        {
            var destination = _interactionService.IsValidReturnUrl(ReturnUrl) || Url.IsLocalUrl(ReturnUrl) ? ReturnUrl! : "/";
            return Redirect($"/Account/Manage/FirstPasskey?returnUrl={Uri.EscapeDataString(destination)}");
        }

        return ValidateAndRedirect(ReturnUrl!);
    }

    private RedirectResult ValidateAndRedirect(string returnUrl)
    {
        if (_interactionService.IsValidReturnUrl(returnUrl) || Url.IsLocalUrl(returnUrl))
        {
            return Redirect(returnUrl);
        }

        return Redirect("~/");
    }
}
