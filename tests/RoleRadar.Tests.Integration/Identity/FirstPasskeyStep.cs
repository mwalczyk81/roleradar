using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace RoleRadar.Tests.Integration.Identity;

/// <summary>
/// Feature 016: the first successful web sign-in of an owner with no passkey is sent to a skippable "Add a passkey" step before the
/// sign-in continues. A test that signs in over plain HTTP and only needs the tokens calls <see cref="ContinueAfterSignInAsync"/> with the
/// response to the one-time code. It does what a person who does not want a passkey does (open the step, press Skip, follow Continue),
/// so the product has no switch and the database is not edited. When the sign-in goes straight on, it returns that location unchanged.
/// </summary>
internal static partial class FirstPasskeyStep
{
    private const string StepPath = "/Account/Manage/FirstPasskey";

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [GeneratedRegex(@"<a[^>]*href=""([^""]+)""[^>]*>\s*Continue\s*</a>")]
    private static partial Regex ContinueLink();

    /// <summary>
    /// Fails, naming the cause, when the auth rate limit (10 page requests a minute from one address, ADR 0017) refused a page. No retry and
    /// no waiting out the window: a flow that needs more permits needs its own Identity host.
    /// </summary>
    public static void ThrowIfRateLimited(HttpResponseMessage response, string page)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException($"The sign-in was rate limited (429) at {page}.");
        }
    }

    /// <summary>Returns the path and query to follow next after the sign-in's redirect, past the "Add a passkey" step when it is shown.</summary>
    public static async Task<string> ContinueAfterSignInAsync(HttpClient client, HttpResponseMessage signInRedirect)
    {
        ThrowIfRateLimited(signInRedirect, "the one-time code");
        var location = signInRedirect.Headers.Location ?? throw new InvalidOperationException("The sign-in did not redirect.");
        var next = location.IsAbsoluteUri ? location.PathAndQuery : location.ToString();
        if (!next.StartsWith(StepPath, StringComparison.OrdinalIgnoreCase))
        {
            return next;
        }

        var query = next.Contains('?', StringComparison.Ordinal) ? next[(next.IndexOf('?', StringComparison.Ordinal) + 1)..] : string.Empty;
        using var step = await client.GetAsync(next);
        ThrowIfRateLimited(step, "the \"Add a passkey\" step");
        if (step.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod && step.Headers.Location is { } onward)
        {
            // At an IP-literal address passkeys are unavailable, so the step is not shown and sends the owner straight on.
            return onward.IsAbsoluteUri ? onward.PathAndQuery : onward.ToString();
        }

        step.EnsureSuccessStatusCode();
        var stepHtml = await step.Content.ReadAsStringAsync();
        var token = AntiForgery().Matches(stepHtml).Last().Groups[1].Value; // the Skip form is the second form on the page

        using var skipped = await client.PostAsync($"{StepPath}?handler=Skip&{query}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
        }));
        ThrowIfRateLimited(skipped, "Skip");
        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        var skippedHtml = await skipped.Content.ReadAsStringAsync();
        var continueHref = ContinueLink().Match(skippedHtml);
        Assert.True(continueHref.Success, "The page shown after skipping must offer a Continue link.");
        return WebUtility.HtmlDecode(continueHref.Groups[1].Value);
    }
}
