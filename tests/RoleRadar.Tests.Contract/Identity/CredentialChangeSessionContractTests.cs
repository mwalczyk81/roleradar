using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static RoleRadar.Tests.Contract.Identity.IdentityContractTestServer;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (research R7 and R8, FR-022, SC-005, T038). The OWNER's own session survives their own credential change and every OTHER
/// session ends. Two browsers (cookie jars) A and B sign in as the owner through the web client's flow. A makes the change through the
/// real coordinator (a test-only route runs the real change, reads the current session id as a page would, and calls
/// <c>CredentialChangeCoordinator.CompleteAsync</c> in A's request). Then: A's refresh token still refreshes at <c>/connect/token</c> and
/// A's cookie still works; B's refresh token is refused; and once the stamp check interval (1 minute) has passed on the test clock, A is
/// still accepted and B is rejected. The change kinds are the three the spec names: password, the first passkey straight after sign-in,
/// and a rename (a rename is a credential change too).
/// </summary>
public sealed class CredentialChangeSessionContractTests
{
    [Theory]
    [InlineData("password")]
    [InlineData("add")]
    [InlineData("rename")]
    public async Task AfterAChange_TheCurrentSessionContinues_AndTheOtherSessionEnds(string kind)
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock);
        var a = await host.SignInAsync();
        var b = await host.SignInAsync();
        if (kind == "rename")
        {
            await host.SeedPasskeyAsync(a);
        }

        var sidBefore = (await host.ProbeAsync(a)).CurrentSessionId;
        var claimsBefore = Claims(a.Tokens.IdToken);

        await host.ChangeAsync(a, kind);

        // A: the refresh token still refreshes, and the cookie still works right away (it was re-issued with the new stamp).
        var refreshA = await RefreshAsync(host.Client, a.Tokens.RefreshToken!);
        Assert.Equal(HttpStatusCode.OK, refreshA.Status);
        Assert.False(string.IsNullOrWhiteSpace(refreshA.NewRefreshToken));
        Assert.Equal(HttpStatusCode.OK, await host.WhoAmIAsync(a));
        Assert.Equal(sidBefore, (await host.ProbeAsync(a)).CurrentSessionId); // the session id is the same after RefreshSignInAsync

        // B: its refresh token is refused at the token endpoint.
        var refreshB = await RefreshAsync(host.Client, b.Tokens.RefreshToken!);
        Assert.Equal(HttpStatusCode.BadRequest, refreshB.Status);

        // After the 1 minute stamp check interval: A is still accepted, B's cookie is rejected.
        clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, await host.WhoAmIAsync(a));
        Assert.Equal(HttpStatusCode.Unauthorized, await host.WhoAmIAsync(b));

        // A revalidated through the stamp check; a new id token still carries idp, amr and auth_time as the first one did.
        var claimsAfter = Claims((await AuthorizeWithExistingSessionAsync(a.Browser)).IdToken);
        foreach (var claim in new[] { "idp", "amr", "auth_time" })
        {
            Assert.Equal(claimsBefore.Contains(claim), claimsAfter.Contains(claim));
        }

        var observation = "R7-CLAIMS " + kind + " before=" + string.Join(",", claimsBefore.Where(c => c is "idp" or "amr" or "auth_time" or "sid")) + " after=" + string.Join(",", claimsAfter.Where(c => c is "idp" or "amr" or "auth_time" or "sid"));
        if (Environment.GetEnvironmentVariable("R7_CLAIMS_FILE") is { Length: > 0 } file)
        {
            File.AppendAllText(file, observation + Environment.NewLine);
        }
    }

    [Fact]
    public async Task WhenTheCurrentSessionIdIsUnknown_EveryGrantOfTheOwnerIsRevoked_IncludingTheCurrentOne()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock);
        var a = await host.SignInAsync();
        var b = await host.SignInAsync();

        await host.ChangeAsync(a, "password", sessionUnknown: true);

        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host.Client, a.Tokens.RefreshToken!)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host.Client, b.Tokens.RefreshToken!)).Status);
        Assert.Equal(HttpStatusCode.OK, await host.WhoAmIAsync(a)); // fail closed toward ending sessions' grants; A's own cookie was still re-issued
    }

    [Fact]
    public async Task TheTail_AnAccessTokenIssuedToAnotherSessionStaysAcceptedUntilItExpires_AndNoClientHasALogoutUri()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock);
        var a = await host.SignInAsync();
        var b = await host.SignInAsync();

        await host.ChangeAsync(a, "password");

        using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", b.AccessToken);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // B's access token, issued before A's change, is not revoked

        Assert.Empty(await host.ClientLogoutUrisAsync());
    }

    private static HashSet<string> Claims(string idToken)
    {
        using var json = JsonDocument.Parse(WebEncoders.Base64UrlDecode(idToken.Split('.')[1]));
        return json.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
    }
}
