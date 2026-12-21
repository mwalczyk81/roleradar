using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Xunit;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (contracts/identity-pages.md "/Account/Login", research R4, R5, FR-001 to FR-007, SC-007, T049). The sign-in page keeps
/// the username-and-password form and adds ONE "Sign in with a passkey" form that needs no username. A passkey ceremony needs a real
/// authenticator, which the browser lane has; here the refusal paths run against the real host: garbage, an unknown credential and a
/// known credential with a bad signature give no session, ONE generic message and ONE event whose reason is fixed. The ceremony shares the
/// Identity.TwoFactorUserId cookie with the password-then-code step (measured at T001), so the passkey form and its options are rendered
/// only on the first GET and on a failed-passkey re-render, never on the code step.
/// </summary>
public sealed partial class LoginPasskeyContractTests
{
    private static readonly string[] MalformedOrUnknown = ["Malformed", "UnknownCredential"];
    private const string GenericMessage = "Passkey sign-in failed. Try again or sign in another way.";
    private static readonly byte[] SeededCredentialId = [0x16, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F];

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""")]
    private static partial Regex AntiForgery();

    [GeneratedRegex(@"data-options=""([^""]*)""")]
    private static partial Regex DataOptions();

    [GeneratedRegex(@"name=""ReturnUrl""[^>]*?value=""([^""]*)""")]
    private static partial Regex ReturnUrlField();

    private static Action<Microsoft.AspNetCore.Builder.WebApplicationBuilder> Issuer(string issuer) =>
        builder => builder.Configuration["Identity:IssuerUri"] = issuer;

    [Fact]
    public async Task Get_ShowsTheUsernameForm_AndOnePasskeyForm_WithOptionsAndTheStaticScript()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://localhost:15001"));
        using var browser = Browser(host);

        var html = await browser.GetStringAsync("/Account/Login");

        Assert.Contains("name=\"Input.Username\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"Input.Password\"", html, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(html, "data-passkey-mode=\"get\""));
        Assert.Contains("Sign in with a passkey", html, StringComparison.Ordinal);
        Assert.Contains("src=\"/js/passkeys.js\"", html, StringComparison.Ordinal);
        var options = JsonDocument.Parse(WebUtility.HtmlDecode(DataOptions().Match(html).Groups[1].Value)).RootElement;
        Assert.False(string.IsNullOrEmpty(options.GetProperty("challenge").GetString()));
        Assert.Equal("localhost", options.GetProperty("rpId").GetString());
        Assert.Equal("required", options.GetProperty("userVerification").GetString());
        Assert.True(!options.TryGetProperty("allowCredentials", out var allow) || allow.GetArrayLength() == 0, "No username is typed, so no credential is named.");
    }

    [Fact]
    public async Task Get_HasNoPasskeyForm_WhenTheIssuerIsAnIpLiteral()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://127.0.0.1:15001"));
        using var browser = Browser(host);

        var html = await browser.GetStringAsync("/Account/Login");

        Assert.DoesNotContain("data-passkey-mode", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-options", html, StringComparison.Ordinal);
        Assert.Contains("name=\"Input.Username\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("{\"rawId\":\"AAAA\",\"type\":\"public-key\"}")]
    public async Task PostPasskey_WithGarbageOrAnUnknownCredential_GivesNoSession_OneGenericMessage_AndOneEventWithNoSubject(string credentialJson)
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: b => { Issuer("http://localhost:15001")(b); b.Logging.AddProvider(sink); });
        var cookies = new CookieContainer();
        using var browser = Browser(host, cookies);
        var login = await browser.GetStringAsync("/Account/Login");

        using var response = await browser.PostAsync("/Account/Login?handler=Passkey", Form(login, ("PasskeyCredentialJson", credentialJson), ("ReturnUrl", "/")));
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(GenericMessage, html, StringComparison.Ordinal);
        Assert.DoesNotContain(cookies.GetCookies(browser.BaseAddress!).Cast<Cookie>(), cookie => cookie.Name == ".AspNetCore.Identity.Application");
        var failed = Assert.Single(sink.WithId(5006));
        Assert.DoesNotContain("subject", failed.Properties.Keys);
        Assert.Contains(failed.Properties["reason"], MalformedOrUnknown);
        Assert.Empty(sink.WithId(5005));
        Assert.Contains("name=\"Input.Username\"", html, StringComparison.Ordinal);          // the fallback is still there
        Assert.Contains("data-passkey-mode=\"get\"", html, StringComparison.Ordinal);        // and so is a fresh passkey form (a failed-passkey re-render)
    }

    [Fact]
    public async Task PostPasskey_ForAKnownCredentialWithABadSignature_CountsAsTheFifthFailure_AndLocksTheAccount()
    {
        var sink = new EventSink();
        await using var host = await SessionProbeHost.StartAsync(configure: b => { Issuer("http://localhost:15001")(b); b.Logging.AddProvider(sink); });
        await host.SeedPasskeyAsync(await host.SignInAsync());
        await host.SetAccessFailedCountAsync(4);
        using var browser = Browser(host);
        var login = await browser.GetStringAsync("/Account/Login");
        var credential = JsonSerializer.Serialize(new
        {
            id = WebEncoders.Base64UrlEncode(SeededCredentialId),
            rawId = WebEncoders.Base64UrlEncode(SeededCredentialId),
            type = "public-key",
            response = new { clientDataJSON = "e30", authenticatorData = "AAAA", signature = "AAAA" },
        });

        using var response = await browser.PostAsync("/Account/Login?handler=Passkey", Form(login, ("PasskeyCredentialJson", credential), ("ReturnUrl", "/")));
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(GenericMessage, html, StringComparison.Ordinal); // the same message as any other rejection (US2 scenario 4)
        var subject = await host.OwnerSubjectAsync();
        var failed = Assert.Single(sink.WithId(5006));
        Assert.Equal(subject, failed.Properties["subject"]);
        Assert.Equal("AssertionInvalid", failed.Properties["reason"]);
        Assert.Equal(subject, Assert.Single(sink.WithId(5003)).Properties["subject"]);
    }

    [Fact]
    public async Task Reauth_ShowsConfirmItIsYou_AndKeepsOnlyALocalManageReturnPath()
    {
        await using var host = await SessionProbeHost.StartAsync();
        using var browser = Browser(host);

        var local = await browser.GetStringAsync("/Account/Login?reauth=1&returnUrl=%2FAccount%2FManage%2FPasskeys");
        var elsewhere = await browser.GetStringAsync("/Account/Login?reauth=1&returnUrl=https%3A%2F%2Fevil.test%2F");
        var notManage = await browser.GetStringAsync("/Account/Login?reauth=1&returnUrl=%2Fconnect%2Fauthorize");

        Assert.Contains("Confirm it is you", local, StringComparison.Ordinal);
        Assert.Equal("/Account/Manage/Passkeys", WebUtility.HtmlDecode(ReturnUrlField().Match(local).Groups[1].Value));
        Assert.Equal("/Account/Manage", WebUtility.HtmlDecode(ReturnUrlField().Match(elsewhere).Groups[1].Value));
        Assert.Equal("/Account/Manage", WebUtility.HtmlDecode(ReturnUrlField().Match(notManage).Groups[1].Value));
    }

    [Fact]
    public async Task PasswordAndCode_StillSignsIn_AndNowSetsTheRecentSignInMarker()
    {
        await using var host = await SessionProbeHost.StartAsync();

        var session = await host.SignInAsync();

        Assert.True(await host.HasRecentSignInMarkerAsync(session));
    }

    [Fact]
    public async Task AfterACorrectPassword_TheResponseIsTheCodeStep_WithNoPasskeyFormAndNoOptions_AndACodeThenSignsIn()
    {
        // Measured at T001: requesting passkey options while the code step is showing drops the pending step (shared cookie).
        await using var host = await SessionProbeHost.StartAsync(configure: Issuer("http://localhost:15001"));
        var key = await host.AuthenticatorKeyAsync();
        using var browser = Browser(host);
        var login = await browser.GetStringAsync("/Account/Login");
        Assert.Contains("data-passkey-mode=\"get\"", login, StringComparison.Ordinal);

        using var password = await browser.PostAsync("/Account/Login", Form(login, ("ReturnUrl", "/"), ("RequiresTwoFactor", "false"), ("Input.Username", "testowner"), ("Input.Password", "Password123!")));
        var codeStep = await password.Content.ReadAsStringAsync();

        Assert.Contains("name=\"TwoFactorInput.Code\"", codeStep, StringComparison.Ordinal);
        Assert.DoesNotContain("data-passkey-mode", codeStep, StringComparison.Ordinal);
        Assert.DoesNotContain("data-options", codeStep, StringComparison.Ordinal);
        Assert.DoesNotContain("passkeys.js", codeStep, StringComparison.Ordinal);

        using var code = await browser.PostAsync("/Account/Login", Form(codeStep, ("ReturnUrl", "/"), ("RequiresTwoFactor", "true"), ("TwoFactorInput.Code", TotpTestCodes.NextUnused(key))));
        Assert.Equal(HttpStatusCode.Redirect, code.StatusCode);
    }

    [Fact]
    public async Task FirstSignInWithNoPasskey_GoesToTheFirstPasskeyStep_ButNotAfterAReauth_AndNotWithAPasskey()
    {
        await using var host = await SessionProbeHost.StartAsync(promptOffered: false);
        var key = await host.AuthenticatorKeyAsync();

        var first = await SignInAsync(host, key, "/Account/Login?returnUrl=%2Fconnect%2Fauthorize%3Fx%3D1", "/connect/authorize?x=1");
        var reauth = await SignInAsync(host, key, "/Account/Login?reauth=1&returnUrl=%2FAccount%2FManage", "/Account/Manage");
        await host.SeedPasskeyAsync();
        var withPasskey = await SignInAsync(host, key, "/Account/Login?returnUrl=%2F", "/");

        Assert.Equal("/Account/Manage/FirstPasskey?returnUrl=%2Fconnect%2Fauthorize%3Fx%3D1", first);
        Assert.Equal("/Account/Manage", reauth);
        Assert.Equal("/", withPasskey);
    }

    [Fact]
    public async Task ANonLocalReturnUrl_IsIgnored_AfterAPasswordAndCodeSignIn()
    {
        await using var host = await SessionProbeHost.StartAsync();
        var key = await host.AuthenticatorKeyAsync();

        var location = await SignInAsync(host, key, "/Account/Login?returnUrl=https%3A%2F%2Fevil.test%2F", "https://evil.test/");

        Assert.Equal("/", location);
    }

    [Fact]
    public async Task ASignInInTheSameCookieJarThroughTheLoginPage_KeepsTheSessionId_AndTheEarlierRefreshTokenStillRefreshesAfterAChange()
    {
        // The gate's re-sign-in path (research R8). If the session id changed here the plan's contingency would apply: stop and report.
        await using var host = await SessionProbeHost.StartAsync();
        var session = await host.SignInAsync();
        var before = (await host.ProbeAsync(session)).CurrentSessionId;

        var landed = await host.ReauthenticateAsync(session, "/Account/Login?reauth=1&returnUrl=%2FAccount%2FManage");
        var after = (await host.ProbeAsync(session)).CurrentSessionId;
        await host.ChangeAsync(session, "password");
        var refreshed = await IdentityContractTestServer.RefreshAsync(host.Client, session.Tokens.RefreshToken!);

        Assert.Equal("/Account/Manage", landed);
        Assert.Equal(before, after);
        Assert.Equal(HttpStatusCode.OK, refreshed.Status);
    }

    private static HttpClient Browser(SessionProbeHost host, CookieContainer? cookies = null) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = cookies ?? new CookieContainer() }) { BaseAddress = host.Client.BaseAddress };

    private static FormUrlEncodedContent Form(string page, params (string Name, string Value)[] fields)
    {
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", AntiForgery().Match(page).Groups[1].Value) };
        form.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)));
        return new FormUrlEncodedContent(form);
    }

    /// <summary>A fresh browser signs in through the login page at <paramref name="loginUrl"/>; returns where the code POST redirects.</summary>
    private static async Task<string> SignInAsync(SessionProbeHost host, string key, string loginUrl, string returnUrl)
    {
        using var browser = Browser(host);
        var login = await browser.GetStringAsync(loginUrl);
        using var password = await browser.PostAsync(loginUrl, Form(login, ("ReturnUrl", returnUrl), ("RequiresTwoFactor", "false"), ("Input.Username", "testowner"), ("Input.Password", "Password123!")));
        var codeStep = await password.Content.ReadAsStringAsync();
        using var code = await browser.PostAsync(loginUrl, Form(codeStep, ("ReturnUrl", returnUrl), ("RequiresTwoFactor", "true"), ("TwoFactorInput.Code", TotpTestCodes.NextUnused(key))));
        Assert.Equal(HttpStatusCode.Redirect, code.StatusCode);
        return code.Headers.Location!.OriginalString;
    }
}
