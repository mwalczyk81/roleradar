using System.Net;
using Xunit;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (contracts/identity-pages.md "/Account/Manage", FR-013, T056). The overview needs a sign-in but not a recent one. It says in
/// plain words how the owner can sign in (the number of passkeys, and password with an authenticator code), links to the three change pages
/// as plain links (the gate is enforced on each target), and shows no credential material. A signed-out visitor sees no account information.
/// </summary>
public sealed class ManageOverviewContractTests
{
    [Fact]
    public async Task ASignedOutVisitor_IsSentToSignIn_AndSeesNoAccountInformation()
    {
        await using var host = await SessionProbeHost.StartAsync();

        using var response = await host.Client.GetAsync("/Account/Manage");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Account/Login", response.Headers.Location!.AbsolutePathOrSelf());
        Assert.DoesNotContain("passkey", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheOverview_NamesTheSignInMethods_AndLinksToTheThreeChangePages()
    {
        await using var host = await SessionProbeHost.StartAsync();
        await host.SeedPasskeysAsync(3);
        var session = await host.SignInAsync();

        var html = await session.Browser.GetStringAsync("/Account/Manage");

        Assert.Contains("3 passkeys", html, StringComparison.Ordinal);
        Assert.Contains("Password and authenticator code", html, StringComparison.Ordinal);
        foreach (var link in new[] { "/Account/Manage/Passkeys", "/Account/Manage/Password", "/Account/Manage/Authenticator" })
        {
            Assert.Contains($"href=\"{link}\"", html, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(0, "No passkeys yet")]
    [InlineData(1, "1 passkey")]
    public async Task ThePasskeyCount_IsInPlainWords(int count, string expected)
    {
        await using var host = await SessionProbeHost.StartAsync();
        if (count > 0)
        {
            await host.SeedPasskeysAsync(count);
        }

        var html = await (await host.SignInAsync()).Browser.GetStringAsync("/Account/Manage");

        Assert.Contains(expected, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOverview_IsNotGatedByTheRecentSignInWindow_AndShowsNoCredentialMaterial()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock);
        await host.SeedPasskeysAsync(2);
        var session = await host.SignInAsync();
        clock.Advance(TimeSpan.FromMinutes(11));

        using var response = await session.Browser.GetAsync("/Account/Manage");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("credentialId", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AuthenticatorKey", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Handle", html, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(SessionProbeHost.SeededCredentialId(1)), html, StringComparison.OrdinalIgnoreCase);
    }
}
