using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleRadar.Identity.Data;
using RoleRadar.Identity.Services;
using Xunit;
using static RoleRadar.Tests.Contract.Identity.IdentityContractTestServer;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>One sign-in: its own cookie jar and the tokens it produced.</summary>
internal sealed record SignedInSession(HttpClient Browser, CookieContainer Cookies, SignedInTokens Tokens)
{
    public string AccessToken => Tokens.AccessToken;

    public string? Sid => Tokens.Sid;
}

/// <summary>What the host reports for one browser's cookie.</summary>
internal sealed record SessionProbe(string? CurrentSessionId, string? UserSessionId);

/// <summary>
/// Feature 016 (T034, T035): the real Identity host plus two test-only routes, added by a startup filter so nothing ships:
/// <c>GET /__test/session</c> reports what <see cref="CurrentSessionId"/> and Duende's <c>IUserSession</c> say for the request's
/// cookie, and <c>POST /__test/resignin</c> signs the owner in again with <c>SignInManager.SignInAsync</c> in the same browser, the
/// call the recent sign-in gate will make. Each <see cref="SignInAsync"/> uses a fresh cookie jar, so a test can hold several sessions.
/// </summary>
internal sealed class SessionProbeHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _directory;

    private SessionProbeHost(WebApplication app, HttpClient client, string directory)
    {
        _app = app;
        Client = client;
        _directory = directory;
    }

    public IServiceProvider Services => _app.Services;

    /// <summary>A client with no cookies, for calls that carry a bearer token.</summary>
    public HttpClient Client { get; }

    public static async Task<SessionProbeHost> StartAsync(TimeProvider? timeProvider = null, Action<WebApplicationBuilder>? configure = null, bool promptOffered = true)
    {
        var (app, client, _, directory) = await StartHostAsync(builder =>
        {
            // The probe adds only its startup filter: every service its routes use is registered by the production host (T041, proved by
            // IdentityHostWiringContractTests).
            builder.Services.AddSingleton<IStartupFilter, ProbeStartupFilter>();
            configure?.Invoke(builder);
        }, timeProvider: timeProvider, promptOffered: promptOffered);

        var bearerOnly = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = client.BaseAddress };
        client.Dispose();
        return new SessionProbeHost(app, bearerOnly, directory);
    }

    /// <summary>A new browser: its own cookie jar, signed in as the fictional owner through the web client's flow.</summary>
    public async Task<SignedInSession> SignInAsync()
    {
        var cookies = new CookieContainer();
        var browser = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }) { BaseAddress = Client.BaseAddress };
        var tokens = await SignInAndGetTokensAsync(browser, _app.Services);
        return new SignedInSession(browser, cookies, tokens);
    }

    public async Task<SessionProbe> ProbeAsync(SignedInSession session)
    {
        using var response = await session.Browser.GetAsync("/__test/session");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return new SessionProbe(
            json.RootElement.GetProperty("currentSessionId").GetString(),
            json.RootElement.GetProperty("userSessionId").GetString());
    }

    /// <summary>200 when the browser's Identity cookie is still accepted (this runs the security stamp check), 401 when it was rejected.</summary>
    public async Task<HttpStatusCode> WhoAmIAsync(SignedInSession session)
    {
        using var response = await session.Browser.GetAsync("/__test/whoami");
        return response.StatusCode;
    }

    /// <summary>Adds the fictional first passkey straight to the owner, with no session involved (a fixture, not a credential change).</summary>
    public async Task SeedPasskeyAsync()
    {
        using var response = await Client.PostAsync("/__test/seed-passkey", content: null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>Adds the fictional first passkey to the owner WITHOUT ending any session (a fixture, not a credential change).</summary>
    public async Task SeedPasskeyAsync(SignedInSession session)
    {
        using var response = await session.Browser.PostAsync("/__test/seed-passkey", content: null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>Makes a real credential change inside this browser's request and completes it with the coordinator. <c>kind</c> is password, add or rename.</summary>
    public async Task ChangeAsync(SignedInSession session, string kind, bool sessionUnknown = false)
    {
        using var response = await session.Browser.PostAsync($"/__test/change?kind={kind}&session={(sessionUnknown ? "unknown" : "current")}", content: null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>
    /// Signs the owner in again through the Login page the gate sent them to (password, then a code), in the same browser, and follows the
    /// redirect. Returns the path the owner lands on.
    /// </summary>
    public async Task<string> ReauthenticateAsync(SignedInSession session, string loginUrl)
    {
        var form = new Regex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""");
        var page = await session.Browser.GetStringAsync(loginUrl);
        var returnUrl = WebUtility.HtmlDecode(new Regex(@"name=""ReturnUrl""[^>]*?value=""([^""]*)""").Match(page).Groups[1].Value);
        using var password = await session.Browser.PostAsync(loginUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = form.Match(page).Groups[1].Value,
            ["ReturnUrl"] = returnUrl,
            ["RequiresTwoFactor"] = "false",
            ["Input.Username"] = "testowner",
            ["Input.Password"] = "Password123!",
        }));
        var codeStep = await password.Content.ReadAsStringAsync();
        string key;
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
            key = await db.UserTokens.AsNoTracking().Where(t => t.Name == "AuthenticatorKey").Select(t => t.Value!).SingleAsync();
        }

        using var code = await session.Browser.PostAsync(loginUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = form.Match(codeStep).Groups[1].Value,
            ["ReturnUrl"] = returnUrl,
            ["RequiresTwoFactor"] = "true",
            ["TwoFactorInput.Code"] = TotpTestCodes.NextUnused(key),
        }));
        Assert.Equal(HttpStatusCode.Redirect, code.StatusCode);
        return new Uri(new Uri("http://host"), code.Headers.Location!.OriginalString).AbsolutePath;
    }

    public async Task SignInAgainAsync(SignedInSession session)
    {
        using var response = await session.Browser.PostAsync("/__test/resignin", content: null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>The <c>SessionId</c> of every refresh-token grant, read straight from the operational table ("&lt;null&gt;" for a grant with none).</summary>
    public async Task<string[]> RefreshTokenSessionIdsAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        return await db.PersistedGrants.AsNoTracking()
            .Where(grant => grant.Type == "refresh_token")
            .Select(grant => grant.SessionId ?? "<null>")
            .ToArrayAsync();
    }

    /// <summary>
    /// A fresh browser signs in through the Login page (password, then a code) at <paramref name="returnUrl"/>. Returns the browser, signed
    /// in, and the address the code POST redirected to (the destination, or the "Add a passkey" step).
    /// </summary>
    public async Task<(HttpClient Browser, string Location)> SignInBrowserAsync(string returnUrl = "/")
    {
        var form = new Regex(@"name=""__RequestVerificationToken""[^>]*?value=""([^""]+)""");
        var browser = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = Client.BaseAddress };
        var loginUrl = $"/Account/Login?returnUrl={Uri.EscapeDataString(returnUrl)}";
        var page = await browser.GetStringAsync(loginUrl);
        using var password = await browser.PostAsync(loginUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = form.Match(page).Groups[1].Value,
            ["ReturnUrl"] = returnUrl,
            ["RequiresTwoFactor"] = "false",
            ["Input.Username"] = "testowner",
            ["Input.Password"] = "Password123!",
        }));
        var codeStep = await password.Content.ReadAsStringAsync();
        using var code = await browser.PostAsync(loginUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = form.Match(codeStep).Groups[1].Value,
            ["ReturnUrl"] = returnUrl,
            ["RequiresTwoFactor"] = "true",
            ["TwoFactorInput.Code"] = TotpTestCodes.NextUnused(await AuthenticatorKeyAsync()),
        }));
        Assert.Equal(HttpStatusCode.Redirect, code.StatusCode);
        return (browser, code.Headers.Location!.OriginalString);
    }

    /// <summary>
    /// The seeding helper of T058: gives the owner <paramref name="count"/> fictional passkeys (distinct credential ids, names "Seeded 1"...)
    /// and, when asked, removes the authenticator key so a passkey is the only working method (the state the last-method guard is proved in).
    /// </summary>
    public async Task SeedPasskeysAsync(int count, bool clearAuthenticator = false)
    {
        using var response = await Client.PostAsync($"/__test/seed-passkeys?count={count}&clearAuthenticator={clearAuthenticator}", content: null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>The credential id of seeded passkey number <paramref name="number"/> (1-based), for tests that must prove it is never shown.</summary>
    public static byte[] SeededCredentialId(int number) => [0x7E, (byte)number, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE];

    /// <summary>Whether the owner's "Add a passkey" step has been marked as offered.</summary>
    public async Task<bool> PromptOfferedAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        return await db.UserTokens.AsNoTracking().AnyAsync(t => t.LoginProvider == "RoleRadar.Passkeys" && t.Name == "PromptOffered");
    }

    /// <summary>The owner's stored authenticator key, so a test can produce a code (test code only).</summary>
    public async Task<string> AuthenticatorKeyAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        return await db.UserTokens.AsNoTracking().Where(t => t.Name == "AuthenticatorKey").Select(t => t.Value!).SingleAsync();
    }

    /// <summary>Sets the owner's failed-attempt count directly (a test fixture), so a lockout can be reached in one request.</summary>
    public async Task SetAccessFailedCountAsync(int count)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        await db.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET AccessFailedCount = {0}", count);
    }

    /// <summary>Whether the browser's Identity cookie carries the recent sign-in marker.</summary>
    public async Task<bool> HasRecentSignInMarkerAsync(SignedInSession session)
    {
        using var response = await session.Browser.GetAsync("/__test/marker");
        return await response.Content.ReadAsStringAsync() == "true";
    }

    /// <summary>How many passkeys the owner holds, read straight from the table.</summary>
    public async Task<int> PasskeyCountAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        return await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM AspNetUserPasskeys").SingleAsync();
    }

    /// <summary>The owner's id in the "D" format, as every event carries it.</summary>
    public async Task<string> OwnerSubjectAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        return (await db.Users.AsNoTracking().SingleAsync(u => u.UserName == "testowner")).Id.ToString("D");
    }

    /// <summary>Every back-channel or front-channel logout URI of every registered client (there must be none: no back-channel logout is added).</summary>
    public async Task<string[]> ClientLogoutUrisAsync()
    {
        using var scope = _app.Services.CreateScope();
        var clients = scope.ServiceProvider.GetRequiredService<Duende.IdentityServer.Stores.IClientStore>();
        var found = new List<string>();
        foreach (var clientId in new[] { "roleradar-web", "roleradar-headless" })
        {
            var client = await clients.FindClientByIdAsync(clientId, CancellationToken.None);
            Assert.NotNull(client);
            found.AddRange(new[] { client.BackChannelLogoutUri, client.FrontChannelLogoutUri }.Where(uri => !string.IsNullOrWhiteSpace(uri))!);
        }

        return [.. found];
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static UserPasskeyInfo Fixture() => new(
        credentialId: [0x16, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F],
        publicKey: [1, 2, 3, 4],
        createdAt: new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
        signCount: 0,
        transports: ["internal"],
        isUserVerified: true,
        isBackupEligible: false,
        isBackedUp: false,
        attestationObject: [9, 9],
        clientDataJson: [8, 8]);

    private sealed class ProbeStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                // Test-only: a TestServer request has no remote address, so every caller would share one limiter partition. A test that
                // plays one browser can name its own address (the limit stays 10 per minute per address); a test that does not is one address.
                if (context.Request.Headers.TryGetValue("X-Test-Remote-Address", out var address) && System.Net.IPAddress.TryParse(address.ToString(), out var parsed))
                {
                    context.Connection.RemoteIpAddress = parsed;
                }

                if (context.Request.Path == "/__test/session" && HttpMethods.IsGet(context.Request.Method))
                {
                    var current = await context.RequestServices.GetRequiredService<CurrentSessionId>().GetAsync(context.RequestAborted);
                    var userSession = await context.RequestServices.GetRequiredService<Duende.IdentityServer.Services.IUserSession>().GetSessionIdAsync(context.RequestAborted);
                    await context.Response.WriteAsJsonAsync(new { currentSessionId = current, userSessionId = userSession });
                    return;
                }

                if (context.Request.Path == "/__test/whoami" && HttpMethods.IsGet(context.Request.Method))
                {
                    var result = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
                    context.Response.StatusCode = result.Succeeded ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized;
                    return;
                }

                if (context.Request.Path == "/__test/marker" && HttpMethods.IsGet(context.Request.Method))
                {
                    var result = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
                    await context.Response.WriteAsync(result.Succeeded && result.Properties!.Items.ContainsKey("rr.signed_in_utc") ? "true" : "false");
                    return;
                }

                if (context.Request.Path == "/__test/seed-passkeys" && HttpMethods.IsPost(context.Request.Method))
                {
                    var users = context.RequestServices.GetRequiredService<UserManager<IdentityUser<Guid>>>();
                    var owner = (await users.FindByNameAsync("testowner"))!;
                    for (var number = 1; number <= int.Parse(context.Request.Query["count"].ToString(), System.Globalization.CultureInfo.InvariantCulture); number++)
                    {
                        var passkey = new UserPasskeyInfo(
                            credentialId: SeededCredentialId(number),
                            publicKey: [1, 2, 3, 4],
                            createdAt: new DateTimeOffset(2026, 12, 1, 9, number % 60, 0, TimeSpan.Zero),
                            signCount: 0,
                            transports: ["internal"],
                            isUserVerified: true,
                            isBackupEligible: false,
                            isBackedUp: false,
                            attestationObject: [9, 9],
                            clientDataJson: [8, 8])
                        { Name = $"Seeded {number}" };
                        Assert.True((await users.AddOrUpdatePasskeyAsync(owner, passkey)).Succeeded);
                    }

                    if (context.Request.Query["clearAuthenticator"] == "True")
                    {
                        Assert.True((await users.RemoveAuthenticationTokenAsync(owner, "[AspNetUserStore]", "AuthenticatorKey")).Succeeded);
                    }

                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }

                if (context.Request.Path == "/__test/seed-passkey" && HttpMethods.IsPost(context.Request.Method))
                {
                    var users = context.RequestServices.GetRequiredService<UserManager<IdentityUser<Guid>>>();
                    var owner = await users.FindByNameAsync("testowner");
                    Assert.True((await users.AddOrUpdatePasskeyAsync(owner!, Fixture())).Succeeded);
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }

                if (context.Request.Path == "/__test/change" && HttpMethods.IsPost(context.Request.Method))
                {
                    var services = context.RequestServices;
                    var users = services.GetRequiredService<UserManager<IdentityUser<Guid>>>();
                    var owner = (await users.FindByNameAsync("testowner"))!;
                    var kind = context.Request.Query["kind"].ToString();
                    CredentialChange change;
                    switch (kind)
                    {
                        case "password":
                            Assert.True((await users.ChangePasswordAsync(owner, "Password123!", "Replacement-Pass-456!")).Succeeded);
                            change = CredentialChange.PasswordChanged;
                            break;
                        case "add":
                            Assert.Equal(PasskeyAddOutcome.Added, await services.GetRequiredService<PasskeyService>().AddAsync(owner, Fixture(), "First passkey"));
                            change = CredentialChange.PasskeyAdded;
                            break;
                        case "rename":
                            Assert.Equal(PasskeyChangeOutcome.Done, await services.GetRequiredService<PasskeyService>().RenameAsync(owner, Fixture().CredentialId, "Renamed passkey"));
                            change = CredentialChange.PasskeyRenamed;
                            break;
                        default:
                            throw new InvalidOperationException("Unknown change kind.");
                    }

                    // The current session id is read as a page would read it, then handed to the coordinator. "unknown" simulates not knowing it.
                    var currentSession = context.Request.Query["session"] == "unknown"
                        ? null
                        : await services.GetRequiredService<CurrentSessionId>().GetAsync(context.RequestAborted);
                    await services.GetRequiredService<CredentialChangeCoordinator>().CompleteAsync(owner, change, currentSession, context.RequestAborted);
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }

                if (context.Request.Path == "/__test/resignin" && HttpMethods.IsPost(context.Request.Method))
                {
                    var users = context.RequestServices.GetRequiredService<UserManager<IdentityUser<Guid>>>();
                    var signIn = context.RequestServices.GetRequiredService<SignInManager<IdentityUser<Guid>>>();
                    var owner = await users.FindByNameAsync("testowner");
                    await signIn.SignInAsync(owner!, new AuthenticationProperties(), "pwd");
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }

                await nextMiddleware(context);
            });
            next(app);
        };
    }
}
