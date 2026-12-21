using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (research R6, FR-013, FR-018, FR-021, SC-004, T043). Every credential change needs a sign-in within the last 10 minutes.
/// Outside the window a GET redirects to /Account/Login?reauth=1&amp;returnUrl=&lt;the page&gt;, and a POST changes nothing, raises ONE
/// 5013 CredentialChangeRefused (ReauthenticationRequired) and redirects the same way. A signed-out visitor is challenged and sees no
/// account data. A POST with no anti-forgery token is a 400 that changes nothing. The passkeys, password and authenticator pages are all
/// gated the same way.
/// </summary>
public sealed partial class RequireRecentSignInContractTests
{
    private const string PasskeysPage = "/Account/Manage/Passkeys";

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [Fact]
    public async Task ASignedOutVisitor_IsChallenged_AndNoAccountDataIsRendered()
    {
        await using var host = await SessionProbeHost.StartAsync();
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };

        using var response = await anonymous.GetAsync(PasskeysPage);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Account/Login", response.Headers.Location!.AbsolutePathOrSelf());
        Assert.DoesNotContain("passkey", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AtNineFiftyNine_TheGatedPageRuns_AtTenOhOne_AGetRedirectsToReauthenticate()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock);
        var session = await host.SignInAsync();

        clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        using (var recent = await session.Browser.GetAsync(PasskeysPage))
        {
            Assert.Equal(HttpStatusCode.OK, recent.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(2));
        using var stale = await session.Browser.GetAsync(PasskeysPage);
        Assert.Equal(HttpStatusCode.Redirect, stale.StatusCode);
        Assert.Equal($"/Account/Login?reauth=1&returnUrl={Uri.EscapeDataString(PasskeysPage)}", stale.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task APostAfterTheWindow_ChangesNothing_RaisesOneRefusedEvent_AndRedirectsTheSameWay()
    {
        var clock = TestClock.StartingNow();
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(clock, builder => builder.Logging.AddProvider(sink));
        var session = await host.SignInAsync();
        await host.SeedPasskeyAsync(session);
        var token = AntiForgery().Match(await session.Browser.GetStringAsync(PasskeysPage)).Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(token));
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        using var response = await session.Browser.PostAsync($"{PasskeysPage}?handler=Remove", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Handle"] = "a-handle-that-would-remove-the-passkey",
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/Account/Login?reauth=1&returnUrl={Uri.EscapeDataString(PasskeysPage)}", response.Headers.Location!.OriginalString);
        Assert.Equal(1, await host.PasskeyCountAsync());
        var refused = Assert.Single(sink.WithId(5013));
        Assert.Equal("ReauthenticationRequired", refused.Properties["reason"]);
        Assert.Equal("RemovePasskey", refused.Properties["action"]);
        Assert.Equal(await host.OwnerSubjectAsync(), refused.Properties["subject"]);
    }

    [Fact]
    public async Task AShortenedWindow_GatesAfterThatManySeconds()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock, builder => builder.Configuration["Identity:Account:RecentSignInWindowSeconds"] = "5");
        var session = await host.SignInAsync();

        clock.Advance(TimeSpan.FromSeconds(4));
        using (var within = await session.Browser.GetAsync(PasskeysPage))
        {
            Assert.Equal(HttpStatusCode.OK, within.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(2));
        using var after = await session.Browser.GetAsync(PasskeysPage);
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
    }

    [Fact]
    public async Task AfterSigningInAgain_TheOwnerLandsOnTheStartedPage_WithNothingAppliedInBetween()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock);
        var session = await host.SignInAsync();
        clock.Advance(TimeSpan.FromMinutes(11));
        using var stale = await session.Browser.GetAsync(PasskeysPage);
        var loginUrl = stale.Headers.Location!.OriginalString;

        var landed = await host.ReauthenticateAsync(session, loginUrl);

        Assert.Equal(PasskeysPage, landed);
        using var again = await session.Browser.GetAsync(PasskeysPage);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(0, await host.PasskeyCountAsync());
    }

    [Fact]
    public async Task APostWithNoAntiForgeryToken_IsRefused_AndChangesNothing()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var session = await host.SignInAsync();
        await host.SeedPasskeyAsync(session);

        using var response = await session.Browser.PostAsync($"{PasskeysPage}?handler=Remove", new FormUrlEncodedContent(new Dictionary<string, string> { ["Handle"] = "x" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(1, await host.PasskeyCountAsync());
    }

    [Fact]
    public Task PasswordPage_IsGated() => AssertGatedAsync("/Account/Manage/Password", "ChangePassword",
        ("CurrentPassword", "Password123!"), ("NewPassword", "Replacement-Pass-456!"), ("ConfirmNewPassword", "Replacement-Pass-456!"));

    [Fact]
    public Task AuthenticatorPage_IsGated() => AssertGatedAsync("/Account/Manage/Authenticator", "ReenrolAuthenticator",
        ("Candidate", "anything"), ("Code", "123456"));

    /// <summary>Signed out is a challenge with no form; a stale GET redirects; a stale POST changes nothing and raises one refusal.</summary>
    private static async Task AssertGatedAsync(string page, string action, params (string Name, string Value)[] fields)
    {
        var clock = TestClock.StartingNow();
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(clock, builder => builder.Logging.AddProvider(sink));
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        using (var signedOut = await anonymous.GetAsync(page))
        {
            Assert.Equal(HttpStatusCode.Redirect, signedOut.StatusCode);
            Assert.Equal("/Account/Login", signedOut.Headers.Location!.AbsolutePathOrSelf());
            Assert.DoesNotContain("<form", await signedOut.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        var session = await host.SignInAsync();
        var token = AntiForgery().Match(await session.Browser.GetStringAsync(page)).Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(token));
        var keyBefore = await host.AuthenticatorKeyAsync();
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        var expected = $"/Account/Login?reauth=1&returnUrl={Uri.EscapeDataString(page)}";

        using (var stale = await session.Browser.GetAsync(page))
        {
            Assert.Equal(HttpStatusCode.Redirect, stale.StatusCode);
            Assert.Equal(expected, stale.Headers.Location!.OriginalString);
        }

        Assert.Empty(sink.WithId(5013));
        var form = fields.ToDictionary(f => f.Name, f => f.Value);
        form["__RequestVerificationToken"] = token;
        using var post = await session.Browser.PostAsync(page, new FormUrlEncodedContent(form));

        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal(expected, post.Headers.Location!.OriginalString);
        var refused = Assert.Single(sink.WithId(5013));
        Assert.Equal("ReauthenticationRequired", refused.Properties["reason"]);
        Assert.Equal(action, refused.Properties["action"]);
        Assert.Empty(sink.WithId(5011));
        Assert.Empty(sink.WithId(5012));
        Assert.Equal(keyBefore, await host.AuthenticatorKeyAsync());
        // The old password still signs in.
        Assert.Equal("/Account/Manage", await host.ReauthenticateAsync(session, "/Account/Login?reauth=1&returnUrl=%2FAccount%2FManage"));
    }
}
