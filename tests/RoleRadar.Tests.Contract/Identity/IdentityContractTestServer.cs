using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>How the fictional owner's second factor is set up when a contract host starts (feature 014).</summary>
internal enum OwnerSecondFactor
{
    /// <summary>Activated by submitting a code, as the interactive enrolment does. The code is recorded as used.</summary>
    ActivatedByCode,

    /// <summary>Two-factor switched on directly, with no code submitted, so no used-code record exists yet.</summary>
    EnabledWithoutCode,

    /// <summary>Provisioned but not activated: two-factor is off.</summary>
    NotActivated,
}

internal static class IdentityContractTestServer
{
    public static async Task<(WebApplication App, HttpClient Client, CookieContainer Cookies, string DbDir)> StartHostAsync(
        Action<WebApplicationBuilder>? configure = null,
        OwnerSecondFactor secondFactor = OwnerSecondFactor.ActivatedByCode,
        string[]? extraArgs = null,
        TimeProvider? timeProvider = null,
        bool promptOffered = true)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rrtest_identity_contract_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "identity.db");

        var args = new List<string> { "--urls", "http://127.0.0.1:0" };
        if (extraArgs is not null)
        {
            args.AddRange(extraArgs);
        }

        var app = RoleRadar.Identity.Program.CreateApp(
            args.ToArray(),
            builder =>
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:IdentityConnection"] = $"Data Source={dbPath}",
                    ["Clients:Web:Secret"] = "web-secret-test-123456789012345",
                    ["Clients:Headless:Secret"] = "headless-secret-test-123456789012345",
                    ["Clients:Web:RedirectUri"] = "https://localhost:5003/auth/callback",
                    ["Clients:Web:PostLogoutRedirectUri"] = "https://localhost:5003/auth/logout",
                });
                if (timeProvider is not null)
                {
                    // Feature 016 (T038): a test clock that replaces the host's TimeProvider, so a test can pass the stamp check interval.
                    builder.Services.AddSingleton(timeProvider);
                }

                configure?.Invoke(builder);
            });

        await app.StartAsync();

        using (var scope = app.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
            var provisioningService = OwnerProvisioningService.Create(dbContext);
            var provisionResult = await provisioningService.ProvisionOwnerAsync("testowner", "Password123!");
            if (secondFactor == OwnerSecondFactor.ActivatedByCode)
            {
                var totpCode = TotpTestCodes.NextUnused(provisionResult.AuthenticatorKey);
                var activated = await provisioningService.VerifyTotpAndActivateAsync(provisionResult.UserId, totpCode);
                Assert.True(activated);
            }
            if (promptOffered)
            {
                // Feature 016 (FR-008): an owner with no passkey is offered the "Add a passkey" step once after the first sign-in. The existing
                // contract tests sign in an owner with no passkey and follow the redirect to the authorize URL, so by default the fixture marks
                // the step as already offered. A test of the step itself starts the host with promptOffered: false.
                dbContext.UserTokens.Add(new Microsoft.AspNetCore.Identity.IdentityUserToken<Guid>
                {
                    UserId = provisionResult.UserId,
                    LoginProvider = "RoleRadar.Passkeys",
                    Name = "PromptOffered",
                    Value = "true",
                });
                await dbContext.SaveChangesAsync();
            }

            if (secondFactor == OwnerSecondFactor.EnabledWithoutCode)
            {
                var owner = dbContext.Users.Single(u => u.Id == provisionResult.UserId);
                owner.TwoFactorEnabled = true;
                await dbContext.SaveChangesAsync();
            }
        }

        var server = app.Services.GetRequiredService<IServer>();
        var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var cookies = new CookieContainer();
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            AllowAutoRedirect = false
        };
        var client = new HttpClient(handler) { BaseAddress = new Uri(address) };

        return (app, client, cookies, tempDir);
    }

    public static void AssertIsRedirect(HttpResponseMessage response)
    {
        Assert.True(
            response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.MovedPermanently or HttpStatusCode.TemporaryRedirect,
            $"Expected redirect status, got {response.StatusCode}");
    }

    private const string DefaultCodeVerifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~0123456789";

    /// <summary>The tokens of one authorization-code sign-in of the web client (feature 016).</summary>
    internal sealed record SignedInTokens(string IdToken, string AccessToken, string? RefreshToken)
    {
        /// <summary>The <c>sid</c> claim of the id token: the session this sign-in created.</summary>
        public string? Sid
        {
            get
            {
                var payload = IdToken.Split('.')[1];
                using var json = JsonDocument.Parse(WebEncoders.Base64UrlDecode(payload));
                return json.RootElement.TryGetProperty("sid", out var sid) ? sid.GetString() : null;
            }
        }
    }

    /// <summary>
    /// An authorization-code flow for a browser that is ALREADY signed in: no login page is shown, the code comes straight back. Fails if
    /// the host sends the browser to sign in (the session was rejected).
    /// </summary>
    public static async Task<SignedInTokens> AuthorizeWithExistingSessionAsync(HttpClient browser, string codeVerifier = DefaultCodeVerifier)
    {
        var challenge = Base64UrlTextEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        var authUrl = $"/connect/authorize?client_id=roleradar-web&response_type=code&scope=openid%20profile%20roleradar.api%20offline_access&redirect_uri={Uri.EscapeDataString("https://localhost:5003/auth/callback")}&code_challenge={challenge}&code_challenge_method=S256&state=state-{Guid.NewGuid():N}";
        var authorize = await browser.GetAsync(authUrl);
        AssertIsRedirect(authorize);
        var location = authorize.Headers.Location!;
        Assert.StartsWith("https://localhost:5003/auth/callback", location.ToString(), StringComparison.OrdinalIgnoreCase);
        var code = QueryHelpers.ParseQuery(location.Query)["code"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(code), "Expected an authorization code for the signed-in browser.");

        var token = await browser.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "roleradar-web",
            ["client_secret"] = "web-secret-test-123456789012345",
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = "https://localhost:5003/auth/callback",
            ["code_verifier"] = codeVerifier,
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        using var doc = JsonDocument.Parse(await token.Content.ReadAsStringAsync());
        return new SignedInTokens(
            doc.RootElement.GetProperty("id_token").GetString()!,
            doc.RootElement.GetProperty("access_token").GetString()!,
            doc.RootElement.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : null);
    }

    /// <summary>The refresh-token grant of the web client, exactly as <c>session.server.ts</c> sends it. Returns the status and, on success, the new refresh token.</summary>
    public static async Task<(HttpStatusCode Status, string? NewRefreshToken)> RefreshAsync(HttpClient client, string refreshToken)
    {
        using var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "roleradar-web",
            ["client_secret"] = "web-secret-test-123456789012345",
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        }));
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (response.StatusCode, null);
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, doc.RootElement.TryGetProperty("refresh_token", out var next) ? next.GetString() : null);
    }

    public static async Task<string> LoginAndGetIdTokenAsync(
        HttpClient client,
        IServiceProvider services,
        string codeVerifier = DefaultCodeVerifier) =>
        (await SignInAndGetTokensAsync(client, services, codeVerifier)).IdToken;

    /// <summary>Signs the fictional owner in (password, then code) through the web client's authorization-code flow and returns the tokens.</summary>
    public static async Task<SignedInTokens> SignInAndGetTokensAsync(
        HttpClient client,
        IServiceProvider services,
        string codeVerifier = DefaultCodeVerifier)
    {
        var challengeBytes = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        var codeChallenge = Base64UrlTextEncoder.Encode(challengeBytes);
        var state = "state-" + Guid.NewGuid().ToString("N");

        var authUrl = $"/connect/authorize?client_id=roleradar-web&response_type=code&scope=openid%20profile%20roleradar.api%20offline_access&redirect_uri={Uri.EscapeDataString("https://localhost:5003/auth/callback")}&code_challenge={codeChallenge}&code_challenge_method=S256&state={state}";
        var authResponse = await client.GetAsync(authUrl);
        AssertIsRedirect(authResponse);

        var loginUrl = authResponse.Headers.Location!.ToString();
        var loginPageResponse = await client.GetAsync(loginUrl);
        Assert.Equal(HttpStatusCode.OK, loginPageResponse.StatusCode);
        var loginHtml = await loginPageResponse.Content.ReadAsStringAsync();

        var tokenMatch = Regex.Match(loginHtml, @"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""");
        Assert.True(tokenMatch.Success, $"Expected __RequestVerificationToken. Status: {loginPageResponse.StatusCode}, Url: {loginUrl}, Html: {loginHtml}");
        var antiForgeryToken = tokenMatch.Groups[1].Value;

        var returnUrlMatch = Regex.Match(loginHtml, @"name=""ReturnUrl""[^>]*?value=""([^""]+)""");
        var returnUrl = returnUrlMatch.Success ? WebUtility.HtmlDecode(returnUrlMatch.Groups[1].Value) : authUrl;

        var step1Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = antiForgeryToken,
            ["ReturnUrl"] = returnUrl,
            ["RequiresTwoFactor"] = "false",
            ["Input.Username"] = "testowner",
            ["Input.Password"] = "Password123!"
        });

        var step1Response = await client.PostAsync(loginUrl, step1Content);
        Assert.Equal(HttpStatusCode.OK, step1Response.StatusCode);
        var step1Html = await step1Response.Content.ReadAsStringAsync();

        var token2Match = Regex.Match(step1Html, @"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""");
        Assert.True(token2Match.Success, "Expected __RequestVerificationToken in 2FA form");
        var antiForgeryToken2 = token2Match.Groups[1].Value;

        string totpCode;
        using (var scope = services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
            var user = dbContext.Users.Single(u => u.UserName == "testowner");
            var token = dbContext.UserTokens.Single(t => t.UserId == user.Id && t.Name == "AuthenticatorKey");
            // The owner was activated with a code in StartHostAsync; the sign-in must not reuse it (ADR 0042).
            totpCode = TotpTestCodes.NextUnused(token.Value!);
        }

        var step2Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = antiForgeryToken2,
            ["ReturnUrl"] = returnUrl,
            ["RequiresTwoFactor"] = "true",
            ["TwoFactorInput.Code"] = totpCode
        });

        var step2Response = await client.PostAsync(loginUrl, step2Content);
        AssertIsRedirect(step2Response);
        var authorizeRedirectUrl = step2Response.Headers.Location!.ToString();

        var authorizeResultResponse = await client.GetAsync(authorizeRedirectUrl);
        AssertIsRedirect(authorizeResultResponse);
        var callbackUri = authorizeResultResponse.Headers.Location!;
        Assert.StartsWith("https://localhost:5003/auth/callback", callbackUri.ToString(), StringComparison.OrdinalIgnoreCase);

        var query = QueryHelpers.ParseQuery(callbackUri.Query);
        var code = query["code"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(code), "Expected authorization code");

        var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "/connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = "roleradar-web",
                ["client_secret"] = "web-secret-test-123456789012345",
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = "https://localhost:5003/auth/callback",
                ["code_verifier"] = codeVerifier
            })
        };

        var tokenResponse = await client.SendAsync(tokenRequest);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var tokenJson = await tokenResponse.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(tokenJson);
        var idToken = doc.RootElement.GetProperty("id_token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(idToken), "Expected valid id_token");
        var accessToken = doc.RootElement.GetProperty("access_token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(accessToken), "Expected valid access_token");
        var refreshToken = doc.RootElement.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : null;

        return new SignedInTokens(idToken!, accessToken!, refreshToken);
    }
}
