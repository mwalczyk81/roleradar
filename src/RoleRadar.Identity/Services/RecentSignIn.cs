using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RoleRadar.Observability;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (research R6, FR-021). Whether the owner signed in within the last 10 minutes, the same window for every credential
/// change, measured from the sign-in and not from the last activity. The sign-in time is an item of the Identity cookie's
/// <see cref="AuthenticationProperties"/> (the cookie's own issue time resets on sliding renewal). A missing, unreadable or
/// future-dated marker gates. <c>Identity:Account:RecentSignInWindowSeconds</c> can only SHORTEN the window, within 1 to 600 seconds.
/// </summary>
public sealed class RecentSignIn
{
    public const string MarkerKey = "rr.signed_in_utc";

    public const string WindowSettingName = "Identity:Account:RecentSignInWindowSeconds";

    public static readonly TimeSpan MaximumWindow = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan MinimumWindow = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _clock;
    private readonly TimeSpan _window;

    public RecentSignIn(TimeProvider clock, TimeSpan window)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThan(window, MinimumWindow);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(window, MaximumWindow);
        _clock = clock;
        _window = window;
    }

    /// <summary>
    /// The window for a setting value: none means the full ten minutes; otherwise a whole number of seconds from 1 to 600. Anything else
    /// (zero, negative, above 600, text, a sign, spaces, decimals) throws with a message that names the setting, so startup stops.
    /// </summary>
    public static TimeSpan ResolveWindow(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
        {
            return MaximumWindow;
        }

        if (int.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 1
            && seconds <= (int)MaximumWindow.TotalSeconds)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        throw new InvalidOperationException(
            $"{WindowSettingName} must be a whole number of seconds from 1 to 600. It can only shorten the 10-minute window.");
    }

    public void Stamp(AuthenticationProperties properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        properties.Items[MarkerKey] = _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    }

    public bool IsRecent(AuthenticationProperties? properties)
    {
        if (properties is null
            || !properties.Items.TryGetValue(MarkerKey, out var value)
            || value is null
            || !value.EndsWith('Z')
            || !DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var signedIn))
        {
            return false;
        }

        var age = _clock.GetUtcNow() - signedIn;
        return age >= TimeSpan.Zero && age <= _window;
    }
}

/// <summary>
/// Feature 016 (research R6, FR-021). The gate for every page that changes a credential. A signed-out visitor is challenged. A signed-in
/// owner whose sign-in is older than the window is sent to sign in again and brought back: a GET only redirects; a POST changes nothing,
/// raises ONE 5013 <c>CredentialChangeRefused</c> (<c>ReauthenticationRequired</c>) and redirects the same way. It runs just before the handler
/// (after binding, which has no side effect here), so nothing is done. Anti-forgery is checked earlier by Razor Pages, so a POST with no token never reaches it.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class RequireRecentSignInAttribute(string defaultAction = SecurityEventActions.ChangePassword) : Attribute, IAsyncPageFilter
{
    public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

    public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var http = context.HttpContext;

        var authentication = await http.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (!authentication.Succeeded)
        {
            context.Result = new ChallengeResult();
            return;
        }

        if (http.RequestServices.GetRequiredService<RecentSignIn>().IsRecent(authentication.Properties))
        {
            await next();
            return;
        }

        if (HttpMethods.IsPost(http.Request.Method))
        {
            var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger<RequireRecentSignInAttribute>();
            // The user id claim is whatever Identity is configured to use (Duende makes it "sub"), so ask the user manager, not a fixed claim type.
            var subject = authentication.Principal is { } principal
                ? http.RequestServices.GetRequiredService<UserManager<IdentityUser<Guid>>>().GetUserId(principal) ?? string.Empty
                : string.Empty;
            var action = ActionFor(context.HandlerMethod?.Name);
            SecurityEvents.CredentialChangeRefused(logger, subject, action, SecurityEventReasons.ReauthenticationRequired);
        }

        context.Result = new RedirectResult($"/Account/Login?reauth=1&returnUrl={Uri.EscapeDataString(http.Request.Path.Value ?? "/Account/Manage")}");
    }

    private string ActionFor(string? handler) => handler switch
    {
        "Add" => SecurityEventActions.AddPasskey,
        "Rename" => SecurityEventActions.RenamePasskey,
        "Remove" => SecurityEventActions.RemovePasskey,
        _ => defaultAction,
    };
}
