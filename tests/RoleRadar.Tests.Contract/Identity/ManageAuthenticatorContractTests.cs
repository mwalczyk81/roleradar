using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RoleRadar.Identity.Data;
using Xunit;
using static RoleRadar.Tests.Contract.Identity.IdentityContractTestServer;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (contracts/identity-pages.md "/Account/Manage/Authenticator", FR-015, FR-020, FR-022, ADR 0042, T062). A candidate key is
/// shown as text; the stored key keeps working until a code of the candidate is entered. A good code replaces the key and the replay
/// memory in one transaction, records the confirming code as used, keeps the current session and ends the others.
/// </summary>
public sealed partial class ManageAuthenticatorContractTests
{
    private const string Page = "/Account/Manage/Authenticator";

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [GeneratedRegex(@"data-authenticator-key[^>]*>([^<]+)<")]
    private static partial Regex ShownKey();

    [GeneratedRegex(@"data-enrolment-uri[^>]*>([^<]+)<")]
    private static partial Regex ShownUri();

    [GeneratedRegex(@"name=""Candidate""[^>]*?value=""([^""]+)""")]
    private static partial Regex CandidateField();

    private sealed record Shown(string Page, string Key, string Candidate);

    private static async Task<Shown> OpenAsync(SignedInSession session) => Read(await session.Browser.GetStringAsync(Page));

    private static Shown Read(string page) =>
        new(page, ShownKey().Match(page).Groups[1].Value.Trim(), WebUtility.HtmlDecode(CandidateField().Match(page).Groups[1].Value));

    private static Task<HttpResponseMessage> PostAsync(SignedInSession session, Shown shown, string code, string? candidate = null) =>
        session.Browser.PostAsync(Page, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiForgery().Match(shown.Page).Groups[1].Value,
            ["Candidate"] = candidate ?? shown.Candidate,
            ["Code"] = code,
        }));

    /// <summary>Six digits that are not a code of <paramref name="key"/> anywhere near now.</summary>
    private static string NotACodeOf(string key)
    {
        var near = Enumerable.Range(-4, 9).Select(offset => TotpTestCodes.Current(key, offset)).ToHashSet(StringComparer.Ordinal);
        return Enumerable.Range(123450, 20).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)).First(code => !near.Contains(code));
    }

    [Fact]
    public async Task AGet_ShowsTheCandidateKeyAndEnrolmentLinkAsText_WithNoQrImage_AndTheOldKeyStillWorks()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: builder => builder.Logging.AddProvider(sink));
        var session = await host.SignInAsync();
        var oldKey = await host.AuthenticatorKeyAsync();

        var shown = await OpenAsync(session);

        Assert.Matches("^[A-Z2-7]{16,}$", shown.Key);
        Assert.NotEqual(oldKey, shown.Key);
        var uri = WebUtility.HtmlDecode(ShownUri().Match(shown.Page).Groups[1].Value.Trim());
        Assert.StartsWith("otpauth://totp/", uri, StringComparison.Ordinal);
        Assert.Contains(shown.Key, uri, StringComparison.Ordinal);
        Assert.NotEmpty(shown.Candidate);
        Assert.DoesNotContain(shown.Key, shown.Candidate, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", shown.Page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<canvas", shown.Page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(oldKey, shown.Page, StringComparison.Ordinal);
        Assert.Equal(oldKey, await host.AuthenticatorKeyAsync());
        Assert.DoesNotContain(sink.Events, e => e.Id >= 5011);
    }

    [Theory]
    [InlineData("wrong code", "WrongCode")]
    [InlineData("old key code", "WrongCode")]
    [InlineData("tampered candidate", "InvalidCandidate")]
    [InlineData("missing candidate", "InvalidCandidate")]
    [InlineData("expired candidate", "InvalidCandidate")]
    public async Task ARefusedConfirmation_LeavesTheOldKey_AndRaisesOneRefusal(string attempt, string reason)
    {
        var clock = TestClock.StartingNow();
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(clock, builder => builder.Logging.AddProvider(sink));
        var session = await host.SignInAsync();
        var oldKey = await host.AuthenticatorKeyAsync();
        var shown = await OpenAsync(session);
        var code = TotpTestCodes.NextUnused(shown.Key);
        string? candidate = null;
        switch (attempt)
        {
            case "wrong code":
                code = NotACodeOf(shown.Key);
                break;
            case "old key code":
                code = TotpTestCodes.NextUnused(oldKey);
                break;
            case "tampered candidate":
                candidate = shown.Candidate[..^4] + (shown.Candidate.EndsWith("AAAA", StringComparison.Ordinal) ? "BBBB" : "AAAA");
                break;
            case "missing candidate":
                candidate = string.Empty;
                break;
            case "expired candidate":
                // The candidate is older than ten minutes but the sign-in is fresh, so the gate lets the request through.
                clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
                await host.ReauthenticateAsync(session, $"/Account/Login?reauth=1&returnUrl={Uri.EscapeDataString(Page)}");
                var fresh = await session.Browser.GetStringAsync(Page);
                shown = shown with { Page = fresh };
                break;
        }

        using var response = await PostAsync(session, shown, code, candidate);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("role=\"alert\"", body, StringComparison.Ordinal);
        Assert.Equal(oldKey, await host.AuthenticatorKeyAsync());
        var refused = Assert.Single(sink.WithId(5013));
        Assert.Equal("ReenrolAuthenticator", refused.Properties["action"]);
        Assert.Equal(reason, refused.Properties["reason"]);
        Assert.Empty(sink.WithId(5012));
        var again = Read(body);
        if (reason == "WrongCode")
        {
            Assert.Equal(shown.Key, again.Key);             // the owner can try again with the key already in their app
            Assert.Equal(shown.Candidate, again.Candidate); // and the ten minutes still run from when it was first shown
        }
        else
        {
            Assert.NotEmpty(again.Key);
            Assert.NotEqual(shown.Key, again.Key);          // a candidate that cannot be read is discarded for a new one
        }
    }

    [Fact]
    public async Task AGoodCode_ReplacesTheKeyAndTheReplayMemory_RaisesOneEvent_AndEndsOnlyTheOtherSession()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: builder => builder.Logging.AddProvider(sink));
        var a = await host.SignInAsync();
        var b = await host.SignInAsync();
        var oldKey = await host.AuthenticatorKeyAsync();
        Assert.True(await ReplayRowCountAsync(host) >= 2); // the two sign-ins above
        var shown = await OpenAsync(a);
        var confirming = TotpTestCodes.NextUnused(shown.Key);

        using var response = await PostAsync(a, shown, confirming);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Account/Manage", response.Headers.Location!.OriginalString);
        Assert.Contains("Authenticator replaced.", await a.Browser.GetStringAsync("/Account/Manage"), StringComparison.Ordinal);
        Assert.Equal(shown.Key, await host.AuthenticatorKeyAsync());
        Assert.Equal(1, await ReplayRowCountAsync(host)); // only the confirming code
        Assert.Equal(await host.OwnerSubjectAsync(), Assert.Single(sink.WithId(5012)).Properties["subject"]);
        Assert.Empty(sink.WithId(5013));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(host.Client, a.Tokens.RefreshToken!)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host.Client, b.Tokens.RefreshToken!)).Status);

        Assert.False(await SignsInWithAsync(host, "198.51.100.41", TotpTestCodes.NextUnused(oldKey)), "A code of the old key must be refused.");
        Assert.False(await SignsInWithAsync(host, "198.51.100.42", confirming), "The confirming code was already used.");
        var next = TotpTestCodes.NextUnused(shown.Key);
        Assert.True(await SignsInWithAsync(host, "198.51.100.43", next), "A new code of the new key signs in.");
        Assert.False(await SignsInWithAsync(host, "198.51.100.44", next), "The same code a second time is a replay.");
    }

    [Fact]
    public async Task Abandoning_LeavesTheOldKeyWorking()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var session = await host.SignInAsync();
        var oldKey = await host.AuthenticatorKeyAsync();

        var shown = await OpenAsync(session);
        await session.Browser.GetStringAsync("/Account/Manage");

        Assert.NotEmpty(shown.Key);
        Assert.Equal(oldKey, await host.AuthenticatorKeyAsync());
        Assert.True(await SignsInWithAsync(host, "198.51.100.45", TotpTestCodes.NextUnused(oldKey)));
    }

    [Fact]
    public async Task WhenTheRecentSignInWindowEndsMidFlow_TheCandidateIsDiscarded()
    {
        var clock = TestClock.StartingNow();
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(clock, builder => builder.Logging.AddProvider(sink));
        var session = await host.SignInAsync();
        var oldKey = await host.AuthenticatorKeyAsync();
        var shown = await OpenAsync(session);
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        using var response = await PostAsync(session, shown, TotpTestCodes.NextUnused(shown.Key));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/Account/Login?reauth=1&returnUrl={Uri.EscapeDataString(Page)}", response.Headers.Location!.OriginalString);
        Assert.Equal(oldKey, await host.AuthenticatorKeyAsync());
        Assert.Equal("ReauthenticationRequired", Assert.Single(sink.WithId(5013)).Properties["reason"]);
        await host.ReauthenticateAsync(session, response.Headers.Location!.OriginalString);
        Assert.NotEqual(shown.Key, (await OpenAsync(session)).Key);
    }

    [Fact]
    public async Task APostWithNoAntiForgeryToken_IsRefused_AndChangesNothing()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var session = await host.SignInAsync();
        var oldKey = await host.AuthenticatorKeyAsync();
        var shown = await OpenAsync(session);

        using var response = await session.Browser.PostAsync(Page, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Candidate"] = shown.Candidate,
            ["Code"] = TotpTestCodes.NextUnused(shown.Key),
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(oldKey, await host.AuthenticatorKeyAsync());
    }

    private static async Task<int> ReplayRowCountAsync(SessionProbeHost host)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>().UsedAuthenticatorCodes.CountAsync();
    }

    /// <summary>A fresh browser, from its own address, sends the password and then exactly this code.</summary>
    private static async Task<bool> SignsInWithAsync(SessionProbeHost host, string address, string code)
    {
        using var browser = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        browser.DefaultRequestHeaders.Add("X-Test-Remote-Address", address);
        var page = await browser.GetStringAsync("/Account/Login");
        using var password = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiForgery().Match(page).Groups[1].Value,
            ["ReturnUrl"] = "/",
            ["RequiresTwoFactor"] = "false",
            ["Input.Username"] = "testowner",
            ["Input.Password"] = "Password123!",
        }));
        var codeStep = await password.Content.ReadAsStringAsync();
        using var response = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiForgery().Match(codeStep).Groups[1].Value,
            ["ReturnUrl"] = "/",
            ["RequiresTwoFactor"] = "true",
            ["TwoFactorInput.Code"] = code,
        }));
        return response.StatusCode == HttpStatusCode.Redirect;
    }
}
