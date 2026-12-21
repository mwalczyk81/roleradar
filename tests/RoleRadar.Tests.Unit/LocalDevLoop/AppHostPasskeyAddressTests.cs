using RoleRadar.AppHost;
using RoleRadar.Identity.Services;
using Xunit;

namespace RoleRadar.Tests.Unit.LocalDevLoop;

/// <summary>
/// Feature 016 (FR-018, research R2): passkeys need a relying party that is a domain, so the local dev loop addresses Identity
/// by name. An IP literal there would silently switch passkeys off in the loop.
/// </summary>
public sealed class AppHostPasskeyAddressTests
{
    [Fact]
    public void TheIdentityIssuer_HasADnsHost_NeverAnIpLiteral()
    {
        var issuer = new Uri(AppHostSettings.IdentityIssuerUri);

        Assert.Equal(UriHostNameType.Dns, issuer.HostNameType);
        Assert.Equal("localhost", issuer.Host);
        Assert.Equal(AppHostSettings.IdentityHostPort, issuer.Port);
    }

    [Fact]
    public void PasskeysAreAvailable_AtTheLoopsIdentityIssuer()
    {
        var environment = new PasskeyEnvironment(AppHostSettings.IdentityIssuerUri);

        Assert.True(environment.IsAvailable);
        Assert.Equal("localhost", environment.ServerDomain);
    }
}
