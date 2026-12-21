using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RoleRadar.Identity.Services;
using Xunit;
using static RoleRadar.Tests.Contract.Identity.IdentityContractTestServer;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>
/// Feature 016 (contracts/configuration.md, research R1, R6, R7, R9, FR-037, T039). What the REAL Identity host resolves: the passkey
/// options (user verification and resident key required; the relying party and the one allowed origin derived from the issuer), schema
/// version 3, the 1 minute stamp check interval driven by the host's own <c>TimeProvider</c>, the services the account area needs, the
/// bounded recent sign-in window setting that stops startup when invalid, and the unchanged global rate limit.
/// </summary>
public sealed class IdentityHostWiringContractTests
{
    [Fact]
    public async Task PasskeyOptions_AreDerivedFromTheIssuer_AndRequireUserVerificationAndAResidentKey()
    {
        await using var host = await SessionProbeHost.StartAsync(configure: builder => builder.Configuration["Identity:IssuerUri"] = "http://localhost:15001");

        var options = host.Services.GetRequiredService<IOptions<IdentityPasskeyOptions>>().Value;

        Assert.Equal("required", options.UserVerificationRequirement);
        Assert.Equal("required", options.ResidentKeyRequirement);
        Assert.Equal("localhost", options.ServerDomain);
        Assert.NotNull(options.ValidateOrigin);
        Assert.True(await options.ValidateOrigin!(Context("http://localhost:15001")));
        Assert.False(await options.ValidateOrigin!(Context("http://localhost:15002")));
        Assert.False(await options.ValidateOrigin!(Context("http://127.0.0.1:15001")));
    }

    [Fact]
    public async Task WithNoIssuer_TheRelyingPartyAndOriginStayAtThePlatformDefaults_ButTheRequirementsStillApply()
    {
        await using var host = await SessionProbeHost.StartAsync();

        var options = host.Services.GetRequiredService<IOptions<IdentityPasskeyOptions>>().Value;

        Assert.Equal("required", options.UserVerificationRequirement);
        Assert.Equal("required", options.ResidentKeyRequirement);
        Assert.Null(options.ServerDomain);
        Assert.Null(options.ValidateOrigin);
    }

    [Fact]
    public async Task SchemaVersion3_AndTheOneMinuteStampIntervalOnTheHostsTimeProvider_AreConfigured()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock);

        Assert.Equal(IdentitySchemaVersions.Version3, host.Services.GetRequiredService<IOptions<IdentityOptions>>().Value.Stores.SchemaVersion);
        var stamp = host.Services.GetRequiredService<IOptions<SecurityStampValidatorOptions>>().Value;
        Assert.Equal(TimeSpan.FromMinutes(1), stamp.ValidationInterval);
        Assert.Same(clock, stamp.TimeProvider);
        Assert.Same(clock, host.Services.GetRequiredService<TimeProvider>());
    }

    [Fact]
    public async Task TheAccountAreaServices_AreRegisteredByTheHostItself()
    {
        // The probe host adds nothing of its own (the registrations it needed before T041 were removed), so this proves Program.cs does.
        await using var host = await SessionProbeHost.StartAsync();
        using var scope = host.Services.CreateScope();

        foreach (var type in new[]
        {
            typeof(PasskeyEnvironment), typeof(PasskeyHandle), typeof(AuthenticatorEnrolment), typeof(RecentSignIn),
            typeof(PasskeyLastUsedStore), typeof(PasskeyService), typeof(CurrentSessionId), typeof(OwnerGrantRevocation), typeof(CredentialChangeCoordinator),
        })
        {
            Assert.NotNull(scope.ServiceProvider.GetService(type));
        }
    }

    [Theory]
    [InlineData("601")]
    [InlineData("3600")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    public void AnInvalidRecentSignInWindow_StopsStartup_WithAClearMessage(string setting)
    {
        var directory = Path.Combine(Path.GetTempPath(), "rrtest_identity_window_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var error = Assert.Throws<InvalidOperationException>(() => RoleRadar.Identity.Program.CreateApp(
                ["--urls", "http://127.0.0.1:0"],
                builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:IdentityConnection"] = $"Data Source={Path.Combine(directory, "identity.db")}",
                    ["Clients:Web:Secret"] = "web-secret-test-123456789012345",
                    ["Clients:Headless:Secret"] = "headless-secret-test-123456789012345",
                    ["Clients:Web:RedirectUri"] = "https://localhost:5003/auth/callback",
                    ["Clients:Web:PostLogoutRedirectUri"] = "https://localhost:5003/auth/logout",
                    ["Identity:Account:RecentSignInWindowSeconds"] = setting,
                })));

            Assert.Contains("Identity:Account:RecentSignInWindowSeconds", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AShortenedWindow_IsAccepted_AndItGatesAfterThatManySeconds()
    {
        var clock = TestClock.StartingNow();
        await using var host = await SessionProbeHost.StartAsync(clock, builder => builder.Configuration["Identity:Account:RecentSignInWindowSeconds"] = "300");
        var recent = host.Services.GetRequiredService<RecentSignIn>();
        var properties = new AuthenticationProperties();
        recent.Stamp(properties);

        clock.Advance(TimeSpan.FromSeconds(299));
        Assert.True(recent.IsRecent(properties));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(recent.IsRecent(properties));
    }

    // ENFORCEMENT (ADR 0017 addendum, research R9). Program.cs used to call UseRateLimiter() BEFORE UseRouting(), so the endpoint-level
    // RequireRateLimiting policy was not visible to the limiter and the limit was never enforced (11 requests in a row all returned 200).
    // The existing LockoutAndRateLimitingTests only check that the policy is registered with these values, so they never saw it.
    [Fact]
    public async Task TheGlobalAuthRateLimit_IsStill10RequestsPerMinutePerAddress()
    {
        await using var host = await SessionProbeHost.StartAsync();

        var statuses = new List<HttpStatusCode>();
        for (var request = 0; request < 11; request++)
        {
            using var response = await host.Client.GetAsync("/Account/Login");
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(10), status => Assert.Equal(HttpStatusCode.OK, status));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[10]);
    }

    [Fact]
    public async Task ARejectedRequest_SaysWhenToComeBack_InPlainText_WithTheAccountHeaders()
    {
        await using var host = await SessionProbeHost.StartAsync();
        for (var request = 0; request < 10; request++)
        {
            using var allowed = await host.Client.GetAsync("/Account/Login");
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }

        using var rejected = await host.Client.GetAsync("/Account/Login");

        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.NotNull(rejected.Headers.RetryAfter?.Delta);
        Assert.InRange(rejected.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        Assert.Equal("text/plain", rejected.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Too many requests. Wait a minute and try again.", await rejected.Content.ReadAsStringAsync());

        // The account security headers of ADR 0034 still apply to a refusal.
        Assert.StartsWith("default-src 'none'; ", rejected.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal("nosniff", rejected.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", rejected.Headers.GetValues("Referrer-Policy").Single());
        Assert.False(rejected.Headers.Contains("Set-Cookie"), "A refused request sets no cookie.");
    }

    private static PasskeyOriginValidationContext Context(string origin) => new()
    {
        Origin = origin,
        CrossOrigin = false,
        HttpContext = new DefaultHttpContext(),
    };
}
