using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.Identity;

/// <summary>
/// Feature 016 (contracts/configuration.md "PasskeyEnvironment derivation", research R2, FR-011, FR-032). The relying party id and the
/// allowed origin come from the issuer address and are never hard-coded. An IP literal cannot be a relying party, so passkeys are
/// unavailable there. The comparison is exact on scheme, host (case-insensitive) and port.
/// </summary>
public sealed class PasskeyEnvironmentTests
{
    [Theory]
    [InlineData("https://identity:5001", "identity")]
    [InlineData("https://identity.localhost:5101", "identity.localhost")]
    [InlineData("http://localhost:15001", "localhost")]
    [InlineData("HTTP://LocalHost:15001", "localhost")]
    public void ADnsIssuer_IsAvailable_AndNamesTheRelyingParty(string issuer, string expectedDomain)
    {
        var environment = new PasskeyEnvironment(issuer);

        Assert.True(environment.IsAvailable);
        Assert.Equal(expectedDomain, environment.ServerDomain);
    }

    [Theory]
    [InlineData("http://127.0.0.1:15001")]
    [InlineData("https://127.0.0.1:5001")]
    [InlineData("http://[::1]:15001")]
    [InlineData("https://10.0.0.5:5001")]
    [InlineData("not a uri")]
    [InlineData("/relative/path")]
    public async Task AnIpLiteralOrUnusableIssuer_IsUnavailable_WithNoRelyingParty_AndNoOriginAccepted(string issuer)
    {
        var environment = new PasskeyEnvironment(issuer);

        Assert.False(environment.IsAvailable);
        Assert.Null(environment.ServerDomain);
        Assert.False(await environment.ValidateOrigin(Context(issuer.StartsWith("http", StringComparison.Ordinal) ? issuer : "http://localhost:1")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnUnsetIssuer_LeavesTheRelyingPartyToThePlatform_AndTheHostDecides(string? issuer)
    {
        var environment = new PasskeyEnvironment(issuer);

        Assert.True(environment.IsAvailable);
        Assert.Null(environment.ServerDomain);
        Assert.True(environment.IsAvailableForRequestHost("localhost"));
        Assert.True(environment.IsAvailableForRequestHost("identity.localhost:5101"));
        Assert.False(environment.IsAvailableForRequestHost("127.0.0.1"));
        Assert.False(environment.IsAvailableForRequestHost("127.0.0.1:15001"));
        Assert.False(environment.IsAvailableForRequestHost("[::1]:15001"));
    }

    [Fact]
    public void AnUnsetIssuer_LeavesTheOriginCheckAtThePlatformDefault()
    {
        var options = new IdentityPasskeyOptions();

        new PasskeyEnvironment(null).Configure(options);

        Assert.Null(options.ServerDomain);
        Assert.Null(options.ValidateOrigin);
    }

    [Fact]
    public void ADnsIssuer_SetsTheRelyingPartyAndTheOriginCheckOnTheOptions()
    {
        var options = new IdentityPasskeyOptions();

        new PasskeyEnvironment("http://localhost:15001").Configure(options);

        Assert.Equal("localhost", options.ServerDomain);
        Assert.NotNull(options.ValidateOrigin);
    }

    [Theory]
    [InlineData("https://identity:5001", "https://identity:5001")]
    [InlineData("https://identity:5001", "HTTPS://IDENTITY:5001")]
    [InlineData("https://identity.localhost:5101", "https://identity.localhost:5101")]
    [InlineData("http://localhost:15001", "http://localhost:15001")]
    public async Task OnlyTheIssuersOwnOrigin_IsAccepted(string issuer, string origin)
    {
        var environment = new PasskeyEnvironment(issuer);

        Assert.True(await environment.ValidateOrigin(Context(origin)));
    }

    [Theory]
    [InlineData("https://identity:5001", "https://identity:5002")]
    [InlineData("https://identity:5001", "http://identity:5001")]
    [InlineData("https://identity:5001", "https://other:5001")]
    [InlineData("https://identity:5001", "https://sub.identity:5001")]
    [InlineData("https://identity:5001", "https://identity:5001.evil.test")]
    [InlineData("http://localhost:15001", "http://localhost:15002")]
    [InlineData("http://localhost:15001", "https://localhost:15001")]
    [InlineData("http://localhost:15001", "http://127.0.0.1:15001")]
    [InlineData("http://localhost:15001", "")]
    [InlineData("http://localhost:15001", "not an origin")]
    public async Task AnyOtherOrigin_IsRejected(string issuer, string origin)
    {
        var environment = new PasskeyEnvironment(issuer);

        Assert.False(await environment.ValidateOrigin(Context(origin)));
    }

    [Fact]
    public async Task ACrossOriginRequest_IsAlwaysRejected_EvenFromTheIssuersOwnOrigin()
    {
        var environment = new PasskeyEnvironment("https://identity:5001");

        Assert.False(await environment.ValidateOrigin(Context("https://identity:5001", crossOrigin: true)));
    }

    private static PasskeyOriginValidationContext Context(string origin, bool crossOrigin = false) => new()
    {
        Origin = origin,
        CrossOrigin = crossOrigin,
        HttpContext = new DefaultHttpContext(),
    };
}
