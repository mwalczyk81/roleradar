using System.Net;
using System.Net.Http.Headers;
using Xunit;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (research R8, FR-022, T034). THE GATE for <c>CredentialChangeCoordinator</c>. The owner's own session must survive their
/// own credential change, so the coordinator keeps the grants whose session id equals "the current sign-in's session id". That rule
/// only works if three things name the same session: the <c>SessionId</c> stored on the refresh-token grant, the <c>sid</c> claim of the
/// id token of the sign-in that created it, and the id that <c>IUserSession</c> (through <see cref="CurrentSessionId"/>) reports for that
/// browser's cookie. Nothing read in the Duende documentation or source says they are equal, so this test measures it, and it also
/// measures what happens to the session id when the SAME browser signs in again (the path the recent sign-in gate takes). Fictional
/// owner, fictional secrets, a temp SQLite file per host.
/// </summary>
public sealed class SessionIdGateContractTests
{
    [Fact]
    public async Task TheGrantSessionId_TheIdTokenSid_AndTheCurrentSessionId_AreOneValue()
    {
        await using var host = await SessionProbeHost.StartAsync();

        var tokens = await host.SignInAsync();

        var grantSessionIds = await host.RefreshTokenSessionIdsAsync();
        var sid = tokens.Sid;
        var probe = await host.ProbeAsync(tokens);

        Assert.False(string.IsNullOrWhiteSpace(sid), "The id token must carry a sid claim.");
        var grantSessionId = Assert.Single(grantSessionIds);
        Assert.Equal(sid, grantSessionId);
        Assert.Equal(sid, probe.CurrentSessionId);
        Assert.Equal(sid, probe.UserSessionId);
    }

    [Fact]
    public async Task TwoSeparateCookieJars_GetTwoDifferentSessionIds()
    {
        await using var host = await SessionProbeHost.StartAsync();

        var first = await host.SignInAsync();
        var second = await host.SignInAsync();

        var probeFirst = await host.ProbeAsync(first);
        var probeSecond = await host.ProbeAsync(second);
        Assert.NotEqual(first.Sid, second.Sid);
        Assert.Equal(first.Sid, probeFirst.CurrentSessionId);
        Assert.Equal(second.Sid, probeSecond.CurrentSessionId);
        var stored = await host.RefreshTokenSessionIdsAsync();
        Assert.Equal(
            new[] { first.Sid!, second.Sid! }.Order(StringComparer.Ordinal).ToArray(),
            stored.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task SigningInAgainInTheSameCookieJar_KeepsTheSessionId_AndTheEarlierRefreshTokenGrant()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var tokens = await host.SignInAsync();
        var before = await host.ProbeAsync(tokens);
        var cookieBefore = IdentityCookie(tokens);

        // The same SignInManager call OwnerSignIn will make for the recent sign-in gate, in the same browser.
        await host.SignInAgainAsync(tokens);
        var after = await host.ProbeAsync(tokens);

        Assert.NotNull(tokens.Sid);
        Assert.NotNull(cookieBefore);
        Assert.NotEqual(cookieBefore, IdentityCookie(tokens)); // a new sign-in really replaced the cookie, so "same id" is not vacuous

        Assert.Equal(before.CurrentSessionId, after.CurrentSessionId);
        Assert.Equal(tokens.Sid, after.CurrentSessionId);
        Assert.Equal(tokens.Sid, Assert.Single(await host.RefreshTokenSessionIdsAsync()));
    }

    private static string? IdentityCookie(SignedInSession session) =>
        session.Cookies.GetCookies(session.Browser.BaseAddress!).Cast<System.Net.Cookie>()
            .FirstOrDefault(cookie => cookie.Name == ".AspNetCore.Identity.Application")?.Value;

    [Fact]
    public async Task UserInfo_CanBeCalledWithTheWebClientsAccessToken()
    {
        // Needed by T038 (an access token issued to another session stays valid until it expires). Measured here so a client or
        // scope problem stops the work before anything is built on it.
        await using var host = await SessionProbeHost.StartAsync();
        var tokens = await host.SignInAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
