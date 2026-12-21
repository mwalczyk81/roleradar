using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (contracts/identity-pages.md "/Account/Manage/FirstPasskey", FR-008, FR-009, SC-002, T053). The skippable "Add a passkey"
/// step is offered ONCE, on the first sign-in of an owner with no passkey; it is marked as offered when it is first displayed, so closing
/// the tab still counts. Skipping shows where a passkey can be added later (a link to the account area, SC-002) and a button to go on.
/// A failed attempt saves nothing and leaves the sign-in alone. The step follows a sign-in, so it is not gated by the 10-minute window.
/// </summary>
public sealed partial class FirstPasskeyContractTests
{
    private const string Step = "/Account/Manage/FirstPasskey";

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [GeneratedRegex(@"data-options=""([^""]*)""")]
    private static partial Regex DataOptions();

    private static Action<Microsoft.AspNetCore.Builder.WebApplicationBuilder> Issuer(string issuer, EventSink? sink = null) => builder =>
    {
        builder.Configuration["Identity:IssuerUri"] = issuer;
        if (sink is not null)
        {
            builder.Logging.AddProvider(sink);
        }
    };

    [Fact]
    public async Task TheFirstGet_OffersTheStepWithCreationOptions_AndMarksItOfferedAtOnce()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://localhost:15001"), promptOffered: false);
        var (browser, location) = await host.SignInBrowserAsync("/");
        Assert.StartsWith(Step, location, StringComparison.Ordinal);

        var html = await browser.GetStringAsync(location);

        Assert.Single(Regex.Matches(html, "data-passkey-mode=\"create\""));
        Assert.Contains("Add a passkey", html, StringComparison.Ordinal);
        Assert.Contains("handler=Skip", html, StringComparison.Ordinal);
        Assert.Contains("src=\"/js/passkeys.js\"", html, StringComparison.Ordinal);
        var options = JsonDocument.Parse(WebUtility.HtmlDecode(DataOptions().Match(html).Groups[1].Value)).RootElement;
        Assert.False(string.IsNullOrEmpty(options.GetProperty("challenge").GetString()));
        Assert.Equal("localhost", options.GetProperty("rp").GetProperty("id").GetString());
        Assert.Equal("required", options.GetProperty("authenticatorSelection").GetProperty("residentKey").GetString());
        Assert.Equal("required", options.GetProperty("authenticatorSelection").GetProperty("userVerification").GetString());
        Assert.True(await host.PromptOfferedAsync(), "The step is shown once even if the tab is closed, so it is marked when displayed.");
    }

    [Fact]
    public async Task ASecondVisit_GoesStraightOn_ThePromptDoesNotReturn()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://localhost:15001"), promptOffered: false);
        var (browser, location) = await host.SignInBrowserAsync("/");
        await browser.GetStringAsync(location);

        using var again = await browser.GetAsync(location);

        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal("/", again.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task AnOwnerWhoAlreadyHasAPasskey_NeverSeesTheStep()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://localhost:15001"), promptOffered: false);
        var (browser, _) = await host.SignInBrowserAsync("/");
        await host.SeedPasskeyAsync();

        using var response = await browser.GetAsync($"{Step}?returnUrl=%2F");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Skip_ShowsWhereToAddAPasskeyLater_WithALinkAndAContinueToTheValidatedReturnUrl()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://localhost:15001"), promptOffered: false);
        var (browser, location) = await host.SignInBrowserAsync("/connect/authorize?x=1");
        var offer = await browser.GetStringAsync(location);

        using var skipped = await browser.PostAsync($"{Step}?handler=Skip&returnUrl=%2Fconnect%2Fauthorize%3Fx%3D1", Form(offer));
        var html = await skipped.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        Assert.Contains("You can add a passkey later from the account area", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/Account/Manage\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/connect/authorize?x=1\"", WebUtility.HtmlDecode(html), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANonLocalReturnUrl_IsReplacedByTheSiteRoot()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://localhost:15001"), promptOffered: false);
        var (browser, _) = await host.SignInBrowserAsync("/");

        var html = await browser.GetStringAsync($"{Step}?returnUrl=https%3A%2F%2Fevil.test%2F");
        using var skipped = await browser.PostAsync($"{Step}?handler=Skip&returnUrl=https%3A%2F%2Fevil.test%2F", Form(html));
        var after = await skipped.Content.ReadAsStringAsync();

        Assert.DoesNotContain("evil.test", after, StringComparison.Ordinal);
        Assert.Contains("href=\"/\"", after, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task AFailedAdd_SavesNothing_OffersRetryOrSkip_AndLeavesTheSignInAlone(string credentialJson)
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://localhost:15001", sink), promptOffered: false);
        var (browser, location) = await host.SignInBrowserAsync("/");
        var offer = await browser.GetStringAsync(location);

        using var response = await browser.PostAsync($"{Step}?handler=Add&returnUrl=%2F", Form(offer, ("PasskeyCredentialJson", credentialJson), ("Name", "My laptop")));
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("The passkey was not saved", html, StringComparison.Ordinal);
        Assert.Contains("data-passkey-mode=\"create\"", html, StringComparison.Ordinal);   // retry
        Assert.Contains("handler=Skip", html, StringComparison.Ordinal);                    // or skip
        Assert.Equal(0, await host.PasskeyCountAsync());
        var refused = Assert.Single(sink.WithId(5008));
        Assert.Equal("AttestationFailed", refused.Properties["reason"]);
        Assert.Equal(await host.OwnerSubjectAsync(), refused.Properties["subject"]);
        Assert.Empty(sink.WithId(5007));
        using var stillSignedIn = await browser.GetAsync("/__test/whoami");
        Assert.Equal(HttpStatusCode.OK, stillSignedIn.StatusCode);
    }

    [Fact]
    public async Task TheStep_IsNotGatedByTheRecentSignInWindow()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock, Issuer("http://localhost:15001"), promptOffered: false);
        var (browser, location) = await host.SignInBrowserAsync("/");
        clock.Advance(TimeSpan.FromMinutes(11));

        using var response = await browser.GetAsync(location);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ASignedOutVisitor_IsSentToSignIn()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://localhost:15001"), promptOffered: false);

        using var response = await host.Client.GetAsync(Step);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Account/Login", response.Headers.Location!.AbsolutePathOrSelf());
    }

    [Fact]
    public async Task WhenPasskeysAreUnavailable_TheOwnerGoesStraightOn_AndNothingIsMarkedOffered()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://127.0.0.1:15001"), promptOffered: false);
        var (browser, location) = await host.SignInBrowserAsync("/");

        using var response = await browser.GetAsync(location);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.OriginalString);
        Assert.False(await host.PromptOfferedAsync());
    }

    private static FormUrlEncodedContent Form(string page, params (string Name, string Value)[] fields)
    {
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", AntiForgery().Match(page).Groups[1].Value) };
        form.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)));
        return new FormUrlEncodedContent(form);
    }
}
